#if TINADEC_FULL_PROFILE
using TinadecTerminal.Bus;
using TinadecTerminal.ExternalAgents;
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

    public async Task<IReadOnlyList<NodeModeManifestDto>> ListModesAsync(CancellationToken cancellationToken = default)
    {
        var catalog = await TryListModesAsync(cancellationToken).ConfigureAwait(false);
        return catalog.Available ? catalog.Modes : [];
    }

    public async Task<ModeCatalog> TryListModesAsync(CancellationToken cancellationToken = default)
    {
        if (_options.DisableCoreDiscovery)
            return new(true, []);
        var discovered = await _coreBridge.TryDiscoverHealthyCoreAsync(cancellationToken).ConfigureAwait(false);
        if (discovered is null)
            return new(false, []);

        var (available, modes) = await _coreBridge.TryGetModesAsync(discovered.BaseUrl, cancellationToken).ConfigureAwait(false);
        if (!available)
            return new(false, []);

        var published = new List<NodeModeManifestDto>(modes.Count);
        foreach (var mode in modes)
        {
            if (!mode.IsPublished) continue;
            published.Add(new NodeModeManifestDto
            {
                ModeVersionId = mode.LatestPublishedModeVersionId!,
                Slug = mode.Slug!,
                DisplayName = string.IsNullOrWhiteSpace(mode.DisplayName) ? mode.Slug! : mode.DisplayName,
                RuntimePolicy = mode.OrchestrationTier ?? string.Empty,
                Capabilities = ["work_session", "streaming", "gates"],
            });
        }
        return new(true, published);
    }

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
        Func<ExternalAgentPermissionRequest, CancellationToken, Task<bool>> onPermissionRequired,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(onPermissionRequired);
        // Neither the CLI's fuzzy WorkMode parser nor ProviderProxy can pin a Core version.
        var selection = string.IsNullOrWhiteSpace(dispatch.ModeVersionId) ? dispatch.ModeSlug : dispatch.ModeVersionId;
        return RunInternalAsync(
            dispatch.ProjectId,
            workspaceRoot,
            selection?.Trim() ?? string.Empty,
            ExecutionBackend.LocalCore,
            dispatch.Text,
            string.IsNullOrWhiteSpace(dispatch.OfficeSessionId) ? $"dispatch:{dispatch.DispatchId}" : dispatch.OfficeSessionId,
            onDelta,
            (prompt, ct) => onPermissionRequired(
                new ExternalAgentPermissionRequest(prompt.Title, prompt.Summary, "tool_approval"), ct),
            cancellationToken,
            nodeDispatch: true);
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
        RunInternalAsync(projectId, workspaceRoot, mode.ToString(), backend, prompt, sessionId, onDelta,
            _onApprovalRequired, cancellationToken, nodeDispatch: false);

    private async Task<LocalModeExecutionResult> RunInternalAsync(
        string projectId,
        string workspaceRoot,
        string mode,
        ExecutionBackend backend,
        string prompt,
        string sessionId,
        Func<string, ValueTask> onDelta,
        Func<CoreApprovalPrompt, CancellationToken, Task<bool>>? onApprovalRequired,
        CancellationToken cancellationToken,
        bool nodeDispatch)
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
                    Mode = mode.ToLowerInvariant(),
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
        if (!nodeDispatch) _activeDiscovery = discoveredCore;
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
                onApprovalRequired,
                cancellationToken,
                onRunStarted: nodeDispatch ? null : runId => ActiveRunId = runId,
                nodeDispatch: nodeDispatch).ConfigureAwait(false);
        }
        finally
        {
            if (!nodeDispatch) ActiveRunId = null;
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
