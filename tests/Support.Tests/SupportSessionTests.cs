using Shared.Transport;
using System.Drawing;
using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;
using Shared;
using Support.Session;

namespace Support.Tests;

/// <summary>
/// Drives <see cref="SupportSession"/> (party B) against an in-memory relay and a scripted customer host
/// (real Spake2 party A + SecureChannel). The host only answers after it has seen what party B must send
/// first, so the handshake order is enforced, not just observed.
/// </summary>
public class SupportSessionTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private static readonly InputEvent Move = new(InputKind.MouseMove, 100, 200, 0, 0, false);
    private static readonly InputEvent KeyA = new(InputKind.Key, 0, 0, 0, 0x41, true);

    // ---------------- fakes ----------------

    private sealed class FakeTransport : IRelayTransport
    {
        private readonly Channel<byte[]?> _incoming = Channel.CreateUnbounded<byte[]?>();
        public readonly Channel<byte[]> Sent = Channel.CreateUnbounded<byte[]>();
        private readonly List<Envelope> _all = new();
        public Exception? FailReceiveWith;
        public volatile bool Closed, Disposed;

        public Task SendAsync(byte[] frame, CancellationToken ct)
        {
            if (Disposed) throw new ObjectDisposedException(nameof(FakeTransport));
            lock (_all) _all.Add(Envelope.Parse(frame));
            Sent.Writer.TryWrite(frame);
            return Task.CompletedTask;
        }

        public async Task<byte[]?> ReceiveAsync(CancellationToken ct)
        {
            var f = await _incoming.Reader.ReadAsync(ct);
            if (f is null && FailReceiveWith is not null) throw FailReceiveWith;
            return f;
        }

        public Task CloseAsync() { Closed = true; return Task.CompletedTask; }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }

        public void Deliver(MessageType t, byte[]? payload = null)
            => _incoming.Writer.TryWrite(new Envelope(t, "", payload ?? []).Serialize());
        public void DeliverEndOfStream() => _incoming.Writer.TryWrite(null);

        public async Task<Envelope> NextSentAsync()
        {
            using var cts = new CancellationTokenSource(Timeout);
            return Envelope.Parse(await Sent.Reader.ReadAsync(cts.Token));
        }

        public Envelope[] Snapshot() { lock (_all) return _all.ToArray(); }
    }

    private sealed class Harness
    {
        public readonly string Code = SessionCode.Generate();
        public readonly FakeTransport Transport = new();
        public readonly SupportSession Session;
        public readonly TaskCompletionSource<SupportEndReason> EndedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly Channel<(bool View, bool Control)> Access = Channel.CreateUnbounded<(bool, bool)>();
        public readonly Channel<(Rectangle Rect, byte[] Jpeg)> Tiles = Channel.CreateUnbounded<(Rectangle, byte[])>();
        public readonly Channel<Size> Screens = Channel.CreateUnbounded<Size>();
        public readonly TaskCompletionSource Blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Connects;
        public bool? ControlAtEnd;
        public SecureChannel? Host;
        public Task Connect = Task.CompletedTask;

        public Harness(Func<string, string>? hash = null)
        {
            Session = new SupportSession(_ =>
            {
                Interlocked.Increment(ref Connects);
                return Task.FromResult<IRelayTransport>(Transport);
            }, hash ?? (c => FakeHash(c)));
            Session.Ended += r => { ControlAtEnd = Session.ControlAllowed; EndedTcs.TrySetResult(r); };
            Session.AccessChanged += (v, c) => Access.Writer.TryWrite((v, c));
            Session.TileReceived += (r, j) => Tiles.Writer.TryWrite((r, j));
            Session.ScreenInfoReceived += s => Screens.Writer.TryWrite(s);
            Session.InputBlocked += () => Blocked.TrySetResult();
        }

        /// <summary>Cheap stand-in for the Argon2id routing hash (the real one is checked in one test).</summary>
        public static string FakeHash(string code) => new string('a', 52) + code;

        public void Start(CancellationToken ct = default) => Connect = Session.ConnectAsync(Code, ct);

        /// <summary>Hello, Joined, then SPAKE2 as party A with <paramref name="hostCode"/>. Returns true if party A verified B.</summary>
        public async Task<bool> HandshakeAsync(string? hostCode = null)
        {
            var hello = await Transport.NextSentAsync();
            Assert.Equal(MessageType.Hello, hello.Type);
            Transport.Deliver(MessageType.Joined);

            var host = new Spake2(hostCode ?? Code, isClient: true);
            var pB = await Transport.NextSentAsync();           // B must send its point before seeing A's
            Assert.Equal(MessageType.Spake, pB.Type);
            Assert.Equal(65, pB.Payload.Length);
            Transport.Deliver(MessageType.Spake, host.Start());
            var tagB = await Transport.NextSentAsync();         // B must send its tag before seeing A's
            Assert.Equal(MessageType.Spake, tagB.Type);
            Assert.Equal(32, tagB.Payload.Length);
            var res = host.Finish(pB.Payload);
            Transport.Deliver(MessageType.Spake, res.ConfirmationTag);
            if (!host.VerifyPeerConfirmation(tagB.Payload, out var key)) return false;
            Host = new SecureChannel(key, isClient: true);
            return true;
        }

        public void DeliverSecure(ChannelMessageKind kind, byte[] body)
            => Transport.Deliver(MessageType.Ciphertext, Host!.Seal(ChannelMessage.Encode(kind, body)));

        public async Task GrantAsync(bool view, bool control)
        {
            DeliverSecure(ChannelMessageKind.Access, ChannelMessage.AccessBody(view, control));
            using var cts = new CancellationTokenSource(Timeout);
            await Access.Reader.ReadAsync(cts.Token);
        }

        public async Task<(ChannelMessageKind Kind, byte[] Body)> NextSecureAsync()
        {
            var env = await Transport.NextSentAsync();
            Assert.Equal(MessageType.Ciphertext, env.Type);
            return ChannelMessage.Decode(Host!.Open(env.Payload));
        }

        public async Task<SupportEndReason> EndedAsync() => await EndedTcs.Task.WaitAsync(Timeout);

        public async Task<SupportEndReason> ConnectedAsync()
        {
            Assert.True(await HandshakeAsync());
            await Connect.WaitAsync(Timeout);
            return Session.EndReason;
        }
    }

    // ---------------- routing (R2) ----------------

    [Fact]
    public async Task Hello_carries_the_real_routing_hash_of_the_normalized_code()
    {
        var code = SessionCode.Generate();
        var h = new Harness(SessionCode.HashForRouting);
        h.Session.ConnectAsync(SessionCode.FormatForDisplay(code), CancellationToken.None).Ignore();
        var hello = await h.Transport.NextSentAsync();
        Assert.Equal(MessageType.Hello, hello.Type);
        Assert.Equal("", hello.SessionId);
        Assert.Equal(SessionCode.HashForRouting(code), Encoding.ASCII.GetString(hello.Payload));
        h.Session.Disconnect();
        await h.EndedAsync();
    }

    [Fact]
    public async Task Hash_runs_off_the_calling_thread_while_state_shows_connecting()
    {
        using var gate = new ManualResetEventSlim(false);
        int hashThread = 0;
        var h = new Harness(c => { hashThread = Environment.CurrentManagedThreadId; gate.Wait(Timeout); return Harness.FakeHash(c); });
        int caller = Environment.CurrentManagedThreadId;

        h.Start();
        Assert.Equal(SupportSessionState.Connecting, h.Session.State);   // visible before the hash finishes
        Assert.False(h.Connect.IsCompleted);
        Assert.Equal(0, h.Connects);
        gate.Set();

        var hello = await h.Transport.NextSentAsync();
        Assert.NotEqual(0, hashThread);
        Assert.NotEqual(caller, hashThread);
        Assert.Equal(Harness.FakeHash(h.Code), Encoding.ASCII.GetString(hello.Payload));
        h.Session.Disconnect();
        await h.EndedAsync();
    }

    [Theory]
    [InlineData("")]
    [InlineData("12345")]
    [InlineData("1234-5678-901a")]
    [InlineData("1234567890123")]
    public async Task Invalid_code_is_rejected_before_any_hash_or_network_use(string code)
    {
        int hashed = 0;
        var h = new Harness(c => { Interlocked.Increment(ref hashed); return Harness.FakeHash(c); });
        await Assert.ThrowsAsync<ArgumentException>(() => h.Session.ConnectAsync(code, CancellationToken.None));
        Assert.Equal(0, hashed);
        Assert.Equal(0, h.Connects);
        Assert.Empty(h.Transport.Snapshot());
    }

    [Theory]
    [InlineData("NotFound", SupportEndReason.CodeInvalid)]
    [InlineData("InvalidHello", SupportEndReason.CodeInvalid)]
    [InlineData("AlreadyUsed", SupportEndReason.CodeUsed)]
    [InlineData("Expired", SupportEndReason.CodeExpired)]
    [InlineData("Other", SupportEndReason.RelayError)]
    public async Task Relay_error_after_hello_ends_with_the_mapped_reason(string reason, SupportEndReason expected)
    {
        var h = new Harness();
        h.Start();
        await h.Transport.NextSentAsync();
        h.Transport.Deliver(MessageType.Error, Encoding.UTF8.GetBytes(reason));
        Assert.Equal(expected, await h.EndedAsync());
        await h.Connect.WaitAsync(Timeout);
        Assert.Equal(SupportSessionState.Ended, h.Session.State);
        Assert.False(h.Session.ControlAllowed);
    }

    // ---------------- handshake (R1) ----------------

    [Fact]
    public async Task Party_B_sends_point_then_tag_and_is_connected_only_after_verifying_A()
    {
        var h = new Harness();
        var states = new List<SupportSessionState>();
        h.Session.StateChanged += s => { lock (states) states.Add(s); };
        h.Start();
        Assert.Equal(SupportEndReason.None, await h.ConnectedAsync());
        Assert.Equal(SupportSessionState.WaitingForAccess, h.Session.State);
        lock (states)
            Assert.Equal([SupportSessionState.Connecting, SupportSessionState.Securing, SupportSessionState.WaitingForAccess], states);
        Assert.Equal([MessageType.Hello, MessageType.Spake, MessageType.Spake], h.Transport.Snapshot().Select(e => e.Type));
        Assert.False(h.Session.ViewAllowed);
        Assert.False(h.Session.ControlAllowed);

        // The channel keys match the host's: a sealed record from the host opens on the support side.
        await h.GrantAsync(view: true, control: false);
        Assert.True(h.Session.ViewAllowed);
        h.Session.Disconnect();
        await h.EndedAsync();
    }

    [Fact]
    public async Task Wrong_code_fails_verification_and_nothing_more_is_sent()
    {
        var h = new Harness();
        h.Start();
        string other = SessionCode.Generate();
        Assert.False(await h.HandshakeAsync(hostCode: other));
        Assert.Equal(SupportEndReason.AuthenticationFailed, await h.EndedAsync());
        await h.Connect.WaitAsync(Timeout);
        Assert.Equal([MessageType.Hello, MessageType.Spake, MessageType.Spake], h.Transport.Snapshot().Select(e => e.Type));
        Assert.True(h.Transport.Disposed);
        Assert.False(h.Session.ControlAllowed);
    }

    [Fact]
    public async Task Invalid_peer_point_fails_without_sending_a_tag()
    {
        var h = new Harness();
        h.Start();
        await h.Transport.NextSentAsync();
        h.Transport.Deliver(MessageType.Joined);
        var pB = await h.Transport.NextSentAsync();
        Assert.Equal(MessageType.Spake, pB.Type);
        h.Transport.Deliver(MessageType.Spake, new byte[65]);   // not a P-256 point
        Assert.Equal(SupportEndReason.AuthenticationFailed, await h.EndedAsync());
        Assert.Equal([MessageType.Hello, MessageType.Spake], h.Transport.Snapshot().Select(e => e.Type));
    }

    [Fact]
    public async Task Ciphertext_during_the_handshake_is_a_protocol_error()
    {
        var h = new Harness();
        h.Start();
        await h.Transport.NextSentAsync();
        h.Transport.Deliver(MessageType.Joined);
        await h.Transport.NextSentAsync();
        h.Transport.Deliver(MessageType.Ciphertext, new byte[40]);
        Assert.Equal(SupportEndReason.ProtocolError, await h.EndedAsync());
        Assert.Equal([MessageType.Hello, MessageType.Spake], h.Transport.Snapshot().Select(e => e.Type));
    }

    [Fact]
    public async Task Peer_leaving_during_the_handshake_ends_the_session()
    {
        var h = new Harness();
        h.Start();
        await h.Transport.NextSentAsync();
        h.Transport.Deliver(MessageType.Joined);
        await h.Transport.NextSentAsync();
        h.Transport.DeliverEndOfStream();
        Assert.Equal(SupportEndReason.PeerLeft, await h.EndedAsync());
    }

    // ---------------- control gate (R4) ----------------

    [Fact]
    public async Task Input_before_access_is_dropped_not_queued()
    {
        var h = new Harness();
        h.Start();
        await h.ConnectedAsync();

        h.Session.SendInput(KeyA);                // no Access yet: dropped
        await h.GrantAsync(view: true, control: false);
        h.Session.SendInput(KeyA);                // view only: dropped
        await h.GrantAsync(view: true, control: true);
        Assert.True(h.Session.ControlAllowed);
        h.Session.SendInput(Move);

        var (kind, body) = await h.NextSecureAsync();
        Assert.Equal(ChannelMessageKind.Input, kind);
        Assert.Equal(Move, InputEvent.Parse(body));   // the first record is the only allowed event
        h.Session.Disconnect();
        await h.EndedAsync();
        Assert.Single(h.Transport.Snapshot(), e => e.Type == MessageType.Ciphertext);
    }

    [Fact]
    public async Task Control_without_view_is_treated_as_no_control()
    {
        var h = new Harness();
        h.Start();
        await h.ConnectedAsync();
        h.DeliverSecure(ChannelMessageKind.Access, [ChannelMessage.ControlFlag]);
        using var cts = new CancellationTokenSource(Timeout);
        var (view, control) = await h.Access.Reader.ReadAsync(cts.Token);
        Assert.False(view);
        Assert.False(control);
        Assert.False(h.Session.ControlAllowed);
        h.Session.SendInput(KeyA);
        h.Session.Disconnect();
        await h.EndedAsync();
        Assert.DoesNotContain(h.Transport.Snapshot(), e => e.Type == MessageType.Ciphertext);
    }

    [Fact]
    public async Task Revoked_control_stops_input()
    {
        var h = new Harness();
        h.Start();
        await h.ConnectedAsync();
        await h.GrantAsync(view: true, control: true);
        h.Session.SendInput(Move);
        Assert.Equal(ChannelMessageKind.Input, (await h.NextSecureAsync()).Kind);

        await h.GrantAsync(view: true, control: false);
        Assert.False(h.Session.ControlAllowed);
        h.Session.SendInput(KeyA);
        h.Session.Disconnect();
        await h.EndedAsync();
        Assert.Single(h.Transport.Snapshot(), e => e.Type == MessageType.Ciphertext);
    }

    [Theory]
    [InlineData("close")]
    [InlineData("eof")]
    [InlineData("error")]
    [InlineData("network")]
    [InlineData("disconnect")]
    public async Task Every_way_out_clears_control_and_later_input_is_dropped(string how)
    {
        var h = new Harness();
        h.Start();
        await h.ConnectedAsync();
        await h.GrantAsync(view: true, control: true);
        Assert.True(h.Session.ControlAllowed);

        switch (how)
        {
            case "close": h.Transport.Deliver(MessageType.Close); break;
            case "eof": h.Transport.DeliverEndOfStream(); break;
            case "error": h.Transport.Deliver(MessageType.Error, Encoding.UTF8.GetBytes("Expired")); break;
            case "network":
                h.Transport.FailReceiveWith = new WebSocketException("gone");
                h.Transport.DeliverEndOfStream();
                break;
            case "disconnect": h.Session.Disconnect(); break;
        }
        var reason = await h.EndedAsync();
        Assert.Equal(how switch
        {
            "close" or "eof" => SupportEndReason.PeerLeft,
            "error" => SupportEndReason.CodeExpired,
            "network" => SupportEndReason.NetworkError,
            _ => SupportEndReason.LocalDisconnect,
        }, reason);
        Assert.False(h.ControlAtEnd);
        Assert.False(h.Session.ControlAllowed);
        Assert.False(h.Session.ViewAllowed);

        h.Session.SendInput(Move);
        await Task.Delay(50);
        Assert.DoesNotContain(h.Transport.Snapshot(), e => e.Type == MessageType.Ciphertext);
        Assert.True(h.Transport.Disposed);
    }

    [Fact]
    public async Task Out_of_range_input_is_rejected()
    {
        var h = new Harness();
        Assert.Throws<ArgumentException>(() => h.Session.SendInput(new InputEvent(InputKind.MouseMove, 70000, 0, 0, 0, false)));
        Assert.Throws<ArgumentNullException>(() => h.Session.SendInput(null!));
        await Task.CompletedTask;
    }

    // ---------------- inbound messages ----------------

    [Fact]
    public async Task Tiles_and_screen_info_are_surfaced_only_after_view_is_granted()
    {
        var h = new Harness();
        h.Start();
        await h.ConnectedAsync();
        var tile = TileFrame.Encode(new Rectangle(1, 2, 8, 8), [0xFF, 0xD8, 0xFF, 0xD9]);
        h.DeliverSecure(ChannelMessageKind.Tile, tile);   // before view: dropped
        await h.GrantAsync(view: true, control: false);
        Assert.Equal(SupportSessionState.Active, h.Session.State);
        h.DeliverSecure(ChannelMessageKind.ScreenInfo, ChannelMessage.ScreenInfoBody(new Size(1920, 1080)));
        h.DeliverSecure(ChannelMessageKind.Tile, tile);

        using var cts = new CancellationTokenSource(Timeout);
        Assert.Equal(new Size(1920, 1080), await h.Screens.Reader.ReadAsync(cts.Token));
        Assert.Equal(new Size(1920, 1080), h.Session.RemoteSize);
        var (rect, jpeg) = await h.Tiles.Reader.ReadAsync(cts.Token);
        Assert.Equal(new Rectangle(1, 2, 8, 8), rect);
        Assert.Equal(4, jpeg.Length);
        Assert.False(h.Tiles.Reader.TryRead(out _));
        h.Session.Disconnect();
        await h.EndedAsync();
    }

    [Fact]
    public async Task Input_blocked_notice_is_surfaced()
    {
        var h = new Harness();
        h.Start();
        await h.ConnectedAsync();
        await h.GrantAsync(view: true, control: true);
        h.DeliverSecure(ChannelMessageKind.InputBlocked, []);
        await h.Blocked.Task.WaitAsync(Timeout);
        h.Session.Disconnect();
        await h.EndedAsync();
    }

    public static TheoryData<ChannelMessageKind, byte[]> BadMessages => new()
    {
        { ChannelMessageKind.Input, KeyA.Serialize() },                     // the host never sends input
        { ChannelMessageKind.Access, [] },
        { ChannelMessageKind.Access, [0x07] },                              // unknown flag bit
        { ChannelMessageKind.Access, [1, 2] },
        { ChannelMessageKind.ScreenInfo, [1, 2, 3] },
        { ChannelMessageKind.ScreenInfo, ChannelMessage.ScreenInfoBody(new Size(100_000, 1080)) },   // above the canvas bound
        { ChannelMessageKind.ScreenInfo, ChannelMessage.ScreenInfoBody(new Size(8193, 1080)) },      // one above the cap
        { ChannelMessageKind.ScreenInfo, ChannelMessage.ScreenInfoBody(new Size(1920, 8193)) },
        { ChannelMessageKind.InputBlocked, [1] },
    };

    [Theory]
    [MemberData(nameof(BadMessages))]
    public async Task Malformed_or_unexpected_channel_messages_are_protocol_errors(ChannelMessageKind kind, byte[] body)
    {
        var h = new Harness();
        h.Start();
        await h.ConnectedAsync();
        await h.GrantAsync(view: true, control: true);
        h.DeliverSecure(kind, body);
        Assert.Equal(SupportEndReason.ProtocolError, await h.EndedAsync());
        Assert.False(h.Session.ControlAllowed);
    }

    [Fact]
    public async Task Malformed_tile_after_view_is_a_protocol_error()
    {
        var h = new Harness();
        h.Start();
        await h.ConnectedAsync();
        await h.GrantAsync(view: true, control: false);
        h.DeliverSecure(ChannelMessageKind.Tile, new byte[TileFrame.HeaderSize]);   // too short
        Assert.Equal(SupportEndReason.ProtocolError, await h.EndedAsync());
    }

    [Fact]
    public async Task Tampered_record_is_a_protocol_error()
    {
        var h = new Harness();
        h.Start();
        await h.ConnectedAsync();
        var record = h.Host!.Seal(ChannelMessage.Encode(ChannelMessageKind.Access, ChannelMessage.AccessBody(true, true)));
        record[^1] ^= 0x01;
        h.Transport.Deliver(MessageType.Ciphertext, record);
        Assert.Equal(SupportEndReason.ProtocolError, await h.EndedAsync());
        Assert.False(h.Session.ControlAllowed);
    }

    [Fact]
    public async Task Screen_info_at_the_cap_is_accepted()
    {
        Assert.Equal(8192, SupportSession.MaxScreenDimension);
        var h = new Harness();
        h.Start();
        await h.ConnectedAsync();
        await h.GrantAsync(view: true, control: false);
        h.DeliverSecure(ChannelMessageKind.ScreenInfo, ChannelMessage.ScreenInfoBody(new Size(8192, 8192)));
        using var cts = new CancellationTokenSource(Timeout);
        Assert.Equal(new Size(8192, 8192), await h.Screens.Reader.ReadAsync(cts.Token));
        Assert.Equal(SupportEndReason.None, h.Session.EndReason);
        h.Session.Disconnect();
        Assert.Equal(SupportEndReason.LocalDisconnect, await h.EndedAsync());
    }

    // ---------------- end ordering ----------------

    [Fact]
    public async Task End_reason_is_never_default_once_the_end_flag_is_observed()
    {
        for (int round = 0; round < 200; round++)
        {
            var h = new Harness();
            using var go = new ManualResetEventSlim(false);
            bool sawDefault = false, sawEnd = false;
            var reader = Task.Run(() =>
            {
                go.Wait();
                var spin = System.Diagnostics.Stopwatch.StartNew();
                while (spin.Elapsed < TimeSpan.FromSeconds(5))
                {
                    if (!h.Session.HasEnded) continue;
                    sawEnd = true;
                    if (h.Session.EndReason == SupportEndReason.None) sawDefault = true;
                    return;
                }
            });
            var writers = Enumerable.Range(0, 4).Select(_ => Task.Run(() => { go.Wait(); h.Session.Disconnect(); })).ToArray();
            go.Set();
            await Task.WhenAll(writers);
            await reader.WaitAsync(Timeout);
            Assert.True(sawEnd);
            Assert.False(sawDefault, $"EndReason was None after the end flag was set (round {round})");
            Assert.Equal(SupportEndReason.LocalDisconnect, h.Session.EndReason);
        }
    }

    [Fact]
    public async Task End_flag_is_not_visible_while_the_reason_is_being_written()
    {
        // Deterministic version of the race: pause End() right after it has claimed the end.
        var h = new Harness();
        using var inWindow = new ManualResetEventSlim(false);
        using var resume = new ManualResetEventSlim(false);
        h.Session.EndClaimedHook = () => { inWindow.Set(); resume.Wait(Timeout); };
        var writer = Task.Run(() => h.Session.Disconnect());
        Assert.True(inWindow.Wait(Timeout));
        // Inside the window: either the end is not visible yet, or it is visible with its real reason.
        Assert.False(h.Session.HasEnded && h.Session.EndReason == SupportEndReason.None);
        Assert.False(h.Session.HasEnded);
        resume.Set();
        await writer.WaitAsync(Timeout);
        Assert.True(h.Session.HasEnded);
        Assert.Equal(SupportEndReason.LocalDisconnect, h.Session.EndReason);
    }

    [Fact]
    public async Task Finished_session_releases_its_cancellation_source_and_send_gate()
    {
        var h = new Harness();
        h.Start();
        await h.ConnectedAsync();
        h.Session.Disconnect();
        await h.EndedAsync();
        await h.Session.Completion.WaitAsync(Timeout);
        Assert.True(h.Session.ResourcesReleased);
        // Calls after the end stay harmless.
        h.Session.Disconnect();
        h.Session.SendInput(Move);
    }

    // ---------------- exit (R7) ----------------

    [Fact]
    public async Task Disconnect_with_the_channel_up_sends_close_and_disposes_the_transport()
    {
        var h = new Harness();
        h.Start();
        await h.ConnectedAsync();
        h.Session.Disconnect();
        Assert.Equal(SupportEndReason.LocalDisconnect, await h.EndedAsync());
        await h.Session.Completion.WaitAsync(Timeout);
        Assert.Equal(MessageType.Close, h.Transport.Snapshot()[^1].Type);
        Assert.True(h.Transport.Closed);
        Assert.True(h.Transport.Disposed);
        Assert.Equal(SupportSessionState.Ended, h.Session.State);
    }

    [Fact]
    public async Task Cancellation_ends_the_session()
    {
        using var cts = new CancellationTokenSource();
        var h = new Harness();
        h.Start(cts.Token);
        await h.Transport.NextSentAsync();
        cts.Cancel();
        Assert.Equal(SupportEndReason.Cancelled, await h.EndedAsync());
        Assert.True(h.Transport.Disposed);
    }

    [Fact]
    public async Task A_session_connects_only_once()
    {
        var h = new Harness();
        h.Start();
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Session.ConnectAsync(h.Code, CancellationToken.None));
        h.Session.Disconnect();
        await h.EndedAsync();
    }
}

internal static class TaskExtensions
{
    public static void Ignore(this Task t) => t.ContinueWith(_ => { }, TaskScheduler.Default);
}
