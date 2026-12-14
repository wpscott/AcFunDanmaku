using Microsoft.Extensions.Logging;
using System.Net;
using System.Net.WebSockets;

namespace AcFunDanmu;

/// <summary>
/// The byte pipe under the danmu protocol: it carries whole frames and nothing else.
/// </summary>
internal interface IDanmuTransport : IAsyncDisposable
{
    /// <summary>
    /// True for transports that must open with <c>Basic.Handshake</c> before <c>Basic.Register</c>.
    /// </summary>
    /// <remarks>
    /// The link services have no handshake command: AcFun's own ImSdk exposes only
    /// ClientConfigGet, KeepAlive, Ping, Register and Unregister under <c>Basic.*</c>, and its WebSocket path
    /// sends Register directly. Only the retired raw-TCP path opened with a handshake.
    /// </remarks>
    bool RequiresHandshake { get; }

    bool IsOpen { get; }

    Task OpenAsync(CancellationToken cancellationToken);

    /// <summary>Sends one complete frame. Safe to call from the read loop and the heartbeat timer concurrently.</summary>
    ValueTask SendAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken);

    /// <summary>
    /// Receives one complete frame into <paramref name="destination"/>.
    /// Returns 0 when the peer closed; throws when the frame does not fit.
    /// </summary>
    ValueTask<int> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken);
}

/// <summary>
/// Carries danmu frames over a WebSocket to the klink link service.
/// </summary>
/// <remarks>
/// Each WebSocket binary message is exactly one danmu frame: the 12-byte header and AES payload are still there,
/// only the streaming reassembly disappears, because the WebSocket layer preserves message boundaries.
/// </remarks>
internal sealed class WebSocketTransport(CookieContainer cookies) : IDanmuTransport
{
    private static readonly Uri[] Hosts =
    [
        new("wss://klink-newproduct-ws1.kuaishouzt.com/"),
        new("wss://klink-newproduct-ws2.kuaishouzt.com/"),
        new("wss://klink-newproduct-ws3.kuaishouzt.com/"),
    ];

    // ClientWebSocket throws if two sends overlap, and this client sends from the read loop and the
    // heartbeat timer, so every send goes through one gate.
    private readonly SemaphoreSlim _sendGate = new(1, 1);

    private ClientWebSocket? _socket;

    public bool RequiresHandshake => false;

    public bool IsOpen => _socket is { State: WebSocketState.Open };

    public async Task OpenAsync(CancellationToken cancellationToken)
    {
        Exception? last = null;

        // A host that fails to connect cannot be reused, so each attempt gets a fresh socket. Retrying is
        // necessary: a handshake to these hosts occasionally times out while the next one succeeds.
        foreach (var host in Hosts)
        {
            var socket = new ClientWebSocket();
            socket.Options.SetRequestHeader("Origin", "https://live.acfun.cn");
            socket.Options.SetRequestHeader("User-Agent", "kuaishou 1.9.0.200");

            // The protocol heartbeats itself; WebSocket-level pings only add noise.
            socket.Options.KeepAliveInterval = TimeSpan.Zero;
            socket.Options.Cookies = cookies;
#if NET6_0_OR_GREATER
            socket.Options.CollectHttpResponseDetails = true;
#endif

            try
            {
                await socket.ConnectAsync(host, cancellationToken).ConfigureAwait(false);
                _socket = socket;
                Client.Logger.LogDebug("Connected to {Host}", host);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                last = ex;
                Client.Logger.LogWarning(ex, "Could not connect to {Host}", host);
                socket.Dispose();
            }
        }

        throw new InvalidOperationException("No link host accepted the WebSocket handshake.", last);
    }

    public async ValueTask SendAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken)
    {
        var socket = _socket ?? throw new InvalidOperationException("Transport is not open.");

        await _sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
#if NET5_0_OR_GREATER
            await socket.SendAsync(frame, WebSocketMessageType.Binary, true, cancellationToken)
                .ConfigureAwait(false);
#else
            var buffer = frame.ToArray();
            await socket.SendAsync(new ArraySegment<byte>(buffer), WebSocketMessageType.Binary, true, cancellationToken)
                .ConfigureAwait(false);
#endif
        }
        finally
        {
            _sendGate.Release();
        }
    }

    public async ValueTask<int> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken)
    {
        var socket = _socket ?? throw new InvalidOperationException("Transport is not open.");

        var total = 0;
        while (true)
        {
#if NET5_0_OR_GREATER
            var result = await socket.ReceiveAsync(destination[total..], cancellationToken).ConfigureAwait(false);
#else
            var buffer = new byte[destination.Length - total];
            var result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken).ConfigureAwait(false);
            buffer.AsSpan(0, result.Count).CopyTo(destination.Span[total..]);
#endif

            if (result.MessageType == WebSocketMessageType.Close)
            {
                // ValueWebSocketReceiveResult carries no close status, so the useful thing left to log is that
                // the peer ended the session rather than that we did.
                Client.Logger.LogInformation("Server closed the WebSocket");
                return 0;
            }

            total += result.Count;

            if (result.EndOfMessage) return total;

            if (total == destination.Length)
                throw new InvalidOperationException($"Danmu frame of at least {total} bytes exceeds the buffer.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        var socket = _socket;
        _socket = null;
        if (socket is null) return;

        try
        {
            if (socket.State == WebSocketState.Open)
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None)
                    .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The peer frequently does not answer the close handshake; abort instead of hanging on it.
            Client.Logger.LogDebug(ex, "Closing the WebSocket");
            socket.Abort();
        }
        finally
        {
            socket.Dispose();
        }
    }
}
