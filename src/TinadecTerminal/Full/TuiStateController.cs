#if TINADEC_FULL_PROFILE
using System.Text;
using TinadecTerminal.Security;

namespace TinadecTerminal.Full;

/// <summary>
/// Pure, testable TUI state controller for the native .NET interactive terminal experience:
/// - Project selector
/// - Mode selector (Solo / Plan / Team / Spec / Review / Correction / ArtEx)
/// - Backend switch (LocalCore offline vs ProviderProxy zero-key)
/// - Streaming output accumulator
/// - Unified tool/gate approval prompt with nonce verification
/// - Slash commands (/mode, /project, /backend, /approve, /reject, /status, /clear, /help, /quit)
/// </summary>
public sealed class TuiStateController
{
    private readonly List<ProjectEntry> _projects = [];
    private readonly List<TuiMessage> _messages = [];
    private readonly StringBuilder _streamBuffer = new();
    private readonly HeadlessCoreEngine? _engine;

    public TuiStateController(
        IEnumerable<ProjectEntry>? initialProjects = null,
        HeadlessCoreEngine? engine = null,
        ExecutionBackend initialBackend = ExecutionBackend.LocalCore)
    {
        _engine = engine;
        if (initialProjects is not null)
        {
            foreach (var p in initialProjects)
                _projects.Add(p);
        }

        if (_projects.Count > 0)
            ActiveProject = _projects[0];

        Backend = initialBackend;
        SessionId = Guid.NewGuid().ToString("N");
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
    public string SessionId { get; }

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
            AddSystemMessage("ProviderProxy endpoint is not configured; staying on LocalCore (offline).");
            return false;
        }

        Backend = backend;
        AddSystemMessage(backend == ExecutionBackend.ProviderProxy
            ? "Execution backend switched to ProviderProxy (zero local LLM key)."
            : "Execution backend switched to LocalCore (100% offline).");
        return true;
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
                return $"Approved gate {d?.GateId}.";
            }
            if (trimmed.Equals("n", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("no", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("/reject", StringComparison.OrdinalIgnoreCase))
            {
                var d = DecidePendingGate(approved: false);
                return $"Rejected gate {d?.GateId}.";
            }
        }

        if (trimmed.StartsWith('/') && !LocalWorkspaceWorkflowEngine.IsExplicitToolCommand(trimmed))
            return HandleSlashCommand(trimmed);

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

    private string HandleSlashCommand(string commandLine)
    {
        var parts = commandLine.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var cmd = parts[0].ToLowerInvariant();
        var arg = parts.Length > 1 ? parts[1] : string.Empty;

        switch (cmd)
        {
            case "/quit":
            case "/exit":
                ShouldExit = true;
                return "Exiting Tinadec TUI.";

            case "/clear":
                _messages.Clear();
                return "Cleared conversation view.";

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
                    return "Switched to LocalCore (offline).";
                }
                return $"Active backend: {Backend}. Usage: /backend local|proxy";

            case "/status":
                return $"Project={ActiveProject?.Name ?? "none"} | Mode={ActiveMode} | Backend={Backend} | Messages={_messages.Count} | PendingGate={PendingGate?.GateId ?? "none"}";

            case "/help":
                return "Commands: /mode <Solo|Plan|Team|Spec|Review|Correction|ArtEx> | /project <name> | /backend <local|proxy> | /ls [path] | /read <path> | /search <query> | /git [status|diff] | /run <cmd> | /write <path> <text> | /approve | /reject | /status | /clear | /quit";

            default:
                return $"Unknown command '{cmd}'. Type /help for commands.";
        }
    }

    private void AddSystemMessage(string text)
    {
        _messages.Add(new TuiMessage("system", text, DateTimeOffset.UtcNow, ActiveMode, Backend));
    }
}
#endif
