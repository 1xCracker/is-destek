using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using Shared;

namespace Relay.Sessions;

/// <summary>
/// Pairs two WebSocket connections that present the same routing hash (Hello) and relays
/// Spake/Ciphertext frames between them byte-for-byte. Never sees or logs the raw session code,
/// and never logs the hash.
/// </summary>
public sealed class RelayHub
{
    public const int MaxFrameBytes = 4 * 1024 * 1024;
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromSeconds(300);
    public static readonly TimeSpan MaxTtl = TimeSpan.FromSeconds(300);
    public static readonly TimeSpan HelloTimeout = TimeSpan.FromSeconds(10);
    /// <summary>A paired room ends after this long, whatever the peers do (bounds resource use and forgotten rooms).</summary>
    public static readonly TimeSpan MaxRoomLifetime = TimeSpan.FromHours(2);

    private sealed class Room
    {
        public required WebSocket Host { get; init; }
        public WebSocket? Joiner;
        public readonly object Gate = new();
        public readonly SemaphoreSlim HostSend = new(1, 1);
        public readonly SemaphoreSlim JoinerSend = new(1, 1);
    }

    private readonly SessionRegistry _registry;
    private readonly ILogger<RelayHub> _log;
    private readonly ConcurrentDictionary<string, Room> _rooms = new();

    public RelayHub(SessionRegistry registry, ILogger<RelayHub> log)
    {
        _registry = registry;
        _log = log;
    }

    public async Task HandleAsync(WebSocket ws, CancellationToken ct)
    {
        string? hash = null;
        Room? room = null;
        bool isHost = false;
        var ttl = DefaultTtl;
        try
        {
            using (var helloCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                helloCts.CancelAfter(HelloTimeout);
                var data = await ReceiveFrameAsync(ws, 1024, helloCts.Token);
                Envelope? first = null;
                try { if (data is not null) first = Envelope.Parse(data); } catch (FormatException) { }
                string? candidate = null;
                if (first is { Type: MessageType.Hello } && first.Payload.Length == 64)
                    candidate = Encoding.ASCII.GetString(first.Payload);
                else if (first is { Type: MessageType.Create } && first.Payload.Length is 64 or 68)
                {
                    candidate = Encoding.ASCII.GetString(first.Payload, 0, 64);
                    isHost = true;
                    if (first.Payload.Length == 68)
                    {
                        var secs = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(first.Payload.AsSpan(64));
                        ttl = TimeSpan.FromSeconds(Math.Clamp(secs, 1u, (uint)MaxTtl.TotalSeconds));
                    }
                }
                if (!SessionCode.IsValidRoutingHash(candidate))
                {
                    await RejectAsync(ws, "InvalidHello", ct);
                    return;
                }
                hash = candidate!;
            }

            if (isHost)
            {
                var newRoom = new Room { Host = ws };
                if (!_registry.RegisterByHash(hash, ttl, Guid.NewGuid()))
                {
                    await RejectAsync(ws, nameof(JoinResult.AlreadyUsed), ct);
                    hash = null; // not the owner of an existing session
                    return;
                }
                // Ack first, publish the room second: a joiner can only find the room (and pair) after the
                // host has been told the code is live. SessionId empty (never echo the hash).
                try { await SendAsync(newRoom, ws, new Envelope(MessageType.Created, "", []).Serialize(), ct); }
                catch { _registry.RemoveByHash(hash); throw; }
                _rooms[hash] = newRoom;
                room = newRoom;
                _log.LogInformation("Host registered, awaiting peer");
            }
            else
            {
                var existing = _rooms.TryGetValue(hash, out var r) ? r : null;
                var result = existing is null ? JoinResult.NotFound : _registry.TryJoinByHash(hash, Guid.NewGuid());
                if (result != JoinResult.Paired)
                {
                    await RejectAsync(ws, result.ToString(), ct);
                    // Expired joiner kills the waiting host's session too.
                    if (result == JoinResult.Expired && existing is not null) await EndRoomAsync(hash, existing);
                    hash = null; // not the owner of the room; do not tear it down on exit
                    return;
                }
                room = existing!;
                room.Joiner = ws;
                _log.LogInformation("Peers paired");
                await SendAsync(room, ws, new Envelope(MessageType.Joined, "", []).Serialize(), ct);
                await SendAsync(room, room.Host, new Envelope(MessageType.Joined, "", []).Serialize(), ct);
            }

            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
            lifetime.CancelAfter(MaxRoomLifetime);
            while (true)
            {
                var data = await ReceiveFrameAsync(ws, MaxFrameBytes, lifetime.Token);
                if (data is null) break;
                Envelope env;
                try { env = Envelope.Parse(data); } catch (FormatException) { break; }
                if (env.Type == MessageType.Close) break;
                if (env.Type is not (MessageType.Spake or MessageType.Ciphertext)) break;
                var peer = isHost ? room.Joiner : room.Host;
                if (peer is null || peer.State != WebSocketState.Open) continue; // peer not yet joined: drop
                await SendAsync(room, peer, data, lifetime.Token);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or InvalidOperationException)
        {
            _log.LogDebug("Connection ended: {Kind}", ex.GetType().Name);
        }
        finally
        {
            if (hash is not null && room is not null) await EndRoomAsync(hash, room);
            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None); } catch { }
            }
        }
    }

    private async Task EndRoomAsync(string hash, Room room)
    {
        if (!_rooms.TryRemove(hash, out _)) return;
        _registry.RemoveByHash(hash);
        foreach (var peer in new[] { room.Host, room.Joiner })
        {
            if (peer is { State: WebSocketState.Open or WebSocketState.CloseReceived })
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await peer.CloseAsync(WebSocketCloseStatus.NormalClosure, "peer left", cts.Token);
                }
                catch { }
            }
        }
        _log.LogInformation("Session ended");
    }

    private static async Task SendAsync(Room room, WebSocket target, byte[] data, CancellationToken ct)
    {
        var gate = ReferenceEquals(target, room.Host) ? room.HostSend : room.JoinerSend;
        await gate.WaitAsync(ct);
        try { await target.SendAsync(data, WebSocketMessageType.Binary, true, ct); }
        finally { gate.Release(); }
    }

    private static async Task RejectAsync(WebSocket ws, string reason, CancellationToken ct)
    {
        var err = new Envelope(MessageType.Error, "", Encoding.UTF8.GetBytes(reason)).Serialize();
        await ws.SendAsync(err, WebSocketMessageType.Binary, true, ct);
        await ws.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, reason, ct);
    }

    /// <summary>Reads one whole message; null on close. Oversized messages abort the connection.</summary>
    private static async Task<byte[]?> ReceiveFrameAsync(WebSocket ws, int max, CancellationToken ct)
    {
        var buf = new byte[8192];
        using var ms = new MemoryStream();
        while (true)
        {
            var r = await ws.ReceiveAsync(buf, ct);
            if (r.MessageType == WebSocketMessageType.Close) return null;
            if (r.MessageType != WebSocketMessageType.Binary) throw new InvalidOperationException("Binary frames only.");
            if (ms.Length + r.Count > max) throw new InvalidOperationException("Frame too large.");
            ms.Write(buf, 0, r.Count);
            if (r.EndOfMessage) return ms.ToArray();
        }
    }
}
