using System.Text.Json;
using System.Text.Json.Serialization;
using TinadecTerminal.Cli;
using TinadecTerminal.ExternalAgents;
using TinadecTerminal.Probe;
using TinadecTerminal.Security;
using TinadecTerminal.Tools;

namespace TinadecTerminal.Bus;

/// <summary>
/// Source-generated System.Text.Json context for zero-reflection NativeAOT compatibility.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    WriteIndented = false,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(WireEnvelope))]
[JsonSerializable(typeof(DispatchReceipt))]
[JsonSerializable(typeof(IReadOnlyList<SessionDispatchAttachmentDto>), TypeInfoPropertyName = "DispatchAttachments")]
[JsonSerializable(typeof(NodeHelloPayload))]
[JsonSerializable(typeof(NodeManifestSyncPayload))]
[JsonSerializable(typeof(NodeProbeDto))]
[JsonSerializable(typeof(NodeWorkspaceManifestDto))]
[JsonSerializable(typeof(NodeModeManifestDto))]
[JsonSerializable(typeof(NodeExternalAgentManifestDto))]
[JsonSerializable(typeof(NodeCompanionManifestDto))]
[JsonSerializable(typeof(SessionDispatchPayload))]
[JsonSerializable(typeof(SessionDispatchAttachmentDto))]
[JsonSerializable(typeof(SessionSteerPayload))]
[JsonSerializable(typeof(SessionCancelPayload))]
[JsonSerializable(typeof(SessionArchivePayload))]
[JsonSerializable(typeof(SessionDeltaPayload))]
[JsonSerializable(typeof(SessionProgressPayload))]
[JsonSerializable(typeof(SessionArtifactPayload))]
[JsonSerializable(typeof(SessionCompletePayload))]
[JsonSerializable(typeof(SessionErrorPayload))]
[JsonSerializable(typeof(ToolRemoteInvokePayload))]
[JsonSerializable(typeof(ToolRemoteResultPayload))]
[JsonSerializable(typeof(InteractionGateRequestedPayload))]
[JsonSerializable(typeof(InteractionGateDecidedPayload))]
[JsonSerializable(typeof(InteractionGateResultPayload))]
[JsonSerializable(typeof(P2pSignalPayload))]
[JsonSerializable(typeof(PairNodeRequestDto))]
[JsonSerializable(typeof(PairNodeResponseDto))]
[JsonSerializable(typeof(EnvironmentProbeSnapshot))]
[JsonSerializable(typeof(ExternalAgentDescriptor))]
[JsonSerializable(typeof(ToolDescriptor))]
[JsonSerializable(typeof(AccessPresetPolicy))]
[JsonSerializable(typeof(TerminalNodeConfig))]
[JsonSerializable(typeof(SessionBindingsDocument))]
[JsonSerializable(typeof(SessionBindingEntry))]
[JsonSerializable(typeof(DaemonDiscoveryManifest))]
public sealed partial class TerminalJsonContext : JsonSerializerContext
{
    public static readonly TerminalJsonContext Indented = new(new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    });
}
