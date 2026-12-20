using System.Collections.Concurrent;
using System.Text.Json;
using TinadecTerminal.Probe;
using TinadecTerminal.Security;
using TinadecTerminal.Tools.BuiltinTools;

namespace TinadecTerminal.Tools;

/// <summary>
/// Workspace-bounded local tool host matching TinadecTools safety invariants and Denv officebridge output preview caps.
/// </summary>
public sealed class SandboxedToolHost
{
    // Matches TinadecDenv/services/server/internal/officebridge/types.go Pillar 5.1 caps
    public const int MaxToolOutputPreviewLen = 2048;
    public const int MaxToolOutputPreviewLines = 40;

    private readonly ConcurrentDictionary<string, ISandboxedTool> _tools = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, WorkspaceBoundary> _workspaces = new(StringComparer.OrdinalIgnoreCase);
    public PtySessionManager PtySessions { get; } = new();

    public void RegisterWorkspace(WorkspaceBoundary boundary)
    {
        ArgumentNullException.ThrowIfNull(boundary);
        _workspaces[boundary.WorkspaceId] = boundary;
    }

    public bool TryGetWorkspace(string workspaceId, out WorkspaceBoundary? boundary) =>
        _workspaces.TryGetValue(workspaceId, out boundary);

    public IReadOnlyList<WorkspaceBoundary> ListWorkspaces() =>
        _workspaces.Values.OrderBy(w => w.WorkspaceId, StringComparer.OrdinalIgnoreCase).ToArray();

    public void RegisterTool(ISandboxedTool tool)
    {
        ArgumentNullException.ThrowIfNull(tool);
        _tools[tool.ToolId] = tool;
    }

    public IReadOnlyList<ToolDescriptor> ListTools() =>
        _tools.Values
            .OrderBy(t => t.ToolId, StringComparer.OrdinalIgnoreCase)
            .Select(t => new ToolDescriptor
            {
                ToolId = t.ToolId,
                Description = t.Description,
                RiskLevel = t.RiskLevel switch
                {
                    OperationRiskLevel.Read => "read",
                    OperationRiskLevel.StandardWrite => "write",
                    OperationRiskLevel.BuildOrTest => "build_or_test",
                    OperationRiskLevel.HighRiskShell => "high_risk_shell",
                    _ => "admin",
                },
            })
            .ToArray();

    public async Task<ToolInvocationResult> InvokeAsync(
        string workspaceId,
        string toolId,
        JsonElement args,
        PrincipalRole callerRole = PrincipalRole.Owner,
        GatePolicyEvaluator? policyEvaluator = null,
        CancellationToken cancellationToken = default)
    {
        // Hard non-overridable guest isolation boundary
        if (callerRole == PrincipalRole.Guest)
        {
            return new ToolInvocationResult
            {
                Ok = false,
                ErrorCode = "guest_forbidden",
                ErrorMessage = "Guest principals have zero visibility and cannot invoke workspace tools.",
            };
        }

        if (!_workspaces.TryGetValue(workspaceId, out var boundary))
        {
            return new ToolInvocationResult
            {
                Ok = false,
                ErrorCode = "workspace_not_authorized",
                ErrorMessage = $"Workspace '{workspaceId}' is not authorized on this node.",
            };
        }

        if (!_tools.TryGetValue(toolId, out var tool))
        {
            return new ToolInvocationResult
            {
                Ok = false,
                ErrorCode = "tool_not_found",
                ErrorMessage = $"Tool '{toolId}' is not registered on this node.",
            };
        }

        if (policyEvaluator is not null)
        {
            var decision = policyEvaluator.Evaluate(callerRole, tool.RiskLevel);
            if (decision.Action == GateDecisionAction.DenyHard)
            {
                return new ToolInvocationResult
                {
                    Ok = false,
                    ErrorCode = "policy_denied",
                    ErrorMessage = decision.Reason,
                };
            }
            if (decision.Action == GateDecisionAction.RequireGate)
            {
                return new ToolInvocationResult
                {
                    Ok = false,
                    ErrorCode = "gate_required",
                    ErrorMessage = decision.Reason,
                };
            }
        }

        try
        {
            var rawResult = await tool.ExecuteAsync(boundary, args, cancellationToken).ConfigureAwait(false);
            return rawResult with { Preview = TruncatePreview(rawResult.Preview) };
        }
        catch (UnauthorizedAccessException ex)
        {
            return new ToolInvocationResult
            {
                Ok = false,
                ErrorCode = "workspace_boundary_violation",
                ErrorMessage = ex.Message,
            };
        }
        catch (Exception ex) when (ex is ArgumentException or DirectoryNotFoundException or FileNotFoundException or KeyNotFoundException)
        {
            return new ToolInvocationResult
            {
                Ok = false,
                ErrorCode = ex is KeyNotFoundException ? "pty_not_found" : "invalid_arguments",
                ErrorMessage = ex.Message,
            };
        }
    }

    public static string TruncatePreview(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var lines = text.Split('\n');
        var truncated = false;
        if (lines.Length > MaxToolOutputPreviewLines)
        {
            lines = lines[..MaxToolOutputPreviewLines];
            truncated = true;
        }

        var joined = string.Join('\n', lines);
        if (joined.Length > MaxToolOutputPreviewLen)
        {
            joined = joined[..MaxToolOutputPreviewLen];
            truncated = true;
        }

        return truncated ? joined + "\n... [truncated]" : joined;
    }

    public static SandboxedToolHost CreateDefault(ICommandRunner? commandRunner = null)
    {
        var runner = commandRunner ?? new ProcessCommandRunner();
        var host = new SandboxedToolHost();
        host.RegisterTool(new FileReadTool());
        host.RegisterTool(new FileWriteTool());
        host.RegisterTool(new FileEditTool());
        host.RegisterTool(new FileListTool());
        host.RegisterTool(new TextSearchTool());
        host.RegisterTool(new ShellExecTool(runner));
        host.RegisterTool(new GitStatusTool(runner));
        host.RegisterTool(new GitDiffTool(runner));
        host.RegisterTool(new PtyStartTool(host.PtySessions));
        host.RegisterTool(new PtyWriteTool(host.PtySessions));
        host.RegisterTool(new PtyReadTool(host.PtySessions));
        host.RegisterTool(new PtyResizeTool(host.PtySessions));
        host.RegisterTool(new PtyKillTool(host.PtySessions));
        return host;
    }
}
