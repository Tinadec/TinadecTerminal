using System.Text.Json;
using TinadecTerminal.Probe;
using TinadecTerminal.Security;

namespace TinadecTerminal.Tools.BuiltinTools;

public sealed class GitStatusTool : ISandboxedTool
{
    private readonly ICommandRunner _runner;
    public GitStatusTool(ICommandRunner runner) => _runner = runner;

    public string ToolId => "git_status";
    public string Description => "Inspect git working tree status inside the workspace.";
    public OperationRiskLevel RiskLevel => OperationRiskLevel.Read;

    public async Task<ToolInvocationResult> ExecuteAsync(
        WorkspaceBoundary boundary,
        JsonElement args,
        CancellationToken cancellationToken = default)
    {
        var rawPath = JsonArgHelper.GetOptionalString(args, "working_directory") ?? ".";
        var cwd = boundary.ResolveDirectory(rawPath, writable: false);

        var res = await _runner.RunAsync("git", ["status", "--short", "--branch"], workingDirectory: cwd, timeout: TimeSpan.FromSeconds(15), cancellationToken: cancellationToken).ConfigureAwait(false);
        return new ToolInvocationResult
        {
            Ok = res.ExitCode == 0 && !res.NotFound && !res.TimedOut,
            Preview = res.StdOut,
            ErrorCode = res.ExitCode == 0 ? null : "git_error",
            ErrorMessage = res.ExitCode == 0 ? null : res.StdErr,
        };
    }
}

public sealed class GitDiffTool : ISandboxedTool
{
    private readonly ICommandRunner _runner;
    public GitDiffTool(ICommandRunner runner) => _runner = runner;

    public string ToolId => "git_diff";
    public string Description => "Inspect git unified diff inside the workspace.";
    public OperationRiskLevel RiskLevel => OperationRiskLevel.Read;

    public async Task<ToolInvocationResult> ExecuteAsync(
        WorkspaceBoundary boundary,
        JsonElement args,
        CancellationToken cancellationToken = default)
    {
        var rawPath = JsonArgHelper.GetOptionalString(args, "working_directory") ?? ".";
        var cwd = boundary.ResolveDirectory(rawPath, writable: false);
        var staged = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("staged", out var s) && s.ValueKind == JsonValueKind.True;

        var gitArgs = staged ? new[] { "diff", "--cached" } : new[] { "diff" };
        var res = await _runner.RunAsync("git", gitArgs, workingDirectory: cwd, timeout: TimeSpan.FromSeconds(20), cancellationToken: cancellationToken).ConfigureAwait(false);
        return new ToolInvocationResult
        {
            Ok = res.ExitCode == 0 && !res.NotFound && !res.TimedOut,
            Preview = res.StdOut,
            ErrorCode = res.ExitCode == 0 ? null : "git_error",
            ErrorMessage = res.ExitCode == 0 ? null : res.StdErr,
        };
    }
}
