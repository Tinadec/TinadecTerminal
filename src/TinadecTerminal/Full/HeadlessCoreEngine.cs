#if TINADEC_FULL_PROFILE
using TinadecTerminal.Bus;
using TinadecTerminal.Security;
using TinadecTerminal.Tools;

namespace TinadecTerminal.Full;

public sealed record HeadlessCoreOptions
{
    public string? CoreUrlOverride { get; init; }
    public string? DiscoveryManifestPath { get; init; }
    public string? DaemonManifestPath { get; init; }
    public bool DisableCoreDiscovery { get; init; }
    public TimeSpan HealthProbeTimeout { get; init; } = TimeSpan.FromSeconds(2);
    public PrincipalRole DefaultCallerRole { get; init; } = PrincipalRole.Owner;
}

/// <summary>
/// Layer 1 headless Core engine fully converged onto TinadecCore:
///   - ProviderProxy (when backend == ProviderProxy): zero local key route via primary machine;
///   - LocalCore (when backend == LocalCore): attaches to the always-on embedded TinadecCore daemon
///     (`~/.tinadec/terminal/daemon.json` or explicit `TINADEC_CORE_URL`), delegating all durable
///     SQLite session persistence, DmaEA 7-mode orchestration, tools, and approvals to TinadecCore.
/// </summary>
public sealed class HeadlessCoreEngine : ILocalModeDispatcher
{
    private static readonly NodeModeManifestDto[] SupportedModes =
    [
        new() { ModeVersionId = "mode:solo:v1", Slug = "solo", DisplayName = "Solo", RuntimePolicy = "direct_execution", Capabilities = ["file_rw", "shell", "git", "pty"] },
        new() { ModeVersionId = "mode:plan:v1", Slug = "plan", DisplayName = "Plan", RuntimePolicy = "plan_before_edit", Capabilities = ["analysis", "plan_confirm"] },
        new() { ModeVersionId = "mode:team:v1", Slug = "team", DisplayName = "Team", RuntimePolicy = "multi_worker", Capabilities = ["task_graph", "parallel_workers"] },
        new() { ModeVersionId = "mode:spec:v1", Slug = "spec", DisplayName = "Spec", RuntimePolicy = "spec_driven", Capabilities = ["spec_confirm", "acceptance"] },
        new() { ModeVersionId = "mode:review:v1", Slug = "review", DisplayName = "Review", RuntimePolicy = "read_only_audit", Capabilities = ["diff_audit", "findings"] },
        new() { ModeVersionId = "mode:correction:v1", Slug = "correction", DisplayName = "Correction", RuntimePolicy = "iterative_fix", Capabilities = ["test_loop", "patch"] },
        new() { ModeVersionId = "mode:artex:v1", Slug = "artex", DisplayName = "ArtEx", RuntimePolicy = "exploratory_design", Capabilities = ["architecture", "prototype"] },
    ];

    private readonly SandboxedToolHost _toolHost;
    private readonly ProviderProxyClient? _providerProxy;
    private readonly GatePolicyEvaluator? _policyEvaluator;
    private readonly HeadlessCoreOptions _options;
    private readonly LocalCoreBridgeClient _coreBridge;
    private Func<CoreApprovalPrompt, CancellationToken, Task<bool>>? _onApprovalRequired;

    public HeadlessCoreEngine(
        SandboxedToolHost toolHost,
        ProviderProxyClient? providerProxy = null,
        GatePolicyEvaluator? policyEvaluator = null,
        HeadlessCoreOptions? options = null,
        HttpClient? httpClient = null,
        Func<string, string?>? envReader = null,
        Func<CoreApprovalPrompt, CancellationToken, Task<bool>>? onApprovalRequired = null)
    {
        _toolHost = toolHost ?? throw new ArgumentNullException(nameof(toolHost));
        _providerProxy = providerProxy;
        _policyEvaluator = policyEvaluator;
        _options = options ?? new HeadlessCoreOptions();
        _onApprovalRequired = onApprovalRequired;

        var effectiveEnv = envReader ?? Environment.GetEnvironmentVariable;
        var sharedHttp = httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(5) };

