#if TINADEC_FULL_PROFILE
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TinadecTerminal.Full;

// ============================================================
// Local TinadecCore.Api Discovery & DmaEA Bridge DTOs
// ============================================================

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

internal sealed record CoreSessionDto
{
    [JsonPropertyName("id")]
    public string? Id { get; init; }

    [JsonPropertyName("project_id")]
    public string? ProjectId { get; init; }

    [JsonPropertyName("title")]
    public string? Title { get; init; }
}

internal sealed record CoreCreateInteractionRequestDto
{
    [JsonPropertyName("content")]
    public required string Content { get; init; }

    [JsonPropertyName("dispatch_mode")]
    public string DispatchMode { get; init; } = "queued";

    [JsonPropertyName("client_request_id")]
    public string? ClientRequestId { get; init; }

    [JsonPropertyName("mode_version_id")]
    public string? ModeVersionId { get; init; }
}

internal sealed record CoreInteractionCreatedDto
{
    [JsonPropertyName("interaction_id")]
    public string? InteractionId { get; init; }

    [JsonPropertyName("session_id")]
    public string? SessionId { get; init; }

    [JsonPropertyName("run_id")]
    public string? RunId { get; init; }

    [JsonPropertyName("turn_id")]
    public string? TurnId { get; init; }

    [JsonPropertyName("status")]
    public string? Status { get; init; }
}

internal sealed record CoreRunStreamChunkDto
{
    [JsonPropertyName("run_id")]
    public string? RunId { get; init; }

    [JsonPropertyName("turn_id")]
    public string? TurnId { get; init; }

    [JsonPropertyName("seq")]
    public long? Seq { get; init; }

    [JsonPropertyName("kind")]
    public string? Kind { get; init; }

    [JsonPropertyName("delta")]
    public string? Delta { get; init; }

    [JsonPropertyName("finish_reason")]
    public string? FinishReason { get; init; }

    [JsonPropertyName("error_category")]
    public string? ErrorCategory { get; init; }

    [JsonPropertyName("safe_error_message")]
    public string? SafeErrorMessage { get; init; }
}

// ============================================================
// OpenAI-Compatible Chat Completions + Tool Calling DTOs
// ============================================================

internal sealed record OpenAiChatRequestDto
{
    [JsonPropertyName("model")]
    public required string Model { get; init; }

    [JsonPropertyName("messages")]
    public required List<OpenAiChatMessageDto> Messages { get; init; }

    [JsonPropertyName("tools")]
    public List<OpenAiToolDefinitionDto>? Tools { get; init; }

    [JsonPropertyName("tool_choice")]
    public string? ToolChoice { get; init; }

    [JsonPropertyName("stream")]
    public bool Stream { get; init; }
}

internal sealed record OpenAiChatMessageDto
{
    [JsonPropertyName("role")]
    public required string Role { get; init; }

    [JsonPropertyName("content")]
    public string? Content { get; init; }

    [JsonPropertyName("tool_call_id")]
    public string? ToolCallId { get; init; }

    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonPropertyName("tool_calls")]
    public List<OpenAiToolCallDto>? ToolCalls { get; init; }
}

internal sealed record OpenAiToolCallDto
{
    [JsonPropertyName("id")]
    public string? Id { get; init; }

    [JsonPropertyName("type")]
    public string Type { get; init; } = "function";

    [JsonPropertyName("function")]
    public OpenAiToolCallFunctionDto? Function { get; init; }
}

internal sealed record OpenAiToolCallFunctionDto
{
    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonPropertyName("arguments")]
    public string? Arguments { get; init; }
}

internal sealed record OpenAiToolDefinitionDto
{
    [JsonPropertyName("type")]
    public string Type { get; init; } = "function";

    [JsonPropertyName("function")]
    public required OpenAiToolFunctionDefDto Function { get; init; }
}

internal sealed record OpenAiToolFunctionDefDto
{
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("description")]
    public required string Description { get; init; }

    [JsonPropertyName("parameters")]
    public required JsonSchemaObjectDto Parameters { get; init; }
}

internal sealed record JsonSchemaObjectDto
{
    [JsonPropertyName("type")]
    public string Type { get; init; } = "object";

    [JsonPropertyName("properties")]
    public required Dictionary<string, JsonSchemaPropertyDto> Properties { get; init; }

    [JsonPropertyName("required")]
    public List<string>? Required { get; init; }
}

internal sealed record JsonSchemaPropertyDto
{
    [JsonPropertyName("type")]
    public required string Type { get; init; }

    [JsonPropertyName("description")]
    public string? Description { get; init; }

    [JsonPropertyName("items")]
    public JsonSchemaItemsDto? Items { get; init; }
}

internal sealed record JsonSchemaItemsDto
{
    [JsonPropertyName("type")]
    public required string Type { get; init; }
}

internal sealed record OpenAiChatResponseDto
{
    [JsonPropertyName("id")]
    public string? Id { get; init; }

    [JsonPropertyName("model")]
    public string? Model { get; init; }

    [JsonPropertyName("choices")]
    public List<OpenAiChoiceDto>? Choices { get; init; }

    [JsonPropertyName("error")]
    public OpenAiErrorDto? Error { get; init; }
}

internal sealed record OpenAiChoiceDto
{
    [JsonPropertyName("index")]
    public int Index { get; init; }

    [JsonPropertyName("message")]
    public OpenAiChatMessageDto? Message { get; init; }

    [JsonPropertyName("finish_reason")]
    public string? FinishReason { get; init; }
}

