using System.Text.Json;
using System.Text.Json.Serialization;
using TinadecTerminal.Security;

namespace TinadecTerminal.Tools;

public sealed record ToolDescriptor
{
    [JsonPropertyName("tool_id")]
    public required string ToolId { get; init; }

    [JsonPropertyName("description")]
    public required string Description { get; init; }

    [JsonPropertyName("risk_level")]
    public required string RiskLevel { get; init; } // read | write | build_or_test | high_risk_shell
}

public sealed record ToolInvocationResult
{
    public required bool Ok { get; init; }
    public string Preview { get; init; } = string.Empty;
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
}

public interface ISandboxedTool
{
    string ToolId { get; }
    string Description { get; }
    OperationRiskLevel RiskLevel { get; }

    Task<ToolInvocationResult> ExecuteAsync(
        WorkspaceBoundary boundary,
        JsonElement args,
        CancellationToken cancellationToken = default);
}
