using System.Text.Json;
using TinadecTerminal.Bus;
using TinadecTerminal.ExternalAgents;
using TinadecTerminal.Pairing;
using TinadecTerminal.Probe;
using TinadecTerminal.Security;
using TinadecTerminal.Tools;
#if TINADEC_FULL_PROFILE
using TinadecTerminal.Full;
#endif

namespace TinadecTerminal.Cli;

public sealed class CommandRouter
{
    public const string ProductVersion = "0.1.0-preview.1";

#if TINADEC_FULL_PROFILE
    public const string CompiledProfile = "full";
#else
    public const string CompiledProfile = "hand";
#endif

    private readonly NodeConfigStore _configStore;
    private readonly EnvironmentProber _prober;
    private readonly ExternalAgentRegistry _externalAgents;
    private readonly SandboxedToolHost _toolHost;
    private readonly PairingClient _pairingClient;
    private readonly Func<INodeBusTransport> _transportFactory;
    private readonly TextReader _stdin;
    private readonly TextWriter _stdout;
    private readonly TextWriter _stderr;

    public CommandRouter(
        NodeConfigStore? configStore = null,
        EnvironmentProber? prober = null,
        ExternalAgentRegistry? externalAgents = null,
        SandboxedToolHost? toolHost = null,
        PairingClient? pairingClient = null,
        Func<INodeBusTransport>? transportFactory = null,
        TextReader? stdin = null,
        TextWriter? stdout = null,
        TextWriter? stderr = null)
    {
        _configStore = configStore ?? new NodeConfigStore();
        _prober = prober ?? new EnvironmentProber();
        _externalAgents = externalAgents ?? ExternalAgentRegistry.CreateDefault();
        _toolHost = toolHost ?? SandboxedToolHost.CreateDefault();
        _pairingClient = pairingClient ?? new PairingClient();
        _transportFactory = transportFactory ?? (() => new WebSocketNodeBusTransport());
        _stdin = stdin ?? Console.In;
        _stdout = stdout ?? Console.Out;
        _stderr = stderr ?? Console.Error;
    }

    public async Task<int> ExecuteAsync(string[] args, CancellationToken cancellationToken = default)
    {
        var parsed = CliArgs.Parse(args);
        if (!string.IsNullOrEmpty(parsed.Error))
        {
            await _stderr.WriteLineAsync($"Error: {parsed.Error}").ConfigureAwait(false);
            return 2;
        }

        return parsed.Command switch
        {
            "help" => PrintHelp(),
            "version" => PrintVersion(),
            "probe" => await RunProbeAsync(parsed, cancellationToken).ConfigureAwait(false),
            "status" => await RunStatusAsync(parsed, cancellationToken).ConfigureAwait(false),
            "join" => await RunJoinAsync(parsed, cancellationToken).ConfigureAwait(false),
            "node" => await RunNodeAsync(parsed, cancellationToken).ConfigureAwait(false),
            "tui" => await RunTuiAsync(parsed, cancellationToken).ConfigureAwait(false),
            _ => PrintHelp(),
        };
    }

    private int PrintVersion()
    {
        _stdout.WriteLine($"tinadec {ProductVersion} (profile: {CompiledProfile})");
        return 0;
    }

    private int PrintHelp()
    {
        _stdout.WriteLine($"""
            TinadecTerminal (`tinadec`) v{ProductVersion} [profile: {CompiledProfile}]

            Usage:
              tinadec                                              Launch interactive TUI (Full profile)
              tinadec tui [--workspace <path>] [--proxy <url>]     Launch interactive TUI (Full profile)
              tinadec join <code> [--hand|--brain]                 Pair node with Denv server
                           [--preset self-hand|personal-peer|team-shared]
                           [--server <url>] [--workspace <path>] [--strict] [--offline]
              tinadec node [--hand|--brain] [--workspace <path>]   Run outbound Unified Node Bus agent
              tinadec status [--json]                              Show node config, preset, and profile status
              tinadec probe [--json]                               Probe OS/CPU/GPU, toolchains, and external Agent CLIs
              tinadec version                                      Print version and compiled profile
            """);
        return 0;
    }

