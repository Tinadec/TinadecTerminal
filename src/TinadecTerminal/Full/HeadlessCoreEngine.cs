#if TINADEC_FULL_PROFILE
using TinadecTerminal.Bus;
using TinadecTerminal.Security;
using TinadecTerminal.Tools;

namespace TinadecTerminal.Full;

/// <summary>
/// Configuration options for the Layer 1 HeadlessCoreEngine.
/// All external dependencies (HTTP, environment variables, discovery file, policy gate)
/// can be injected for deterministic testing while defaulting to live OS discovery at runtime.
/// </summary>
public sealed record HeadlessCoreOptions
{
    public string? CoreUrlOverride { get; init; }
    public string? DiscoveryManifestPath { get; init; }
    public bool DisableCoreDiscovery { get; init; }
    public string? ApiKey { get; init; }
    public string? ApiBaseUrl { get; init; }
    public string? Model { get; init; }
    public string? ApiProvider { get; init; }
    public int MaxToolTurns { get; init; } = ModelToolLoopRunner.DefaultMaxTurns;
    public TimeSpan HealthProbeTimeout { get; init; } = TimeSpan.FromSeconds(2);
    public PrincipalRole DefaultCallerRole { get; init; } = PrincipalRole.Owner;
}

/// <summary>
/// Layer 1 headless Core engine supporting the 7 Tinadec engineering modes
/// (Solo / Plan / Team / Spec / Review / Correction / ArtEx), executing via:
///   - ProviderProxy (when backend == ProviderProxy): zero local key route via primary machine;
///   - LocalCore (when backend == LocalCore), resolving in priority order:
///       1) Local TinadecCore.Api Discovery Bridge (~/.tinadec/discovery/office.json or TINADEC_CORE_URL)
///       2) Direct OpenAI/Anthropic-compatible HTTP Model Tool-Loop (TINADEC_API_KEY / OPENAI_API_KEY / ANTHROPIC_API_KEY)
///       3) Deterministic Local Workspace Workflow Engine (100% offline zero-key fallback via SandboxedToolHost)
/// </summary>
public sealed class HeadlessCoreEngine : ILocalModeDispatcher
{
    private static readonly NodeModeManifestDto[] SupportedModes =
    [
        new() { ModeVersionId = "mode:solo:v1", Slug = "solo", DisplayName = "Solo", RuntimePolicy = "direct_execution", Capabilities = ["file_rw", "shell", "git"] },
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
    private readonly ModelToolLoopRunner _modelLoop;
    private readonly LocalWorkspaceWorkflowEngine _workspaceWorkflow;
    private readonly Func<LocalGateRequest, CancellationToken, Task<bool>>? _onGateRequired;

    public HeadlessCoreEngine(
        SandboxedToolHost toolHost,
        ProviderProxyClient? providerProxy = null,
        GatePolicyEvaluator? policyEvaluator = null,
        HeadlessCoreOptions? options = null,
        HttpClient? httpClient = null,
        Func<string, string?>? envReader = null,
        Func<LocalGateRequest, CancellationToken, Task<bool>>? onGateRequired = null)
    {
        _toolHost = toolHost ?? throw new ArgumentNullException(nameof(toolHost));
        _providerProxy = providerProxy;
        _policyEvaluator = policyEvaluator;
        _options = options ?? new HeadlessCoreOptions();
        _onGateRequired = onGateRequired;

        var effectiveEnv = envReader ?? Environment.GetEnvironmentVariable;
        var sharedHttp = httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(5) };

        _coreBridge = new LocalCoreBridgeClient(
            sharedHttp,
            effectiveEnv,
            _options.CoreUrlOverride,
            _options.DiscoveryManifestPath,
            _options.HealthProbeTimeout);

        _modelLoop = new ModelToolLoopRunner(
            _toolHost,
            sharedHttp,
            effectiveEnv,
            _options);

        _workspaceWorkflow = new LocalWorkspaceWorkflowEngine(_toolHost);
    }

    public bool HasProviderProxy => _providerProxy is not null;

    /// <summary>
    /// Route used by the most recent execution:
    /// provider_proxy | local_core_api | model_tool_loop | local_workspace_workflow
    /// </summary>
    public string LastExecutionRoute { get; private set; } = string.Empty;

    public IReadOnlyList<NodeModeManifestDto> ListModes() => SupportedModes;

