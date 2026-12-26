using TinadecTerminal.Security;

namespace TinadecTerminal.Tests;

public sealed class AccessPresetAndSecurityTests
{
    [Theory]
    [InlineData("self-hand", AccessPresetKind.SelfHand, "auto-approve")]
    [InlineData("personal-peer", AccessPresetKind.PersonalPeer, "trust-owner")]
    [InlineData("team-shared", AccessPresetKind.TeamShared, "gated-mutations")]
    public void AccessPreset_ParsesThreeChoicesAndEnforcesHardInvariants(string raw, AccessPresetKind expectedKind, string expectedMode)
    {
        Assert.True(AccessPresetPolicy.TryParsePreset(raw, out var kind));
        Assert.Equal(expectedKind, kind);

        var policy = AccessPresetPolicy.FromKind(kind);
        Assert.Equal(expectedMode, policy.DefaultPermissionMode);
        Assert.True(policy.GuestZeroVisibility);
        Assert.True(policy.EnforceWorkspaceBoundary);
        Assert.True(policy.EnforceTokenHeaderOnly);
    }

    [Fact]
    public void GatePolicyEvaluator_TrustFirstOwnerLowFriction_AndOptInStrict()
    {
        var selfPolicy = AccessPresetPolicy.FromKind(AccessPresetKind.SelfHand, strictOptIn: false);
        var eval = new GatePolicyEvaluator(selfPolicy);

        Assert.Equal(GateDecisionAction.AllowDirect, eval.Evaluate(PrincipalRole.Owner, OperationRiskLevel.Read).Action);
        Assert.Equal(GateDecisionAction.AllowDirect, eval.Evaluate(PrincipalRole.Owner, OperationRiskLevel.StandardWrite).Action);
        Assert.Equal(GateDecisionAction.AllowDirect, eval.Evaluate(PrincipalRole.Owner, OperationRiskLevel.HighRiskShell).Action);

        // Opt-in strict mode adds gate for owner high-risk shell
        var strictEval = new GatePolicyEvaluator(AccessPresetPolicy.FromKind(AccessPresetKind.SelfHand, strictOptIn: true));
        Assert.Equal(GateDecisionAction.RequireGate, strictEval.Evaluate(PrincipalRole.Owner, OperationRiskLevel.HighRiskShell).Action);
    }

    [Theory]
    [InlineData(AccessPresetKind.PersonalPeer)]
    [InlineData(AccessPresetKind.TeamShared)]
    public void StrictMutationPreset_GatesOwnerWritesWithoutDisablingReads(AccessPresetKind preset)
    {
        var evaluator = new GatePolicyEvaluator(AccessPresetPolicy.FromKind(preset, strictOptIn: true));
        Assert.Equal(GateDecisionAction.AllowDirect, evaluator.Evaluate(PrincipalRole.Owner, OperationRiskLevel.Read).Action);
        Assert.Equal(GateDecisionAction.RequireGate, evaluator.Evaluate(PrincipalRole.Owner, OperationRiskLevel.StandardWrite).Action);
        Assert.Equal(GateDecisionAction.RequireGate, evaluator.Evaluate(PrincipalRole.Owner, OperationRiskLevel.BuildOrTest).Action);
    }

    [Fact]
    public void GatePolicyEvaluator_TeamShared_GatesMemberMutationsAndAlwaysIsolatesGuests()
    {
        var teamEval = new GatePolicyEvaluator(AccessPresetPolicy.FromKind(AccessPresetKind.TeamShared));

        Assert.Equal(GateDecisionAction.AllowDirect, teamEval.Evaluate(PrincipalRole.TrustedMember, OperationRiskLevel.Read).Action);
        Assert.Equal(GateDecisionAction.RequireGate, teamEval.Evaluate(PrincipalRole.TrustedMember, OperationRiskLevel.StandardWrite).Action);
        Assert.Equal(GateDecisionAction.RequireGate, teamEval.Evaluate(PrincipalRole.TrustedMember, OperationRiskLevel.HighRiskShell).Action);

        // Guest zero-visibility is non-overridable across every preset
        foreach (var kind in Enum.GetValues<AccessPresetKind>())
        {
            var evaluator = new GatePolicyEvaluator(AccessPresetPolicy.FromKind(kind));
            Assert.Equal(GateDecisionAction.DenyHard, evaluator.Evaluate(PrincipalRole.Guest, OperationRiskLevel.Read).Action);
            Assert.Equal(GateDecisionAction.DenyHard, evaluator.Evaluate(PrincipalRole.Guest, OperationRiskLevel.StandardWrite).Action);
            Assert.Equal(GateDecisionAction.DenyHard, evaluator.Evaluate(PrincipalRole.Guest, OperationRiskLevel.HighRiskShell).Action);
        }
    }