    private async Task<int> RunProbeAsync(ParsedCliCommand parsed, CancellationToken ct)
    {
        var snapshot = await _prober.ProbeAsync(ct).ConfigureAwait(false);
        if (parsed.JsonOutput)
        {
            var json = JsonSerializer.Serialize(snapshot, TerminalJsonContext.Indented.EnvironmentProbeSnapshot);
            await _stdout.WriteLineAsync(json).ConfigureAwait(false);
            return 0;
        }

        await _stdout.WriteLineAsync($"Host      : {snapshot.Hostname} ({snapshot.Os}/{snapshot.Arch})").ConfigureAwait(false);
        await _stdout.WriteLineAsync($"CPU / RAM : {snapshot.CpuCores} cores / {snapshot.TotalMemoryMb} MB").ConfigureAwait(false);
        var gpuText = snapshot.Gpus.Count == 0
            ? "none detected"
            : string.Join(", ", snapshot.Gpus.Select(g => g.VramMb.HasValue ? $"{g.Name} ({g.VramMb} MB)" : g.Name));
        await _stdout.WriteLineAsync($"GPUs      : {gpuText}").ConfigureAwait(false);

        var availableTools = snapshot.Toolchains.Where(t => t.Available).Select(t => $"{t.Name} ({t.Version})").ToArray();
        await _stdout.WriteLineAsync($"Toolchains: {(availableTools.Length == 0 ? "none" : string.Join(", ", availableTools))}").ConfigureAwait(false);

        var availableAgents = snapshot.ExternalAgents.Where(a => a.Available).Select(a => $"{a.DisplayName} [{a.AgentId}] ({a.Version})").ToArray();
        await _stdout.WriteLineAsync($"Ext CLIs  : {(availableAgents.Length == 0 ? "none detected" : string.Join(", ", availableAgents))}").ConfigureAwait(false);
        return 0;
    }

    private async Task<int> RunStatusAsync(ParsedCliCommand parsed, CancellationToken ct)
    {
        var cfg = _configStore.Load();
        if (parsed.JsonOutput)
        {
            // Never leak raw node_token in status output.
            var redacted = cfg with { NodeToken = string.IsNullOrEmpty(cfg.NodeToken) ? string.Empty : "***redacted***" };
            var json = JsonSerializer.Serialize(redacted, TerminalJsonContext.Indented.TerminalNodeConfig);
            await _stdout.WriteLineAsync(json).ConfigureAwait(false);
            return 0;
        }

        var presetKind = AccessPresetPolicy.TryParsePreset(cfg.Preset, out var pk) ? pk : AccessPresetKind.SelfHand;
        var policy = AccessPresetPolicy.FromKind(presetKind, cfg.StrictOptIn);

        await _stdout.WriteLineAsync($"Profile    : {CompiledProfile} (v{ProductVersion})").ConfigureAwait(false);
        await _stdout.WriteLineAsync($"Node       : {(string.IsNullOrEmpty(cfg.NodeId) ? "(unpaired)" : $"{cfg.NodeName} [{cfg.NodeId}]")}").ConfigureAwait(false);
        await _stdout.WriteLineAsync($"Ring       : {cfg.Ring}").ConfigureAwait(false);
        await _stdout.WriteLineAsync($"Space      : {(string.IsNullOrEmpty(cfg.SpaceId) ? "(none)" : $"{cfg.SpaceName} ({cfg.SpaceId})")}").ConfigureAwait(false);
        await _stdout.WriteLineAsync($"Preset     : {policy.PresetSlug} ({policy.DefaultPermissionMode}, guest_zero_visibility={policy.GuestZeroVisibility})").ConfigureAwait(false);
        await _stdout.WriteLineAsync($"Workspaces : {cfg.Workspaces.Count}").ConfigureAwait(false);
        await _stdout.WriteLineAsync($"Config     : {_configStore.ConfigPath}").ConfigureAwait(false);
        return 0;
    }

