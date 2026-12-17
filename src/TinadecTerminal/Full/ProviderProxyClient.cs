#if TINADEC_FULL_PROFILE
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using TinadecTerminal.Security;

namespace TinadecTerminal.Full;

public sealed record ProviderProxyChatRequest
{
    [JsonPropertyName("mode")]
    public required string Mode { get; init; }

    [JsonPropertyName("project_id")]
    public required string ProjectId { get; init; }

    [JsonPropertyName("prompt")]
    public required string Prompt { get; init; }

    [JsonPropertyName("stream")]
    public bool Stream { get; init; } = true;

    [JsonPropertyName("session_id")]
    public string? SessionId { get; init; }
}

public sealed record ProviderProxyDeltaFrame
{
    [JsonPropertyName("delta")]
    public string? Delta { get; init; }

    [JsonPropertyName("summary")]
    public string? Summary { get; init; }

    [JsonPropertyName("done")]
    public bool Done { get; init; }

    [JsonPropertyName("error")]
    public string? Error { get; init; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ProviderProxyChatRequest))]
[JsonSerializable(typeof(ProviderProxyDeltaFrame))]
internal sealed partial class FullJsonContext : JsonSerializerContext;

public sealed record ProviderProxyResult(bool Ok, string Content, string? ErrorMessage = null);

/// <summary>
/// Layer 1 ProviderProxyClient: borrows the user's primary machine LLM route via Denv/Office
/// without requiring any local LLM API keys on secondary terminals or cloud dev boxes.
/// Enforces non-overridable header-only bearer token auth.
/// </summary>
public sealed class ProviderProxyClient
{
    private readonly HttpClient _httpClient;
    private readonly string _endpointUrl;
    private readonly string _nodeToken;

    public ProviderProxyClient(string endpointUrl, string nodeToken, HttpClient? httpClient = null)
    {
        SecurityGuards.EnsureNoTokenInUrlQuery(endpointUrl);
        _nodeToken = SecurityGuards.ValidateBearerToken(nodeToken, nameof(nodeToken));
        _endpointUrl = endpointUrl.TrimEnd('/');
        _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
    }

    public string EndpointUrl => _endpointUrl;

    public async Task<ProviderProxyResult> StreamCompletionAsync(
        ProviderProxyChatRequest request,
        Func<string, ValueTask> onDelta,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var url = _endpointUrl.EndsWith("/chat", StringComparison.OrdinalIgnoreCase)
            ? _endpointUrl
            : _endpointUrl + "/api/v1/provider-proxy/chat";

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, url);
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _nodeToken);
        httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/x-ndjson"));

        var json = JsonSerializer.Serialize(request, FullJsonContext.Default.ProviderProxyChatRequest);
        httpRequest.Content = new StringContent(json, Encoding.UTF8, "application/json");

        using var response = await _httpClient.SendAsync(
            httpRequest,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            var errBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return new ProviderProxyResult(false, string.Empty, $"ProviderProxy returned {(int)response.StatusCode}: {errBody}");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        var full = new StringBuilder();
        while (!cancellationToken.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null) break;
            if (string.IsNullOrWhiteSpace(line)) continue;

            var payload = line.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
                ? line["data:".Length..].Trim()
                : line.Trim();

            if (payload == "[DONE]")
                break;

            try
            {
                var frame = JsonSerializer.Deserialize(payload, FullJsonContext.Default.ProviderProxyDeltaFrame);
                if (frame is null) continue;

                if (!string.IsNullOrEmpty(frame.Error))
                    return new ProviderProxyResult(false, full.ToString(), frame.Error);

                if (!string.IsNullOrEmpty(frame.Delta))
                {
                    full.Append(frame.Delta);
                    await onDelta(frame.Delta).ConfigureAwait(false);
                }
                else if (!string.IsNullOrEmpty(frame.Summary) && full.Length == 0)
                {
                    full.Append(frame.Summary);
                    await onDelta(frame.Summary).ConfigureAwait(false);
                }

                if (frame.Done)
                    break;
            }
            catch (JsonException)
            {
                full.Append(payload);
                await onDelta(payload).ConfigureAwait(false);
            }
        }

        return new ProviderProxyResult(true, full.ToString());
    }
}
#endif