internal sealed record OpenAiErrorDto
{
    [JsonPropertyName("message")]
    public string? Message { get; init; }

    [JsonPropertyName("type")]
    public string? Type { get; init; }

    [JsonPropertyName("code")]
    public string? Code { get; init; }
}

// ============================================================
// Anthropic Messages API + Tool Use DTOs
// ============================================================

internal sealed record AnthropicMessagesRequestDto
{
    [JsonPropertyName("model")]
    public required string Model { get; init; }

    [JsonPropertyName("max_tokens")]
    public int MaxTokens { get; init; } = 2048;

    [JsonPropertyName("system")]
    public string? System { get; init; }

    [JsonPropertyName("messages")]
    public required List<AnthropicMessageDto> Messages { get; init; }

    [JsonPropertyName("tools")]
    public List<AnthropicToolDefinitionDto>? Tools { get; init; }
}

internal sealed record AnthropicMessageDto
{
    [JsonPropertyName("role")]
    public required string Role { get; init; }

    [JsonPropertyName("content")]
    public required List<AnthropicContentBlockDto> Content { get; init; }
}

internal sealed record AnthropicContentBlockDto
{
    [JsonPropertyName("type")]
    public required string Type { get; init; }

    [JsonPropertyName("text")]
    public string? Text { get; init; }

    [JsonPropertyName("id")]
    public string? Id { get; init; }

    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonPropertyName("input")]
    public JsonElement? Input { get; init; }

    [JsonPropertyName("tool_use_id")]
    public string? ToolUseId { get; init; }

    [JsonPropertyName("content")]
    public string? Content { get; init; }

    [JsonPropertyName("is_error")]
    public bool? IsError { get; init; }
}

internal sealed record AnthropicToolDefinitionDto
{
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("description")]
    public required string Description { get; init; }

    [JsonPropertyName("input_schema")]
    public required JsonSchemaObjectDto InputSchema { get; init; }
}

internal sealed record AnthropicMessagesResponseDto
{
    [JsonPropertyName("id")]
    public string? Id { get; init; }

    [JsonPropertyName("model")]
    public string? Model { get; init; }

    [JsonPropertyName("stop_reason")]
    public string? StopReason { get; init; }

    [JsonPropertyName("content")]
    public List<AnthropicContentBlockDto>? Content { get; init; }

    [JsonPropertyName("error")]
    public AnthropicErrorDto? Error { get; init; }
}

internal sealed record AnthropicErrorDto
{
    [JsonPropertyName("type")]
    public string? Type { get; init; }

    [JsonPropertyName("message")]
    public string? Message { get; init; }
}

// ============================================================
// AOT-Safe SandboxedToolHost Argument DTOs
// ============================================================

internal sealed record FileReadArgsDto
{
    [JsonPropertyName("path")]
    public required string Path { get; init; }

    [JsonPropertyName("start_line")]
    public int? StartLine { get; init; }

    [JsonPropertyName("max_lines")]
    public int? MaxLines { get; init; }
}

internal sealed record FileWriteArgsDto
{
    [JsonPropertyName("path")]
    public required string Path { get; init; }

    [JsonPropertyName("content")]
    public required string Content { get; init; }
}

internal sealed record FileListArgsDto
{
    [JsonPropertyName("path")]
    public string? Path { get; init; }
}

internal sealed record TextSearchArgsDto
{
    [JsonPropertyName("query")]
    public required string Query { get; init; }

    [JsonPropertyName("path")]
    public string? Path { get; init; }

    [JsonPropertyName("max_results")]
    public int? MaxResults { get; init; }
}

internal sealed record ShellExecArgsDto
{
    [JsonPropertyName("executable")]
    public required string Executable { get; init; }

    [JsonPropertyName("arguments")]
    public List<string>? Arguments { get; init; }

    [JsonPropertyName("working_directory")]
    public string? WorkingDirectory { get; init; }

    [JsonPropertyName("timeout_ms")]
    public int? TimeoutMs { get; init; }
}

internal sealed record GitStatusArgsDto
{
    [JsonPropertyName("working_directory")]
    public string? WorkingDirectory { get; init; }
}

internal sealed record GitDiffArgsDto
{
    [JsonPropertyName("working_directory")]
    public string? WorkingDirectory { get; init; }

    [JsonPropertyName("staged")]
    public bool Staged { get; init; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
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
[JsonSerializable(typeof(CoreSessionDto))]
[JsonSerializable(typeof(CoreCreateInteractionRequestDto))]
[JsonSerializable(typeof(CoreInteractionCreatedDto))]
[JsonSerializable(typeof(CoreRunStreamChunkDto))]
[JsonSerializable(typeof(OpenAiChatRequestDto))]
[JsonSerializable(typeof(OpenAiChatResponseDto))]
[JsonSerializable(typeof(AnthropicMessagesRequestDto))]
[JsonSerializable(typeof(AnthropicMessagesResponseDto))]
[JsonSerializable(typeof(FileReadArgsDto))]
[JsonSerializable(typeof(FileWriteArgsDto))]
[JsonSerializable(typeof(FileListArgsDto))]
[JsonSerializable(typeof(TextSearchArgsDto))]
[JsonSerializable(typeof(ShellExecArgsDto))]
[JsonSerializable(typeof(GitStatusArgsDto))]
[JsonSerializable(typeof(GitDiffArgsDto))]
internal sealed partial class FullJsonContext : JsonSerializerContext;
#endif