    [Theory]
    [InlineData("wss://denv.example.com/ws?token=abc")]
    [InlineData("https://denv.example.com/api?access_token=xyz")]
    [InlineData("https://denv.example.com/api?foo=1&node_token=secret")]
    [InlineData("https://denv.example.com/api?api_key=sk-123")]
    public void SecurityGuards_RejectsTokensInUrlQuery(string url)
    {
        Assert.Throws<UnauthorizedAccessException>(() => SecurityGuards.EnsureNoTokenInUrlQuery(url));
    }

    [Fact]
    public void SecurityGuards_AllowsCleanUrlAndSingleUseTicketQuery()
    {
        SecurityGuards.EnsureNoTokenInUrlQuery("wss://denv.example.com/ws/v1/office-bridge");
        SecurityGuards.EnsureNoTokenInUrlQuery("wss://denv.example.com/ws/v1/office-bridge?node_id=ofn_123");
        SecurityGuards.EnsureNoTokenInUrlQuery("https://denv.example.com/api/v1/events?ticket=one-time-jti");
    }

    [Theory]
    [InlineData("../secret.txt")]
    [InlineData("a/../../etc/passwd")]
    [InlineData("foo\0bar.txt")]
    [InlineData("")]
    public void SecurityGuards_RejectsPathTraversalAndNullBytes(string path)
    {
        Assert.Throws<UnauthorizedAccessException>(() => SecurityGuards.ValidateRelativeWorkspacePath(path));
    }

    [Fact]
    public void SecurityGuards_DetectsGitMetadataAndProtectedTinadecPaths()
    {
        var ws = Path.Combine(Path.GetTempPath(), "tinadec_sec_test_ws");
        Assert.True(SecurityGuards.IsGitMetadataPath(Path.Combine(ws, ".git", "hooks", "pre-commit")));
        Assert.True(SecurityGuards.IsGitMetadataPath(Path.Combine(ws, ".git", "config")));
        Assert.False(SecurityGuards.IsGitMetadataPath(Path.Combine(ws, "src", "Program.cs")));

        Assert.True(SecurityGuards.IsProtectedTinadecInternalPath(ws, Path.Combine(ws, ".tinadec", "state", "db.sqlite")));
        Assert.True(SecurityGuards.IsProtectedTinadecInternalPath(ws, Path.Combine(ws, ".tinadec", "project.toml")));
        Assert.False(SecurityGuards.IsProtectedTinadecInternalPath(ws, Path.Combine(ws, ".tinadec", "config", "rules.toml")));
        Assert.False(SecurityGuards.IsProtectedTinadecInternalPath(ws, Path.Combine(ws, ".tinadec", "skills", "my-skill.md")));
    }

    [Fact]
    public void SecurityGuards_RejectsBroadWriteTargets()
    {
        var root = Path.GetPathRoot(Path.GetTempPath())!;
        Assert.Throws<UnauthorizedAccessException>(() => SecurityGuards.EnsureNotBroadWriteTarget(root));

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home))
        {
            Assert.Throws<UnauthorizedAccessException>(() => SecurityGuards.EnsureNotBroadWriteTarget(home));
        }
    }

    [Fact]
    public void SecurityGuards_ConstantTimeTokenComparison()
    {
        Assert.True(SecurityGuards.VerifyTokenConstantTime("node-tok-123", "node-tok-123"));
        Assert.False(SecurityGuards.VerifyTokenConstantTime("node-tok-123", "node-tok-124"));
        Assert.False(SecurityGuards.VerifyTokenConstantTime("node-tok-123", ""));
        Assert.Throws<UnauthorizedAccessException>(() => SecurityGuards.ValidateBearerToken("   "));
        Assert.Throws<UnauthorizedAccessException>(() => SecurityGuards.ValidateBearerToken("bad token\n"));
    }
}
