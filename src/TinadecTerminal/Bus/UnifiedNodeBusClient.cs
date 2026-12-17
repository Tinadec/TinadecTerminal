using System.Collections.Concurrent;
using System.Text.Json;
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
    public required string Ring { get; init; } // "hand" | "brain"
    public AccessPresetPolicy PresetPolicy { get; init; } = AccessPresetPolicy.FromKind(AccessPresetKind.SelfHand);
    public string? ExpectedLeaseSecret { get; init; }
    public bool ProviderProxyEnabled { get; init; }
    public string ProviderProxyEndpoint { get; init; } = string.Empty;
}

/// <summary>
/// Unified Node Bus outbound client implementing Contract 02:
/// - node.hello -> node.manifest_sync
/// - tool.remote_invoke -> tool.remote_result (workspace-bounded + lease/token/guest/path guards)
/// - session.dispatch (external_cli & tinadec_mode) -> session.delta / session.complete / session.error
/// - session.cancel / session.steer / session.archive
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

    private readonly ConcurrentDictionary<string, CancellationTokenSource> _activeDispatches = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PendingGateState> _pendingGates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _gateIdempotencyLog = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _archivedThreads = new(StringComparer.Ordinal);

    private sealed record PendingGateState(string GateId, string Nonce, long ExpiresAtUnixMs, TaskCompletionSource<InteractionGateDecidedPayload> Completion);

    public UnifiedNodeBusClient(
        NodeBusOptions options,
        INodeBusTransport transport,
        EnvironmentProber prober,
        SandboxedToolHost toolHost,
        ExternalAgentRegistry externalAgents,
        ILocalModeDispatcher? localModeDispatcher = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _prober = prober ?? throw new ArgumentNullException(nameof(prober));
        _toolHost = toolHost ?? throw new ArgumentNullException(nameof(toolHost));
        _externalAgents = externalAgents ?? throw new ArgumentNullException(nameof(externalAgents));
        _policyEvaluator = new GatePolicyEvaluator(options.PresetPolicy);
        _p2p = new P2pSignalingCoordinator(options.NodeId);
        _localModeDispatcher = localModeDispatcher;
    }

    public P2pSignalingCoordinator P2p => _p2p;
    public bool IsThreadArchived(string threadId) => _archivedThreads.TryGetValue(threadId, out var a) && a;

    public async Task ConnectAndSyncAsync(CancellationToken cancellationToken = default)
    {
        // Enforce non-overridable URL & token guards before dialing out
        var effectiveWsUrl = BuildNodeWebSocketUrl(_options.WsUrl, _options.NodeId);
        var token = SecurityGuards.ValidateBearerToken(_options.NodeToken, nameof(_options.NodeToken));

        await _transport.ConnectAsync(effectiveWsUrl, token, cancellationToken).ConfigureAwait(false);

        // 1. Send node.hello
        var hello = new NodeHelloPayload
        {
            NodeId = _options.NodeId,
            NodeToken = token,
            NodeName = _options.NodeName,
            Ring = _options.Ring,
        };
        await SendFrameAsync(BusFrameTypes.NodeHello, hello, TerminalJsonContext.Default.NodeHelloPayload, cancellationToken).ConfigureAwait(false);

        // 2. Probe environment & discover external CLIs, then send node.manifest_sync
        var manifest = await BuildManifestAsync(cancellationToken).ConfigureAwait(false);
        await SendFrameAsync(BusFrameTypes.NodeManifestSync, manifest, TerminalJsonContext.Default.NodeManifestSyncPayload, cancellationToken).ConfigureAwait(false);
    }

    internal static string BuildNodeWebSocketUrl(string wsUrl, string nodeId)
    {
        SecurityGuards.EnsureNoTokenInUrlQuery(wsUrl);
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

    public async Task RunReceiveLoopAsync(CancellationToken cancellationToken = default)
    {
        while (!cancellationToken.IsCancellationRequested && _transport.IsConnected)
        {
            var frame = await _transport.ReceiveAsync(cancellationToken).ConfigureAwait(false);
            if (frame is null)
                break;

            await HandleInboundFrameAsync(frame, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task HandleInboundFrameAsync(WireEnvelope frame, CancellationToken cancellationToken = default)
    {
        switch (frame.Type)
        {
            case BusFrameTypes.Ping:
                await _transport.SendAsync(new WireEnvelope
                {
                    Type = BusFrameTypes.Pong,
                    Id = frame.Id,
                }, cancellationToken).ConfigureAwait(false);
                break;

            case BusFrameTypes.ToolRemoteInvoke:
                await HandleToolRemoteInvokeAsync(frame, cancellationToken).ConfigureAwait(false);
                break;

            case BusFrameTypes.SessionDispatch:
                await HandleSessionDispatchAsync(frame, cancellationToken).ConfigureAwait(false);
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
        CancellationToken cancellationToken = default)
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
            Payload = payload,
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
        var dispatch = frame.Payload.Deserialize(TerminalJsonContext.Default.SessionDispatchPayload);
        if (dispatch is null)
            return;

        var role = ParseRole(dispatch.CallerRole);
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

        async ValueTask EmitDelta(string chunk)
        {
            var nextSeq = Interlocked.Increment(ref seq);
            var delta = new SessionDeltaPayload
            {
                DispatchId = dispatch.DispatchId,
                ThreadId = dispatch.ThreadId,
                OfficeSessionId = dispatch.OfficeSessionId ?? dispatch.DispatchId,
                RunId = runId,
                Delta = chunk,
                Seq = nextSeq,
            };
            await SendFrameAsync(BusFrameTypes.SessionDelta, delta, TerminalJsonContext.Default.SessionDeltaPayload, ct).ConfigureAwait(false);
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

                var runRes = await adapter.ExecuteAsync(
                    new ExternalAgentRunRequest
                    {
                        DispatchId = dispatch.DispatchId,
                        Prompt = dispatch.Text,
                        WorkingDirectory = workspace.WritableRoot,
                        PermissionMode = dispatch.PermissionMode,
                        SessionRef = dispatch.OfficeSessionId,
                    },
                    EmitDelta,
                    dispatchCts.Token).ConfigureAwait(false);

                if (runRes.Ok)
                {
                    await SendSessionCompleteAsync(dispatch, runRes.Summary, runRes.SessionRef, ct).ConfigureAwait(false);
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
                await SendSessionCompleteAsync(dispatch, modeRes.Summary, modeRes.SessionRef, ct).ConfigureAwait(false);
            }
            else
            {
                await SendSessionErrorAsync(dispatch, modeRes.ErrorCode ?? "mode_execution_failed", modeRes.ErrorMessage ?? "Mode execution failed.", ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _activeDispatches.TryRemove(dispatch.DispatchId, out _);
            dispatchCts.Dispose();
        }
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
        }
    }

    private async Task HandleGateDecidedAsync(WireEnvelope frame, CancellationToken ct)
    {
        var decided = frame.Payload.Deserialize(TerminalJsonContext.Default.InteractionGateDecidedPayload);
        if (decided is null) return;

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

    private Task SendSessionCompleteAsync(SessionDispatchPayload dispatch, string summary, string? sessionRef, CancellationToken ct)
    {
        var payload = new SessionCompletePayload
        {
            DispatchId = dispatch.DispatchId,
            ThreadId = dispatch.ThreadId,
            OfficeSessionId = dispatch.OfficeSessionId ?? dispatch.DispatchId,
            Summary = summary,
            Artifacts = [],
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
            OfficeSessionId = dispatch.OfficeSessionId ?? dispatch.DispatchId,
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
}
