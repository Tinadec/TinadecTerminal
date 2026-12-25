using System.Text.Json;
using System.Text.Json.Serialization;
using TinadecTerminal.Probe;

namespace TinadecTerminal.Bus;

public static class BusFrameTypes
{
    public const string Ping = "ping";
    public const string Pong = "pong";
    public const string NodeHello = "node.hello";
    public const string NodeWelcome = "node.welcome";
    public const string NodePaused = "node.paused";
    public const string NodeRevoked = "node.revoked";
    public const string NodeUnbind = "node.unbind";
    public const string NodeManifestSync = "node.manifest_sync";
    public const string SessionDispatch = "session.dispatch";
    public const string SessionSteer = "session.steer";
    public const string SessionCancel = "session.cancel";
    public const string SessionArchive = "session.archive";
    public const string SessionDelta = "session.delta";
    public const string SessionProgress = "session.progress";
    public const string SessionArtifact = "session.artifact";
    public const string SessionComplete = "session.complete";
    public const string SessionError = "session.error";
    public const string InteractionGateRequested = "interaction.gate_requested";
    public const string InteractionGateDecided = "interaction.gate_decided";
    public const string InteractionGateResult = "interaction.gate_result";
    public const string ToolRemoteInvoke = "tool.remote_invoke";
    public const string ToolRemoteResult = "tool.remote_result";
    public const string P2pOffer = "p2p.offer";
    public const string P2pAnswer = "p2p.answer";
    public const string P2pIce = "p2p.ice";
}

/// <summary>
/// WireEnvelope matching TinadecDenv/services/server/internal/officebridge/types.go.
/// </summary>
public sealed record WireEnvelope
{
    [JsonPropertyName("type")]
    public required string Type { get; init; }

