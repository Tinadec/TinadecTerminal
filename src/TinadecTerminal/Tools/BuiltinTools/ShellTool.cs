using System.Text.Json;
using TinadecTerminal.Probe;
using TinadecTerminal.Security;

namespace TinadecTerminal.Tools.BuiltinTools;

/// <summary>
/// Workspace-bounded command execution tool matching TinadecTools SandboxRequestValidator invariants:
/// non-empty executable, no NUL bytes in executable or argv, bounded timeout (1..1_800_000 ms),
/// working_directory strictly confined inside workspace boundary.
/// </summary>
public sealed class ShellExecTool : ISandboxedTool
{
    public const int MinTimeoutMs = 1;
    public const int MaxTimeoutMs = 1_800_000;

    private readonly ICommandRunner _runner;

    public ShellExecTool(ICommandRunner runner)
    {
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
    }

    public string ToolId => "shell_exec";
    public string Description => "Execute a validated command inside the workspace boundary.";
    public OperationRiskLevel RiskLevel => OperationRiskLevel.HighRiskShell;

    public async Task<ToolInvocationResult> ExecuteAsync(
        WorkspaceBoundary boundary,
        JsonElement args,
        CancellationToken cancellationToken = default)
    {
        var executable = JsonArgHelper.GetRequiredString(args, "executable");
        if (executable.Contains('\0'))
            throw new ArgumentException("executable must not contain NUL bytes.");

        var argv = JsonArgHelper.GetOptionalStringList(args, "arguments");
        foreach (var item in argv)
        {
            if (item.Contains('\0'))
                throw new ArgumentException("arguments must not contain NUL bytes.");
        }

        var timeoutMs = JsonArgHelper.GetOptionalInt(args, "timeout_ms") ?? 30_000;
        if (timeoutMs is < MinTimeoutMs or > MaxTimeoutMs)
            throw new ArgumentOutOfRangeException(nameof(args), $"timeout_ms must be between {MinTimeoutMs} and {MaxTimeoutMs}.");

        var rawCwd = JsonArgHelper.GetOptionalString(args, "working_directory") ?? ".";
        var workingDirectory = boundary.ResolveDirectory(rawCwd, writable: false);

        var result = await _runner.RunAsync(
            executable,
            argv,
            workingDirectory: workingDirectory,
            timeout: TimeSpan.FromMilliseconds(timeoutMs),
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (result.NotFound)
        {
            return new ToolInvocationResult
            {
                Ok = false,
                ErrorCode = "executable_not_found",
                ErrorMessage = result.StdErr,
            };
        }

        if (result.TimedOut)
        {
            return new ToolInvocationResult
            {
                Ok = false,
                Preview = result.StdOut,
                ErrorCode = "command_timeout",
                ErrorMessage = $"Command timed out after {timeoutMs}ms.",
            };
        }

        var combined = string.IsNullOrWhiteSpace(result.StdErr)
            ? result.StdOut
            : string.IsNullOrWhiteSpace(result.StdOut) ? result.StdErr : $"{result.StdOut}\n[stderr]\n{result.StdErr}";

        return new ToolInvocationResult
        {
            Ok = result.ExitCode == 0,
            Preview = combined,
            ErrorCode = result.ExitCode == 0 ? null : "nonzero_exit",
            ErrorMessage = result.ExitCode == 0 ? null : $"Command exited with code {result.ExitCode}.",
        };
    }
}