    public Task<LocalModeExecutionResult> ExecuteModeAsync(
        SessionDispatchPayload dispatch,
        string workspaceRoot,
        Func<string, ValueTask> onDelta,
        CancellationToken cancellationToken = default)
    {
        var mode = ParseMode(dispatch.ModeVersionId);
        var backend = _providerProxy is not null ? ExecutionBackend.ProviderProxy : ExecutionBackend.LocalCore;
        return RunAsync(
            dispatch.ProjectId,
            workspaceRoot,
            mode,
            backend,
            dispatch.Text,
            dispatch.OfficeSessionId ?? dispatch.DispatchId,
            onDelta,
            cancellationToken);
    }

    public async Task<LocalModeExecutionResult> RunAsync(
        string projectId,
        string workspaceRoot,
        WorkMode mode,
        ExecutionBackend backend,
        string prompt,
        string sessionId,
        Func<string, ValueTask> onDelta,
        CancellationToken cancellationToken = default)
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

        // Explicit local tool slash commands (/read, /ls, /search, /git, /run, /write)
        // execute directly through SandboxedToolHost without requiring network/LLM round-trips.
        var isExplicitToolCmd = LocalWorkspaceWorkflowEngine.IsExplicitToolCommand(prompt);

        // Path A: Local TinadecCore.Api Discovery Bridge
        if (!isExplicitToolCmd && !_options.DisableCoreDiscovery)
        {
            var discoveredCore = await _coreBridge.TryDiscoverHealthyCoreAsync(cancellationToken).ConfigureAwait(false);
            if (discoveredCore is not null)
            {
                LastExecutionRoute = "local_core_api";
                return await _coreBridge.ExecuteAsync(
                    discoveredCore,
                    projectId,
                    workspaceRoot,
                    mode,
                    prompt,
                    sessionId,
                    onDelta,
                    cancellationToken).ConfigureAwait(false);
            }
        }

        // Ensure workspace boundary is registered & validated before invoking local SandboxedToolHost
        string effectiveWorkspaceId;
        try
        {
            effectiveWorkspaceId = EnsureWorkspaceRegistered(projectId, workspaceRoot);
        }
        catch (UnauthorizedAccessException ex)
        {
            return new LocalModeExecutionResult(false, string.Empty, sessionId, "workspace_boundary_violation", ex.Message);
        }

        // Path B: Direct OpenAI/Anthropic-compatible HTTP Model Tool-Loop
        if (!isExplicitToolCmd)
        {
            ModelEndpointConfig? modelConfig;
            try
            {
                modelConfig = _modelLoop.TryResolveConfig();
            }
            catch (UnauthorizedAccessException ex)
            {
                return new LocalModeExecutionResult(false, string.Empty, sessionId, "invalid_api_credentials", ex.Message);
            }

            if (modelConfig is not null)
            {
                LastExecutionRoute = "model_tool_loop";
                return await _modelLoop.RunAsync(
                    modelConfig,
                    effectiveWorkspaceId,
                    workspaceRoot,
                    mode,
                    prompt,
                    sessionId,
                    _options.DefaultCallerRole,
                    _policyEvaluator,
                    _onGateRequired,
                    onDelta,
                    cancellationToken).ConfigureAwait(false);
            }
        }

        // Path C: Deterministic Local Workspace Workflow Engine (Offline Zero-Key Fallback)
        LastExecutionRoute = "local_workspace_workflow";
        return await _workspaceWorkflow.RunAsync(
            effectiveWorkspaceId,
            workspaceRoot,
            mode,
            prompt,
            sessionId,
            _options.DefaultCallerRole,
            _policyEvaluator,
            _onGateRequired,
            onDelta,
            cancellationToken).ConfigureAwait(false);
    }

    private string EnsureWorkspaceRegistered(string projectId, string workspaceRoot)
    {
        var normalizedRoot = SecurityGuards.NormalizePath(workspaceRoot);
        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        var candidateId = string.IsNullOrWhiteSpace(projectId) ? "default" : projectId;
        if (_toolHost.TryGetWorkspace(candidateId, out var existing)
            && existing is not null
            && string.Equals(existing.WritableRoot, normalizedRoot, pathComparison))
        {
            return existing.WorkspaceId;
        }

        foreach (var registered in _toolHost.ListWorkspaces())
        {
            if (string.Equals(registered.WritableRoot, normalizedRoot, pathComparison))
                return registered.WorkspaceId;
        }

        var boundary = new WorkspaceBoundary(candidateId, normalizedRoot);
        _toolHost.RegisterWorkspace(boundary);
        return boundary.WorkspaceId;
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
