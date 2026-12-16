using System.IO;
using System.Net.WebSockets;

namespace Support.Session;

/// <summary>
/// <see cref="IRelayTransport"/> over a client WebSocket. Only wss:// is accepted, except ws:// to a
/// loopback host for local development. Frames above <see cref="MaxFrameBytes"/> abort the connection.
/// (Same behaviour as the customer app's transport; the Support app does not reference the Client project.)
/// </summary>
public sealed class WebSocketRelayTransport : IRelayTransport
{
    public const int MaxFrameBytes = 4 * 1024 * 1024; // matches RelayHub.MaxFrameBytes

    private readonly ClientWebSocket _ws;
    private readonly SemaphoreSlim _sendGate = new(1, 1);

    private WebSocketRelayTransport(ClientWebSocket ws) => _ws = ws;

    public static bool IsAllowedUrl(Uri url)
        => url.IsAbsoluteUri && (url.Scheme == "wss" || (url.Scheme == "ws" && url.IsLoopback));

    public static async Task<IRelayTransport> ConnectAsync(Uri url, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (!IsAllowedUrl(url))
            throw new ArgumentException("Relay URL must use wss:// (ws:// only for loopback).", nameof(url));
        var ws = new ClientWebSocket();
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        try
        {
            await ws.ConnectAsync(url, ct);
            return new WebSocketRelayTransport(ws);
        }
        catch
        {
            ws.Dispose();
            throw;
        }
    }

    public async Task SendAsync(byte[] frame, CancellationToken ct)
    {
        await _sendGate.WaitAsync(ct);
        try { await _ws.SendAsync(frame, WebSocketMessageType.Binary, true, ct); }
        finally { _sendGate.Release(); }
    }

    public async Task<byte[]?> ReceiveAsync(CancellationToken ct)
    {
        var buf = new byte[16 * 1024];
        using var ms = new MemoryStream();
        while (true)
        {
            var r = await _ws.ReceiveAsync(buf, ct);
            if (r.MessageType == WebSocketMessageType.Close) return null;
            if (r.MessageType != WebSocketMessageType.Binary)
                throw new WebSocketException(WebSocketError.InvalidMessageType, "Binary frames only.");
            if (ms.Length + r.Count > MaxFrameBytes)
                throw new WebSocketException(WebSocketError.Faulted, "Frame too large.");
            ms.Write(buf, 0, r.Count);
            if (r.EndOfMessage) return ms.ToArray();
        }
    }

    public async Task CloseAsync()
    {
        if (_ws.State is not (WebSocketState.Open or WebSocketState.CloseReceived)) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", cts.Token);
        }
        catch { _ws.Abort(); }
    }

    public ValueTask DisposeAsync()
    {
        _ws.Dispose();
        _sendGate.Dispose();
        return ValueTask.CompletedTask;
    }
}
