#if TINADEC_FULL_PROFILE
using System.Text;
using TinadecTerminal.Cli;
using TinadecTerminal.ExternalAgents;
using TinadecTerminal.Security;

namespace TinadecTerminal.Full;

/// <summary>
/// Pure, testable TUI state controller for the detachable native .NET terminal presentation shell:
/// - Project selector &amp; Mode selector (Solo / Plan / Team / Spec / Review / Correction / ArtEx)
/// - Backend switch (TinadecCore always-on daemon vs ProviderProxy zero-key)
/// - Durable Core session listing &amp; resume (`/sessions`, `/resume [id|last]`, `/new`)
/// - Local external agent quick-dispatch (`/agent <agy|claude|codex|opencode|gemini|cursor|copilot|acp:*> <prompt>`)
/// - Daemon status (`/daemon`)
/// - Streaming output accumulator &amp; unified Gate/Approval resolution with nonce verification
/// </summary>
public sealed class TuiStateController
{
    private readonly List<ProjectEntry> _projects = [];
    private readonly List<TuiMessage> _messages = [];
    private readonly StringBuilder _streamBuffer = new();
    private readonly HeadlessCoreEngine? _engine;
    private readonly ExternalAgentRegistry? _externalAgents;
    private readonly DaemonManager? _daemonManager;

    public TuiStateController(
        IEnumerable<ProjectEntry>? initialProjects = null,
        HeadlessCoreEngine? engine = null,
        ExecutionBackend initialBackend = ExecutionBackend.LocalCore,
        ExternalAgentRegistry? externalAgents = null,
        DaemonManager? daemonManager = null)
    {
        _engine = engine;
        _externalAgents = externalAgents;
        _daemonManager = daemonManager;
        if (initialProjects is not null)
        {
            foreach (var p in initialProjects)
                _projects.Add(p);
        }

        if (_projects.Count > 0)
            ActiveProject = _projects[0];

        Backend = initialBackend;
        SessionId = $"local_{Guid.NewGuid():N}";
    }

    public IReadOnlyList<ProjectEntry> Projects => _projects;
    public ProjectEntry? ActiveProject { get; private set; }
    public WorkMode ActiveMode { get; private set; } = WorkMode.Solo;
    public ExecutionBackend Backend { get; private set; }
    public IReadOnlyList<TuiMessage> Messages => _messages;
    public bool IsStreaming { get; private set; }
    public string CurrentStreamBuffer => _streamBuffer.ToString();
    public GatePromptState? PendingGate { get; private set; }
    public bool ShouldExit { get; private set; }
    public string SessionId { get; private set; }
    public HeadlessCoreEngine? Engine => _engine;
    public ExternalAgentRegistry? ExternalAgents => _externalAgents;
    public DaemonManager? DaemonManager => _daemonManager;