    [JsonPropertyName("id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Id { get; init; }

    [JsonPropertyName("ts")]
    public long Ts { get; init; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    [JsonPropertyName("payload")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public JsonElement Payload { get; init; }
}

/// <summary>
/// node.hello payload matching officebridge.NodeHelloPayload. The bearer token stays on the
/// WebSocket Authorization header; it is not a hello field.
/// </summary>
public sealed record NodeHelloPayload
{
    [JsonPropertyName("node_id")]
    public required string NodeId { get; init; }

    [JsonPropertyName("node_name")]
    public required string NodeName { get; init; }

    [JsonPropertyName("host_label")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? HostLabel { get; init; }

    [JsonPropertyName("version")]
    public string Version { get; init; } = "0.1.0";

    [JsonPropertyName("protocol_version")]
    public int ProtocolVersion { get; init; } = 4;

    [JsonPropertyName("node_kind")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NodeKind { get; init; }

    [JsonPropertyName("os")]
    public string Os { get; init; } = EnvironmentProber.DetectNormalizedOs();

    [JsonPropertyName("arch")]
    public string Arch { get; init; } = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();

    [JsonPropertyName("capabilities")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Capabilities { get; init; }
}

public sealed record NodeProbeDto
{
    [JsonPropertyName("os")]
    public required string Os { get; init; }

    [JsonPropertyName("arch")]
    public required string Arch { get; init; }

    [JsonPropertyName("cpu_cores")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? CpuCores { get; init; }

    [JsonPropertyName("memory_mb")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? MemoryMb { get; init; }

    [JsonPropertyName("gpu_names")]
    public IReadOnlyList<string> GpuNames { get; init; } = [];

    [JsonPropertyName("toolchains")]
    public IReadOnlyList<string> Toolchains { get; init; } = [];

    [JsonPropertyName("hostname")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Hostname { get; init; }
}

public sealed record NodeWorkspaceManifestDto
{
    [JsonPropertyName("node_id")]
    public string NodeId { get; init; } = string.Empty;

    [JsonPropertyName("project_id")]
    public required string ProjectId { get; init; }

    [JsonPropertyName("space_id")]
    public string SpaceId { get; init; } = string.Empty;

    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("root_summary")]
    public string RootSummary { get; init; } = string.Empty;

    [JsonPropertyName("sync_enabled")]
    public bool SyncEnabled { get; init; } = true;

    [JsonPropertyName("updated_at")]
    public long UpdatedAt { get; init; }
}

public sealed record NodeModeManifestDto
{
    [JsonPropertyName("node_id")]
    public string NodeId { get; init; } = string.Empty;

    [JsonPropertyName("mode_version_id")]
    public required string ModeVersionId { get; init; }

    [JsonPropertyName("space_id")]
    public string SpaceId { get; init; } = string.Empty;

    [JsonPropertyName("slug")]
    public required string Slug { get; init; }

    [JsonPropertyName("display_name")]
    public required string DisplayName { get; init; }

    [JsonPropertyName("runtime_policy")]
    public string RuntimePolicy { get; init; } = string.Empty;

    [JsonPropertyName("capabilities")]
    public IReadOnlyList<string> Capabilities { get; init; } = [];

    [JsonPropertyName("updated_at")]
    public long UpdatedAt { get; init; }
}

public sealed record NodeExternalAgentManifestDto
{
    [JsonPropertyName("node_id")]
    public string NodeId { get; init; } = string.Empty;

    [JsonPropertyName("agent_id")]
    public required string AgentId { get; init; }

    [JsonPropertyName("space_id")]
    public string SpaceId { get; init; } = string.Empty;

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

    [JsonPropertyName("updated_at")]
    public long UpdatedAt { get; init; }
}

public sealed record NodeCompanionManifestDto
{
    [JsonPropertyName("companion_id")]
    public required string CompanionId { get; init; }

    [JsonPropertyName("node_id")]
    public string NodeId { get; init; } = string.Empty;

    [JsonPropertyName("space_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SpaceId { get; init; }

    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("avatar")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Avatar { get; init; }

    [JsonPropertyName("role_summary")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RoleSummary { get; init; }

    [JsonPropertyName("capabilities")]
    public IReadOnlyList<string> Capabilities { get; init; } = [];

    [JsonPropertyName("online")]
    public bool Online { get; init; } = true;

    [JsonPropertyName("paused")]
    public bool Paused { get; init; }

    [JsonPropertyName("recruitment_mode")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RecruitmentMode { get; init; }

    [JsonPropertyName("sync_enabled")]
    public bool SyncEnabled { get; init; } = true;

    [JsonPropertyName("updated_at")]
    public long UpdatedAt { get; init; }
}

/// <summary>
/// Contract 02 §三: node.manifest_sync (wire parity with TinadecDenv/services/server/internal/protocol/gen_types.go).
/// </summary>
public sealed record NodeManifestSyncPayload
{
    [JsonPropertyName("node_id")]
    public required string NodeId { get; init; }

    [JsonPropertyName("space_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SpaceId { get; init; }

    [JsonPropertyName("full")]
    public bool Full { get; init; } = true;

    [JsonPropertyName("ring")]
    public required string Ring { get; init; } // hand | brain | office

    [JsonPropertyName("probe")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public NodeProbeDto? Probe { get; init; }

    [JsonPropertyName("tools_hand")]
    public IReadOnlyList<string> ToolsHand { get; init; } = [];

    [JsonPropertyName("workspaces")]
    public IReadOnlyList<NodeWorkspaceManifestDto> Workspaces { get; init; } = [];

    [JsonPropertyName("modes")]
    public IReadOnlyList<NodeModeManifestDto> Modes { get; init; } = [];

    [JsonPropertyName("external_agents")]
    public IReadOnlyList<NodeExternalAgentManifestDto> ExternalAgents { get; init; } = [];

    [JsonPropertyName("companions")]
    public IReadOnlyList<NodeCompanionManifestDto> Companions { get; init; } = [];

    [JsonPropertyName("provider_proxy")]
    public bool ProviderProxy { get; init; }
}

/// <summary>
/// Attachment object on session.dispatch. Denv sends objects, not bare strings.
/// </summary>
public sealed record SessionDispatchAttachmentDto
{
    [JsonPropertyName("attachment_id")]
    public string AttachmentId { get; init; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    [JsonPropertyName("mime_type")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MimeType { get; init; }

    [JsonPropertyName("uri")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Uri { get; init; }

    [JsonPropertyName("size_bytes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? SizeBytes { get; init; }
}

/// <summary>
/// Contract 02 §三: session.dispatch. caller_role is not on the Denv wire; an absent value
/// must not be treated as guest. An explicit guest value is still rejected.
/// </summary>
public sealed record SessionDispatchPayload
{
    [JsonPropertyName("dispatch_id")]
    public required string DispatchId { get; init; }

    [JsonPropertyName("binding_key")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BindingKey { get; init; }

    [JsonPropertyName("thread_id")]
    public string ThreadId { get; init; } = string.Empty;

    [JsonPropertyName("conversation_id")]
    public string ConversationId { get; init; } = string.Empty;

    [JsonPropertyName("project_id")]
    public string ProjectId { get; init; } = string.Empty;

    [JsonPropertyName("executor_kind")]
    public string ExecutorKind { get; init; } = "tinadec_mode"; // tinadec_mode | external_cli

    [JsonPropertyName("mode_version_id")]
    public string? ModeVersionId { get; init; }

    [JsonPropertyName("mode_slug")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ModeSlug { get; init; }

    [JsonPropertyName("external_agent_id")]
    public string? ExternalAgentId { get; init; }

    [JsonPropertyName("office_session_id")]
    public string? OfficeSessionId { get; init; }

    [JsonPropertyName("actor_companion_id")]
    public string? ActorCompanionId { get; init; }

    [JsonPropertyName("permission_mode")]
    public string PermissionMode { get; init; } = "auto-approve";

    [JsonPropertyName("caller_role")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CallerRole { get; init; }

    [JsonPropertyName("text")]
    public string Text { get; init; } = string.Empty;

    [JsonPropertyName("attachments")]
    public IReadOnlyList<SessionDispatchAttachmentDto> Attachments { get; init; } = [];
}

public sealed record SessionSteerPayload
{
    [JsonPropertyName("dispatch_id")]
    public required string DispatchId { get; init; }

    [JsonPropertyName("thread_id")]
    public string ThreadId { get; init; } = string.Empty;

    [JsonPropertyName("office_session_id")]
    public string? OfficeSessionId { get; init; }

    [JsonPropertyName("guidance")]
    public string Guidance { get; init; } = string.Empty;
}

public sealed record SessionCancelPayload
{
    [JsonPropertyName("dispatch_id")]
    public required string DispatchId { get; init; }

    [JsonPropertyName("thread_id")]
    public string ThreadId { get; init; } = string.Empty;

    [JsonPropertyName("office_session_id")]
    public string? OfficeSessionId { get; init; }

    [JsonPropertyName("reason")]
    public string? Reason { get; init; }
}

public sealed record SessionArchivePayload
{
    [JsonPropertyName("thread_id")]
    public required string ThreadId { get; init; }

    [JsonPropertyName("office_session_id")]
    public string? OfficeSessionId { get; init; }

    [JsonPropertyName("archived")]
    public bool Archived { get; init; }
}

public sealed record SessionDeltaPayload
{
    [JsonPropertyName("dispatch_id")]
    public required string DispatchId { get; init; }

    [JsonPropertyName("thread_id")]
    public string ThreadId { get; init; } = string.Empty;

    [JsonPropertyName("office_session_id")]
    public string OfficeSessionId { get; init; } = string.Empty;

    [JsonPropertyName("run_id")]
    public string RunId { get; init; } = string.Empty;

    [JsonPropertyName("delta")]
    public required string Delta { get; init; }

    [JsonPropertyName("seq")]
    public long Seq { get; init; }
}

public sealed record SessionProgressPayload
{
    [JsonPropertyName("dispatch_id")]
    public required string DispatchId { get; init; }

    [JsonPropertyName("thread_id")]
    public string ThreadId { get; init; } = string.Empty;

    [JsonPropertyName("kind")]
    public required string Kind { get; init; } // task_graph | worker_assigned | plan_updated

    [JsonPropertyName("payload")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public JsonElement Payload { get; init; }
}

public sealed record SessionArtifactPayload
{
    [JsonPropertyName("dispatch_id")]
    public required string DispatchId { get; init; }

    [JsonPropertyName("thread_id")]
    public string ThreadId { get; init; } = string.Empty;

    [JsonPropertyName("artifact_id")]
    public required string ArtifactId { get; init; }

    [JsonPropertyName("kind")]
    public required string Kind { get; init; } // diff | file | image | pr | canvas_ref

    [JsonPropertyName("title")]
    public required string Title { get; init; }

    [JsonPropertyName("uri_or_blob_id")]
    public string UriOrBlobId { get; init; } = string.Empty;
}

public sealed record SessionArtifactRefDto
{
    [JsonPropertyName("artifact_id")]
    public required string ArtifactId { get; init; }

    [JsonPropertyName("kind")]
    public required string Kind { get; init; } // diff | file | image | pr | canvas_ref

    [JsonPropertyName("title")]
    public required string Title { get; init; }

    [JsonPropertyName("uri_or_blob_id")]
    public string UriOrBlobId { get; init; } = string.Empty;
}

public sealed record SessionCompletePayload
{
    [JsonPropertyName("dispatch_id")]
    public required string DispatchId { get; init; }

    [JsonPropertyName("thread_id")]
    public string ThreadId { get; init; } = string.Empty;

    [JsonPropertyName("office_session_id")]
    public string OfficeSessionId { get; init; } = string.Empty;

    [JsonPropertyName("summary")]
    public string Summary { get; init; } = string.Empty;

    [JsonPropertyName("artifacts")]
    public IReadOnlyList<SessionArtifactPayload> Artifacts { get; init; } = [];

    [JsonPropertyName("session_ref")]
    public string? SessionRef { get; init; }
}

public sealed record SessionErrorPayload
{
    [JsonPropertyName("dispatch_id")]
    public required string DispatchId { get; init; }

    [JsonPropertyName("thread_id")]
    public string ThreadId { get; init; } = string.Empty;

    [JsonPropertyName("office_session_id")]
    public string OfficeSessionId { get; init; } = string.Empty;

    [JsonPropertyName("code")]
    public required string Code { get; init; }

    [JsonPropertyName("message")]
    public required string Message { get; init; }
}

public sealed record ToolRemoteInvokePayload
{
    [JsonPropertyName("call_id")]
    public required string CallId { get; init; }

    [JsonPropertyName("lease_token")]
    public required string LeaseToken { get; init; }

    [JsonPropertyName("target_workspace_id")]
    public required string TargetWorkspaceId { get; init; }

    [JsonPropertyName("tool_id")]
    public required string ToolId { get; init; }

    [JsonPropertyName("caller_role")]
    public string CallerRole { get; init; } = "owner";

    [JsonPropertyName("args")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public JsonElement Args { get; init; }
}

public sealed record ToolRemoteResultPayload
{
    [JsonPropertyName("call_id")]
    public required string CallId { get; init; }

    [JsonPropertyName("ok")]
    public required bool Ok { get; init; }

    [JsonPropertyName("preview")]
    public string Preview { get; init; } = string.Empty;

    [JsonPropertyName("error_code")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ErrorCode { get; init; }

    [JsonPropertyName("error_message")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ErrorMessage { get; init; }
}

public sealed record InteractionGateRequestedPayload
{
    [JsonPropertyName("gate_id")]
    public required string GateId { get; init; }

    [JsonPropertyName("space_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SpaceId { get; init; }

    [JsonPropertyName("conversation_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ConversationId { get; init; }

    [JsonPropertyName("thread_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ThreadId { get; init; }

    [JsonPropertyName("dispatch_id")]
    public required string DispatchId { get; init; }

    [JsonPropertyName("office_session_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OfficeSessionId { get; init; }

    [JsonPropertyName("gate_kind")]
    public required string GateKind { get; init; } // tool_approval | diff_approval | plan_confirm | spec_confirm | supervision_review | browser_handoff | agent_question

    [JsonPropertyName("title")]
    public required string Title { get; init; }

    [JsonPropertyName("summary")]
    public string Summary { get; init; } = string.Empty;

    [JsonPropertyName("nonce")]
    public required string Nonce { get; init; }

    [JsonPropertyName("expires_at")]
    public long ExpiresAtUnixMs { get; init; }

    [JsonPropertyName("payload")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public JsonElement Payload { get; init; }
}

public sealed record InteractionGateDecidedPayload
{
    [JsonPropertyName("gate_id")]
    public required string GateId { get; init; }

    [JsonPropertyName("nonce")]
    public required string Nonce { get; init; }

    [JsonPropertyName("decision")]
    public required string Decision { get; init; } // approved | rejected | answered | expired

    [JsonPropertyName("decision_payload")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public JsonElement DecisionPayload { get; init; }

    [JsonPropertyName("idempotency_key")]
    public required string IdempotencyKey { get; init; }
}

public sealed record InteractionGateResultPayload
{
    [JsonPropertyName("gate_id")]
    public required string GateId { get; init; }

    [JsonPropertyName("ok")]
    public required bool Ok { get; init; }

    [JsonPropertyName("decision")]
    public required string Decision { get; init; }

    [JsonPropertyName("error_code")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ErrorCode { get; init; }

    [JsonPropertyName("error_message")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Message { get; init; }
}

/// <summary>
/// Contract 02 §三: p2p.offer / p2p.answer / p2p.ice
/// </summary>
public sealed record P2pSignalPayload
{
    [JsonPropertyName("session_id")]
    public required string SessionId { get; init; }

    [JsonPropertyName("target_node_id")]
    public required string TargetNodeId { get; init; }

    [JsonPropertyName("transport_hint")]
    public required string TransportHint { get; init; } // lan | tailscale | ice | relay

    [JsonPropertyName("ticket")]
    public required string Ticket { get; init; }

    [JsonPropertyName("sdp_or_endpoint")]
    public required string SdpOrEndpoint { get; init; }
}

public sealed record PairNodeRequestDto
{
    [JsonPropertyName("code")]
    public required string Code { get; init; }

    [JsonPropertyName("node_name")]
    public required string NodeName { get; init; }

    [JsonPropertyName("host_label")]
    public string HostLabel { get; init; } = string.Empty;

    [JsonPropertyName("version")]
    public string Version { get; init; } = "0.1.0";

    [JsonPropertyName("node_kind")]
    public required string NodeKind { get; init; } // hand | brain

    [JsonPropertyName("os")]
    public required string Os { get; init; }

    [JsonPropertyName("arch")]
    public required string Arch { get; init; }

    [JsonPropertyName("protocol_version")]
    public int ProtocolVersion { get; init; } = 4;

    [JsonPropertyName("capabilities")]
    public IReadOnlyList<string> Capabilities { get; init; } = [];
}

public sealed record PairNodeResponseDto
{
    [JsonPropertyName("node_id")]
    public required string NodeId { get; init; }

    [JsonPropertyName("node_token")]
    public required string NodeToken { get; init; }

    [JsonPropertyName("space_id")]
    public required string SpaceId { get; init; }

    [JsonPropertyName("space_name")]
    public string SpaceName { get; init; } = string.Empty;

    [JsonPropertyName("ws_url")]
    public required string WsUrl { get; init; }

    [JsonPropertyName("heartbeat_interval_ms")]
    public long HeartbeatIntervalMs { get; init; } = 25_000;
}
