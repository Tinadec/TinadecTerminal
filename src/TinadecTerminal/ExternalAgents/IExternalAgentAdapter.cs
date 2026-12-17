using System.Text.Json.Serialization;

namespace TinadecTerminal.ExternalAgents;

public sealed record ExternalAgentDescriptor
{
    [JsonPropertyName("agent_id")]
    public required string AgentId { get; init; }

    [JsonPropertyName("adapter_kind")]
    public required string AdapterKind { get; init; } // "acp" | "cli_stdio"

    [JsonPropertyName("display_name")]
    public required string DisplayName { get; init; }

    [JsonPropertyName("version")]
    public string Version { get; init; } = string.Empty;

    [JsonPropertyName("capabilities")]
    public IReadOnlyList<string> Capabilities { get; init; } = [];

    [JsonPropertyName("available")]
    public bool Available { get; init; }
}

public sealed record ExternalAgentRunRequest
{
    public required string DispatchId { get; init; }
    public required string Prompt { get; init; }
    public required string WorkingDirectory { get; init; }
    public string? PermissionMode { get; init; }
    public string? SessionRef { get; init; }
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(10);
}

public sealed record ExternalAgentRunResult
{
    public required bool Ok { get; init; }
    public string Summary { get; init; } = string.Empty;
    public string? SessionRef { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
}

/// <summary>
/// Plugin-ready external Agent CLI adapter interface (compile-time registered; no dynamic plugin loader).
/// Implemented by AcpStdioAdapter and CliProcessAdapter (Claude Code / Codex / OpenCode / Gemini).
/// </summary>
public interface IExternalAgentAdapter
{
    string AgentId { get; }
    string AdapterKind { get; } // "acp" | "cli_stdio"
    string DisplayName { get; }
    IReadOnlyList<string> Capabilities { get; }

    Task<ExternalAgentDescriptor> ProbeAsync(CancellationToken cancellationToken = default);

    Task<ExternalAgentRunResult> ExecuteAsync(
        ExternalAgentRunRequest request,
        Func<string, ValueTask> onDelta,
        CancellationToken cancellationToken = default);
}
