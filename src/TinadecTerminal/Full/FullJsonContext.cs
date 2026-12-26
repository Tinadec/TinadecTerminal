#if TINADEC_FULL_PROFILE
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TinadecTerminal.Full;

public sealed record OfficeDiscoveryManifest
{
    [JsonPropertyName("schema")]
    public string? Schema { get; init; }

    [JsonPropertyName("product")]
    public string? Product { get; init; }

    [JsonPropertyName("version")]
    public string? Version { get; init; }

    [JsonPropertyName("core_default_url")]
    public string? CoreDefaultUrl { get; init; }

    [JsonPropertyName("core_executable")]
    public string? CoreExecutable { get; init; }

    [JsonPropertyName("user_root")]
    public string? UserRoot { get; init; }
}

internal sealed record CoreHealthResponseDto
{
    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonPropertyName("status")]
    public string? Status { get; init; }

    [JsonPropertyName("version")]
    public string? Version { get; init; }
}

internal sealed record CoreCreateProjectRequestDto
{
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("path")]
    public required string Path { get; init; }
}

internal sealed record CoreProjectDto
{
    [JsonPropertyName("id")]
    public string? Id { get; init; }

    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonPropertyName("path")]
    public string? Path { get; init; }
}

internal sealed record CoreAgentModeSummaryDto
{
    [JsonPropertyName("id")]
    public string? Id { get; init; }

    [JsonPropertyName("slug")]
    public string? Slug { get; init; }

    [JsonPropertyName("display_name")]
    public string? DisplayName { get; init; }

    [JsonPropertyName("status")]
    public string? Status { get; init; }

    [JsonPropertyName("latest_published_mode_version_id")]
    public string? LatestPublishedModeVersionId { get; init; }

    [JsonPropertyName("archived_at")]
    public string? ArchivedAt { get; init; }

    [JsonPropertyName("pack_disabled")]
    public bool PackDisabled { get; init; }

    [JsonPropertyName("orchestration_tier")]
    public string? OrchestrationTier { get; init; }

    internal bool IsPublished => !PackDisabled && ArchivedAt is null
        && (Status is null || string.Equals(Status, "published", StringComparison.OrdinalIgnoreCase))
        && !string.IsNullOrWhiteSpace(Slug) && !string.IsNullOrWhiteSpace(LatestPublishedModeVersionId);
}

internal sealed record CoreCreateSessionRequestDto
{
    [JsonPropertyName("project_id")]
    public string? ProjectId { get; init; }

    [JsonPropertyName("title")]
    public string? Title { get; init; }

    [JsonPropertyName("mode_version_id")]
    public string? ModeVersionId { get; init; }

    [JsonPropertyName("origin")]
    public string? Origin { get; init; }
}

public sealed record CoreSessionSummaryDto
{
    [JsonPropertyName("id")]
    public string Id { get; init; } = string.Empty;

    [JsonPropertyName("project_id")]
    public string? ProjectId { get; init; }

    [JsonPropertyName("title")]
    public string? Title { get; init; }

    [JsonPropertyName("lifecycle_status")]
    public string? LifecycleStatus { get; init; }

    [JsonPropertyName("updated_at")]
    public string? UpdatedAt { get; init; }
}

public sealed record CoreMessageSummaryDto
{
    [JsonPropertyName("id")]
    public string? Id { get; init; }

    [JsonPropertyName("role")]
    public string Role { get; init; } = "assistant";

    [JsonPropertyName("content")]
    public string Content { get; init; } = string.Empty;

    [JsonPropertyName("created_at")]
    public string? CreatedAt { get; init; }
}

internal sealed record CoreCreateInteractionRequestDto
{
    [JsonPropertyName("content")]
    public required string Content { get; init; }

    [JsonPropertyName("dispatch_mode")]
    public string DispatchMode { get; init; } = "queued";

    [JsonPropertyName("client_request_id")]
    public string? ClientRequestId { get; init; }

    [JsonPropertyName("permission_mode")]
    public string? PermissionMode { get; init; }

    [JsonPropertyName("mode_version_id")]
    public string? ModeVersionId { get; init; }
}

internal sealed record CoreInteractionCreatedDto
{
    [JsonPropertyName("interaction_id")]
    public string? InteractionId { get; init; }

    [JsonPropertyName("turn_id")]
    public string? TurnId { get; init; }

