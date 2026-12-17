using System.Text;
using TinadecTerminal.Probe;

namespace TinadecTerminal.ExternalAgents;

/// <summary>
/// Built-in stdio bridge adapter for external Agent CLIs (Claude Code, Codex, OpenCode, Gemini CLI).
/// Reuses the machine's existing CLI authentication (zero extra LLM key in Hand/Bridge profile)
/// while stripping Tinadec node tokens from the child environment.
/// </summary>
public sealed class CliProcessAdapter : IExternalAgentAdapter
{
    private readonly string _command;
    private readonly Func<ExternalAgentRunRequest, IReadOnlyList<string>> _buildArgs;
    private readonly ICommandRunner _commandRunner;
    private readonly IStdioProcessFactory _processFactory;

    public CliProcessAdapter(
        string agentId,
        string displayName,
        string command,
        IReadOnlyList<string> capabilities,
        Func<ExternalAgentRunRequest, IReadOnlyList<string>> buildArgs,
        ICommandRunner? commandRunner = null,
        IStdioProcessFactory? processFactory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(command);

        AgentId = agentId;
        DisplayName = displayName;
        _command = command;
        Capabilities = capabilities;
        _buildArgs = buildArgs;
        _commandRunner = commandRunner ?? new ProcessCommandRunner();
        _processFactory = processFactory ?? new SystemStdioProcessFactory();
    }

    public string AgentId { get; }
    public string AdapterKind => "cli_stdio";
    public string DisplayName { get; }
    public IReadOnlyList<string> Capabilities { get; }

    public IReadOnlyList<string> BuildCommandArguments(ExternalAgentRunRequest request) => _buildArgs(request);

    public async Task<ExternalAgentDescriptor> ProbeAsync(CancellationToken cancellationToken = default)
    {
        var result = await _commandRunner.RunAsync(
            _command,
            ["--version"],
            timeout: TimeSpan.FromSeconds(3),
            cancellationToken: cancellationToken).ConfigureAwait(false);

        var available = !result.NotFound && !result.TimedOut && result.ExitCode == 0;
        var version = available
            ? (!string.IsNullOrWhiteSpace(result.StdOut) ? result.StdOut : result.StdErr).Split('\n')[0].Trim()
            : string.Empty;

        return new ExternalAgentDescriptor
        {
            AgentId = AgentId,
            AdapterKind = AdapterKind,
            DisplayName = DisplayName,
            Version = version,
            Capabilities = Capabilities,
            Available = available,
        };
    }

    public async Task<ExternalAgentRunResult> ExecuteAsync(
        ExternalAgentRunRequest request,
        Func<string, ValueTask> onDelta,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Prompt))
        {
            return new ExternalAgentRunResult
            {
                Ok = false,
                ErrorCode = "empty_prompt",
                ErrorMessage = "Prompt must not be empty.",
            };
        }

        if (!Directory.Exists(request.WorkingDirectory))
        {
            return new ExternalAgentRunResult
            {
                Ok = false,
                ErrorCode = "workspace_not_found",
                ErrorMessage = $"Working directory does not exist: '{request.WorkingDirectory}'.",
            };
        }

        var args = _buildArgs(request);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(request.Timeout);

        IStdioProcess process;
        try
        {
            process = _processFactory.Start(
                _command,
                args,
                request.WorkingDirectory,
                new Dictionary<string, string?>
                {
                    ["TINADEC_NODE_TOKEN"] = null,
                    ["DENV_NODE_TOKEN"] = null,
                });
        }
        catch (Exception ex)
        {
            return new ExternalAgentRunResult
            {
                Ok = false,
                ErrorCode = "cli_launch_failed",
                ErrorMessage = ex.Message,
            };
        }

        await using (process)
        {
            try
            {
                process.StandardInput.Close();
                var output = new StringBuilder();
                var buffer = new char[1024];

                while (!cts.Token.IsCancellationRequested)
                {
                    var read = await process.StandardOutput.ReadAsync(buffer.AsMemory(), cts.Token).ConfigureAwait(false);
                    if (read <= 0) break;
                    var chunk = new string(buffer, 0, read);
                    if (output.Length < 131_072)
                        output.Append(chunk);
                    await onDelta(chunk).ConfigureAwait(false);
                }

                var stderr = await process.StandardError.ReadToEndAsync(cts.Token).ConfigureAwait(false);
                var exitCode = await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);

                if (exitCode != 0)
                {
                    return new ExternalAgentRunResult
                    {
                        Ok = false,
                        Summary = output.ToString().Trim(),
                        ErrorCode = "cli_nonzero_exit",
                        ErrorMessage = string.IsNullOrWhiteSpace(stderr)
                            ? $"{DisplayName} exited with code {exitCode}."
                            : stderr.Trim(),
                    };
                }

                return new ExternalAgentRunResult
                {
                    Ok = true,
                    Summary = output.ToString().Trim(),
                    SessionRef = request.SessionRef ?? request.DispatchId,
                };
            }
            catch (OperationCanceledException)
            {
                process.Kill();
                return new ExternalAgentRunResult
                {
                    Ok = false,
                    ErrorCode = cancellationToken.IsCancellationRequested ? "cancelled" : "timeout",
                    ErrorMessage = cancellationToken.IsCancellationRequested
                        ? $"{DisplayName} execution cancelled."
                        : $"{DisplayName} execution timed out.",
                };
            }
        }
    }

    public static CliProcessAdapter CreateClaudeCode(ICommandRunner? runner = null, IStdioProcessFactory? factory = null) =>
        new(
            agentId: "claude_code",
            displayName: "Claude Code",
            command: "claude",
            capabilities: ["code_edit", "shell", "mcp", "streaming"],
            buildArgs: req =>
            {
                var args = new List<string> { "-p", req.Prompt, "--output-format", "text" };
                if (!string.IsNullOrWhiteSpace(req.SessionRef))
                {
                    args.Add("--resume");
                    args.Add(req.SessionRef);
                }
                return args;
            },
            commandRunner: runner,
            processFactory: factory);

    public static CliProcessAdapter CreateCodex(ICommandRunner? runner = null, IStdioProcessFactory? factory = null) =>
        new(
            agentId: "codex",
            displayName: "Codex CLI",
            command: "codex",
            capabilities: ["code_edit", "shell", "sandbox", "streaming"],
            buildArgs: req => ["exec", "--cd", req.WorkingDirectory, req.Prompt],
            commandRunner: runner,
            processFactory: factory);

    public static CliProcessAdapter CreateOpenCode(ICommandRunner? runner = null, IStdioProcessFactory? factory = null) =>
        new(
            agentId: "opencode",
            displayName: "OpenCode",
            command: "opencode",
            capabilities: ["code_edit", "shell", "acp", "streaming"],
            buildArgs: req => ["run", req.Prompt],
            commandRunner: runner,
            processFactory: factory);

    public static CliProcessAdapter CreateGemini(ICommandRunner? runner = null, IStdioProcessFactory? factory = null) =>
        new(
            agentId: "gemini",
            displayName: "Gemini CLI",
            command: "gemini",
            capabilities: ["code_edit", "shell", "streaming"],
            buildArgs: req => ["-p", req.Prompt],
            commandRunner: runner,
            processFactory: factory);
}