        _coreBridge = new LocalCoreBridgeClient(
            sharedHttp,
            effectiveEnv,
            _options.CoreUrlOverride,
            _options.DiscoveryManifestPath,
            _options.HealthProbeTimeout,
            _options.DaemonManifestPath);
    }

    public bool HasProviderProxy => _providerProxy is not null;
    public string LastExecutionRoute { get; private set; } = string.Empty;
    public string? LastDiscoveredCoreUrl { get; private set; }
    public string? ActiveRunId { get; private set; }
    private CoreDiscoveryInfo? _activeDiscovery;

    public void SetApprovalHandler(Func<CoreApprovalPrompt, CancellationToken, Task<bool>>? handler) =>
        _onApprovalRequired = handler;

    public async Task<bool> CancelActiveRunAsync(string? reason = null, CancellationToken cancellationToken = default)
    {
        var runId = ActiveRunId;
        var discovery = _activeDiscovery;
        if (string.IsNullOrWhiteSpace(runId) || discovery is null)
            return false;
        return await _coreBridge.SendRunControlAsync(discovery, runId, "cancel", reason ?? "Cancelled by user in TUI", cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> SteerActiveRunAsync(string guidance, CancellationToken cancellationToken = default)
    {
        var runId = ActiveRunId;
        var discovery = _activeDiscovery;
        if (string.IsNullOrWhiteSpace(runId) || discovery is null || string.IsNullOrWhiteSpace(guidance))
            return false;
        return await _coreBridge.SendRunControlAsync(discovery, runId, "steer", guidance.Trim(), cancellationToken).ConfigureAwait(false);
    }

    public IReadOnlyList<NodeModeManifestDto> ListModes() => SupportedModes;

    public async Task<IReadOnlyList<CoreSessionSummaryDto>> ListCoreSessionsAsync(
        string? projectId = null,
        CancellationToken cancellationToken = default)
    {
        if (_options.DisableCoreDiscovery)
            return [];
        var discovered = await _coreBridge.TryDiscoverHealthyCoreAsync(cancellationToken).ConfigureAwait(false);
        if (discovered is null)
            return [];
        LastDiscoveredCoreUrl = discovered.BaseUrl;
        return await _coreBridge.ListSessionsAsync(discovered, projectId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<CoreMessageSummaryDto>> GetCoreSessionMessagesAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        if (_options.DisableCoreDiscovery)
            return [];
        var discovered = await _coreBridge.TryDiscoverHealthyCoreAsync(cancellationToken).ConfigureAwait(false);
        if (discovered is null)
            return [];
        LastDiscoveredCoreUrl = discovered.BaseUrl;
        return await _coreBridge.GetSessionMessagesAsync(discovered, sessionId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> DecideCoreApprovalAsync(
        string approvalId,
        bool approved,
        string? comment = null,
        CancellationToken cancellationToken = default)
    {
        var discovered = await _coreBridge.TryDiscoverHealthyCoreAsync(cancellationToken).ConfigureAwait(false);
        if (discovered is null)
            return false;
        return await _coreBridge.DecideApprovalAsync(discovered, approvalId, approved, comment, cancellationToken).ConfigureAwait(false);
    }

    public Task<LocalModeExecutionResult> ExecuteModeAsync(
        SessionDispatchPayload dispatch,
        string workspaceRoot,
        Func<string, ValueTask> onDelta,
        CancellationToken cancellationToken = default)
    {
        // Remote selections must match a published mode. CLI substring matching would turn
        // an unknown mode (including a read-only one) into an unrelated Solo execution.
        var selection = string.IsNullOrWhiteSpace(dispatch.ModeVersionId) ? dispatch.ModeSlug : dispatch.ModeVersionId;
        var mode = WorkMode.Solo;
        if (!string.IsNullOrWhiteSpace(selection))
        {
            var requested = selection.Trim();
            var match = Array.Find(SupportedModes, m => string.Equals(m.ModeVersionId, requested, StringComparison.OrdinalIgnoreCase)
                || string.Equals(m.Slug, requested, StringComparison.OrdinalIgnoreCase));
            if (match is null)
                return Task.FromResult(new LocalModeExecutionResult(false, "", ErrorCode: "mode_not_found", ErrorMessage: "The requested mode is not published by this node."));
            mode = ParseMode(match.Slug);
        }
        var backend = _providerProxy is not null && string.IsNullOrWhiteSpace(_options.CoreUrlOverride)
            ? ExecutionBackend.ProviderProxy
            : ExecutionBackend.LocalCore;
        return RunInternalAsync(
            dispatch.ProjectId,
            workspaceRoot,
            mode,
            backend,
            dispatch.Text,
            string.IsNullOrWhiteSpace(dispatch.OfficeSessionId) ? dispatch.DispatchId : dispatch.OfficeSessionId,
            onDelta,
            cancellationToken,
            nodeDispatch: dispatch);
    }

    public Task<LocalModeExecutionResult> RunAsync(
        string projectId,
        string workspaceRoot,
        WorkMode mode,
        ExecutionBackend backend,
        string prompt,
        string sessionId,
        Func<string, ValueTask> onDelta,
        CancellationToken cancellationToken = default) =>
        RunInternalAsync(projectId, workspaceRoot, mode, backend, prompt, sessionId, onDelta, cancellationToken, nodeDispatch: null);

    private async Task<LocalModeExecutionResult> RunInternalAsync(
        string projectId,
        string workspaceRoot,
        WorkMode mode,
        ExecutionBackend backend,
        string prompt,
        string sessionId,
        Func<string, ValueTask> onDelta,
        CancellationToken cancellationToken,
        SessionDispatchPayload? nodeDispatch)
    {
        if (string.IsNullOrWhiteSpace(prompt))
            return new LocalModeExecutionResult(false, string.Empty, sessionId, "empty_prompt", "Prompt must not be empty.");

        if (backend == ExecutionBackend.ProviderProxy)
        {
            if (_providerProxy is null)
            {
                return new LocalModeExecutionResult(
                    false,
                    string.Empty,
                    sessionId,
                    "provider_proxy_unconfigured",
                    "ProviderProxy is not configured. Pair with a primary machine or switch to LocalCore.");
            }

            LastExecutionRoute = "provider_proxy";
            var proxyResult = await _providerProxy.StreamCompletionAsync(
                new ProviderProxyChatRequest
                {
                    Mode = mode.ToString().ToLowerInvariant(),
                    ProjectId = projectId,
                    Prompt = prompt,
                    Stream = true,
                    SessionId = sessionId,
                },
                onDelta,
                cancellationToken).ConfigureAwait(false);

            return proxyResult.Ok
                ? new LocalModeExecutionResult(true, proxyResult.Content, sessionId)
                : new LocalModeExecutionResult(false, proxyResult.Content, sessionId, "provider_proxy_error", proxyResult.ErrorMessage);
        }

        // Validate workspace boundary before dispatching to TinadecCore
        try
        {
            _ = new WorkspaceBoundary(string.IsNullOrWhiteSpace(projectId) ? "default" : projectId, workspaceRoot);
        }
        catch (UnauthorizedAccessException ex)
        {
            return new LocalModeExecutionResult(false, string.Empty, sessionId, "workspace_boundary_violation", ex.Message);
        }

        if (_options.DisableCoreDiscovery)
        {
            return new LocalModeExecutionResult(
                false,
                string.Empty,
                sessionId,
                "core_unavailable",
                "TinadecCore discovery is disabled. Start `tinadec daemon start` or configure TINADEC_CORE_URL.");
        }

        var discoveredCore = await _coreBridge.TryDiscoverHealthyCoreAsync(cancellationToken).ConfigureAwait(false);
        if (discoveredCore is null)
        {
            return new LocalModeExecutionResult(
                false,
                string.Empty,
                sessionId,
                "core_unavailable",
                "TinadecCore daemon is not reachable. Run `tinadec daemon start` or set TINADEC_CORE_URL.");
        }

        LastDiscoveredCoreUrl = discoveredCore.BaseUrl;
        LastExecutionRoute = "tinadec_core";
        if (nodeDispatch is null) _activeDiscovery = discoveredCore;
        string? admittedRunId = null;
        try
        {
            return await _coreBridge.ExecuteAsync(
                discoveredCore,
                projectId,
                workspaceRoot,
                mode,
                prompt,
                sessionId,
                onDelta,
                _onApprovalRequired,
                cancellationToken,
                onRunStarted: runId =>
                {
                    admittedRunId = runId;
                    if (nodeDispatch is null) ActiveRunId = runId;
                },
                requirePublishedMode: !string.IsNullOrWhiteSpace(nodeDispatch?.ModeVersionId) || !string.IsNullOrWhiteSpace(nodeDispatch?.ModeSlug)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (nodeDispatch is not null && cancellationToken.IsCancellationRequested && admittedRunId is not null)
        {
            // Disconnecting the SSE reader does not stop durable Core work. Use this invocation's
            // run ID, never the TUI's current run (other dispatches can execute concurrently).
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await _coreBridge.SendRunControlAsync(discoveredCore, admittedRunId, "cancel", "Node dispatch cancelled", timeout.Token).ConfigureAwait(false);
            throw;
        }
        finally
        {
            if (nodeDispatch is null) ActiveRunId = null;
        }
    }

    public static WorkMode ParseMode(string? raw)
    {
        var normalized = raw?.Trim().ToLowerInvariant() ?? string.Empty;
        if (normalized.Contains("plan")) return WorkMode.Plan;
        if (normalized.Contains("team")) return WorkMode.Team;
        if (normalized.Contains("spec")) return WorkMode.Spec;
        if (normalized.Contains("review")) return WorkMode.Review;
        if (normalized.Contains("correction")) return WorkMode.Correction;
        if (normalized.Contains("artex")) return WorkMode.ArtEx;
        return WorkMode.Solo;
    }
}
#endif
