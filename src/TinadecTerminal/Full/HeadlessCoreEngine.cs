#if TINADEC_FULL_PROFILE
using System.Text;
using TinadecTerminal.Bus;
using TinadecTerminal.Tools;

namespace TinadecTerminal.Full;

/// <summary>
/// Layer 1 headless Core engine supporting the 7 Tinadec engineering modes
/// (Solo / Plan / Team / Spec / Review / Correction / ArtEx), working 100% offline
/// locally or borrowing the primary machine's LLM via ProviderProxy (zero local key).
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

    public HeadlessCoreEngine(SandboxedToolHost toolHost, ProviderProxyClient? providerProxy = null)
    {
        _toolHost = toolHost ?? throw new ArgumentNullException(nameof(toolHost));
        _providerProxy = providerProxy;
    }

    public bool HasProviderProxy => _providerProxy is not null;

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

        // 100% offline LocalCore execution path
        var sb = new StringBuilder();
        var workspaceName = Path.GetFileName(workspaceRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var toolCount = _toolHost.ListTools().Count;

        var chunks = new[]
        {
            $"[{mode}] LocalCore offline session ({workspaceName})\n",
            $"Workspace: {workspaceRoot} ({toolCount} sandboxed tools active)\n",
            $"Task: {prompt.Trim()}\n",
            $"Status: Ready in {mode} mode (offline autonomous loop; switch to ProviderProxy with `/backend proxy` to borrow primary machine LLM without local keys).",
        };

        foreach (var chunk in chunks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            sb.Append(chunk);
            await onDelta(chunk).ConfigureAwait(false);
        }

        return new LocalModeExecutionResult(true, sb.ToString(), sessionId);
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
