#if TINADEC_FULL_PROFILE
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using TinadecTerminal.Bus;
using TinadecTerminal.Security;

namespace TinadecTerminal.Full;

public sealed record CoreDiscoveryInfo(
    string BaseUrl,
    string Source,
    string? Product = null,
    string? Version = null);

/// <summary>
/// Path A: Local TinadecCore.Api Discovery Bridge.
/// Probes TINADEC_CORE_URL and discovery manifests (~/.tinadec/discovery/office.json + OS-standard
/// Tinadec discovery paths), verifies GET /api/v1/health, creates or reuses a real DmaEA session
/// with the selected WorkMode, submits POST /api/v1/sessions/{id}/interactions, and streams real
/// run deltas/events from GET /api/v1/runs/{runId}/stream.
/// </summary>
public sealed class LocalCoreBridgeClient
{
    public const string DiscoverySchema = "tinadec.discovery/v1";

    private readonly HttpClient _httpClient;
    private readonly Func<string, string?> _envReader;
    private readonly string? _coreUrlOverride;
    private readonly string? _discoveryManifestOverride;
    private readonly TimeSpan _healthProbeTimeout;
    private readonly ConcurrentDictionary<string, string> _sessionCache = new(StringComparer.OrdinalIgnoreCase);

    public LocalCoreBridgeClient(
        HttpClient? httpClient = null,
        Func<string, string?>? envReader = null,
        string? coreUrlOverride = null,
        string? discoveryManifestOverride = null,
        TimeSpan? healthProbeTimeout = null)
    {
        _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        _envReader = envReader ?? Environment.GetEnvironmentVariable;
        _coreUrlOverride = coreUrlOverride;
        _discoveryManifestOverride = discoveryManifestOverride;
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

    public async Task<LocalModeExecutionResult> ExecuteAsync(
        CoreDiscoveryInfo discovery,
        string projectId,
        string workspaceRoot,
        WorkMode mode,
        string prompt,
        string localSessionKey,
        Func<string, ValueTask> onDelta,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(discovery);
        var baseUrl = discovery.BaseUrl.TrimEnd('/');
        SecurityGuards.EnsureNoTokenInUrlQuery(baseUrl);

        var modeVersionId = await TryResolveModeVersionIdAsync(baseUrl, mode, cancellationToken).ConfigureAwait(false);
        var cacheKey = $"{baseUrl}|{workspaceRoot}|{mode}|{localSessionKey}";
        if (!_sessionCache.TryGetValue(cacheKey, out var coreSessionId) || string.IsNullOrWhiteSpace(coreSessionId))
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
                    created.ErrorMessage ?? "Failed to create session on local TinadecCore.Api.");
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
            // Evict cached session in case it was archived/deleted remotely
            if (interactionResp.StatusCode == HttpStatusCode.NotFound)
                _sessionCache.TryRemove(cacheKey, out _);

            return new LocalModeExecutionResult(
                false,
                string.Empty,
                coreSessionId,
                "core_interaction_failed",
                $"TinadecCore.Api returned {(int)interactionResp.StatusCode} on interaction submit: {interactionBody}");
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
                "TinadecCore.Api interaction response did not include run_id.");
        }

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
                $"TinadecCore.Api stream returned {(int)streamResp.StatusCode}: {errBody}");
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

            // SSE comment (e.g. ": heartbeat")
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
            if (string.IsNullOrEmpty(payload) || payload == "[DONE]")
                break;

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
            if (!string.IsNullOrWhiteSpace(chunk.SafeErrorMessage) || kind is "error" or "run.failed" or "failed")
            {
                var errMsg = chunk.SafeErrorMessage ?? chunk.ErrorCategory ?? "Local TinadecCore run failed.";
                return new LocalModeExecutionResult(false, output.ToString(), coreSessionId, "core_run_failed", errMsg);
            }

            if (!string.IsNullOrEmpty(chunk.Delta))
            {
                var formatted = kind.Contains("tool", StringComparison.Ordinal) || kind.Contains("step", StringComparison.Ordinal)
                    ? $"[{kind}] {chunk.Delta}\n"
                    : chunk.Delta;
                output.Append(formatted);
                await onDelta(formatted).ConfigureAwait(false);
            }

            if (!string.IsNullOrWhiteSpace(chunk.FinishReason)
                || kind is "done" or "completed" or "run.completed" or "turn.completed")
            {
                break;
            }
        }

        return new LocalModeExecutionResult(true, output.ToString(), coreSessionId);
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

        AddIfValid(_coreUrlOverride, "options:core_url");
        AddIfValid(_envReader("TINADEC_CORE_URL"), "env:TINADEC_CORE_URL");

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
                // Ignore malformed or unreadable discovery manifest safely.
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
        {
            yield return Path.Combine(home, ".tinadec", "discovery", "office.json");
        }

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
            // Project registration is best-effort; sessions can still be created without project_id.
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
            var session = JsonSerializer.Deserialize(body, FullJsonContext.Default.CoreSessionDto);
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
