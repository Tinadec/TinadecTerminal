#if TINADEC_FULL_PROFILE
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using TinadecTerminal.Bus;
using TinadecTerminal.Cli;
using TinadecTerminal.Security;

namespace TinadecTerminal.Full;

public sealed record CoreDiscoveryInfo(
    string BaseUrl,
    string Source,
    string? Product = null,
    string? Version = null);

public sealed record CoreApprovalPrompt(
    string ApprovalId,
    string Title,
    string Summary,
    string? RunId = null);

/// <summary>
/// Full HTTP/SSE client bridging TinadecTerminal to TinadecCore.AspNetCore:
/// - Discovers explicit CoreUrlOverride / TINADEC_CORE_URL / `~/.tinadec/terminal/daemon.json` / Office discovery manifest
/// - Lists &amp; resumes durable Core SQLite sessions (`GET /api/v1/sessions`, `GET /api/v1/sessions/{id}/messages`)
/// - Submits interactions (`POST /api/v1/sessions/{id}/interactions`) and streams resumable SSE (`GET /api/v1/runs/{runId}/stream?after_seq=...`)
/// - Sends run control commands (`POST /api/v1/runs/{runId}/control`: cancel / steer)
/// - Handles Core approval gates (`GET /api/v1/approvals`, `POST /api/v1/approvals/{id}/decision`)
/// </summary>
public sealed class LocalCoreBridgeClient
{
    public const string DiscoverySchema = "tinadec.discovery/v1";

    private readonly HttpClient _httpClient;
    private readonly Func<string, string?> _envReader;
    private readonly string? _coreUrlOverride;
    private readonly string? _discoveryManifestOverride;
    private readonly string? _daemonManifestOverride;
    private readonly TimeSpan _healthProbeTimeout;
    private readonly ConcurrentDictionary<string, string> _sessionCache = new(StringComparer.OrdinalIgnoreCase);

    public LocalCoreBridgeClient(
        HttpClient? httpClient = null,
        Func<string, string?>? envReader = null,
        string? coreUrlOverride = null,
        string? discoveryManifestOverride = null,
        TimeSpan? healthProbeTimeout = null,
        string? daemonManifestOverride = null)
    {
        _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        _envReader = envReader ?? Environment.GetEnvironmentVariable;
        _coreUrlOverride = coreUrlOverride;
        _discoveryManifestOverride = discoveryManifestOverride;
        _daemonManifestOverride = daemonManifestOverride;
        _healthProbeTimeout = healthProbeTimeout ?? TimeSpan.FromSeconds(2);
    }

    public async Task<CoreDiscoveryInfo?> TryDiscoverHealthyCoreAsync(CancellationToken cancellationToken = default)
    {
        var candidates = await ResolveCandidateEndpointsAsync(cancellationToken).ConfigureAwait(false);
        foreach (var candidate in candidates)
        {
            if (await ProbeHealthAsync(candidate.BaseUrl, cancellationToken).ConfigureAwait(false))
                return candidate;
        }
        return null;
    }

    public async Task<IReadOnlyList<CoreSessionSummaryDto>> ListSessionsAsync(
        CoreDiscoveryInfo discovery,
        string? projectId = null,
        CancellationToken cancellationToken = default)
    {
        var baseUrl = discovery.BaseUrl.TrimEnd('/');
        var url = string.IsNullOrWhiteSpace(projectId)
            ? $"{baseUrl}/api/v1/sessions"
            : $"{baseUrl}/api/v1/sessions?project_id={Uri.EscapeDataString(projectId)}";

        using var resp = await _httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            return [];

        var body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize(body, FullJsonContext.Default.ListCoreSessionSummaryDto) ?? [];
    }

