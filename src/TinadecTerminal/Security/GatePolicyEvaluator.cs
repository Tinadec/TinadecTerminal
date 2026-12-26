namespace TinadecTerminal.Security;

public sealed record GateEvaluationResult(
    GateDecisionAction Action,
    string Reason,
    string? RequiredGateKind = null);

/// <summary>
/// Evaluates inbound operations under Trust-First semantics while enforcing non-overridable boundaries.
/// </summary>
public sealed class GatePolicyEvaluator
{
    private readonly AccessPresetPolicy _policy;

    public GatePolicyEvaluator(AccessPresetPolicy policy)
    {
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
    }

    public AccessPresetPolicy Policy => _policy;

    public GateEvaluationResult Evaluate(
        PrincipalRole role,
        OperationRiskLevel risk,
        string? explicitAuthorizedSessionId = null,
        string? requestedSessionId = null)
    {
        // Hard non-overridable boundary #1: External guest zero-visibility isolation
        if (role == PrincipalRole.Guest)
        {
            if (risk == OperationRiskLevel.Read
                && !string.IsNullOrWhiteSpace(explicitAuthorizedSessionId)
                && string.Equals(explicitAuthorizedSessionId, requestedSessionId, StringComparison.Ordinal))
            {
                return new GateEvaluationResult(
                    GateDecisionAction.RequireGate,
                    "Guest access is strictly scoped to the explicitly authorized session card and requires approval.",
                    "tool_approval");
            }

            return new GateEvaluationResult(
                GateDecisionAction.DenyHard,
                "Guest principals have zero visibility into host workspaces and tools.");
        }

        // Owner: default trust-first low-friction
        if (role == PrincipalRole.Owner)
        {
            return risk switch
            {
                OperationRiskLevel.Read when _policy.OwnerAutoApproveStandard
                    => new GateEvaluationResult(GateDecisionAction.AllowDirect, "Owner workspace read allowed."),
                OperationRiskLevel.StandardWrite or OperationRiskLevel.BuildOrTest
                    when _policy.OwnerAutoApproveStandard && !(_policy.StrictOptIn && _policy.DefaultPermissionMode is "ask-mutations" or "gated-mutations")
                    => new GateEvaluationResult(GateDecisionAction.AllowDirect, "Owner low-friction default allow."),
                OperationRiskLevel.HighRiskShell when _policy.OwnerAutoApproveHighRisk && !_policy.StrictOptIn
                    => new GateEvaluationResult(GateDecisionAction.AllowDirect, "Owner high-risk allowed under trust-first preset."),
                OperationRiskLevel.AdminConfig
                    => new GateEvaluationResult(GateDecisionAction.RequireGate, "Admin configuration changes require explicit confirmation.", "tool_approval"),
                _ => new GateEvaluationResult(GateDecisionAction.RequireGate, "Strict opt-in gate active for owner operation.", "tool_approval"),
            };
        }

        // Trusted channel member
        return risk switch
        {
            OperationRiskLevel.Read when _policy.MemberAutoApproveRead
                => new GateEvaluationResult(GateDecisionAction.AllowDirect, "Trusted member workspace read allowed."),
            OperationRiskLevel.StandardWrite or OperationRiskLevel.BuildOrTest when _policy.MemberAutoApproveWrite && !_policy.StrictOptIn
                => new GateEvaluationResult(GateDecisionAction.AllowDirect, "Trusted member write/build allowed by personal-peer preset."),
            OperationRiskLevel.StandardWrite or OperationRiskLevel.BuildOrTest
                => new GateEvaluationResult(GateDecisionAction.RequireGate, "Member mutation requires approval gate.", "diff_approval"),
            OperationRiskLevel.HighRiskShell or OperationRiskLevel.AdminConfig
                => new GateEvaluationResult(GateDecisionAction.RequireGate, "High-risk shell/admin command requires owner gate approval.", "tool_approval"),
            _ => new GateEvaluationResult(GateDecisionAction.DenyHard, "Member read disabled under self-hand preset."),
        };
    }
}