    public bool SelectProject(string projectIdOrName)
    {
        var match = _projects.FirstOrDefault(p =>
            string.Equals(p.ProjectId, projectIdOrName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(p.Name, projectIdOrName, StringComparison.OrdinalIgnoreCase));
        if (match is null)
            return false;

        ActiveProject = match;
        AddSystemMessage($"Switched project to '{match.Name}' ({match.RootPath}).");
        return true;
    }

    public void AddProject(ProjectEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var existingIdx = _projects.FindIndex(p => string.Equals(p.ProjectId, entry.ProjectId, StringComparison.OrdinalIgnoreCase));
        if (existingIdx >= 0)
            _projects[existingIdx] = entry;
        else
            _projects.Add(entry);

        ActiveProject ??= entry;
    }

    public bool TrySelectMode(string rawMode)
    {
        if (!Enum.TryParse<WorkMode>(rawMode.Trim(), ignoreCase: true, out var parsed))
            return false;

        ActiveMode = parsed;
        AddSystemMessage($"Mode switched to {parsed}.");
        return true;
    }

    public void SelectMode(WorkMode mode)
    {
        ActiveMode = mode;
        AddSystemMessage($"Mode switched to {mode}.");
    }

    public bool SetBackend(ExecutionBackend backend)
    {
        if (backend == ExecutionBackend.ProviderProxy && _engine is { HasProviderProxy: false })
        {
            AddSystemMessage("ProviderProxy endpoint is not configured; staying on LocalCore.");
            return false;
        }

        Backend = backend;
        AddSystemMessage(backend == ExecutionBackend.ProviderProxy
            ? "Execution backend switched to ProviderProxy (zero local LLM key)."
            : "Execution backend switched to LocalCore (TinadecCore backend).");
        return true;
    }

    public async Task<string> TryResumeSessionAsync(string sessionIdOrLast, CancellationToken cancellationToken = default)
    {
        if (_engine is null)
            return "Headless Core engine is not attached.";

        var targetId = sessionIdOrLast.Trim();
        if (targetId.Equals("last", StringComparison.OrdinalIgnoreCase))
        {
            var sessions = await _engine.ListCoreSessionsAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            if (sessions.Count == 0)
                return "No persisted TinadecCore sessions found to resume.";
            targetId = sessions[0].Id;
        }

        SessionId = targetId;
        var history = await _engine.GetCoreSessionMessagesAsync(targetId, cancellationToken).ConfigureAwait(false);
        _messages.Clear();
        foreach (var msg in history)
        {
            _messages.Add(new TuiMessage(msg.Role, msg.Content, DateTimeOffset.UtcNow, ActiveMode, Backend));
        }

        var note = $"Resumed Core session '{SessionId}' ({history.Count} persisted messages).";
        AddSystemMessage(note);
        return note;
    }

    public void BeginStream()
    {
        _streamBuffer.Clear();
        IsStreaming = true;
    }

    public void AppendStreamDelta(string delta)
    {
        if (!IsStreaming) BeginStream();
        _streamBuffer.Append(delta);
    }

    public void CompleteStream()
    {
        if (!IsStreaming) return;
        var text = _streamBuffer.ToString();
        _streamBuffer.Clear();
        IsStreaming = false;
        if (!string.IsNullOrEmpty(text))
        {
            _messages.Add(new TuiMessage("assistant", text, DateTimeOffset.UtcNow, ActiveMode, Backend));
        }
    }

    public void RaiseGatePrompt(string gateId, string gateKind, string title, string summary, string nonce)
    {
        PendingGate = new GatePromptState
        {
            GateId = gateId,
            GateKind = gateKind,
            Title = title,
            Summary = summary,
            Nonce = nonce,
            Decision = "pending",
        };
    }

    public GatePromptState? DecidePendingGate(bool approved, string? expectedNonce = null)
    {
        if (PendingGate is null)
            return null;

        if (!string.IsNullOrEmpty(expectedNonce)
            && !SecurityGuards.VerifyTokenConstantTime(PendingGate.Nonce, expectedNonce))
        {
            AddSystemMessage("Gate decision rejected: anti-TOCTOU nonce mismatch.");
            return null;
        }

        var decided = PendingGate with { Decision = approved ? "approved" : "rejected" };
        PendingGate = null;
        AddSystemMessage($"Gate '{decided.Title}' ({decided.GateKind}) {decided.Decision}.");
        return decided;
    }

    public async Task<string> HandleInputAsync(
        string input,
        Func<string, ValueTask>? onStreamDelta = null,
        CancellationToken cancellationToken = default)
    {
        var trimmed = input.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return string.Empty;

        // If a gate prompt is active, allow fast single-key y/n or /approve /reject
        if (PendingGate is not null)
        {
            if (trimmed.Equals("y", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("yes", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("/approve", StringComparison.OrdinalIgnoreCase))
            {
                var d = DecidePendingGate(approved: true);
                if (d is not null && _engine is not null)
                    await _engine.DecideCoreApprovalAsync(d.GateId, approved: true, cancellationToken: cancellationToken).ConfigureAwait(false);
                return $"Approved gate {d?.GateId}.";
            }
            if (trimmed.Equals("n", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("no", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("/reject", StringComparison.OrdinalIgnoreCase))
            {
                var d = DecidePendingGate(approved: false);
                if (d is not null && _engine is not null)
                    await _engine.DecideCoreApprovalAsync(d.GateId, approved: false, cancellationToken: cancellationToken).ConfigureAwait(false);
                return $"Rejected gate {d?.GateId}.";
            }
        }

        if (trimmed.StartsWith('/'))
            return await HandleSlashCommandAsync(trimmed, onStreamDelta, cancellationToken).ConfigureAwait(false);

        _messages.Add(new TuiMessage("user", trimmed, DateTimeOffset.UtcNow, ActiveMode, Backend));

        if (_engine is null)
            return "Accepted prompt (headless engine not attached).";

        var project = ActiveProject ?? new ProjectEntry("default", "workspace", Environment.CurrentDirectory);
        BeginStream();
        try
        {
            var result = await _engine.RunAsync(
                project.ProjectId,
                project.RootPath,
                ActiveMode,
                Backend,
                trimmed,
                SessionId,
                async chunk =>
                {
                    AppendStreamDelta(chunk);
                    if (onStreamDelta is not null)
                        await onStreamDelta(chunk).ConfigureAwait(false);
                },
                cancellationToken).ConfigureAwait(false);

            CompleteStream();
            if (!string.IsNullOrWhiteSpace(result.SessionRef))
                SessionId = result.SessionRef;

            if (!result.Ok)
            {
                AddSystemMessage($"Error ({result.ErrorCode}): {result.ErrorMessage}");
                return result.ErrorMessage ?? "Execution failed.";
            }
            return result.Summary;
        }
        catch
        {
            CompleteStream();
            throw;
        }
    }

    private async Task<string> HandleSlashCommandAsync(
        string commandLine,
        Func<string, ValueTask>? onStreamDelta,
        CancellationToken ct)
    {
        var parts = commandLine.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var cmd = parts[0].ToLowerInvariant();
        var arg = parts.Length > 1 ? parts[1] : string.Empty;

        switch (cmd)
        {
            case "/quit":
            case "/exit":
            case "/detach":
                ShouldExit = true;
                return "Detaching Tinadec TUI (background daemon continues running).";

            case "/clear":
                _messages.Clear();
                return "Cleared conversation view.";

            case "/new":
                SessionId = $"local_{Guid.NewGuid():N}";
                _messages.Clear();
                AddSystemMessage($"Started new session ({SessionId[..12]}).");
                return $"Started new session ({SessionId[..12]}).";

            case "/cancel":
            {
                if (_engine is null) return "Core engine not attached.";
                var ok = await _engine.CancelActiveRunAsync("Cancelled via /cancel", ct).ConfigureAwait(false);
                return ok ? "Cancellation signal sent to active Core run." : "No active Core run to cancel.";
            }

            case "/steer":
            {
                if (_engine is null) return "Core engine not attached.";
                if (string.IsNullOrWhiteSpace(arg))
                    return "Usage: /steer <guidance>";
                var ok = await _engine.SteerActiveRunAsync(arg, ct).ConfigureAwait(false);
                return ok ? $"Steering guidance delivered: {arg}" : "No active Core run to steer.";
            }

            case "/sessions":
            {
                if (_engine is null) return "Core engine not attached.";
                var sessions = await _engine.ListCoreSessionsAsync(cancellationToken: ct).ConfigureAwait(false);
                if (sessions.Count == 0)
                    return "No persisted Core sessions found (is `tinadec daemon` running?).";
                var lines = sessions.Take(15).Select(s => $"  {s.Id}  {s.Title ?? "(untitled)"}  [{s.LifecycleStatus ?? "active"}]");
                return "Persisted TinadecCore sessions:\n" + string.Join('\n', lines);
            }

            case "/resume":
                if (string.IsNullOrWhiteSpace(arg))
                    return await TryResumeSessionAsync("last", ct).ConfigureAwait(false);
                return await TryResumeSessionAsync(arg, ct).ConfigureAwait(false);

            case "/agent":
                return await HandleExternalAgentCommandAsync(arg, onStreamDelta, ct).ConfigureAwait(false);

            case "/daemon":
            {
                if (_daemonManager is null)
                    return "Daemon manager not attached.";
                if (_daemonManager.IsRunning(out var manifest) && manifest is not null)
                    return $"Daemon running (PID {manifest.Pid}, profile={manifest.Profile}, ring={manifest.Ring}, core={manifest.CoreUrl})";
                return "Daemon is stopped. Run `tinadec daemon start` to launch always-on backend.";
            }

            case "/mode":
                if (string.IsNullOrWhiteSpace(arg))
                    return $"Active mode: {ActiveMode}. Available: {string.Join(", ", Enum.GetNames<WorkMode>())}";
                return TrySelectMode(arg)
                    ? $"Switched mode to {ActiveMode}."
                    : $"Unknown mode '{arg}'. Available: {string.Join(", ", Enum.GetNames<WorkMode>())}";

            case "/project":
                if (string.IsNullOrWhiteSpace(arg))
                    return $"Active project: {ActiveProject?.Name ?? "(none)"}. Available: {string.Join(", ", _projects.Select(p => p.Name))}";
                return SelectProject(arg)
                    ? $"Switched project to {ActiveProject!.Name}."
                    : $"Project '{arg}' not found.";

            case "/backend":
                if (arg.Equals("proxy", StringComparison.OrdinalIgnoreCase) || arg.Equals("provider-proxy", StringComparison.OrdinalIgnoreCase))
                    return SetBackend(ExecutionBackend.ProviderProxy)
                        ? "Switched to ProviderProxy (zero local key)."
                        : "ProviderProxy is not configured.";
                if (arg.Equals("local", StringComparison.OrdinalIgnoreCase) || arg.Equals("core", StringComparison.OrdinalIgnoreCase))
                {
                    SetBackend(ExecutionBackend.LocalCore);
                    return "Switched to LocalCore (TinadecCore backend).";
                }
                return $"Active backend: {Backend}. Usage: /backend local|proxy";

            case "/status":
                return $"Project={ActiveProject?.Name ?? "none"} | Mode={ActiveMode} | Session={SessionId} | Backend={Backend} | Core={_engine?.LastDiscoveredCoreUrl ?? "auto"} | Messages={_messages.Count} | PendingGate={PendingGate?.GateId ?? "none"}";

            case "/help":
                return "Commands: /mode <Solo|Plan|Team|Spec|Review|Correction|ArtEx> | /project <name> | /sessions | /resume [id|last] | /new | /agent <id> <prompt> | /steer <guidance> | /cancel | /backend <local|proxy> | /daemon | /approve | /reject | /status | /clear | /detach | /quit";

            default:
                return $"Unknown command '{cmd}'. Type /help for commands.";
        }
    }

    private async Task<string> HandleExternalAgentCommandAsync(
        string arg,
        Func<string, ValueTask>? onStreamDelta,
        CancellationToken ct)
    {
        if (_externalAgents is null)
            return "External agent registry not attached.";

        if (string.IsNullOrWhiteSpace(arg))
        {
            var ids = string.Join(", ", _externalAgents.ListAdapters().Select(a => a.AgentId));
            return $"Usage: /agent <id> <prompt>. Registered: {ids}";
        }

        var parts = arg.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 2)
            return "Usage: /agent <id> <prompt>";

        if (!_externalAgents.TryGet(parts[0], out var adapter) || adapter is null)
            return $"Unknown external agent '{parts[0]}'.";

        var workspaceRoot = ActiveProject?.RootPath ?? Environment.CurrentDirectory;
        _messages.Add(new TuiMessage("user", $"[@{adapter.AgentId}] {parts[1]}", DateTimeOffset.UtcNow, ActiveMode, Backend));
        BeginStream();
        try
        {
            var res = await adapter.ExecuteAsync(
                new ExternalAgentRunRequest
                {
                    DispatchId = $"tui_ext_{Guid.NewGuid():N}"[..16],
                    Prompt = parts[1],
                    WorkingDirectory = workspaceRoot,
                },
                async chunk =>
                {
                    AppendStreamDelta(chunk);
                    if (onStreamDelta is not null)
                        await onStreamDelta(chunk).ConfigureAwait(false);
                },
                ct).ConfigureAwait(false);

            CompleteStream();
            if (!res.Ok)
            {
                AddSystemMessage($"External agent error ({res.ErrorCode}): {res.ErrorMessage}");
                return res.ErrorMessage ?? "External agent execution failed.";
            }
            return res.Summary;
        }
        catch
        {
            CompleteStream();
            throw;
        }
    }

    private void AddSystemMessage(string text)
    {
        _messages.Add(new TuiMessage("system", text, DateTimeOffset.UtcNow, ActiveMode, Backend));
    }
}
#endif
