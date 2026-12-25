using System.Collections.Concurrent;
using System.Text.Json;
using TinadecTerminal.Cli;
using TinadecTerminal.ExternalAgents;
using TinadecTerminal.Probe;
using TinadecTerminal.Security;
using TinadecTerminal.Tools;

namespace TinadecTerminal.Bus;

public sealed record LocalModeExecutionResult(
    bool Ok,
    string Summary,
    string? SessionRef = null,
    string? ErrorCode = null,
    string? ErrorMessage = null);

/// <summary>
/// Optional Layer 1 hook for executing `executor_kind = "tinadec_mode"` dispatches.
/// Layer 0 (Hand profile) leaves this null and serves tools_hand + external_cli dispatches.
/// </summary>
public interface ILocalModeDispatcher
{
    IReadOnlyList<NodeModeManifestDto> ListModes();

    Task<LocalModeExecutionResult> ExecuteModeAsync(
        SessionDispatchPayload dispatch,
        string workspaceRoot,
        Func<string, ValueTask> onDelta,
        CancellationToken cancellationToken = default);
}

public sealed record NodeBusOptions
{
    public required string NodeId { get; init; }
    public required string NodeName { get; init; }
    public required string NodeToken { get; init; }
    public string SpaceId { get; init; } = string.Empty;
    public required string WsUrl { get; init; }
    public string ServerUrl { get; init; } = string.Empty;
    public required string Ring { get; init; } // "hand" | "brain"
    public AccessPresetPolicy PresetPolicy { get; init; } = AccessPresetPolicy.FromKind(AccessPresetKind.SelfHand);
    public string? ExpectedLeaseSecret { get; init; }
    public bool ProviderProxyEnabled { get; init; }
    public string ProviderProxyEndpoint { get; init; } = string.Empty;
    /// <summary>
    /// Application ping interval. Denv's default heartbeat is 15s and the read timeout is 45s.
    /// Values above 20s are clamped so a stale local default cannot outlive the server timeout.
    /// </summary>
    public TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan InitialReconnectDelay { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan MaxReconnectDelay { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// Unified Node Bus outbound client implementing Contract 02:
/// - node.hello -> node.manifest_sync
/// - Exponential-backoff auto-reconnect + periodic heartbeat ping + manifest re-sync
/// - Non-blocking concurrent session.dispatch (never blocks gate_decided / cancel / steer / ping)
/// - tool.remote_invoke -> tool.remote_result (workspace-bounded + lease/token/guest/path guards + remote gate bridge)
/// - session.dispatch (external_cli &amp; tinadec_mode) -> session.delta / session.progress / session.artifact / session.complete / session.error
/// - session.cancel / session.steer / session.archive (with persistent SessionBindingStore)
/// - interaction.gate_requested / interaction.gate_decided / interaction.gate_result (anti-TOCTOU nonce + idempotency)
/// - p2p.offer / p2p.answer / p2p.ice data-plane signaling
/// </summary>
public sealed class UnifiedNodeBusClient
{
    private readonly NodeBusOptions _options;
    private readonly INodeBusTransport _transport;
    private readonly EnvironmentProber _prober;
    private readonly SandboxedToolHost _toolHost;
    private readonly ExternalAgentRegistry _externalAgents;
    private readonly GatePolicyEvaluator _policyEvaluator;
    private readonly P2pSignalingCoordinator _p2p;
    private readonly ILocalModeDispatcher? _localModeDispatcher;
    private readonly SessionBindingStore? _bindingStore;

    private readonly ConcurrentDictionary<string, CancellationTokenSource> _activeDispatches = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task> _activeDispatchTasks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ConcurrentQueue<string>> _steeringQueues = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PendingGateState> _pendingGates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _gateIdempotencyLog = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _archivedThreads = new(StringComparer.Ordinal);
    private int _heartbeatIntervalMs;
    private int _terminalStop;

    private sealed record PendingGateState(string GateId, string Nonce, long ExpiresAtUnixMs, TaskCompletionSource<InteractionGateDecidedPayload> Completion);

    public UnifiedNodeBusClient(
        NodeBusOptions options,
        INodeBusTransport transport,
        EnvironmentProber prober,
        SandboxedToolHost toolHost,
        ExternalAgentRegistry externalAgents,
        ILocalModeDispatcher? localModeDispatcher = null,
        SessionBindingStore? bindingStore = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _prober = prober ?? throw new ArgumentNullException(nameof(prober));
        _toolHost = toolHost ?? throw new ArgumentNullException(nameof(toolHost));
        _externalAgents = externalAgents ?? throw new ArgumentNullException(nameof(externalAgents));
        _policyEvaluator = new GatePolicyEvaluator(options.PresetPolicy);
        _p2p = new P2pSignalingCoordinator(options.NodeId);
        _localModeDispatcher = localModeDispatcher;
        _bindingStore = bindingStore;
        _heartbeatIntervalMs = ClampHeartbeatMs((long)options.HeartbeatInterval.TotalMilliseconds);

        if (_bindingStore is not null)
        {
            foreach (var b in _bindingStore.ListAll())
            {
                if (b.Archived && !string.IsNullOrWhiteSpace(b.ThreadId))
                    _archivedThreads[b.ThreadId] = true;
            }
        }
    }

    public P2pSignalingCoordinator P2p => _p2p;
    public int ActiveDispatchCount => _activeDispatches.Count;
    internal int HeartbeatIntervalMs => Volatile.Read(ref _heartbeatIntervalMs);
    internal bool TerminalStop => Volatile.Read(ref _terminalStop) != 0;
    internal string? TerminalStopReason { get; private set; }

    public bool IsThreadArchived(string threadId) => _archivedThreads.TryGetValue(threadId, out var a) && a;

    public IReadOnlyList<string> GetPendingSteeringGuidance(string dispatchId) =>
        _steeringQueues.TryGetValue(dispatchId, out var q) ? q.ToArray() : [];

    public async Task WaitForActiveDispatchesAsync(CancellationToken cancellationToken = default)
    {
        var tasks = _activeDispatchTasks.Values.ToArray();
        if (tasks.Length > 0)
            await Task.WhenAll(tasks).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task ConnectAndSyncAsync(CancellationToken cancellationToken = default)
    {
        var effectiveWsUrl = BuildNodeWebSocketUrl(_options.WsUrl, _options.NodeId, _options.ServerUrl);
        var token = SecurityGuards.ValidateBearerToken(_options.NodeToken, nameof(_options.NodeToken));

        await _transport.ConnectAsync(effectiveWsUrl, token, cancellationToken).ConfigureAwait(false);

        // 1. Send node.hello. Token stays on the Authorization header; Denv persists node_kind/os/arch.
        var capabilities = new List<string> { "tools_hand", "external_agents", "p2p_signaling" };
        if (string.Equals(_options.Ring, "brain", StringComparison.OrdinalIgnoreCase))
            capabilities.Add("tinadec_modes");
        var hello = new NodeHelloPayload
        {
            NodeId = _options.NodeId,
            NodeName = _options.NodeName,
            HostLabel = Environment.MachineName,
            NodeKind = _options.Ring,
            Capabilities = capabilities,
        };
        await SendFrameAsync(BusFrameTypes.NodeHello, hello, TerminalJsonContext.Default.NodeHelloPayload, cancellationToken).ConfigureAwait(false);

        // 2. Probe environment & discover external CLIs, then send node.manifest_sync
        var manifest = await BuildManifestAsync(cancellationToken).ConfigureAwait(false);
        await SendFrameAsync(BusFrameTypes.NodeManifestSync, manifest, TerminalJsonContext.Default.NodeManifestSyncPayload, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs a resilient auto-reconnecting node loop with exponential backoff and periodic heartbeat pings.
    /// Ideal for the always-on `tinadec node` / `tinadec daemon` background service.
    /// </summary>
    public async Task RunWithReconnectAsync(
        Func<INodeBusTransport> transportFactory,
        Action<string>? onStatus = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transportFactory);
        var delay = _options.InitialReconnectDelay;
        var attempt = 0;

        while (!cancellationToken.IsCancellationRequested)
        {
            attempt++;
            await using var transport = transportFactory();
            var sessionClient = new UnifiedNodeBusClient(
                _options,
                transport,
                _prober,
                _toolHost,
                _externalAgents,
                _localModeDispatcher,
                _bindingStore);

            try
            {
                onStatus?.Invoke(attempt == 1
                    ? $"Connecting node '{_options.NodeName}' ({_options.NodeId}) [ring={_options.Ring}] to {_options.WsUrl}..."
                    : $"Reconnecting node '{_options.NodeName}' (attempt #{attempt})...");

                await sessionClient.ConnectAndSyncAsync(cancellationToken).ConfigureAwait(false);
                delay = _options.InitialReconnectDelay;
                onStatus?.Invoke("Connected and synced manifest. Listening for dispatches...");

                using var loopCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var heartbeatTask = RunHeartbeatLoopAsync(transport, () => sessionClient.HeartbeatIntervalMs, loopCts.Token);
                try
                {
                    await sessionClient.RunReceiveLoopAsync(loopCts.Token).ConfigureAwait(false);
                }
                finally
                {
                    loopCts.Cancel();
                    try { await heartbeatTask.ConfigureAwait(false); } catch { }
                    await sessionClient.WaitForActiveDispatchesAsync(CancellationToken.None).ConfigureAwait(false);
                }

                if (sessionClient.TerminalStop)
                {
                    onStatus?.Invoke(sessionClient.TerminalStopReason ?? "Node session ended by the server. Not reconnecting.");
                    break;
                }

                if (cancellationToken.IsCancellationRequested)
                    break;

                onStatus?.Invoke($"Connection closed by remote host. Reconnecting in {delay.TotalSeconds:F0}s...");
            }
            catch (NodeBusTerminalStopException ex)
            {
                onStatus?.Invoke(ex.Message);
                break;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (IsTerminalHandshakeFailure(ex))
            {
                onStatus?.Invoke($"Node Bus authentication rejected ({ex.Message}). Not retrying; re-pair or unpause the node.");
                break;
            }
            catch (Exception ex)
            {
                onStatus?.Invoke($"Node Bus error: {ex.Message}. Reconnecting in {delay.TotalSeconds:F0}s...");
            }

            try
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, _options.MaxReconnectDelay.TotalMilliseconds));
        }
    }

    private static async Task RunHeartbeatLoopAsync(INodeBusTransport transport, Func<int> intervalMs, CancellationToken ct)
    {
        var elapsedMs = 0;
        while (!ct.IsCancellationRequested && transport.IsConnected)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            elapsedMs += 1000;
            var current = intervalMs();
            if (current < 1000)
                current = 15_000;
            if (elapsedMs < current)
                continue;

            elapsedMs = 0;
            if (!transport.IsConnected)
                break;
            try
            {
                await transport.SendAsync(new WireEnvelope
                {
                    Type = BusFrameTypes.Ping,
                    Id = Guid.NewGuid().ToString("N"),
                    Ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                }, ct).ConfigureAwait(false);
            }
            catch
            {
                break;
            }
        }
    }

    internal static string BuildNodeWebSocketUrl(string wsUrl, string nodeId, string? serverUrl = null)
    {
        wsUrl = NormalizeOfficeWebSocketUrl(serverUrl, wsUrl);
        if (string.IsNullOrWhiteSpace(nodeId))
            return wsUrl;

        var uri = new Uri(wsUrl, UriKind.Absolute);
        if (!string.IsNullOrEmpty(uri.Query))
        {
            foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = pair.IndexOf('=');
                var key = Uri.UnescapeDataString(eq >= 0 ? pair[..eq] : pair).Trim();
                if (string.Equals(key, "node_id", StringComparison.OrdinalIgnoreCase))
                    return wsUrl;
            }
        }

        var fragmentIndex = wsUrl.IndexOf('#');
        var basePart = fragmentIndex >= 0 ? wsUrl[..fragmentIndex] : wsUrl;
        var fragmentPart = fragmentIndex >= 0 ? wsUrl[fragmentIndex..] : string.Empty;
        var separator = basePart.Contains('?')
            ? (basePart.EndsWith('?') || basePart.EndsWith('&') ? string.Empty : "&")
            : "?";
        var effectiveUrl = $"{basePart}{separator}node_id={Uri.EscapeDataString(nodeId)}{fragmentPart}";
        SecurityGuards.EnsureNoTokenInUrlQuery(effectiveUrl);
        return effectiveUrl;
    }

    /// <summary>
    /// Resolves a pair-response ws_url against the server the user actually joined.
    /// Relative paths and an http(s) scheme mismatch are the cases that fail ClientWebSocket.Connect.
    /// Never downgrades wss to ws.
    /// </summary>
    internal static string NormalizeOfficeWebSocketUrl(string? serverUrl, string wsUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(wsUrl);
        var raw = wsUrl.Trim();
        Uri absolute;
        if (TryParseWebSocketUri(raw, out var parsed))
        {
            var upgraded = UpgradeMatchingHttpsEndpoint(serverUrl, parsed);
            if (ReferenceEquals(upgraded, parsed)
                && (parsed.Scheme.Equals("ws", StringComparison.OrdinalIgnoreCase) || parsed.Scheme.Equals("wss", StringComparison.OrdinalIgnoreCase)))
            {
                SecurityGuards.EnsureNoTokenInUrlQuery(raw);
                return raw;
            }

            absolute = upgraded;
        }
        else if (Uri.TryCreate(serverUrl, UriKind.Absolute, out var server))
        {
            var secure = server.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
                || server.Scheme.Equals("wss", StringComparison.OrdinalIgnoreCase);
            var pathAndQuery = raw.StartsWith('/') ? raw : "/" + raw;
            var split = pathAndQuery.IndexOf('?');
            var path = split >= 0 ? pathAndQuery[..split] : pathAndQuery;
            var query = split >= 0 ? pathAndQuery[(split + 1)..] : string.Empty;
            var builder = new UriBuilder(server)
            {
                Scheme = secure ? "wss" : "ws",
                Path = path,
            };
            if (!string.IsNullOrEmpty(query))
                builder.Query = query;
            if (server.IsDefaultPort)
                builder.Port = -1;
            absolute = builder.Uri;
        }
        else
        {
            throw new ArgumentException($"WebSocket URL '{wsUrl}' is not absolute and no server URL is available to resolve it.", nameof(wsUrl));
        }

        if (absolute.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) || absolute.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase))
        {
            var secure = absolute.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase);
            var builder = new UriBuilder(absolute) { Scheme = secure ? "wss" : "ws" };
            if (absolute.IsDefaultPort)
                builder.Port = -1;
            absolute = builder.Uri;
        }

