using System.Text.Json.Serialization;

namespace TinadecTerminal.Security;

/// <summary>
/// Three-choice onboarding presets aligned with Trust-First security philosophy
/// (01-architecture-and-boundaries.zh-CN.md §四).
/// </summary>
public enum AccessPresetKind
{
    /// <summary>Self-owned machine / test hand: zero friction for owner, guests isolated.</summary>
    SelfHand,
    /// <summary>Personal secondary machine: owner low-friction, trusted members smooth with opt-in high-risk gate.</summary>
    PersonalPeer,
    /// <summary>Team shared host: owner low-friction, members gated on write/shell, guests zero-visibility.</summary>
    TeamShared,
}

public enum PrincipalRole
{
    Owner,
    TrustedMember,
    Guest,
}

public enum OperationRiskLevel
{
    Read,
    StandardWrite,
    BuildOrTest,
    HighRiskShell,
    AdminConfig,
}

public enum GateDecisionAction
{
    AllowDirect,
    RequireGate,
    DenyHard,
}

public sealed record AccessPresetPolicy
{
    [JsonPropertyName("preset")]
    public required string PresetSlug { get; init; }

    [JsonPropertyName("display_name")]
    public required string DisplayName { get; init; }

    [JsonPropertyName("permission_mode")]
    public required string DefaultPermissionMode { get; init; }

    [JsonPropertyName("owner_auto_approve_standard")]
    public bool OwnerAutoApproveStandard { get; init; } = true;

    [JsonPropertyName("owner_auto_approve_high_risk")]
    public bool OwnerAutoApproveHighRisk { get; init; } = true;

    [JsonPropertyName("member_auto_approve_read")]
    public bool MemberAutoApproveRead { get; init; } = true;

    [JsonPropertyName("member_auto_approve_write")]
    public bool MemberAutoApproveWrite { get; init; }

    [JsonPropertyName("member_auto_approve_high_risk")]
    public bool MemberAutoApproveHighRisk { get; init; }

    [JsonPropertyName("strict_opt_in")]
    public bool StrictOptIn { get; init; }

    /// <summary>
    /// Non-overridable system invariant: guests never receive workspace tool or catalog visibility.
    /// </summary>
    [JsonPropertyName("guest_zero_visibility")]
    public bool GuestZeroVisibility => true;

    /// <summary>
    /// Non-overridable system invariant: workspace containment & path traversal guards cannot be disabled.
    /// </summary>
    [JsonPropertyName("enforce_workspace_boundary")]
    public bool EnforceWorkspaceBoundary => true;

    /// <summary>
    /// Non-overridable system invariant: bearer tokens are never accepted in URL query parameters.
    /// </summary>
    [JsonPropertyName("enforce_token_header_only")]
    public bool EnforceTokenHeaderOnly => true;

    public static AccessPresetPolicy FromKind(AccessPresetKind kind, bool strictOptIn = false) => kind switch
    {
        AccessPresetKind.SelfHand => new AccessPresetPolicy
        {
            PresetSlug = "self-hand",
            DisplayName = "Self Hand / Test Machine",
            DefaultPermissionMode = strictOptIn ? "ask-high-risk" : "auto-approve",
            OwnerAutoApproveStandard = true,
            OwnerAutoApproveHighRisk = !strictOptIn,
            MemberAutoApproveRead = false,
            MemberAutoApproveWrite = false,
            MemberAutoApproveHighRisk = false,
            StrictOptIn = strictOptIn,
        },
        AccessPresetKind.PersonalPeer => new AccessPresetPolicy
        {
            PresetSlug = "personal-peer",
            DisplayName = "Personal Secondary Device",
            DefaultPermissionMode = strictOptIn ? "ask-mutations" : "trust-owner",
            OwnerAutoApproveStandard = true,
            OwnerAutoApproveHighRisk = !strictOptIn,
            MemberAutoApproveRead = true,
            MemberAutoApproveWrite = !strictOptIn,
            MemberAutoApproveHighRisk = false,
            StrictOptIn = strictOptIn,
        },
        AccessPresetKind.TeamShared => new AccessPresetPolicy
        {
            PresetSlug = "team-shared",
            DisplayName = "Team Shared Machine",
            DefaultPermissionMode = "gated-mutations",
            OwnerAutoApproveStandard = true,
            OwnerAutoApproveHighRisk = !strictOptIn,
            MemberAutoApproveRead = true,
            MemberAutoApproveWrite = false,
            MemberAutoApproveHighRisk = false,
            StrictOptIn = strictOptIn,
        },
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown access preset."),
    };

    public static bool TryParsePreset(string? raw, out AccessPresetKind kind)
    {
        switch (raw?.Trim().ToLowerInvariant())
        {
            case "self-hand":
            case "self_hand":
            case "self":
                kind = AccessPresetKind.SelfHand;
                return true;
            case "personal-peer":
            case "personal_peer":
            case "personal":
                kind = AccessPresetKind.PersonalPeer;
                return true;
            case "team-shared":
            case "team_shared":
            case "team":
                kind = AccessPresetKind.TeamShared;
                return true;
            default:
                kind = AccessPresetKind.SelfHand;
                return false;
        }
    }
}
