using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using TinadecTerminal.Security;

namespace TinadecTerminal.Bus;

public interface INodeBusTransport : IAsyncDisposable
{
    bool IsConnected { get; }
    Task ConnectAsync(string wsUrl, string bearerToken, CancellationToken cancellationToken = default);
    Task SendAsync(WireEnvelope envelope, CancellationToken cancellationToken = default);
    Task<WireEnvelope?> ReceiveAsync(CancellationToken cancellationToken = default);
    Task CloseAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Real outbound ClientWebSocket transport for the Unified Node Bus.
/// Enforces non-overridable header-only bearer token authentication (never passes tokens in URL query strings).
/// </summary>
public sealed class WebSocketNodeBusTransport : INodeBusTransport
{
    private const int MaxFrameBytes = 4 * 1024 * 1024;
    private ClientWebSocket? _socket;
    private readonly HttpMessageInvoker _handshake = new(new SocketsHttpHandler { AllowAutoRedirect = false });
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    public bool IsConnected => _socket is { State: WebSocketState.Open };

    public async Task ConnectAsync(string wsUrl, string bearerToken, CancellationToken cancellationToken = default)
    {
        SecurityGuards.EnsureNoTokenInUrlQuery(wsUrl);
        var token = SecurityGuards.ValidateBearerToken(bearerToken, nameof(bearerToken));

        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {token}");
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(25);

        socket.Options.CollectHttpResponseDetails = true;
        try
        {
            await socket.ConnectAsync(new Uri(wsUrl), _handshake, cancellationToken).ConfigureAwait(false);
            _socket = socket;
        }
        catch (WebSocketException) when (socket.HttpStatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
            throw new NodeBusTerminalStopException("Node token was rejected. Not reconnecting; run join again.");
        }
        finally
        {
            if (_socket != socket) socket.Dispose();
        }
    }

    public async Task SendAsync(WireEnvelope envelope, CancellationToken cancellationToken = default)
    {
        if (_socket is not { State: WebSocketState.Open })
            throw new InvalidOperationException("Node Bus WebSocket is not connected.");

        var bytes = JsonSerializer.SerializeToUtf8Bytes(envelope, TerminalJsonContext.Default.WireEnvelope);
        if (bytes.Length > MaxFrameBytes)
            throw new InvalidOperationException($"WireEnvelope exceeds maximum frame size ({MaxFrameBytes} bytes).");

        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public async Task<WireEnvelope?> ReceiveAsync(CancellationToken cancellationToken = default)
    {
        if (_socket is not { State: WebSocketState.Open })
            return null;

        var buffer = new byte[16 * 1024];
        using var ms = new MemoryStream();

        while (true)
        {
            var result = await _socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
                return null;

            ms.Write(buffer, 0, result.Count);
            if (ms.Length > MaxFrameBytes)
                throw new InvalidOperationException("Inbound WebSocket frame exceeded maximum allowed payload size.");

            if (result.EndOfMessage)
                break;
        }

        if (ms.Length == 0)
            return null;

        var json = Encoding.UTF8.GetString(ms.ToArray());
        return JsonSerializer.Deserialize(json, TerminalJsonContext.Default.WireEnvelope);
    }

    public async Task CloseAsync(CancellationToken cancellationToken = default)
    {
        if (_socket is { State: WebSocketState.Open or WebSocketState.CloseReceived })
        {
            try
            {
                await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "shutdown", cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // Ignore close race errors.
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await CloseAsync().ConfigureAwait(false);
        _socket?.Dispose();
        _handshake.Dispose();
        _sendLock.Dispose();
    }
}