    private async Task<int> RunJoinAsync(ParsedCliCommand parsed, CancellationToken ct)
    {
        var requestedRing = parsed.Ring;
        if (requestedRing == "brain" && CompiledProfile != "full")
        {
            await _stderr.WriteLineAsync("Error: '--brain' requires the Layer 1 'full' profile. Rebuild or install with '-Profile full', or use '--hand'.").ConfigureAwait(false);
            return 2;
        }

        var policy = AccessPresetPolicy.FromKind(parsed.Preset, parsed.StrictOptIn);
        var probe = await _prober.ProbeAsync(ct).ConfigureAwait(false);
        var serverUrl = parsed.ServerUrl ?? _configStore.Load().ServerUrl;
        var nodeName = parsed.NodeName ?? Environment.MachineName;

        var workspaceRoot = Path.GetFullPath(parsed.WorkspacePath ?? Environment.CurrentDirectory);
        // Validate workspace boundary (cannot authorize disk root or broad OS paths)
        var boundary = new WorkspaceBoundary("default", workspaceRoot);

        PairNodeResponseDto pairResult;
        if (parsed.Offline)
        {
            // Local offline/test pairing fixture without contacting a remote server
            pairResult = new PairNodeResponseDto
            {
                NodeId = $"node_{Guid.NewGuid():N}"[..16],
                NodeToken = $"tok_{Guid.NewGuid():N}",
                SpaceId = "space_local",
                SpaceName = "Local Offline Space",
                WsUrl = serverUrl.Replace("https://", "wss://", StringComparison.OrdinalIgnoreCase).Replace("http://", "ws://", StringComparison.OrdinalIgnoreCase).TrimEnd('/') + "/ws/v1/office-bridge",
            };
        }
        else
        {
            pairResult = await _pairingClient.PairAsync(
                serverUrl,
                parsed.PositionalArg!,
                nodeName,
                requestedRing,
                probe,
                ct).ConfigureAwait(false);
        }

        var existing = _configStore.Load();
        var updated = existing with
        {
            NodeId = pairResult.NodeId,
            NodeName = nodeName,
            NodeToken = pairResult.NodeToken,
            SpaceId = pairResult.SpaceId,
            SpaceName = pairResult.SpaceName,
            ServerUrl = serverUrl,
            WsUrl = pairResult.WsUrl,
            Ring = requestedRing,
            Preset = policy.PresetSlug,
            StrictOptIn = parsed.StrictOptIn,
            ProviderProxyUrl = parsed.ProviderProxyUrl ?? existing.ProviderProxyUrl,
            Workspaces = [new AuthorizedWorkspaceConfig { WorkspaceId = boundary.WorkspaceId, Path = boundary.WritableRoot }],
        };
        _configStore.Save(updated);

        await _stdout.WriteLineAsync($"Paired node '{updated.NodeName}' ({updated.NodeId}) as ring={updated.Ring}, preset={updated.Preset}.").ConfigureAwait(false);
        await _stdout.WriteLineAsync($"Authorized workspace: {boundary.WritableRoot}").ConfigureAwait(false);
        await _stdout.WriteLineAsync("Run `tinadec node --hand` (or `tinadec`) to start serving.").ConfigureAwait(false);
        return 0;
    }

