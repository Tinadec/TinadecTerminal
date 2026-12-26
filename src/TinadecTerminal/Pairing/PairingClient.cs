using System.Net.Http.Headers;
using System.Text.Json;
using TinadecTerminal.Bus;
using TinadecTerminal.Probe;
using TinadecTerminal.Security;

namespace TinadecTerminal.Pairing;

public sealed class PairingClient
{
    private readonly HttpClient _httpClient;

    public PairingClient(HttpClient? httpClient = null)
    {
        _httpClient = httpClient ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(15),
        };
    }

    public async Task<PairNodeResponseDto> PairAsync(
        string serverBaseUrl,
        string pairingCode,
        string nodeName,
        string ring,
        EnvironmentProbeSnapshot probe,
        CancellationToken cancellationToken = default)
    {
        SecurityGuards.EnsureNoTokenInUrlQuery(serverBaseUrl);
        var origin = new Uri(serverBaseUrl, UriKind.Absolute);
        if (origin.Scheme is not ("http" or "https") || origin.UserInfo.Length != 0
            || origin.Query.Length != 0 || origin.Fragment.Length != 0)
            throw new ArgumentException("Expected an HTTP(S) pairing base URL without credentials, query or fragment.", nameof(serverBaseUrl));
        if (string.IsNullOrWhiteSpace(pairingCode))
            throw new ArgumentException("Pairing code must not be empty.", nameof(pairingCode));

        var endpoint = serverBaseUrl.TrimEnd('/') + "/api/v1/office-bridge/pair";
        var capabilities = new List<string> { "tools_hand", "external_agents", "p2p_signaling" };
        if (string.Equals(ring, "brain", StringComparison.OrdinalIgnoreCase))
            capabilities.Add("tinadec_modes");

        var request = new PairNodeRequestDto
        {
            Code = pairingCode.Trim().ToUpperInvariant().Replace(" ", string.Empty),
            NodeName = nodeName,
            HostLabel = probe.Hostname,
            NodeKind = ring,
            Os = probe.Os,
            Arch = probe.Arch,
            Capabilities = capabilities,
        };

        // A pairing request is small and bounded. Send a fixed Content-Length so a proxy
        // need not accept chunked POST bodies on the public pairing endpoint.
        using var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(request, TerminalJsonContext.Default.PairNodeRequestDto));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var response = await _httpClient.PostAsync(endpoint, content, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Pairing failed ({(int)response.StatusCode}): {body}");
        }

        var parsed = JsonSerializer.Deserialize(body, TerminalJsonContext.Default.PairNodeResponseDto)
            ?? throw new InvalidOperationException("Server returned empty pairing response.");

        var wsUrl = UnifiedNodeBusClient.NormalizeOfficeWebSocketUrl(serverBaseUrl, parsed.WsUrl);
        SecurityGuards.ValidateBearerToken(parsed.NodeToken, nameof(parsed.NodeToken));
        return parsed with { WsUrl = wsUrl };
    }
}
