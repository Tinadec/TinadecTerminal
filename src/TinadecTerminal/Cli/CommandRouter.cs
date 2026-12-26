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
    private readonly DaemonManager _daemonManager;
    private readonly SessionBindingStore _bindingStore;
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
        TextWriter? stderr = null,
        DaemonManager? daemonManager = null,
        SessionBindingStore? bindingStore = null)
    {
        _configStore = configStore ?? new NodeConfigStore();
        _prober = prober ?? new EnvironmentProber();
        _toolHost = toolHost ?? SandboxedToolHost.CreateDefault();
        _externalAgents = externalAgents ?? ExternalAgentRegistry.CreateDefault(ptyManager: _toolHost.PtySessions);
        _pairingClient = pairingClient ?? new PairingClient();
        _daemonManager = daemonManager ?? new DaemonManager(Environment.GetEnvironmentVariable("TINADEC_DAEMON_BASE_DIR"));
        _bindingStore = bindingStore ?? new SessionBindingStore(Path.Combine(_daemonManager.BaseDirectory, "bindings.json"));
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

        try
        {
            return await ExecuteParsedAsync(parsed, cancellationToken).ConfigureAwait(false);
        }
        catch (DaemonPolicyMismatchException ex)
        {
            await _stderr.WriteLineAsync($"Error: {ex.Message}").ConfigureAwait(false);
            return 1;
        }
    }

    private async Task<int> ExecuteParsedAsync(ParsedCliCommand parsed, CancellationToken cancellationToken)
    {
        return parsed.Command switch
        {
            "help" => PrintHelp(),
            "version" => PrintVersion(),
            "probe" => await RunProbeAsync(parsed, cancellationToken).ConfigureAwait(false),
            "status" => await RunStatusAsync(parsed, cancellationToken).ConfigureAwait(false),
            "join" => await RunJoinAsync(parsed, cancellationToken).ConfigureAwait(false),
            "node" => await RunNodeAsync(parsed, cancellationToken).ConfigureAwait(false),
            "daemon" => await RunDaemonAsync(parsed, cancellationToken).ConfigureAwait(false),
            "workspace" => await RunWorkspaceAsync(parsed, cancellationToken).ConfigureAwait(false),
            "exec" => await RunExecAsync(parsed, cancellationToken).ConfigureAwait(false),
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
              tinadec                                              Attach Terminal UI to always-on Core backend (Full profile)
              tinadec tui [--workspace <path>] [--resume [id|last]] [--core <url>] [--proxy <url>] [--no-auto-start]
              tinadec daemon start|stop|status|logs|run [--hand|--brain] [--strict] [--workspace <path>] [--lines <n>]
              tinadec workspace add <path> [--id <id>] | ls [--json] | rm <id-or-path>
              tinadec exec <prompt> [--agent <id>] [--mode <mode>] [--workspace <path>] [--resume <id>]
              tinadec join <code> [--hand|--brain]                 Pair node with Denv server
                           [--preset self-hand|personal-peer|team-shared]
                           [--server <url>] [--workspace <path>] [--strict] [--offline]
              tinadec node [--hand|--brain] [--workspace <path>]   Run foreground resilient Unified Node Bus agent
              tinadec status [--json]                              Show node config, daemon status, preset, and profile
              tinadec probe [--json]                               Probe OS/CPU/GPU, toolchains, and local Agent CLIs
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
            var redacted = cfg with { NodeToken = string.IsNullOrEmpty(cfg.NodeToken) ? string.Empty : "***redacted***" };
            var json = JsonSerializer.Serialize(redacted, TerminalJsonContext.Indented.TerminalNodeConfig);
            await _stdout.WriteLineAsync(json).ConfigureAwait(false);
            return 0;
        }

        var presetKind = AccessPresetPolicy.TryParsePreset(cfg.Preset, out var pk) ? pk : AccessPresetKind.SelfHand;
        var policy = AccessPresetPolicy.FromKind(presetKind, cfg.StrictOptIn);
        var daemonRunning = _daemonManager.IsRunning(out var daemonManifest);

        await _stdout.WriteLineAsync($"Profile    : {CompiledProfile} (v{ProductVersion})").ConfigureAwait(false);
        await _stdout.WriteLineAsync($"Daemon     : {(daemonRunning ? $"running (PID {daemonManifest!.Pid}, ring={daemonManifest.Ring}{(string.IsNullOrWhiteSpace(daemonManifest.CoreUrl) ? "" : $", core={daemonManifest.CoreUrl}")})" : "stopped")}").ConfigureAwait(false);
        await _stdout.WriteLineAsync($"Node       : {(string.IsNullOrEmpty(cfg.NodeId) ? "(unpaired)" : $"{cfg.NodeName} [{cfg.NodeId}]")}").ConfigureAwait(false);
        await _stdout.WriteLineAsync($"Ring       : {cfg.Ring}").ConfigureAwait(false);
        await _stdout.WriteLineAsync($"Space      : {(string.IsNullOrEmpty(cfg.SpaceId) ? "(none)" : $"{cfg.SpaceName} ({cfg.SpaceId})")}").ConfigureAwait(false);
        await _stdout.WriteLineAsync($"Preset     : {policy.PresetSlug} ({policy.DefaultPermissionMode}, guest_zero_visibility={policy.GuestZeroVisibility})").ConfigureAwait(false);
        await _stdout.WriteLineAsync($"Workspaces : {cfg.Workspaces.Count}").ConfigureAwait(false);
        await _stdout.WriteLineAsync($"Config     : {_configStore.ConfigPath}").ConfigureAwait(false);
        return 0;
    }

    private async Task<int> RunWorkspaceAsync(ParsedCliCommand parsed, CancellationToken ct)
    {
        var cfg = _configStore.Load();
        switch (parsed.SubCommand)
        {
            case "ls":
            case "list":
            {
                if (parsed.JsonOutput)
                {
                    var redacted = cfg with { NodeToken = string.IsNullOrEmpty(cfg.NodeToken) ? string.Empty : "***redacted***" };
                    var json = JsonSerializer.Serialize(redacted, TerminalJsonContext.Indented.TerminalNodeConfig);
                    await _stdout.WriteLineAsync(json).ConfigureAwait(false);
                    return 0;
                }

                if (cfg.Workspaces.Count == 0)
                {
                    await _stdout.WriteLineAsync("No authorized workspaces configured. Run `tinadec workspace add <path>`.").ConfigureAwait(false);
                    return 0;
                }

                foreach (var ws in cfg.Workspaces)
                    await _stdout.WriteLineAsync($"  {ws.WorkspaceId,-18} {ws.Path}").ConfigureAwait(false);
                return 0;
            }

            case "add":
            {
                var fullPath = Path.GetFullPath(parsed.PositionalArg!);
                if (!Directory.Exists(fullPath))
                {
                    await _stderr.WriteLineAsync($"Error: Workspace directory does not exist: '{fullPath}'.").ConfigureAwait(false);
                    return 1;
                }

                var wsId = string.IsNullOrWhiteSpace(parsed.WorkspaceId)
                    ? SanitizeWorkspaceId(Path.GetFileName(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)))
                    : parsed.WorkspaceId.Trim();

                try
                {
                    var boundary = new WorkspaceBoundary(wsId, fullPath);
                    var list = cfg.Workspaces.ToList();
                    list.RemoveAll(w =>
                        string.Equals(w.WorkspaceId, boundary.WorkspaceId, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(w.Path, boundary.WritableRoot, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
                    list.Add(new AuthorizedWorkspaceConfig { WorkspaceId = boundary.WorkspaceId, Path = boundary.WritableRoot });
                    _configStore.Save(cfg with { Workspaces = list });
                    await _stdout.WriteLineAsync($"Authorized workspace '{boundary.WorkspaceId}' -> {boundary.WritableRoot}").ConfigureAwait(false);
                    return 0;
                }
                catch (UnauthorizedAccessException ex)
                {
                    await _stderr.WriteLineAsync($"Error: {ex.Message}").ConfigureAwait(false);
                    return 2;
                }
            }

            case "rm":
            case "remove":
            {
                var target = parsed.PositionalArg!.Trim();
                var targetPath = Path.IsPathRooted(target) ? Path.GetFullPath(target) : null;
                var list = cfg.Workspaces.ToList();
                var removed = list.RemoveAll(w =>
                    string.Equals(w.WorkspaceId, target, StringComparison.OrdinalIgnoreCase)
                    || (targetPath is not null && string.Equals(w.Path, targetPath, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)));

                if (removed == 0)
                {
                    await _stderr.WriteLineAsync($"Workspace '{target}' not found.").ConfigureAwait(false);
                    return 1;
                }

                _configStore.Save(cfg with { Workspaces = list });
                await _stdout.WriteLineAsync($"Removed {removed} workspace entry matching '{target}'.").ConfigureAwait(false);
                return 0;
            }

            default:
                return PrintHelp();
        }
    }

    private async Task<int> RunDaemonAsync(ParsedCliCommand parsed, CancellationToken ct)
    {
        var cfg = _configStore.Load();
        var defaultRing = CompiledProfile == "full" ? "brain" : "hand";
        var ring = parsed.RingExplicit ? parsed.Ring : (string.IsNullOrWhiteSpace(cfg.Ring) ? defaultRing : cfg.Ring);
        if (ring == "brain" && CompiledProfile != "full")
        {
            await _stderr.WriteLineAsync("Error: '--brain' requires the Layer 1 'full' profile.").ConfigureAwait(false);
            return 2;
        }

        switch (parsed.SubCommand)
        {
            case "status":
            {
                var running = _daemonManager.IsRunning(out var manifest);
                if (parsed.JsonOutput)
                {
                    var dto = manifest ?? new DaemonDiscoveryManifest { Pid = 0, Profile = CompiledProfile, Ring = ring, LogPath = _daemonManager.LogPath };
                    var json = JsonSerializer.Serialize(dto, TerminalJsonContext.Indented.DaemonDiscoveryManifest);
                    await _stdout.WriteLineAsync(json).ConfigureAwait(false);
                    return running ? 0 : 1;
                }

                if (!running || manifest is null)
                {
                    await _stdout.WriteLineAsync("TinadecTerminal daemon is stopped.").ConfigureAwait(false);
                    return 1;
                }

                await _stdout.WriteLineAsync($"Daemon   : running (PID {manifest.Pid})").ConfigureAwait(false);
                await _stdout.WriteLineAsync($"Profile  : {manifest.Profile} (v{manifest.Version})").ConfigureAwait(false);
                await _stdout.WriteLineAsync($"Ring     : {manifest.Ring}").ConfigureAwait(false);
                await _stdout.WriteLineAsync($"Strict   : {manifest.StrictOptIn}").ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(manifest.CoreUrl))
                    await _stdout.WriteLineAsync($"Core URL : {manifest.CoreUrl}").ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(manifest.NodeId))
                    await _stdout.WriteLineAsync($"Node ID  : {manifest.NodeId}").ConfigureAwait(false);
                await _stdout.WriteLineAsync($"Log      : {manifest.LogPath}").ConfigureAwait(false);
                return 0;
            }

            case "stop":
            {
                var stopped = _daemonManager.Stop(out var msg);
                await _stdout.WriteLineAsync(msg).ConfigureAwait(false);
                return stopped ? 0 : 1;
            }

            case "logs":
            {
                var lines = _daemonManager.ReadLogTail(parsed.TailLines ?? 80);
                if (lines.Count == 0)
                {
                    await _stdout.WriteLineAsync($"No daemon logs found at {_daemonManager.LogPath}.").ConfigureAwait(false);
                    return 0;
                }
                foreach (var line in lines)
                    await _stdout.WriteLineAsync(line).ConfigureAwait(false);
                return 0;
            }

            case "start":
            {
                var strict = cfg.StrictOptIn || parsed.StrictOptIn;
                if (_daemonManager.FindCompatibleDaemon(strict) is { } existing)
                {
                    await _stdout.WriteLineAsync($"TinadecTerminal daemon is already running (PID {existing.Pid}, strict={FormatStrict(existing.StrictOptIn)}{(string.IsNullOrWhiteSpace(existing.CoreUrl) ? "" : $", core={existing.CoreUrl}")}).").ConfigureAwait(false);
                    return 0;
                }

                var started = await _daemonManager.EnsureStartedAsync(ring, parsed.WorkspacePath, TimeSpan.FromSeconds(20), ct, strict).ConfigureAwait(false);
                if (started is null || (strict && !started.StrictOptIn))
                {
                    await _stderr.WriteLineAsync(strict
                        ? "Error: strict mode was requested, but strict mode is not active. Run 'tinadec daemon stop' then 'tinadec daemon start --strict'."
                        : $"Failed to start TinadecTerminal daemon. Inspect logs at {_daemonManager.LogPath}.").ConfigureAwait(false);
                    return 1;
                }

                await _stdout.WriteLineAsync($"Started TinadecTerminal daemon (PID {started.Pid}, profile={started.Profile}, ring={started.Ring}, strict={FormatStrict(started.StrictOptIn)}).").ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(started.CoreUrl))
                    await _stdout.WriteLineAsync($"Core API : {started.CoreUrl}").ConfigureAwait(false);
                await _stdout.WriteLineAsync($"Logs     : {started.LogPath}").ConfigureAwait(false);
                return 0;
            }

            case "run":
                return await RunDaemonForegroundAsync(parsed, cfg, ring, ct).ConfigureAwait(false);

            default:
                return PrintHelp();
        }
    }

    private async Task<int> RunDaemonForegroundAsync(ParsedCliCommand parsed, TerminalNodeConfig cfg, string ring, CancellationToken ct)
    {
        var pid = Environment.ProcessId;
        var coreUrl = string.Empty;
        _daemonManager.AppendLog($"Starting TinadecTerminal daemon (PID {pid}, profile={CompiledProfile}, ring={ring}).");

        RegisterConfiguredWorkspaces(cfg, parsed.WorkspacePath);

        ILocalModeDispatcher? modeDispatcher = null;
#if TINADEC_FULL_PROFILE
        await using var coreHost = new TerminalCoreHost(_daemonManager.CoreDataDirectory, msg => _daemonManager.AppendLog(msg));
        // Full installations host the local TUI even when paired as a hand node.
        coreUrl = await coreHost.StartAsync(ct).ConfigureAwait(false);
        _daemonManager.AppendLog($"Embedded TinadecCore.AspNetCore listening at {coreUrl} (data={_daemonManager.CoreDataDirectory}).");
        if (ring == "brain")
        {
            var presetKindFull = AccessPresetPolicy.TryParsePreset(cfg.Preset, out var pkFull) ? pkFull : AccessPresetKind.SelfHand;
            var policyFull = AccessPresetPolicy.FromKind(presetKindFull, cfg.StrictOptIn || parsed.StrictOptIn);
            ProviderProxyClient? proxy = !string.IsNullOrWhiteSpace(cfg.ProviderProxyUrl) && !string.IsNullOrWhiteSpace(cfg.NodeToken)
                ? new ProviderProxyClient(cfg.ProviderProxyUrl, cfg.NodeToken)
                : null;
            modeDispatcher = new HeadlessCoreEngine(
                _toolHost,
                proxy,
                new GatePolicyEvaluator(policyFull),
                new HeadlessCoreOptions { CoreUrlOverride = coreUrl });
        }
#endif

        var manifest = new DaemonDiscoveryManifest
        {
            Pid = pid,
            Profile = CompiledProfile,
            StrictOptIn = cfg.StrictOptIn || parsed.StrictOptIn,
            Ring = ring,
            Version = ProductVersion,
            CoreUrl = coreUrl,
            NodeId = cfg.NodeId,
            LogPath = _daemonManager.LogPath,
            StartedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
        _daemonManager.WriteManifest(manifest);

        try
        {
            if (!string.IsNullOrWhiteSpace(cfg.NodeId) && !string.IsNullOrWhiteSpace(cfg.NodeToken) && !string.IsNullOrWhiteSpace(cfg.WsUrl))
            {
                var presetKind = AccessPresetPolicy.TryParsePreset(cfg.Preset, out var pk) ? pk : AccessPresetKind.SelfHand;
                var policy = AccessPresetPolicy.FromKind(presetKind, cfg.StrictOptIn || parsed.StrictOptIn);

                var busClient = new UnifiedNodeBusClient(
                    BuildNodeBusOptions(cfg, ring, policy),
                    _transportFactory(),
                    _prober,
                    _toolHost,
                    _externalAgents,
                    modeDispatcher,
                    _bindingStore);

                await busClient.RunWithReconnectAsync(
                    _transportFactory,
                    status => _daemonManager.AppendLog(status),
                    ct).ConfigureAwait(false);
            }
            else
            {
                _daemonManager.AppendLog("Node is not paired with Denv yet; serving local Core daemon until stopped.");
                try
                {
                    await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            }
        }
        finally
        {
            _daemonManager.ClearManifest(pid);
            _daemonManager.AppendLog($"TinadecTerminal daemon (PID {pid}) stopped.");
        }

        return 0;
    }

    private async Task<int> RunExecAsync(ParsedCliCommand parsed, CancellationToken ct)
    {
        var prompt = parsed.PositionalArg!;
        var cfg = _configStore.Load();
        var workspaceRoot = Path.GetFullPath(parsed.WorkspacePath ?? Environment.CurrentDirectory);
        var boundary = new WorkspaceBoundary("default", workspaceRoot);
        _toolHost.RegisterWorkspace(boundary);

        // Layer 0 & Layer 1: direct external agent CLI execution (`tinadec exec "..." --agent agy|claude|codex|acp:opencode`)
        if (!string.IsNullOrWhiteSpace(parsed.AgentId))
        {
            if (!_externalAgents.TryGet(parsed.AgentId, out var adapter) || adapter is null)
            {
                await _stderr.WriteLineAsync($"Error: Unknown external agent '{parsed.AgentId}'.").ConfigureAwait(false);
                return 2;
            }

            var res = await adapter.ExecuteAsync(
                new ExternalAgentRunRequest
                {
                    DispatchId = $"exec_{Guid.NewGuid():N}"[..16],
                    Prompt = prompt,
                    WorkingDirectory = boundary.WritableRoot,
                    PermissionMode = cfg.StrictOptIn || parsed.StrictOptIn ? "ask" : null,
                    SessionRef = parsed.ResumeSession is null or "last" ? null : parsed.ResumeSession,
                },
                async chunk =>
                {
                    await _stdout.WriteAsync(chunk).ConfigureAwait(false);
                    await _stdout.FlushAsync(ct).ConfigureAwait(false);
                },
                ct).ConfigureAwait(false);

            await _stdout.WriteLineAsync().ConfigureAwait(false);
            if (!res.Ok)
            {
                await _stderr.WriteLineAsync($"Error ({res.ErrorCode}): {res.ErrorMessage}").ConfigureAwait(false);
                return 1;
            }
            return 0;
        }

#if TINADEC_FULL_PROFILE
        var effectiveCoreUrl = await ResolveOrStartCoreUrlAsync(parsed, cfg.Ring, cfg.StrictOptIn, ct).ConfigureAwait(false);
        var proxyUrl = parsed.ProviderProxyUrl ?? cfg.ProviderProxyUrl;
        ProviderProxyClient? proxy = !string.IsNullOrWhiteSpace(proxyUrl) && !string.IsNullOrWhiteSpace(cfg.NodeToken)
            ? new ProviderProxyClient(proxyUrl, cfg.NodeToken)
            : null;

        var presetKind = AccessPresetPolicy.TryParsePreset(cfg.Preset, out var pk) ? pk : AccessPresetKind.SelfHand;
        var policy = AccessPresetPolicy.FromKind(presetKind, cfg.StrictOptIn || parsed.StrictOptIn);
        var engine = new HeadlessCoreEngine(
            _toolHost,
            proxy,
            new GatePolicyEvaluator(policy),
            new HeadlessCoreOptions { CoreUrlOverride = effectiveCoreUrl });

        var mode = HeadlessCoreEngine.ParseMode(parsed.Mode);
        var backend = proxy is not null && string.IsNullOrWhiteSpace(effectiveCoreUrl)
            ? ExecutionBackend.ProviderProxy
            : ExecutionBackend.LocalCore;
        var sessionKey = string.IsNullOrWhiteSpace(parsed.ResumeSession) || parsed.ResumeSession == "last"
            ? $"local_{Guid.NewGuid():N}"
            : parsed.ResumeSession;

        var result = await engine.RunAsync(
            "default",
            boundary.WritableRoot,
            mode,
            backend,
            prompt,
            sessionKey,
            async chunk =>
            {
                await _stdout.WriteAsync(chunk).ConfigureAwait(false);
                await _stdout.FlushAsync(ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);

        await _stdout.WriteLineAsync().ConfigureAwait(false);
        if (!result.Ok)
        {
            await _stderr.WriteLineAsync($"Error ({result.ErrorCode}): {result.ErrorMessage}").ConfigureAwait(false);
            return 1;
        }
        return 0;
#else
        await _stderr.WriteLineAsync(
            "In Layer 0 'hand' profile, specify --agent <antigravity|claude_code|codex|opencode|gemini|cursor|copilot|acp:*> for `tinadec exec`, or install the Layer 1 'full' profile.").ConfigureAwait(false);
        return 2;
#endif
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
        var boundary = new WorkspaceBoundary("default", workspaceRoot);

        PairNodeResponseDto pairResult;
        if (parsed.Offline)
        {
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
            HeartbeatIntervalMs = pairResult.HeartbeatIntervalMs > 0 ? pairResult.HeartbeatIntervalMs : existing.HeartbeatIntervalMs,
            Ring = requestedRing,
            Preset = policy.PresetSlug,
            StrictOptIn = parsed.StrictOptIn,
            ProviderProxyUrl = parsed.ProviderProxyUrl ?? existing.ProviderProxyUrl,
            Workspaces = [new AuthorizedWorkspaceConfig { WorkspaceId = boundary.WorkspaceId, Path = boundary.WritableRoot }],
        };
        _configStore.Save(updated);

        await _stdout.WriteLineAsync($"Paired node '{updated.NodeName}' ({updated.NodeId}) as ring={updated.Ring}, preset={updated.Preset}.").ConfigureAwait(false);
        await _stdout.WriteLineAsync($"Authorized workspace: {boundary.WritableRoot}").ConfigureAwait(false);
        await _stdout.WriteLineAsync("Run `tinadec daemon start` (background) or `tinadec node` (foreground) to start serving.").ConfigureAwait(false);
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

        RegisterConfiguredWorkspaces(cfg, parsed.WorkspacePath);

        var presetKind = AccessPresetPolicy.TryParsePreset(cfg.Preset, out var pk) ? pk : AccessPresetKind.SelfHand;
        var policy = AccessPresetPolicy.FromKind(presetKind, cfg.StrictOptIn || parsed.StrictOptIn);

        ILocalModeDispatcher? modeDispatcher = null;
#if TINADEC_FULL_PROFILE
        if (ring == "brain")
        {
            var effectiveCoreUrl = await ResolveOrStartCoreUrlAsync(parsed, ring, cfg.StrictOptIn, ct).ConfigureAwait(false);
            ProviderProxyClient? proxy = !string.IsNullOrWhiteSpace(cfg.ProviderProxyUrl)
                ? new ProviderProxyClient(cfg.ProviderProxyUrl, cfg.NodeToken)
                : null;
            modeDispatcher = new HeadlessCoreEngine(
                _toolHost,
                proxy,
                new GatePolicyEvaluator(policy),
                new HeadlessCoreOptions { CoreUrlOverride = effectiveCoreUrl });
        }
#endif

        var client = new UnifiedNodeBusClient(
            BuildNodeBusOptions(cfg, ring, policy),
            _transportFactory(),
            _prober,
            _toolHost,
            _externalAgents,
            modeDispatcher,
            _bindingStore);

        await client.RunWithReconnectAsync(
            _transportFactory,
            status => _stdout.WriteLine(status),
            ct).ConfigureAwait(false);
        return 0;
    }

    private async Task<int> RunTuiAsync(ParsedCliCommand parsed, CancellationToken ct)
    {
#if TINADEC_FULL_PROFILE
        var cfg = _configStore.Load();
        var workspaceRoot = Path.GetFullPath(parsed.WorkspacePath ?? Environment.CurrentDirectory);
        _toolHost.RegisterWorkspace(new WorkspaceBoundary("default", workspaceRoot));

        var isInteractiveTty = !Console.IsInputRedirected
            && !Console.IsOutputRedirected
            && ReferenceEquals(_stdin, Console.In)
            && ReferenceEquals(_stdout, Console.Out);

        var effectiveCoreUrl = await ResolveOrStartCoreUrlAsync(parsed, cfg.Ring, cfg.StrictOptIn, ct, isInteractiveTty).ConfigureAwait(false);
        var proxyUrl = parsed.ProviderProxyUrl ?? cfg.ProviderProxyUrl;
        ProviderProxyClient? proxy = null;
        if (!string.IsNullOrWhiteSpace(proxyUrl) && !string.IsNullOrWhiteSpace(cfg.NodeToken))
        {
            proxy = new ProviderProxyClient(proxyUrl, cfg.NodeToken);
        }

        var presetKind = AccessPresetPolicy.TryParsePreset(cfg.Preset, out var pk) ? pk : AccessPresetKind.SelfHand;
        var policy = AccessPresetPolicy.FromKind(presetKind, cfg.StrictOptIn || parsed.StrictOptIn);
        var engine = new HeadlessCoreEngine(
            _toolHost,
            proxy,
            new GatePolicyEvaluator(policy),
            new HeadlessCoreOptions { CoreUrlOverride = effectiveCoreUrl });

        var projects = new List<ProjectEntry>
        {
            new("default", Path.GetFileName(workspaceRoot), workspaceRoot),
        };
        foreach (var ws in cfg.Workspaces)
        {
            if (!projects.Any(p => string.Equals(p.RootPath, ws.Path, StringComparison.OrdinalIgnoreCase)))
                projects.Add(new ProjectEntry(ws.WorkspaceId, Path.GetFileName(ws.Path), ws.Path));
        }

        var initialBackend = proxy is not null && string.IsNullOrWhiteSpace(effectiveCoreUrl)
            ? ExecutionBackend.ProviderProxy
            : ExecutionBackend.LocalCore;
        var controller = new TuiStateController(projects, engine, initialBackend, _externalAgents, _daemonManager);

        if (!string.IsNullOrWhiteSpace(parsed.ResumeSession))
            await controller.TryResumeSessionAsync(parsed.ResumeSession, ct).ConfigureAwait(false);

        if (isInteractiveTty)
        {
            var guiApp = new TerminalGuiApp(controller);
            return await guiApp.RunAsync(ct).ConfigureAwait(false);
        }

        var app = new InteractiveTuiApp(controller, _stdin, _stdout);
        return await app.RunAsync(ct).ConfigureAwait(false);
#else
        await _stderr.WriteLineAsync(
            "This binary was built with the Layer 0 'hand' profile (minimal install, zero LLM key). " +
            "Rebuild or install with '-Profile full' to use the interactive TUI (`tinadec` / `tinadec tui`).").ConfigureAwait(false);
        return 2;
#endif
    }

#if TINADEC_FULL_PROFILE
    private async Task<string?> ResolveOrStartCoreUrlAsync(ParsedCliCommand parsed, string ring, bool configuredStrict, CancellationToken ct, bool interactive = true)
    {
        var explicitUrl = parsed.CoreUrl ?? Environment.GetEnvironmentVariable("TINADEC_CORE_URL");
        if (!string.IsNullOrWhiteSpace(explicitUrl))
            return explicitUrl;

        var strict = configuredStrict || parsed.StrictOptIn;
        var manifest = _daemonManager.FindCompatibleDaemon(strict);
        if (!string.IsNullOrWhiteSpace(manifest?.CoreUrl))
            return manifest.CoreUrl;

        if (interactive && !parsed.NoAutoStart)
        {
            var started = await _daemonManager.EnsureStartedAsync(ring, parsed.WorkspacePath, TimeSpan.FromSeconds(15), ct, strict).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(started?.CoreUrl))
                return started.CoreUrl;
        }

        return null;
    }
#endif

    private void RegisterConfiguredWorkspaces(TerminalNodeConfig cfg, string? workspaceOverride)
    {
        var workspaces = cfg.Workspaces.Count > 0
            ? cfg.Workspaces
            : [new AuthorizedWorkspaceConfig { WorkspaceId = "default", Path = Path.GetFullPath(workspaceOverride ?? Environment.CurrentDirectory) }];

        foreach (var ws in workspaces)
        {
            if (Directory.Exists(ws.Path))
                _toolHost.RegisterWorkspace(new WorkspaceBoundary(ws.WorkspaceId, ws.Path));
        }
    }

    private static string FormatStrict(bool strict) => strict ? "true" : "false";

    private static NodeBusOptions BuildNodeBusOptions(TerminalNodeConfig cfg, string ring, AccessPresetPolicy policy)
    {
        var heartbeatMs = cfg.HeartbeatIntervalMs is >= 1_000 and <= 120_000
            ? cfg.HeartbeatIntervalMs
            : 15_000;
        return new NodeBusOptions
        {
            NodeId = cfg.NodeId,
            NodeName = cfg.NodeName,
            NodeToken = cfg.NodeToken,
            SpaceId = cfg.SpaceId,
            ServerUrl = cfg.ServerUrl,
            WsUrl = cfg.WsUrl,
            Ring = ring,
            PresetPolicy = policy,
            ProviderProxyEnabled = !string.IsNullOrWhiteSpace(cfg.ProviderProxyUrl),
            ProviderProxyEndpoint = cfg.ProviderProxyUrl,
            HeartbeatInterval = TimeSpan.FromMilliseconds(heartbeatMs),
        };
    }

    private static string SanitizeWorkspaceId(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "ws_" + Guid.NewGuid().ToString("N")[..8];
        var chars = name.Trim().ToLowerInvariant()
            .Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '-')
            .ToArray();
        var cleaned = new string(chars).Trim('-');
        return string.IsNullOrWhiteSpace(cleaned) ? "ws_" + Guid.NewGuid().ToString("N")[..8] : cleaned;
    }
}