    private async Task<int> RunNodeAsync(ParsedCliCommand parsed, CancellationToken ct)
    {
        var cfg = _configStore.Load();
        var ring = parsed.RingExplicit ? parsed.Ring : (string.IsNullOrWhiteSpace(cfg.Ring) ? "hand" : cfg.Ring);
        if (ring == "brain" && CompiledProfile != "full")
        {
            await _stderr.WriteLineAsync("Error: '--brain' requires the Layer 1 'full' profile.").ConfigureAwait(false);
            return 2;
        }

        if (string.IsNullOrWhiteSpace(cfg.NodeId) || string.IsNullOrWhiteSpace(cfg.NodeToken) || string.IsNullOrWhiteSpace(cfg.WsUrl))
        {
            await _stderr.WriteLineAsync("Error: Node is not paired yet. Run `tinadec join <code> --hand` first.").ConfigureAwait(false);
            return 1;
        }

        var workspaces = cfg.Workspaces.Count > 0
            ? cfg.Workspaces
            : [new AuthorizedWorkspaceConfig { WorkspaceId = "default", Path = Path.GetFullPath(parsed.WorkspacePath ?? Environment.CurrentDirectory) }];

        foreach (var ws in workspaces)
            _toolHost.RegisterWorkspace(new WorkspaceBoundary(ws.WorkspaceId, ws.Path));

        var presetKind = AccessPresetPolicy.TryParsePreset(cfg.Preset, out var pk) ? pk : AccessPresetKind.SelfHand;
        var policy = AccessPresetPolicy.FromKind(presetKind, cfg.StrictOptIn || parsed.StrictOptIn);

        ILocalModeDispatcher? modeDispatcher = null;
#if TINADEC_FULL_PROFILE
        if (ring == "brain")
        {
            ProviderProxyClient? proxy = !string.IsNullOrWhiteSpace(cfg.ProviderProxyUrl)
                ? new ProviderProxyClient(cfg.ProviderProxyUrl, cfg.NodeToken)
                : null;
            modeDispatcher = new HeadlessCoreEngine(_toolHost, proxy, new GatePolicyEvaluator(policy));
        }
#endif

        await using var transport = _transportFactory();
        var client = new UnifiedNodeBusClient(
            new NodeBusOptions
            {
                NodeId = cfg.NodeId,
                NodeName = cfg.NodeName,
                NodeToken = cfg.NodeToken,
                SpaceId = cfg.SpaceId,
                WsUrl = cfg.WsUrl,
                Ring = ring,
                PresetPolicy = policy,
                ProviderProxyEnabled = !string.IsNullOrWhiteSpace(cfg.ProviderProxyUrl),
                ProviderProxyEndpoint = cfg.ProviderProxyUrl,
            },
            transport,
            _prober,
            _toolHost,
            _externalAgents,
            modeDispatcher);

        await _stdout.WriteLineAsync($"Connecting node '{cfg.NodeName}' ({cfg.NodeId}) [ring={ring}, preset={policy.PresetSlug}] to {cfg.WsUrl}...").ConfigureAwait(false);
        await client.ConnectAndSyncAsync(ct).ConfigureAwait(false);
        await _stdout.WriteLineAsync("Connected and synced manifest. Listening for dispatches (Ctrl+C to stop)...").ConfigureAwait(false);
        await client.RunReceiveLoopAsync(ct).ConfigureAwait(false);
        return 0;
    }

    private async Task<int> RunTuiAsync(ParsedCliCommand parsed, CancellationToken ct)
    {
#if TINADEC_FULL_PROFILE
        var cfg = _configStore.Load();
        var workspaceRoot = Path.GetFullPath(parsed.WorkspacePath ?? Environment.CurrentDirectory);
        _toolHost.RegisterWorkspace(new WorkspaceBoundary("default", workspaceRoot));

        var proxyUrl = parsed.ProviderProxyUrl ?? cfg.ProviderProxyUrl;
        ProviderProxyClient? proxy = null;
        if (!string.IsNullOrWhiteSpace(proxyUrl) && !string.IsNullOrWhiteSpace(cfg.NodeToken))
        {
            proxy = new ProviderProxyClient(proxyUrl, cfg.NodeToken);
        }

        var presetKind = AccessPresetPolicy.TryParsePreset(cfg.Preset, out var pk) ? pk : AccessPresetKind.SelfHand;
        var policy = AccessPresetPolicy.FromKind(presetKind, cfg.StrictOptIn || parsed.StrictOptIn);
        var engine = new HeadlessCoreEngine(_toolHost, proxy, new GatePolicyEvaluator(policy));
        var projects = new List<ProjectEntry>
        {
            new("default", Path.GetFileName(workspaceRoot), workspaceRoot),
        };
        foreach (var ws in cfg.Workspaces)
        {
            if (!projects.Any(p => string.Equals(p.RootPath, ws.Path, StringComparison.OrdinalIgnoreCase)))
                projects.Add(new ProjectEntry(ws.WorkspaceId, Path.GetFileName(ws.Path), ws.Path));
        }

        var initialBackend = proxy is not null ? ExecutionBackend.ProviderProxy : ExecutionBackend.LocalCore;
        var controller = new TuiStateController(projects, engine, initialBackend);
        var app = new InteractiveTuiApp(controller, _stdin, _stdout);
        return await app.RunAsync(ct).ConfigureAwait(false);
#else
        await _stderr.WriteLineAsync(
            "This binary was built with the Layer 0 'hand' profile (minimal install, zero LLM key). " +
            "Rebuild or install with '-Profile full' to use the interactive TUI (`tinadec` / `tinadec tui`).").ConfigureAwait(false);
        return 2;
#endif
    }
}