    [JsonPropertyName("run_id")]
    public string? RunId { get; init; }

    [JsonPropertyName("status")]
    public string? Status { get; init; }
}

internal sealed record CoreIngressStatusDto
{
    [JsonPropertyName("found")]
    public bool Found { get; init; }

    [JsonPropertyName("stage")]
    public string? Stage { get; init; }

    [JsonPropertyName("session_id")]
    public string? SessionId { get; init; }

    [JsonPropertyName("client_request_id")]
    public string? ClientRequestId { get; init; }

    [JsonPropertyName("run_id")]
    public string? RunId { get; init; }
}

internal sealed record CoreRunStreamChunkDto
{
    [JsonPropertyName("kind")]
    public string? Kind { get; init; }

    [JsonPropertyName("seq")]
    public long? Seq { get; init; }

    [JsonPropertyName("delta")]
    public string? Delta { get; init; }

    [JsonPropertyName("finish_reason")]
    public string? FinishReason { get; init; }

    [JsonPropertyName("safe_error_message")]
    public string? SafeErrorMessage { get; init; }

    [JsonPropertyName("error_category")]
    public string? ErrorCategory { get; init; }

    [JsonPropertyName("approval_id")]
    public string? ApprovalId { get; init; }

    [JsonPropertyName("session_id")]
    public string? SessionId { get; init; }

    [JsonPropertyName("run_id")]
    public string? RunId { get; init; }

    [JsonPropertyName("title")]
    public string? Title { get; init; }

    [JsonPropertyName("summary")]
    public string? Summary { get; init; }
}

internal sealed record CoreRunControlRequestDto
{
    [JsonPropertyName("action")]
    public required string Action { get; init; } // cancel | pause | resume | steer

    [JsonPropertyName("reason")]
    public string? Reason { get; init; }

    [JsonPropertyName("guidance")]
    public string? Guidance { get; init; }
}

public sealed record CoreApprovalItemDto
{
    [JsonPropertyName("id")]
    public string Id { get; init; } = string.Empty;

    [JsonPropertyName("status")]
    public string? Status { get; init; }

    [JsonPropertyName("tool_id")]
    public string? ToolName { get; init; }

    [JsonPropertyName("arguments")]
    public string? Arguments { get; init; }

    [JsonPropertyName("summary")]
    public string? Summary { get; init; }

    [JsonPropertyName("session_id")]
    public string? SessionId { get; init; }

    [JsonPropertyName("run_id")]
    public string? RunId { get; init; }
}

internal sealed record CoreApprovalDecisionRequestDto
{
    [JsonPropertyName("decision")]
    public required string Decision { get; init; } // approved | rejected

    [JsonPropertyName("reason")]
    public string? Comment { get; init; }
}

[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ProviderProxyChatRequest))]
[JsonSerializable(typeof(ProviderProxyDeltaFrame))]
[JsonSerializable(typeof(OfficeDiscoveryManifest))]
[JsonSerializable(typeof(CoreHealthResponseDto))]
[JsonSerializable(typeof(CoreCreateProjectRequestDto))]
[JsonSerializable(typeof(CoreProjectDto))]
[JsonSerializable(typeof(List<CoreProjectDto>))]
[JsonSerializable(typeof(CoreAgentModeSummaryDto))]
[JsonSerializable(typeof(List<CoreAgentModeSummaryDto>))]
[JsonSerializable(typeof(CoreCreateSessionRequestDto))]
[JsonSerializable(typeof(CoreSessionSummaryDto))]
[JsonSerializable(typeof(List<CoreSessionSummaryDto>))]
[JsonSerializable(typeof(CoreMessageSummaryDto))]
[JsonSerializable(typeof(List<CoreMessageSummaryDto>))]
[JsonSerializable(typeof(CoreCreateInteractionRequestDto))]
[JsonSerializable(typeof(CoreInteractionCreatedDto))]
[JsonSerializable(typeof(CoreIngressStatusDto))]
[JsonSerializable(typeof(CoreRunStreamChunkDto))]
[JsonSerializable(typeof(CoreRunControlRequestDto))]
[JsonSerializable(typeof(CoreApprovalItemDto))]
[JsonSerializable(typeof(List<CoreApprovalItemDto>))]
[JsonSerializable(typeof(CoreApprovalDecisionRequestDto))]
internal sealed partial class FullJsonContext : JsonSerializerContext;
#endif