    public async Task<IReadOnlyList<CoreMessageSummaryDto>> GetSessionMessagesAsync(
        CoreDiscoveryInfo discovery,
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        var baseUrl = discovery.BaseUrl.TrimEnd('/');
        using var resp = await _httpClient.GetAsync($"{baseUrl}/api/v1/sessions/{Uri.EscapeDataString(sessionId)}/messages", cancellationToken).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            return [];

        var body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize(body, FullJsonContext.Default.ListCoreMessageSummaryDto) ?? [];
    }

    public async Task<bool> SendRunControlAsync(
        CoreDiscoveryInfo discovery,
        string runId,
        string action,
        string? guidanceOrReason = null,
        CancellationToken cancellationToken = default)
    {
        var baseUrl = discovery.BaseUrl.TrimEnd('/');
        var payload = new CoreRunControlRequestDto
        {
            Action = action,
            Reason = action == "cancel" ? guidanceOrReason : null,
            Guidance = action == "steer" ? guidanceOrReason : null,
        };
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/v1/runs/{Uri.EscapeDataString(runId)}/control")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(payload, FullJsonContext.Default.CoreRunControlRequestDto),
                Encoding.UTF8,
                "application/json"),
        };
        using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
        return resp.IsSuccessStatusCode;
    }

    public async Task<IReadOnlyList<CoreApprovalItemDto>> ListPendingApprovalsAsync(
        CoreDiscoveryInfo discovery,
        string? sessionId = null,
        string? runId = null,
        CancellationToken cancellationToken = default)
    {
        var baseUrl = discovery.BaseUrl.TrimEnd('/');
        var q = new List<string> { "status=pending" };
        if (!string.IsNullOrWhiteSpace(sessionId)) q.Add($"session_id={Uri.EscapeDataString(sessionId)}");
        if (!string.IsNullOrWhiteSpace(runId)) q.Add($"run_id={Uri.EscapeDataString(runId)}");
        using var resp = await _httpClient.GetAsync($"{baseUrl}/api/v1/approvals?{string.Join('&', q)}", cancellationToken).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            return [];

        var body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize(body, FullJsonContext.Default.ListCoreApprovalItemDto) ?? [];
    }

    public async Task<bool> DecideApprovalAsync(
        CoreDiscoveryInfo discovery,
        string approvalId,
        bool approved,
        string? comment = null,
        CancellationToken cancellationToken = default)
    {
        var baseUrl = discovery.BaseUrl.TrimEnd('/');
        var payload = new CoreApprovalDecisionRequestDto
        {
            Decision = approved ? "approved" : "rejected",
            Comment = comment,
        };
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/v1/approvals/{Uri.EscapeDataString(approvalId)}/decision")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(payload, FullJsonContext.Default.CoreApprovalDecisionRequestDto),
                Encoding.UTF8,
                "application/json"),
        };
        using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
        return resp.IsSuccessStatusCode;
    }

    public async Task<LocalModeExecutionResult> ExecuteAsync(
        CoreDiscoveryInfo discovery,
        string projectId,
        string workspaceRoot,
        WorkMode mode,
        string prompt,
        string localSessionKey,
        Func<string, ValueTask> onDelta,
        Func<CoreApprovalPrompt, CancellationToken, Task<bool>>? onApprovalRequired = null,
        CancellationToken cancellationToken = default,
        Action<string>? onRunStarted = null,
        bool requirePublishedMode = false)
    {
        ArgumentNullException.ThrowIfNull(discovery);
        var baseUrl = discovery.BaseUrl.TrimEnd('/');
        SecurityGuards.EnsureNoTokenInUrlQuery(baseUrl);

        var modeVersionId = await TryResolveModeVersionIdAsync(baseUrl, mode, cancellationToken).ConfigureAwait(false);
        // With a null version Core selects the session/default mode, not the one Denv requested.
        if (requirePublishedMode && string.IsNullOrWhiteSpace(modeVersionId))
            return new LocalModeExecutionResult(false, "", ErrorCode: "mode_not_found", ErrorMessage: "TinadecCore has no published version of the requested mode.");
        var cacheKey = $"{baseUrl}|{workspaceRoot}|{mode}|{localSessionKey}";

        string? coreSessionId;
        if (Guid.TryParse(localSessionKey, out _))
        {
            // Explicit durable Core session UUID (e.g. via --resume or /resume)
            coreSessionId = localSessionKey;
            _sessionCache[cacheKey] = coreSessionId;
        }
        else if (!_sessionCache.TryGetValue(cacheKey, out coreSessionId) || string.IsNullOrWhiteSpace(coreSessionId))
        {
            var resolvedProjectId = await TryEnsureProjectAsync(baseUrl, projectId, workspaceRoot, cancellationToken).ConfigureAwait(false);
            var created = await CreateSessionAsync(
                baseUrl,
                resolvedProjectId,
                mode,
                modeVersionId,
                workspaceRoot,
                cancellationToken).ConfigureAwait(false);

            if (!created.Ok || string.IsNullOrWhiteSpace(created.SessionId))
            {
                return new LocalModeExecutionResult(
                    false,
                    string.Empty,
                    localSessionKey,
                    "core_session_create_failed",
                    created.ErrorMessage ?? "Failed to create session on TinadecCore.");
            }

            coreSessionId = created.SessionId;
            _sessionCache[cacheKey] = coreSessionId;
        }

        // Submit durable interaction
        var interactionReq = new CoreCreateInteractionRequestDto
        {
            Content = prompt,
            DispatchMode = "queued",
            ClientRequestId = Guid.NewGuid().ToString("N"),
            ModeVersionId = modeVersionId,
        };
        var interactionUrl = $"{baseUrl}/api/v1/sessions/{Uri.EscapeDataString(coreSessionId)}/interactions";
        using var reqMsg = new HttpRequestMessage(HttpMethod.Post, interactionUrl)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(interactionReq, FullJsonContext.Default.CoreCreateInteractionRequestDto),
                Encoding.UTF8,
                "application/json"),
        };

        using var interactionResp = await _httpClient.SendAsync(reqMsg, cancellationToken).ConfigureAwait(false);
        var interactionBody = await interactionResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!interactionResp.IsSuccessStatusCode)
        {
            if (interactionResp.StatusCode == HttpStatusCode.NotFound)
                _sessionCache.TryRemove(cacheKey, out _);

            return new LocalModeExecutionResult(
                false,
                string.Empty,
                coreSessionId,
                "core_interaction_failed",
                $"TinadecCore returned {(int)interactionResp.StatusCode} on interaction submit: {interactionBody}");
        }

        CoreInteractionCreatedDto? createdInteraction;
        try
        {
            createdInteraction = JsonSerializer.Deserialize(interactionBody, FullJsonContext.Default.CoreInteractionCreatedDto);
        }
        catch (JsonException ex)
        {
            return new LocalModeExecutionResult(false, string.Empty, coreSessionId, "core_invalid_response", ex.Message);
        }

        if (createdInteraction is null || string.IsNullOrWhiteSpace(createdInteraction.RunId))
        {
            return new LocalModeExecutionResult(
                false,
                string.Empty,
                coreSessionId,
                "core_missing_run_id",
                "TinadecCore interaction response did not include run_id.");
        }

        onRunStarted?.Invoke(createdInteraction.RunId);

        // Stream run deltas from GET /api/v1/runs/{runId}/stream
        var streamUrl = $"{baseUrl}/api/v1/runs/{Uri.EscapeDataString(createdInteraction.RunId)}/stream";
        if (!string.IsNullOrWhiteSpace(createdInteraction.TurnId))
            streamUrl += $"?turn_id={Uri.EscapeDataString(createdInteraction.TurnId)}";

        using var streamReq = new HttpRequestMessage(HttpMethod.Get, streamUrl);
        streamReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        using var streamResp = await _httpClient.SendAsync(
            streamReq,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);

        if (!streamResp.IsSuccessStatusCode)
        {
            var errBody = await streamResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return new LocalModeExecutionResult(
                false,
                string.Empty,
                coreSessionId,
                "core_stream_failed",
                $"TinadecCore stream returned {(int)streamResp.StatusCode}: {errBody}");
        }

        await using var stream = await streamResp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        var output = new StringBuilder();
        var currentEvent = string.Empty;

        while (!cancellationToken.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
                break;

            if (line.Length == 0)
            {
                currentEvent = string.Empty;
                continue;
            }

            if (line.StartsWith(':'))
                continue;

            if (line.StartsWith("event:", StringComparison.OrdinalIgnoreCase))
            {
                currentEvent = line["event:".Length..].Trim();
                continue;
            }

            if (!line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                continue;

            var payload = line["data:".Length..].Trim();
            if (string.IsNullOrEmpty(payload)) continue;
            if (payload == "[DONE]")
                return new LocalModeExecutionResult(true, output.ToString(), coreSessionId);

            CoreRunStreamChunkDto? chunk;
            try
            {
                chunk = JsonSerializer.Deserialize(payload, FullJsonContext.Default.CoreRunStreamChunkDto);
            }
            catch (JsonException)
            {
                output.Append(payload);
                await onDelta(payload).ConfigureAwait(false);
                continue;
            }

            if (chunk is null)
                continue;

            var kind = (chunk.Kind ?? currentEvent).Trim().ToLowerInvariant();
            var finish = chunk.FinishReason?.Trim().ToLowerInvariant();
            if (kind is "run.cancelled" or "cancelled" || finish is "cancelled" or "canceled")
                return new LocalModeExecutionResult(false, output.ToString(), coreSessionId, "cancelled", "TinadecCore run cancelled.");
            if (!string.IsNullOrWhiteSpace(chunk.SafeErrorMessage) || kind is "error" or "run.failed" or "failed" || finish is "failed" or "error")
            {
                var errMsg = chunk.SafeErrorMessage ?? chunk.ErrorCategory ?? "TinadecCore run failed.";
                return new LocalModeExecutionResult(false, output.ToString(), coreSessionId, "core_run_failed", errMsg);
            }

            // Live Core approval prompt routing
            if ((kind.Contains("approval", StringComparison.Ordinal) || !string.IsNullOrWhiteSpace(chunk.ApprovalId))
                && !string.IsNullOrWhiteSpace(chunk.ApprovalId)
                && onApprovalRequired is not null)
            {
                var approved = await onApprovalRequired(
                    new CoreApprovalPrompt(
                        chunk.ApprovalId,
                        chunk.Title ?? "TinadecCore Approval",
                        chunk.Summary ?? chunk.Delta ?? "Approve pending Core action?",
                        createdInteraction.RunId),
                    cancellationToken).ConfigureAwait(false);
                await DecideApprovalAsync(discovery, chunk.ApprovalId, approved, null, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (!string.IsNullOrEmpty(chunk.Delta))
            {
                var formatted = kind.Contains("tool", StringComparison.Ordinal) || kind.Contains("step", StringComparison.Ordinal)
                    ? $"[{kind}] {chunk.Delta}\n"
                    : chunk.Delta;
                output.Append(formatted);
                await onDelta(formatted).ConfigureAwait(false);
            }

            // Core can include a finish_reason on non-terminal updates (e.g. context_conflict).
            if (kind is "done" or "completed" or "run.completed" or "turn.completed")
                return new LocalModeExecutionResult(true, output.ToString(), coreSessionId);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return new LocalModeExecutionResult(false, output.ToString(), coreSessionId, "core_stream_incomplete", "TinadecCore stream ended without a terminal event.");
    }

    private async Task<List<CoreDiscoveryInfo>> ResolveCandidateEndpointsAsync(CancellationToken ct)
    {
        var list = new List<CoreDiscoveryInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddIfValid(string? rawUrl, string source, string? product = null, string? version = null)
        {
            if (string.IsNullOrWhiteSpace(rawUrl)) return;
            var trimmed = rawUrl.Trim().TrimEnd('/');
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) return;
            if (uri.Scheme is not ("http" or "https")) return;
            try
            {
                SecurityGuards.EnsureNoTokenInUrlQuery(trimmed);
            }
            catch
            {
                return;
            }

            if (seen.Add(trimmed))
                list.Add(new CoreDiscoveryInfo(trimmed, source, product, version));
        }

        // 1. Explicit override / TINADEC_CORE_URL
        AddIfValid(_coreUrlOverride, "options:core_url");
        AddIfValid(_envReader("TINADEC_CORE_URL"), "env:TINADEC_CORE_URL");

        // 2. Always-on TinadecTerminal daemon manifest (`~/.tinadec/terminal/daemon.json`)
        var daemonPath = _daemonManifestOverride
            ?? Path.Combine(
                _envReader("TINADEC_DAEMON_BASE_DIR")
                    ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".tinadec", "terminal"),
                "daemon.json");
        if (File.Exists(daemonPath))
        {
            try
            {
                var json = await File.ReadAllTextAsync(daemonPath, ct).ConfigureAwait(false);
                var daemon = JsonSerializer.Deserialize(json, TerminalJsonContext.Default.DaemonDiscoveryManifest);
                if (daemon is not null && !string.IsNullOrWhiteSpace(daemon.CoreUrl))
                    AddIfValid(daemon.CoreUrl, $"daemon:{daemonPath}", "TinadecTerminal", daemon.Version);
            }
            catch
            {
            }
        }

        // 3. Discovery manifests (`~/.tinadec/discovery/office.json` etc.)
        foreach (var manifestPath in EnumerateDiscoveryManifestPaths())
        {
            if (string.IsNullOrWhiteSpace(manifestPath) || !File.Exists(manifestPath))
                continue;

            try
            {
                var json = await File.ReadAllTextAsync(manifestPath, ct).ConfigureAwait(false);
                var manifest = JsonSerializer.Deserialize(json, FullJsonContext.Default.OfficeDiscoveryManifest);
                if (manifest is not null
                    && string.Equals(manifest.Schema, DiscoverySchema, StringComparison.Ordinal)
                    && !string.IsNullOrWhiteSpace(manifest.CoreDefaultUrl))
                {
                    AddIfValid(manifest.CoreDefaultUrl, $"discovery:{manifestPath}", manifest.Product, manifest.Version);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
            }
        }

        return list;
    }

    private IEnumerable<string> EnumerateDiscoveryManifestPaths()
    {
        if (!string.IsNullOrWhiteSpace(_discoveryManifestOverride))
        {
            yield return _discoveryManifestOverride;
            yield break;
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home))
            yield return Path.Combine(home, ".tinadec", "discovery", "office.json");

        if (OperatingSystem.IsWindows())
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
                yield return Path.Combine(localAppData, "Tinadec", "discovery", "office.json");
        }
        else if (OperatingSystem.IsMacOS())
        {
            if (!string.IsNullOrWhiteSpace(home))
                yield return Path.Combine(home, "Library", "Application Support", "Tinadec", "discovery", "office.json");
        }
        else if (!string.IsNullOrWhiteSpace(home))
        {
            yield return Path.Combine(home, ".config", "tinadec", "discovery", "office.json");
        }
    }

    private async Task<bool> ProbeHealthAsync(string baseUrl, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_healthProbeTimeout);

        try
        {
            using var resp = await _httpClient.GetAsync($"{baseUrl}/api/v1/health", timeoutCts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return false;

            var body = await resp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            var health = JsonSerializer.Deserialize(body, FullJsonContext.Default.CoreHealthResponseDto);
            return health is null || string.IsNullOrWhiteSpace(health.Status)
                || health.Status.Equals("ok", StringComparison.OrdinalIgnoreCase)
                || health.Status.Equals("healthy", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    private async Task<string?> TryEnsureProjectAsync(string baseUrl, string projectId, string workspaceRoot, CancellationToken ct)
    {
        if (Guid.TryParse(projectId, out _))
            return projectId;

        var workspaceName = Path.GetFileName(workspaceRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(workspaceName))
            workspaceName = "workspace";

        try
        {
            var payload = new CoreCreateProjectRequestDto { Name = workspaceName, Path = workspaceRoot };
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/v1/projects")
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(payload, FullJsonContext.Default.CoreCreateProjectRequestDto),
                    Encoding.UTF8,
                    "application/json"),
            };

            using var resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var dto = JsonSerializer.Deserialize(body, FullJsonContext.Default.CoreProjectDto);
                if (!string.IsNullOrWhiteSpace(dto?.Id))
                    return dto.Id;
            }
            else if (resp.StatusCode == HttpStatusCode.Conflict)
            {
                using var listResp = await _httpClient.GetAsync($"{baseUrl}/api/v1/projects", ct).ConfigureAwait(false);
                if (listResp.IsSuccessStatusCode)
                {
                    var listBody = await listResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    var items = JsonSerializer.Deserialize(listBody, FullJsonContext.Default.ListCoreProjectDto);
                    var normalizedTarget = SecurityGuards.NormalizePath(workspaceRoot);
                    var existing = items?.FirstOrDefault(p =>
                        !string.IsNullOrWhiteSpace(p.Path)
                        && string.Equals(SecurityGuards.NormalizePath(p.Path), normalizedTarget, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
                    if (!string.IsNullOrWhiteSpace(existing?.Id))
                        return existing.Id;
                }
            }
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
        }

        return null;
    }

    private async Task<string?> TryResolveModeVersionIdAsync(string baseUrl, WorkMode mode, CancellationToken ct)
    {
        try
        {
            using var resp = await _httpClient.GetAsync($"{baseUrl}/api/v1/agent-modes", ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return null;

            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var modes = JsonSerializer.Deserialize(body, FullJsonContext.Default.ListCoreAgentModeSummaryDto);
            if (modes is null || modes.Count == 0)
                return null;

            var slug = mode.ToString().ToLowerInvariant();
            var match = modes.FirstOrDefault(m =>
                string.Equals(m.Slug, slug, StringComparison.OrdinalIgnoreCase)
                || string.Equals(m.DisplayName, mode.ToString(), StringComparison.OrdinalIgnoreCase));

            return match?.LatestPublishedModeVersionId;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task<(bool Ok, string? SessionId, string? ErrorMessage)> CreateSessionAsync(
        string baseUrl,
        string? projectId,
        WorkMode mode,
        string? modeVersionId,
        string workspaceRoot,
        CancellationToken ct)
    {
        var workspaceName = Path.GetFileName(workspaceRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var payload = new CoreCreateSessionRequestDto
        {
            ProjectId = projectId,
            Title = $"Terminal [{mode}] {workspaceName}",
            ModeVersionId = modeVersionId,
            Origin = "tinadec-terminal",
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/v1/sessions")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(payload, FullJsonContext.Default.CoreCreateSessionRequestDto),
                Encoding.UTF8,
                "application/json"),
        };

        using var resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            return (false, null, $"POST /api/v1/sessions returned {(int)resp.StatusCode}: {body}");

        try
        {
            var session = JsonSerializer.Deserialize(body, FullJsonContext.Default.CoreSessionSummaryDto);
            if (string.IsNullOrWhiteSpace(session?.Id))
                return (false, null, "Session creation response did not include 'id'.");
            return (true, session.Id, null);
        }
        catch (JsonException ex)
        {
            return (false, null, $"Invalid session response JSON: {ex.Message}");
        }
    }
}
#endif
