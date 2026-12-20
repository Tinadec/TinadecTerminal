using System.Text.Json;
using TinadecTerminal.Security;

namespace TinadecTerminal.Tools.BuiltinTools;

public sealed class PtyStartTool(PtySessionManager manager) : ISandboxedTool
{
    public string ToolId => "pty_start";
    public string Description => "Start an interactive native PTY terminal session inside the workspace boundary.";
    public OperationRiskLevel RiskLevel => OperationRiskLevel.HighRiskShell;

    public async Task<ToolInvocationResult> ExecuteAsync(WorkspaceBoundary boundary, JsonElement args, CancellationToken cancellationToken = default)
    {
        var executable = JsonArgHelper.GetRequiredString(args, "executable");
        var argv = JsonArgHelper.GetOptionalStringList(args, "arguments");
        var rawCwd = JsonArgHelper.GetOptionalString(args, "working_directory") ?? ".";
        var cwd = boundary.ResolveDirectory(rawCwd, writable: false);
        var cols = JsonArgHelper.GetOptionalInt(args, "columns") ?? 120;
        var rows = JsonArgHelper.GetOptionalInt(args, "rows") ?? 30;
        var waitMs = Math.Clamp(JsonArgHelper.GetOptionalInt(args, "initial_wait_ms") ?? 150, 0, 10_000);

        var (sessionId, pid) = manager.StartSession(new PtyStartRequest(executable, argv, cwd, cols, rows));
        var snap = await manager.WaitAndReadAsync(sessionId, TimeSpan.FromMilliseconds(waitMs), consumeUnread: true, cancellationToken).ConfigureAwait(false);
        var header = $"session_id={sessionId} pid={pid} exited={snap.HasExited}" + (snap.ExitCode.HasValue ? $" exit_code={snap.ExitCode}" : string.Empty);
        return new ToolInvocationResult
        {
            Ok = true,
            Preview = string.IsNullOrEmpty(snap.Output) ? header : $"{header}\n{snap.Output}",
        };
    }
}

public sealed class PtyWriteTool(PtySessionManager manager) : ISandboxedTool
{
    public string ToolId => "pty_write";
    public string Description => "Send input/keystrokes to an active PTY session and return incremental output.";
    public OperationRiskLevel RiskLevel => OperationRiskLevel.HighRiskShell;

    public async Task<ToolInvocationResult> ExecuteAsync(WorkspaceBoundary boundary, JsonElement args, CancellationToken cancellationToken = default)
    {
        var sessionId = JsonArgHelper.GetRequiredString(args, "session_id");
        var input = JsonArgHelper.GetOptionalString(args, "input") ?? string.Empty;
        var waitMs = Math.Clamp(JsonArgHelper.GetOptionalInt(args, "wait_ms") ?? 150, 0, 10_000);

        await manager.WriteAsync(sessionId, input, cancellationToken).ConfigureAwait(false);
        var snap = await manager.WaitAndReadAsync(sessionId, TimeSpan.FromMilliseconds(waitMs), consumeUnread: true, cancellationToken).ConfigureAwait(false);
        var footer = snap.HasExited ? $"\n[exited code={snap.ExitCode}]" : string.Empty;
        return new ToolInvocationResult { Ok = true, Preview = snap.Output + footer };
    }
}

public sealed class PtyReadTool(PtySessionManager manager) : ISandboxedTool
{
    public string ToolId => "pty_read";
    public string Description => "Read buffered output and exit status from an active PTY session.";
    public OperationRiskLevel RiskLevel => OperationRiskLevel.Read;

    public async Task<ToolInvocationResult> ExecuteAsync(WorkspaceBoundary boundary, JsonElement args, CancellationToken cancellationToken = default)
    {
        var sessionId = JsonArgHelper.GetRequiredString(args, "session_id");
        var waitMs = Math.Clamp(JsonArgHelper.GetOptionalInt(args, "wait_ms") ?? 0, 0, 10_000);
        var snap = await manager.WaitAndReadAsync(sessionId, TimeSpan.FromMilliseconds(waitMs), consumeUnread: true, cancellationToken).ConfigureAwait(false);
        var status = $"session_id={snap.SessionId} exited={snap.HasExited}" + (snap.ExitCode.HasValue ? $" exit_code={snap.ExitCode}" : string.Empty);
        return new ToolInvocationResult
        {
            Ok = true,
            Preview = string.IsNullOrEmpty(snap.Output) ? status : $"{status}\n{snap.Output}",
        };
    }
}

public sealed class PtyResizeTool(PtySessionManager manager) : ISandboxedTool
{
    public string ToolId => "pty_resize";
    public string Description => "Resize an active PTY terminal session (columns x rows).";
    public OperationRiskLevel RiskLevel => OperationRiskLevel.StandardWrite;

    public Task<ToolInvocationResult> ExecuteAsync(WorkspaceBoundary boundary, JsonElement args, CancellationToken cancellationToken = default)
    {
        var sessionId = JsonArgHelper.GetRequiredString(args, "session_id");
        var cols = JsonArgHelper.GetOptionalInt(args, "columns") ?? 120;
        var rows = JsonArgHelper.GetOptionalInt(args, "rows") ?? 30;
        manager.Resize(sessionId, cols, rows);
        return Task.FromResult(new ToolInvocationResult { Ok = true, Preview = $"Resized {sessionId} to {cols}x{rows}." });
    }
}

public sealed class PtyKillTool(PtySessionManager manager) : ISandboxedTool
{
    public string ToolId => "pty_kill";
    public string Description => "Terminate and release an active PTY session.";
    public OperationRiskLevel RiskLevel => OperationRiskLevel.HighRiskShell;

    public Task<ToolInvocationResult> ExecuteAsync(WorkspaceBoundary boundary, JsonElement args, CancellationToken cancellationToken = default)
    {
        var sessionId = JsonArgHelper.GetRequiredString(args, "session_id");
        var removed = manager.KillAndRelease(sessionId);
        return Task.FromResult(new ToolInvocationResult
        {
            Ok = removed,
            Preview = removed ? $"Terminated PTY session '{sessionId}'." : string.Empty,
            ErrorCode = removed ? null : "pty_not_found",
            ErrorMessage = removed ? null : $"PTY session '{sessionId}' was not found.",
        });
    }
}