        var text = absolute.AbsoluteUri;
        if (text.EndsWith('?'))
            text = text[..^1];
        SecurityGuards.EnsureNoTokenInUrlQuery(text);
        return text;
    }

    private static bool TryParseWebSocketUri(string raw, out Uri uri)
    {
        if (Uri.TryCreate(raw, UriKind.Absolute, out uri!)
            && (uri.Scheme.Equals("ws", StringComparison.OrdinalIgnoreCase)
                || uri.Scheme.Equals("wss", StringComparison.OrdinalIgnoreCase)
                || uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
                || uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        uri = null!;
        return false;
    }

    private static Uri UpgradeMatchingHttpsEndpoint(string? serverUrl, Uri ws)
    {
        if (!ws.Scheme.Equals("ws", StringComparison.OrdinalIgnoreCase) && !ws.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase))
            return ws;
        if (!Uri.TryCreate(serverUrl, UriKind.Absolute, out var server))
            return ws;
        var serverSecure = server.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) || server.Scheme.Equals("wss", StringComparison.OrdinalIgnoreCase);
        if (!serverSecure || !string.Equals(server.IdnHost, ws.IdnHost, StringComparison.OrdinalIgnoreCase))
            return ws;

        var serverPort = server.IsDefaultPort ? 443 : server.Port;
        var wsPort = ws.IsDefaultPort ? (ws.Scheme.Equals("ws", StringComparison.OrdinalIgnoreCase) || ws.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ? 80 : 443) : ws.Port;
        if (!(ws.IsDefaultPort && server.IsDefaultPort) && wsPort != serverPort)
            return ws;

        var builder = new UriBuilder(ws)
        {
            Scheme = "wss",
            Port = ws.IsDefaultPort && server.IsDefaultPort ? -1 : serverPort,
        };
        return builder.Uri;
    }

    public async Task<NodeManifestSyncPayload> BuildManifestAsync(CancellationToken cancellationToken = default)
    {
        var probe = await _prober.ProbeAsync(cancellationToken).ConfigureAwait(false);
        var discoveredAgents = await _externalAgents.DiscoverAllAsync(cancellationToken).ConfigureAwait(false);
        var nowUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var spaceId = _options.SpaceId ?? string.Empty;

        var wireProbe = new NodeProbeDto
        {
            Os = probe.Os,
            Arch = probe.Arch,
            CpuCores = probe.CpuCores,
            MemoryMb = probe.TotalMemoryMb,
            GpuNames = probe.Gpus
                .Select(g => g.Name)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .ToArray(),
            Toolchains = probe.Toolchains
                .Where(t => t.Available)
                .Select(t => t.Name)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .ToArray(),
            Hostname = probe.Hostname,
        };

        var toolsHand = _toolHost.ListTools()
            .Select(t => t.ToolId)
            .ToArray();

        var workspaces = _toolHost.ListWorkspaces()
            .Select(w => new NodeWorkspaceManifestDto
            {
                NodeId = _options.NodeId,
                ProjectId = w.WorkspaceId,
                SpaceId = spaceId,
                Name = Path.GetFileName(w.WritableRoot),
                RootSummary = w.WritableRoot,
                SyncEnabled = true,
                UpdatedAt = nowUnixMs,
            })
            .ToArray();

        var modes = (_localModeDispatcher?.ListModes() ?? [])
            .Select(m => m with
            {
                NodeId = _options.NodeId,
                SpaceId = string.IsNullOrWhiteSpace(m.SpaceId) ? spaceId : m.SpaceId,
                UpdatedAt = m.UpdatedAt > 0 ? m.UpdatedAt : nowUnixMs,
            })
            .ToArray();

        var externalAgents = discoveredAgents
            .Select(a => new NodeExternalAgentManifestDto
            {
                NodeId = _options.NodeId,
                AgentId = a.AgentId,
                SpaceId = spaceId,
                AdapterKind = NormalizeAdapterKind(a.AdapterKind),
                DisplayName = a.DisplayName,
                Version = a.Version,
                Capabilities = a.Capabilities,
                Available = a.Available,
                UpdatedAt = nowUnixMs,
            })
            .ToArray();

        return new NodeManifestSyncPayload
        {
            NodeId = _options.NodeId,
            SpaceId = string.IsNullOrWhiteSpace(spaceId) ? null : spaceId,
            Full = true,
            Ring = _options.Ring,
            Probe = wireProbe,
            ToolsHand = toolsHand,
            Workspaces = workspaces,
            Modes = modes,
            ExternalAgents = externalAgents,
            Companions = [],
            ProviderProxy = _options.ProviderProxyEnabled,
        };
    }

    private static string NormalizeAdapterKind(string? adapterKind) =>
        string.Equals(adapterKind?.Trim(), "acp", StringComparison.OrdinalIgnoreCase)
            ? "acp"
            : "cli_stdio";

    /// <summary>
    /// Non-blocking receive loop: dispatches `session.dispatch` and `tool.remote_invoke` concurrently
    /// off the receive pump so inbound `interaction.gate_decided`, `session.cancel`, `session.steer`,
    /// and `ping` frames are ALWAYS processed immediately without deadlock.
    /// </summary>
    public async Task RunReceiveLoopAsync(CancellationToken cancellationToken = default)
    {
        while (!cancellationToken.IsCancellationRequested && _transport.IsConnected)
        {
            var frame = await _transport.ReceiveAsync(cancellationToken).ConfigureAwait(false);
            if (frame is null)
                break;

            await HandleInboundFrameAsync(frame, cancellationToken, dispatchConcurrently: true).ConfigureAwait(false);
            if (TerminalStop)
                throw new NodeBusTerminalStopException(TerminalStopReason ?? "Node session ended by the server. Not reconnecting.");
        }
    }

    public async Task HandleInboundFrameAsync(
        WireEnvelope frame,
        CancellationToken cancellationToken = default,
        bool dispatchConcurrently = false)
    {
        switch (frame.Type)
        {
            case BusFrameTypes.NodeWelcome:
                NoteWelcome(frame.Payload);
                break;

            case BusFrameTypes.NodeRevoked:
                MarkTerminalStop("Node token was revoked. Not reconnecting; run join again.");
                break;

            case BusFrameTypes.NodeUnbind:
                MarkTerminalStop("Node was unbound. Not reconnecting; run join again.");
                break;

            case BusFrameTypes.NodePaused:
                var resume = frame.Payload.ValueKind == JsonValueKind.Object
                    && frame.Payload.TryGetProperty("paused", out var paused)
                    && paused.ValueKind == JsonValueKind.False;
                if (!resume)
                    MarkTerminalStop("Node was paused. Not reconnecting until it is resumed.");
                break;

            case BusFrameTypes.Ping:
                await _transport.SendAsync(new WireEnvelope
                {
                    Type = BusFrameTypes.Pong,
                    Id = frame.Id,
                }, cancellationToken).ConfigureAwait(false);
                break;

            case BusFrameTypes.ToolRemoteInvoke:
                if (dispatchConcurrently)
                {
                    var key = $"tool_{frame.Id ?? Guid.NewGuid().ToString("N")}";
                    var t = Task.Run(() => HandleToolRemoteInvokeAsync(frame, cancellationToken), cancellationToken);
                    _activeDispatchTasks[key] = t;
                    _ = t.ContinueWith(_ => _activeDispatchTasks.TryRemove(key, out Task? _), TaskScheduler.Default);
                }
                else
                {
                    await HandleToolRemoteInvokeAsync(frame, cancellationToken).ConfigureAwait(false);
                }
                break;

            case BusFrameTypes.SessionDispatch:
                if (dispatchConcurrently)
                {
                    var key = $"disp_{frame.Id ?? Guid.NewGuid().ToString("N")}";
                    var t = Task.Run(() => HandleSessionDispatchAsync(frame, cancellationToken), cancellationToken);
                    _activeDispatchTasks[key] = t;
                    _ = t.ContinueWith(_ => _activeDispatchTasks.TryRemove(key, out Task? _), TaskScheduler.Default);
                }
                else
                {
                    await HandleSessionDispatchAsync(frame, cancellationToken).ConfigureAwait(false);
                }
                break;

            case BusFrameTypes.SessionSteer:
                await HandleSessionSteerAsync(frame, cancellationToken).ConfigureAwait(false);
                break;

            case BusFrameTypes.SessionCancel:
                HandleSessionCancel(frame);
                break;

            case BusFrameTypes.SessionArchive:
                HandleSessionArchive(frame);
                break;

            case BusFrameTypes.InteractionGateDecided:
                await HandleGateDecidedAsync(frame, cancellationToken).ConfigureAwait(false);
                break;

            case BusFrameTypes.P2pOffer:
                await HandleP2pOfferAsync(frame, cancellationToken).ConfigureAwait(false);
                break;

            case BusFrameTypes.P2pAnswer:
                HandleP2pAnswer(frame);
                break;

            case BusFrameTypes.P2pIce:
                HandleP2pIce(frame);
                break;
        }
    }

    /// <summary>
    /// Requests a unified interaction gate (anti-TOCTOU nonce + TTL) and awaits its decision.
    /// </summary>
    public async Task<InteractionGateDecidedPayload> RequestGateAsync(
        string gateId,
        string dispatchId,
        string gateKind,
        string title,
        string summary,
        JsonElement payload,
        TimeSpan? ttl = null,
        CancellationToken cancellationToken = default,
        string? threadId = null,
        string? conversationId = null,
        string? spaceId = null,
        string? officeSessionId = null)
    {
        var nonce = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var expiresAt = DateTimeOffset.UtcNow.Add(ttl ?? TimeSpan.FromMinutes(15)).ToUnixTimeMilliseconds();
        var tcs = new TaskCompletionSource<InteractionGateDecidedPayload>(TaskCreationOptions.RunContinuationsAsynchronously);

        _pendingGates[gateId] = new PendingGateState(gateId, nonce, expiresAt, tcs);

        var req = new InteractionGateRequestedPayload
        {
            GateId = gateId,
            DispatchId = dispatchId,
            GateKind = gateKind,
            Title = title,
            Summary = summary,
            Nonce = nonce,
            ExpiresAtUnixMs = expiresAt,
            Payload = AsJsonObject(payload),
            ThreadId = threadId,
            ConversationId = conversationId,
            SpaceId = spaceId,
            OfficeSessionId = officeSessionId,
        };
        await SendFrameAsync(BusFrameTypes.InteractionGateRequested, req, TerminalJsonContext.Default.InteractionGateRequestedPayload, cancellationToken).ConfigureAwait(false);

        using var reg = cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));
        return await tcs.Task.ConfigureAwait(false);
    }

    private async Task HandleToolRemoteInvokeAsync(WireEnvelope frame, CancellationToken ct)
    {
        var invoke = frame.Payload.Deserialize(TerminalJsonContext.Default.ToolRemoteInvokePayload);
        if (invoke is null)
            return;

        // Non-overridable lease token verification
        if (string.IsNullOrWhiteSpace(invoke.LeaseToken))
        {
            await SendToolResultAsync(invoke.CallId, false, string.Empty, "missing_lease_token", "Lease token is required for remote tool invocation.", ct).ConfigureAwait(false);
            return;
        }

        if (!string.IsNullOrWhiteSpace(_options.ExpectedLeaseSecret)
            && !SecurityGuards.VerifyTokenConstantTime(_options.ExpectedLeaseSecret, invoke.LeaseToken))
        {
            await SendToolResultAsync(invoke.CallId, false, string.Empty, "invalid_lease_token", "Lease token verification failed.", ct).ConfigureAwait(false);
            return;
        }

        // tool.remote_invoke has no caller_role on the Denv wire. Missing role stays guest
        // so this fix does not widen remote tool permissions.
        var role = ParseRole(invoke.CallerRole);
        var result = await _toolHost.InvokeAsync(
            invoke.TargetWorkspaceId,
            invoke.ToolId,
            invoke.Args,
            role,
            _policyEvaluator,
            ct).ConfigureAwait(false);

        await SendToolResultAsync(invoke.CallId, result.Ok, result.Preview, result.ErrorCode, result.ErrorMessage, ct).ConfigureAwait(false);
    }

    private async Task HandleSessionDispatchAsync(WireEnvelope frame, CancellationToken ct)
    {
        SessionDispatchPayload? dispatch;
        try
        {
            dispatch = frame.Payload.ValueKind == JsonValueKind.Object
                ? frame.Payload.Deserialize(TerminalJsonContext.Default.SessionDispatchPayload)
                : null;
        }
        catch (JsonException)
        {
            dispatch = null;
        }

        if (dispatch is null || string.IsNullOrWhiteSpace(dispatch.DispatchId))
        {
            var fallbackId = TryReadDispatchId(frame.Payload);
            if (!string.IsNullOrWhiteSpace(fallbackId))
            {
                await SendSessionErrorAsync(new SessionDispatchPayload
                {
                    DispatchId = fallbackId,
                    ThreadId = TryReadString(frame.Payload, "thread_id") ?? string.Empty,
                }, "invalid_dispatch", "session.dispatch payload does not match the Denv wire shape.", ct).ConfigureAwait(false);
            }
            return;
        }

        if (string.IsNullOrWhiteSpace(dispatch.ModeVersionId) && !string.IsNullOrWhiteSpace(dispatch.ModeSlug))
            dispatch = dispatch with { ModeVersionId = dispatch.ModeSlug };

        // The paired socket is already authenticated. Denv does not send caller_role.
        // Only an explicit guest role is rejected; missing role is the authenticated node.
        var role = ParseSessionCaller(dispatch.CallerRole);
        if (role == PrincipalRole.Guest)
        {
            await SendSessionErrorAsync(dispatch, "guest_forbidden", "Guest principals cannot dispatch arbitrary node sessions.", ct).ConfigureAwait(false);
            return;
        }

        if (!_toolHost.TryGetWorkspace(dispatch.ProjectId, out var workspace) || workspace is null)
        {
            await SendSessionErrorAsync(dispatch, "workspace_not_authorized", $"Project workspace '{dispatch.ProjectId}' is not authorized on this node.", ct).ConfigureAwait(false);
            return;
        }

        var dispatchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _activeDispatches[dispatch.DispatchId] = dispatchCts;
        var runId = Guid.NewGuid().ToString("N");
        long seq = 0;
        var collectedArtifacts = new List<SessionArtifactPayload>();

        var bindingKey = !string.IsNullOrWhiteSpace(dispatch.ThreadId)
            ? dispatch.ThreadId
            : (dispatch.BindingKey ?? dispatch.OfficeSessionId ?? dispatch.DispatchId);
        var priorBinding = _bindingStore?.TryGet(bindingKey) ?? _bindingStore?.TryGet(dispatch.BindingKey ?? string.Empty);
        var echoedOfficeSessionId = string.IsNullOrWhiteSpace(dispatch.OfficeSessionId) ? string.Empty : dispatch.OfficeSessionId;

        async ValueTask EmitDelta(string chunk)
        {
            var nextSeq = Interlocked.Increment(ref seq);
            var delta = new SessionDeltaPayload
            {
                DispatchId = dispatch.DispatchId,
                ThreadId = dispatch.ThreadId,
                OfficeSessionId = echoedOfficeSessionId,
                RunId = runId,
                Delta = chunk,
                Seq = nextSeq,
            };
            await SendFrameAsync(BusFrameTypes.SessionDelta, delta, TerminalJsonContext.Default.SessionDeltaPayload, ct).ConfigureAwait(false);
        }

        async ValueTask EmitExternalEvent(ExternalAgentEvent evt)
        {
            if (evt.Kind == ExternalAgentEventKinds.Progress)
            {
                var payload = new SessionProgressPayload
                {
                    DispatchId = dispatch.DispatchId,
                    ThreadId = dispatch.ThreadId,
                    Kind = "plan_updated",
                    Payload = AsJsonObject(evt.Payload),
                };
                await SendFrameAsync(BusFrameTypes.SessionProgress, payload, TerminalJsonContext.Default.SessionProgressPayload, ct).ConfigureAwait(false);
            }
            else if (evt.Kind == ExternalAgentEventKinds.Artifact && !string.IsNullOrWhiteSpace(evt.ArtifactUri))
            {
                var artifactId = $"art_{Guid.NewGuid():N}"[..16];
                var artKind = NormalizeArtifactKind(evt.ArtifactKind);
                var artTitle = evt.Title ?? Path.GetFileName(evt.ArtifactUri);
                var artPayload = new SessionArtifactPayload
                {
                    DispatchId = dispatch.DispatchId,
                    ThreadId = dispatch.ThreadId,
                    ArtifactId = artifactId,
                    Kind = artKind,
                    Title = artTitle,
                    UriOrBlobId = evt.ArtifactUri,
                };
                collectedArtifacts.Add(artPayload);
                await SendFrameAsync(BusFrameTypes.SessionArtifact, artPayload, TerminalJsonContext.Default.SessionArtifactPayload, ct).ConfigureAwait(false);
            }
        }

        async Task<bool> HandleRemotePermissionAsync(ExternalAgentPermissionRequest permReq, CancellationToken permCt)
        {
            var eval = _policyEvaluator.Evaluate(role, OperationRiskLevel.StandardWrite);
            if (eval.Action == GateDecisionAction.DenyHard)
                return false;
            if (eval.Action == GateDecisionAction.AllowDirect && !WireRequiresApproval(dispatch.PermissionMode))
                return true;

            var gateId = $"gate_{Guid.NewGuid():N}"[..16];
            var decided = await RequestGateAsync(
                gateId,
                dispatch.DispatchId,
                permReq.GateKind,
                permReq.Title,
                permReq.Summary,
                permReq.Payload ?? default,
                cancellationToken: permCt,
                threadId: dispatch.ThreadId,
                conversationId: dispatch.ConversationId,
                spaceId: _options.SpaceId,
                officeSessionId: echoedOfficeSessionId).ConfigureAwait(false);
            return string.Equals(decided.Decision, "approved", StringComparison.OrdinalIgnoreCase)
                || string.Equals(decided.Decision, "answered", StringComparison.OrdinalIgnoreCase);
        }

        try
        {
            if (string.Equals(dispatch.ExecutorKind, "external_cli", StringComparison.OrdinalIgnoreCase))
            {
                var agentId = dispatch.ExternalAgentId ?? string.Empty;
                if (!_externalAgents.TryGet(agentId, out var adapter) || adapter is null)
                {
                    await SendSessionErrorAsync(dispatch, "external_agent_not_found", $"External agent '{agentId}' is not registered on this node.", ct).ConfigureAwait(false);
                    return;
                }

                var resumeSessionRef = !string.IsNullOrWhiteSpace(priorBinding?.ExternalSessionRef)
                    ? priorBinding.ExternalSessionRef
                    : dispatch.OfficeSessionId;

                var runRes = await adapter.ExecuteAsync(
                    new ExternalAgentRunRequest
                    {
                        DispatchId = dispatch.DispatchId,
                        Prompt = dispatch.Text,
                        WorkingDirectory = workspace.WritableRoot,
                        PermissionMode = ToLocalPermissionMode(dispatch.PermissionMode),
                        SessionRef = resumeSessionRef,
                        OnEvent = EmitExternalEvent,
                        OnPermissionRequired = HandleRemotePermissionAsync,
                    },
                    EmitDelta,
                    dispatchCts.Token).ConfigureAwait(false);

                if (runRes.Ok)
                {
                    if (_bindingStore is not null && !string.IsNullOrWhiteSpace(runRes.SessionRef))
                    {
                        _bindingStore.Upsert(new SessionBindingEntry
                        {
                            BindingKey = bindingKey,
                            ThreadId = dispatch.ThreadId,
                            OfficeSessionId = PublishedOfficeSessionId(dispatch, runRes.SessionRef),
                            WorkspaceId = dispatch.ProjectId,
                            ExecutorKind = "external_cli",
                            AgentId = adapter.AgentId,
                            ExternalSessionRef = runRes.SessionRef,
                        });
                    }
                    await SendSessionCompleteAsync(dispatch, runRes.Summary, runRes.SessionRef, collectedArtifacts, ct).ConfigureAwait(false);
                }
                else
                {
                    await SendSessionErrorAsync(dispatch, runRes.ErrorCode ?? "external_agent_failed", runRes.ErrorMessage ?? "External CLI execution failed.", ct).ConfigureAwait(false);
                }
                return;
            }

            // tinadec_mode execution (Layer 1 Full profile only)
            if (_localModeDispatcher is null)
            {
                await SendSessionErrorAsync(
                    dispatch,
                    "full_profile_required",
                    "This node runs the Layer 0 'hand' profile and cannot execute tinadec_mode directly; dispatch external_cli or tool.remote_invoke instead.",
                    ct).ConfigureAwait(false);
                return;
            }

            var modeRes = await _localModeDispatcher.ExecuteModeAsync(dispatch, workspace.WritableRoot, EmitDelta, dispatchCts.Token).ConfigureAwait(false);
            if (modeRes.Ok)
            {
                if (_bindingStore is not null && !string.IsNullOrWhiteSpace(modeRes.SessionRef))
                {
                    _bindingStore.Upsert(new SessionBindingEntry
                    {
                        BindingKey = bindingKey,
                        ThreadId = dispatch.ThreadId,
                        OfficeSessionId = PublishedOfficeSessionId(dispatch, modeRes.SessionRef),
                        WorkspaceId = dispatch.ProjectId,
                        ExecutorKind = "tinadec_mode",
                        AgentId = dispatch.ModeVersionId ?? "solo",
                        ExternalSessionRef = modeRes.SessionRef,
                    });
                }
                await SendSessionCompleteAsync(dispatch, modeRes.Summary, modeRes.SessionRef, collectedArtifacts, ct).ConfigureAwait(false);
            }
            else
            {
                await SendSessionErrorAsync(dispatch, modeRes.ErrorCode ?? "mode_execution_failed", modeRes.ErrorMessage ?? "Mode execution failed.", ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _activeDispatches.TryRemove(dispatch.DispatchId, out _);
            _steeringQueues.TryRemove(dispatch.DispatchId, out _);
            dispatchCts.Dispose();
        }
    }

    private async Task HandleSessionSteerAsync(WireEnvelope frame, CancellationToken ct)
    {
        var steer = frame.Payload.Deserialize(TerminalJsonContext.Default.SessionSteerPayload);
        if (steer is null || string.IsNullOrWhiteSpace(steer.DispatchId))
            return;

        var queue = _steeringQueues.GetOrAdd(steer.DispatchId, _ => new ConcurrentQueue<string>());
        queue.Enqueue(steer.Guidance);

        var progress = new SessionProgressPayload
        {
            DispatchId = steer.DispatchId,
            ThreadId = steer.ThreadId,
            Kind = "plan_updated",
            Payload = JsonDocument.Parse($$"""{"event":"steer_accepted","active":{{(_activeDispatches.ContainsKey(steer.DispatchId) ? "true" : "false")}}}""").RootElement.Clone(),
        };
        await SendFrameAsync(BusFrameTypes.SessionProgress, progress, TerminalJsonContext.Default.SessionProgressPayload, ct).ConfigureAwait(false);
    }

    private void HandleSessionCancel(WireEnvelope frame)
    {
        var cancel = frame.Payload.Deserialize(TerminalJsonContext.Default.SessionCancelPayload);
        if (cancel is not null && _activeDispatches.TryGetValue(cancel.DispatchId, out var cts))
        {
            cts.Cancel();
        }
    }

    private void HandleSessionArchive(WireEnvelope frame)
    {
        var archive = frame.Payload.Deserialize(TerminalJsonContext.Default.SessionArchivePayload);
        if (archive is not null)
        {
            _archivedThreads[archive.ThreadId] = archive.Archived;
            _bindingStore?.SetArchived(archive.ThreadId, archive.Archived);
        }
    }

    private async Task HandleGateDecidedAsync(WireEnvelope frame, CancellationToken ct)
    {
        InteractionGateDecidedPayload? decided;
        try
        {
            decided = frame.Payload.ValueKind == JsonValueKind.Object
                ? frame.Payload.Deserialize(TerminalJsonContext.Default.InteractionGateDecidedPayload)
                : null;
        }
        catch (JsonException)
        {
            decided = null;
        }
        if (decided is null || string.IsNullOrWhiteSpace(decided.IdempotencyKey)) return;

        // Idempotency replay protection
        if (_gateIdempotencyLog.TryGetValue(decided.IdempotencyKey, out var priorDecision))
        {
            await SendGateResultAsync(decided.GateId, true, priorDecision, null, "Idempotent replay acknowledged.", ct).ConfigureAwait(false);
            return;
        }

        if (!_pendingGates.TryGetValue(decided.GateId, out var pending))
        {
            await SendGateResultAsync(decided.GateId, false, decided.Decision, "gate_not_found", "Pending gate not found.", ct).ConfigureAwait(false);
            return;
        }

        if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() > pending.ExpiresAtUnixMs)
        {
            _pendingGates.TryRemove(decided.GateId, out _);
            await SendGateResultAsync(decided.GateId, false, "expired", "gate_expired", "Gate expired before decision.", ct).ConfigureAwait(false);
            return;
        }

        if (!SecurityGuards.VerifyTokenConstantTime(pending.Nonce, decided.Nonce))
        {
            await SendGateResultAsync(decided.GateId, false, decided.Decision, "gate_nonce_mismatch", "Anti-TOCTOU nonce mismatch.", ct).ConfigureAwait(false);
            return;
        }

        _pendingGates.TryRemove(decided.GateId, out _);
        _gateIdempotencyLog[decided.IdempotencyKey] = decided.Decision;
        pending.Completion.TrySetResult(decided);

        await SendGateResultAsync(decided.GateId, true, decided.Decision, null, "Gate decision applied.", ct).ConfigureAwait(false);
    }

    private async Task HandleP2pOfferAsync(WireEnvelope frame, CancellationToken ct)
    {
        var offer = frame.Payload.Deserialize(TerminalJsonContext.Default.P2pSignalPayload);
        if (offer is null) return;
        try
        {
            var answer = _p2p.HandleOffer(offer);
            await SendFrameAsync(BusFrameTypes.P2pAnswer, answer, TerminalJsonContext.Default.P2pSignalPayload, ct).ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException)
        {
            // Silently ignore unticketed P2P offers.
        }
    }

    private void HandleP2pAnswer(WireEnvelope frame)
    {
        var answer = frame.Payload.Deserialize(TerminalJsonContext.Default.P2pSignalPayload);
        if (answer is not null)
            _p2p.HandleAnswer(answer);
    }

    private void HandleP2pIce(WireEnvelope frame)
    {
        var ice = frame.Payload.Deserialize(TerminalJsonContext.Default.P2pSignalPayload);
        if (ice is not null)
            _p2p.HandleIce(ice);
    }

    private Task SendToolResultAsync(string callId, bool ok, string preview, string? errorCode, string? errorMessage, CancellationToken ct)
    {
        var payload = new ToolRemoteResultPayload
        {
            CallId = callId,
            Ok = ok,
            Preview = preview,
            ErrorCode = errorCode,
            ErrorMessage = errorMessage,
        };
        return SendFrameAsync(BusFrameTypes.ToolRemoteResult, payload, TerminalJsonContext.Default.ToolRemoteResultPayload, ct);
    }

    private Task SendSessionCompleteAsync(SessionDispatchPayload dispatch, string summary, string? sessionRef, IReadOnlyList<SessionArtifactPayload> artifacts, CancellationToken ct)
    {
        var payload = new SessionCompletePayload
        {
            DispatchId = dispatch.DispatchId,
            ThreadId = dispatch.ThreadId,
            OfficeSessionId = PublishedOfficeSessionId(dispatch, sessionRef),
            Summary = summary,
            Artifacts = artifacts,
            SessionRef = sessionRef,
        };
        return SendFrameAsync(BusFrameTypes.SessionComplete, payload, TerminalJsonContext.Default.SessionCompletePayload, ct);
    }

    private Task SendSessionErrorAsync(SessionDispatchPayload dispatch, string code, string message, CancellationToken ct)
    {
        var payload = new SessionErrorPayload
        {
            DispatchId = dispatch.DispatchId,
            ThreadId = dispatch.ThreadId,
            OfficeSessionId = string.IsNullOrWhiteSpace(dispatch.OfficeSessionId) ? string.Empty : dispatch.OfficeSessionId,
            Code = code,
            Message = message,
        };
        return SendFrameAsync(BusFrameTypes.SessionError, payload, TerminalJsonContext.Default.SessionErrorPayload, ct);
    }

    private Task SendGateResultAsync(string gateId, bool ok, string decision, string? errorCode, string message, CancellationToken ct)
    {
        var payload = new InteractionGateResultPayload
        {
            GateId = gateId,
            Ok = ok,
            Decision = decision,
            ErrorCode = errorCode,
            Message = message,
        };
        return SendFrameAsync(BusFrameTypes.InteractionGateResult, payload, TerminalJsonContext.Default.InteractionGateResultPayload, ct);
    }

    private Task SendFrameAsync<T>(string frameType, T payload, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo, CancellationToken ct)
    {
        var element = JsonSerializer.SerializeToElement(payload, typeInfo);
        var envelope = new WireEnvelope
        {
            Type = frameType,
            Id = Guid.NewGuid().ToString("N"),
            Ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Payload = element,
        };
        return _transport.SendAsync(envelope, ct);
    }

    private static PrincipalRole ParseRole(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "owner" => PrincipalRole.Owner,
        "member" or "trusted_member" => PrincipalRole.TrustedMember,
        _ => PrincipalRole.Guest,
    };

    private static PrincipalRole ParseSessionCaller(string? raw) =>
        string.IsNullOrWhiteSpace(raw) ? PrincipalRole.TrustedMember : ParseRole(raw);

    internal static bool WireRequiresApproval(string? mode)
    {
        var normalized = (mode ?? string.Empty).Trim().ToLowerInvariant().Replace('-', '_');
        return normalized is "opt_in_strict" or "strict" or "ask" or "strict_gate" or "approve_each";
    }

    internal static string ToLocalPermissionMode(string? mode) =>
        WireRequiresApproval(mode) ? "ask" : "auto-approve";

    internal static int ClampHeartbeatMs(long advertisedMs)
    {
        if (advertisedMs < 1_000)
            return 15_000;
        if (advertisedMs > 20_000)
            return 20_000;
        return (int)advertisedMs;
    }

    private static string PublishedOfficeSessionId(SessionDispatchPayload dispatch, string? learnedRef)
    {
        if (!string.IsNullOrWhiteSpace(dispatch.OfficeSessionId))
            return dispatch.OfficeSessionId;
        return string.IsNullOrWhiteSpace(learnedRef) ? string.Empty : learnedRef.Trim();
    }

    private static string NormalizeArtifactKind(string? kind)
    {
        var normalized = kind?.Trim().ToLowerInvariant().Replace('-', '_') ?? string.Empty;
        return normalized is "diff" or "file" or "image" or "pr" or "canvas_ref" ? normalized : "file";
    }

    private static JsonElement AsJsonObject(JsonElement? payload)
    {
        if (payload is { ValueKind: JsonValueKind.Object } element)
            return element;
        if (payload is null || payload.Value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            return JsonDocument.Parse("{}").RootElement.Clone();
        return JsonDocument.Parse($$"""{"value":{{payload.Value.GetRawText()}}}""").RootElement.Clone();
    }

    private static string? TryReadDispatchId(JsonElement payload) => TryReadString(payload, "dispatch_id");

    private static string? TryReadString(JsonElement payload, string name)
    {
        if (payload.ValueKind != JsonValueKind.Object || !payload.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
            return null;
        return value.GetString();
    }

    private void NoteWelcome(JsonElement payload)
    {
        if (payload.ValueKind == JsonValueKind.Object
            && payload.TryGetProperty("heartbeat_interval_ms", out var interval)
            && interval.TryGetInt64(out var ms))
        {
            Volatile.Write(ref _heartbeatIntervalMs, ClampHeartbeatMs(ms));
        }

        if (payload.ValueKind == JsonValueKind.Object
            && payload.TryGetProperty("paused", out var paused)
            && paused.ValueKind == JsonValueKind.True)
        {
            MarkTerminalStop("Node is paused. Not reconnecting until it is resumed.");
        }
    }

    private void MarkTerminalStop(string reason)
    {
        TerminalStopReason = reason;
        Volatile.Write(ref _terminalStop, 1);
    }

    private static bool IsTerminalHandshakeFailure(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            var message = current.Message;
            if (message.Contains("401", StringComparison.Ordinal)
                || message.Contains("403", StringComparison.Ordinal)
                || message.Contains("Unauthorized", StringComparison.OrdinalIgnoreCase)
                || message.Contains("Forbidden", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}

public sealed class NodeBusTerminalStopException : Exception
{
    public NodeBusTerminalStopException(string message) : base(message)
    {
    }
}
