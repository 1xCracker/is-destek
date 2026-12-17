using Shared.Transport;
using System.Drawing;
using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;
using Client.Input;
using Client.Session;
using Shared;

namespace Client.Tests;

/// <summary>
/// Drives <see cref="ClientSession"/> against an in-memory relay and a scripted support peer
/// (real Spake2 party B + SecureChannel), so the consent gate and every access-clearing path
/// run through the production code.
/// </summary>
public class ClientSessionTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    // ---------------- fakes ----------------

    private sealed class FakeTransport : IRelayTransport
    {
        private readonly Channel<byte[]?> _incoming = Channel.CreateUnbounded<byte[]?>();
        public readonly Channel<byte[]> Sent = Channel.CreateUnbounded<byte[]>();
        public readonly List<Envelope> AllSent = new();
        public readonly System.Collections.Concurrent.ConcurrentQueue<string> Log = new();
        public Exception? FailReceiveWith;
        /// <summary>Every attempted Ciphertext record in seal order, with whether it was delivered.</summary>
        public readonly List<(Envelope Env, bool Delivered)> Attempts = new();
        public int FailNextCiphertextSends;
        public bool Closed;

        public Task SendAsync(byte[] frame, CancellationToken ct)
        {
            var parsed = Envelope.Parse(frame);
            if (parsed.Type == MessageType.Ciphertext)
            {
                bool fail = Interlocked.Decrement(ref FailNextCiphertextSends) >= 0;
                lock (Attempts) Attempts.Add((parsed, !fail));
                if (fail) throw new WebSocketException("send failed");
            }
            lock (AllSent) AllSent.Add(Envelope.Parse(frame));
            Log.Enqueue("send:" + Envelope.Parse(frame).Type);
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
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public void Deliver(MessageType t, byte[]? payload = null)
            => _incoming.Writer.TryWrite(new Envelope(t, "", payload ?? []).Serialize());
        public void DeliverEndOfStream() => _incoming.Writer.TryWrite(null);

        public async Task<Envelope> NextSentAsync()
        {
            using var cts = new CancellationTokenSource(Timeout);
            return Envelope.Parse(await Sent.Reader.ReadAsync(cts.Token));
        }

        public Envelope[] Snapshot() { lock (AllSent) return AllSent.ToArray(); }
    }

    private sealed class FakeConsent : IConsentPrompt
    {
        private readonly TaskCompletionSource<ConsentDecision> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;
        public void Answer(ConsentDecision d) => _answer.TrySetResult(d);

        public async Task<ConsentDecision> RequestAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            Asked.TrySetResult();
            return await _answer.Task.WaitAsync(ct);
        }
    }

    private sealed class FakeFrames : IFrameSource
    {
        public Rectangle MonitorBounds { get; } = new(0, 0, 1920, 1080);
        public int Runs;
        public bool Stopped;
        public readonly TaskCompletionSource<int> Selected = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void SelectMonitor(int index) => Selected.TrySetResult(index);

        public async Task RunAsync(Func<byte[], CancellationToken, Task> sendTile, CancellationToken ct)
        {
            Interlocked.Increment(ref Runs);
            try
            {
                await sendTile(TileFrame.Encode(new Rectangle(0, 0, 8, 8), [0xFF, 0xD8, 0xFF, 0xD9]), ct);
                await Task.Delay(System.Threading.Timeout.Infinite, ct);
            }
            finally { Stopped = true; }
        }
    }

    private sealed class Harness
    {
        public readonly string Code = SessionCode.Generate();
        public readonly FakeTransport Transport = new();
        public readonly FakeConsent Consent = new();
        public readonly FakeFrames Frames = new();
        public readonly List<InputInjector.NativeInput[]> Injected = new();
        public readonly Channel<InjectionResult> Processed = Channel.CreateUnbounded<InjectionResult>();
        public readonly ClientSession Session;
        public readonly List<string> Shown = new();
        public SecureChannel? Support;
        private byte[]? _key;
        public Task Run = Task.CompletedTask;

        public Harness(Func<InputInjector.NativeInput[], (int, int)>? send = null)
        {
            var injector = new InputInjector(send ?? (inputs => { Transport.Log.Enqueue("inject"); lock (Injected) Injected.Add(inputs); return (inputs.Length, 0); }));
            Session = new ClientSession(_ => Task.FromResult<IRelayTransport>(Transport), Consent, injector, Frames);
            Session.CodeReady += c => { lock (Shown) Shown.Add(c); };
            Session.InputProcessed += r => Processed.Writer.TryWrite(r);
        }

        public void Start(CancellationToken ct = default) => Run = Session.RunAsync(Code, ct);

        /// <summary>Create/Created/Joined then SPAKE2 as party B with <paramref name="supportCode"/>.</summary>
        public async Task<bool> HandshakeAsync(string? supportCode = null)
        {
            var create = await Transport.NextSentAsync();
            Assert.Equal(MessageType.Create, create.Type);
            Transport.Deliver(MessageType.Created);
            Transport.Deliver(MessageType.Joined);

            var sup = new Spake2(supportCode ?? Code, isClient: false);
            var pA = await Transport.NextSentAsync();
            Assert.Equal(MessageType.Spake, pA.Type);
            Transport.Deliver(MessageType.Spake, sup.Start());
            var res = sup.Finish(pA.Payload);
            var tagA = await Transport.NextSentAsync();
            Assert.Equal(MessageType.Spake, tagA.Type);
            Transport.Deliver(MessageType.Spake, res.ConfirmationTag);
            if (!sup.VerifyPeerConfirmation(tagA.Payload, out var key)) return false;
            _key = (byte[])key.Clone();
            Support = new SecureChannel(key, isClient: false);
            return true;
        }

        public async Task<(ChannelMessageKind Kind, byte[] Body)> NextSecureAsync()
        {
            var env = await Transport.NextSentAsync();
            Assert.Equal(MessageType.Ciphertext, env.Type);
            return ChannelMessage.Decode(Support!.Open(env.Payload));
        }

        /// <summary>Full happy path up to the Access message; returns its flags byte.</summary>
        public async Task<byte> ActivateAsync(ConsentDecision decision)
        {
            Start();
            Assert.True(await HandshakeAsync());
            await Consent.Asked.Task.WaitAsync(Timeout);
            Consent.Answer(decision);
            var (kind, body) = await NextSecureAsync();
            Assert.Equal(ChannelMessageKind.Access, kind);
            return body[0];
        }

        /// <summary>Flags of every Access message the client has sent so far, in order (independent decoder).</summary>
        public byte[] AccessFlagsSent()
        {
            // Decode every attempted record in order (the counter advances on failed sends too),
            // report only delivered Access messages.
            using var observer = new SecureChannel(_key!, isClient: false);
            (Envelope Env, bool Delivered)[] attempts;
            lock (Transport.Attempts) attempts = Transport.Attempts.ToArray();
            return attempts
                .Select(a => (Msg: ChannelMessage.Decode(observer.Open(a.Env.Payload)), a.Delivered))
                .Where(x => x.Delivered && x.Msg.Kind == ChannelMessageKind.Access)
                .Select(x => x.Msg.Body.Single()).ToArray();
        }

        public async Task WaitForAccessCountAsync(int n)
        {
            var deadline = DateTime.UtcNow + Timeout;
            while (AccessFlagsSent().Length < n && DateTime.UtcNow < deadline) await Task.Delay(10);
        }

        public void SendInput(InputEvent e)
            => Transport.Deliver(MessageType.Ciphertext,
                Support!.Seal(ChannelMessage.Encode(ChannelMessageKind.Input, e.Serialize())));

        public void SendSelectMonitor(int index)
            => Transport.Deliver(MessageType.Ciphertext,
                Support!.Seal(ChannelMessage.Encode(ChannelMessageKind.SelectMonitor, ChannelMessage.SelectMonitorBody(index))));

        public async Task<InjectionResult> NextProcessedAsync()
        {
            using var cts = new CancellationTokenSource(Timeout);
            return await Processed.Reader.ReadAsync(cts.Token);
        }

        public async Task FinishAsync() => await Run.WaitAsync(Timeout);
    }

    private static readonly InputEvent KeyA = new(InputKind.Key, 0, 0, 0, 0x41, true);

    // ---------------- Ruling D: code shown only after Created ----------------

    [Fact]
    public async Task Sends_routing_hash_and_shows_code_only_after_Created()
    {
        var h = new Harness();
        h.Start();
        var create = await h.Transport.NextSentAsync();
        Assert.Equal(MessageType.Create, create.Type);
        Assert.Equal(SessionCode.HashForRouting(h.Code), Encoding.ASCII.GetString(create.Payload));
        Assert.DoesNotContain(h.Code, Encoding.ASCII.GetString(create.Payload));
        Assert.Empty(h.Shown);
        Assert.Equal(ClientSessionState.Connecting, h.Session.State);

        h.Transport.Deliver(MessageType.Created);
        var deadline = DateTime.UtcNow + Timeout;
        while (h.Session.State != ClientSessionState.WaitingForPeer && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert.Equal(new[] { SessionCode.FormatForDisplay(h.Code) }, h.Shown);

        h.Session.Disconnect();
        await h.FinishAsync();
    }

    [Theory]
    [InlineData("AlreadyUsed", SessionEndReason.CodeUsed)]
    [InlineData("Expired", SessionEndReason.CodeExpired)]
    [InlineData("NotFound", SessionEndReason.CodeInvalid)]
    [InlineData("Something", SessionEndReason.RelayError)]
    public async Task Relay_error_on_create_never_shows_code(string reason, SessionEndReason expected)
    {
        var h = new Harness();
        h.Start();
        await h.Transport.NextSentAsync();
        h.Transport.Deliver(MessageType.Error, Encoding.UTF8.GetBytes(reason));
        await h.FinishAsync();
        Assert.Empty(h.Shown);
        Assert.Equal(expected, h.Session.EndReason);
        Assert.Equal(0, h.Consent.Calls);
    }

    [Fact]
    public async Task Invalid_code_is_rejected_before_any_network_use()
    {
        var h = new Harness();
        await Assert.ThrowsAsync<ArgumentException>(() => h.Session.RunAsync("12345", default));
        Assert.Empty(h.Transport.Snapshot());
    }

    // ---------------- Ruling C: Spake verify gate ----------------

    [Fact]
    public async Task Wrong_code_fails_verification_and_nothing_more_is_sent()
    {
        var h = new Harness();
        h.Start();
        string other;
        do other = SessionCode.Generate(); while (other == h.Code);
        Assert.False(await h.HandshakeAsync(other));
        await h.FinishAsync();

        Assert.Equal(SessionEndReason.AuthenticationFailed, h.Session.EndReason);
        Assert.Equal(new[] { MessageType.Create, MessageType.Spake, MessageType.Spake },
            h.Transport.Snapshot().Select(e => e.Type));
        Assert.Equal(0, h.Consent.Calls);
        Assert.Equal(0, h.Frames.Runs);
        Assert.False(h.Session.Access.ControlAllowed);
        Assert.True(h.Transport.Closed);
    }

    [Fact]
    public async Task Invalid_peer_point_fails_without_further_sends()
    {
        var h = new Harness();
        h.Start();
        await h.Transport.NextSentAsync();
        h.Transport.Deliver(MessageType.Created);
        h.Transport.Deliver(MessageType.Joined);
        await h.Transport.NextSentAsync(); // pA
        h.Transport.Deliver(MessageType.Spake, new byte[65]); // not a curve point
        await h.FinishAsync();
        Assert.Equal(SessionEndReason.AuthenticationFailed, h.Session.EndReason);
        Assert.Equal(new[] { MessageType.Create, MessageType.Spake }, h.Transport.Snapshot().Select(e => e.Type));
    }

    [Fact]
    public async Task Ciphertext_before_handshake_is_a_protocol_error()
    {
        var h = new Harness();
        h.Start();
        await h.Transport.NextSentAsync();
        h.Transport.Deliver(MessageType.Created);
        h.Transport.Deliver(MessageType.Joined);
        await h.Transport.NextSentAsync(); // pA
        h.Transport.Deliver(MessageType.Ciphertext, new byte[40]);
        await h.FinishAsync();
        Assert.Equal(SessionEndReason.ProtocolError, h.Session.EndReason);
        Assert.Equal(0, h.Consent.Calls);
    }

    // ---------------- Ruling B / A: consent decides access ----------------

    [Fact]
    public async Task Nothing_flows_and_input_is_dropped_while_consent_is_pending()
    {
        var h = new Harness();
        h.Start();
        Assert.True(await h.HandshakeAsync());
        await h.Consent.Asked.Task.WaitAsync(Timeout);
        Assert.Equal(ClientSessionState.AwaitingConsent, h.Session.State);

        h.SendInput(KeyA);
        Assert.Equal(InjectionResult.NotAllowed, await h.NextProcessedAsync());
        Assert.Empty(h.Injected);
        Assert.Equal(0, h.Frames.Runs);
        Assert.DoesNotContain(h.Transport.Snapshot(), e => e.Type == MessageType.Ciphertext);

        // The stale input must not be replayed after a later grant.
        h.Consent.Answer(new ConsentDecision(true, true));
        var (kind, _) = await h.NextSecureAsync();
        Assert.Equal(ChannelMessageKind.Access, kind);
        Assert.Empty(h.Injected);

        h.Session.Disconnect();
        await h.FinishAsync();
    }

    [Fact]
    public async Task Denied_consent_ends_session_without_access()
    {
        var h = new Harness();
        h.Start();
        Assert.True(await h.HandshakeAsync());
        await h.Consent.Asked.Task.WaitAsync(Timeout);
        h.Consent.Answer(ConsentDecision.None);
        await h.FinishAsync();

        Assert.Equal(SessionEndReason.ConsentDenied, h.Session.EndReason);
        Assert.False(h.Session.Access.ViewAllowed);
        Assert.False(h.Session.Access.ControlAllowed);
        Assert.Equal(0, h.Frames.Runs);
        Assert.DoesNotContain(h.Transport.Snapshot(), e => e.Type == MessageType.Ciphertext);
        Assert.Equal(MessageType.Close, h.Transport.Snapshot()[^1].Type);
    }

    [Fact]
    public async Task View_only_streams_tiles_but_never_injects()
    {
        var h = new Harness();
        var flags = await h.ActivateAsync(new ConsentDecision(true, false));
        Assert.Equal(ChannelMessage.ViewFlag, flags);
        Assert.True(h.Session.Access.ViewAllowed);
        Assert.False(h.Session.Access.ControlAllowed);

        var (k1, info) = await h.NextSecureAsync();
        Assert.Equal(ChannelMessageKind.ScreenInfo, k1);
        Assert.Equal(new Size(1920, 1080), ChannelMessage.DecodeScreenInfo(info));
        var (k2, monitors) = await h.NextSecureAsync();
        Assert.Equal(ChannelMessageKind.MonitorList, k2);
        Assert.Equal(0, ChannelMessage.DecodeMonitorList(monitors).Current);
        var (k3, _) = await h.NextSecureAsync();
        Assert.Equal(ChannelMessageKind.Tile, k3);

        h.SendInput(KeyA);
        Assert.Equal(InjectionResult.NotAllowed, await h.NextProcessedAsync());
        Assert.Empty(h.Injected);

        // Viewing allows switching the captured screen; it never injects anything.
        h.SendSelectMonitor(0);
        Assert.Equal(0, await h.Frames.Selected.Task.WaitAsync(Timeout));

        h.Session.Disconnect();
        await h.FinishAsync();
    }

    [Fact]
    public async Task Control_granted_injects_input()
    {
        var h = new Harness();
        var flags = await h.ActivateAsync(new ConsentDecision(true, true));
        Assert.Equal(ChannelMessage.ViewFlag | ChannelMessage.ControlFlag, flags);
        Assert.Equal(ClientSessionState.Active, h.Session.State);

        h.SendInput(KeyA);
        Assert.Equal(InjectionResult.Injected, await h.NextProcessedAsync());
        Assert.Single(h.Injected);

        h.Session.Disconnect();
        await h.FinishAsync();
    }

    // ---------------- Ruling G: live read, no caching ----------------

    [Fact]
    public async Task Revoking_control_mid_session_stops_injection_immediately()
    {
        var h = new Harness();
        await h.ActivateAsync(new ConsentDecision(true, true));
        h.SendInput(KeyA);
        Assert.Equal(InjectionResult.Injected, await h.NextProcessedAsync());

        h.Session.Access.Revoke(AccessKind.Control);
        h.SendInput(KeyA);
        Assert.Equal(InjectionResult.NotAllowed, await h.NextProcessedAsync());
        // One key-down was injected; the only other SendInput is the release on revoke.
        lock (h.Injected)
            Assert.Single(h.Injected.SelectMany(a => a), i => i.type == 1 && (i.u.ki.dwFlags & 0x2) == 0);

        h.Session.Disconnect();
        await h.FinishAsync();
    }

    private static readonly InputEvent LeftDown = new(InputKind.MouseButton, 0, 0, 0, 0, true);

    private static (int MouseUps, int KeyUps) CountUps(Harness h)
    {
        lock (h.Injected)
        {
            var all = h.Injected.SelectMany(a => a).ToArray();
            return (all.Count(i => i.type == 0 && i.u.mi.dwFlags == 0x4),
                    all.Count(i => i.type == 1 && i.u.ki.wVk == 0x41 && (i.u.ki.dwFlags & 0x2) != 0));
        }
    }

    private static async Task PressButtonAndKeyAsync(Harness h)
    {
        h.SendInput(LeftDown);
        Assert.Equal(InjectionResult.Injected, await h.NextProcessedAsync());
        h.SendInput(KeyA);
        Assert.Equal(InjectionResult.Injected, await h.NextProcessedAsync());
        Assert.Equal(2, h.Session.Injector.HeldCount);
    }

    [Fact]
    public async Task Revoking_control_releases_held_button_and_key_once()
    {
        var h = new Harness();
        await h.ActivateAsync(new ConsentDecision(true, true));
        await PressButtonAndKeyAsync(h);

        h.Session.Access.Revoke(AccessKind.Control);
        Assert.Equal((1, 1), CountUps(h));
        Assert.Equal(0, h.Session.Injector.HeldCount);

        h.Session.Disconnect();
        await h.FinishAsync();
        Assert.Equal((1, 1), CountUps(h)); // no second release on End / finally
    }

    [Fact]
    public async Task Disconnect_releases_held_button_and_key_once()
    {
        var h = new Harness();
        await h.ActivateAsync(new ConsentDecision(true, true));
        await PressButtonAndKeyAsync(h);

        h.Session.Disconnect();
        Assert.Equal((1, 1), CountUps(h)); // synchronous, before cleanup
        await h.FinishAsync();
        Assert.Equal((1, 1), CountUps(h));
        Assert.Equal(0, h.Session.Injector.HeldCount);
    }

    [Fact]
    public async Task Peer_leaving_releases_held_button_and_key()
    {
        var h = new Harness();
        await h.ActivateAsync(new ConsentDecision(true, true));
        await PressButtonAndKeyAsync(h);
        h.Transport.DeliverEndOfStream();
        await h.FinishAsync();
        Assert.Equal((1, 1), CountUps(h));
        Assert.Equal(0, h.Session.Injector.HeldCount);
    }

    // ---------------- Access updates to the supporter ----------------

    private const byte V = ChannelMessage.ViewFlag, C = ChannelMessage.ControlFlag;

    [Fact]
    public async Task Granting_control_sends_view_and_control()
    {
        var h = new Harness();
        Assert.Equal(V, await h.ActivateAsync(new ConsentDecision(true, false)));
        h.Session.Access.Grant(AccessKind.Control);
        await h.WaitForAccessCountAsync(2);
        Assert.Equal(new[] { V, (byte)(V | C) }, h.AccessFlagsSent());
        h.Session.Disconnect();
        await h.FinishAsync();
    }

    [Fact]
    public async Task Each_change_sends_one_Access_and_unchanged_state_sends_none()
    {
        var h = new Harness();
        await h.ActivateAsync(new ConsentDecision(true, true));

        h.Session.Access.Revoke(AccessKind.Control);
        await h.WaitForAccessCountAsync(2);
        h.Session.Access.Revoke(AccessKind.Control);       // no change
        h.Session.Access.Grant(AccessKind.View);            // no change
        h.Session.Access.Revoke(AccessKind.View);
        await h.WaitForAccessCountAsync(3);
        h.Session.Access.RevokeAll();                       // no change

        // Barrier: an input round-trip goes through the same loop after the changes above.
        h.SendInput(KeyA);
        await h.NextProcessedAsync();
        Assert.Equal(new byte[] { V | C, V, 0 }, h.AccessFlagsSent());

        h.Session.Disconnect();
        await h.FinishAsync();
        Assert.Equal(new byte[] { V | C, V, 0 }, h.AccessFlagsSent()); // already 0: nothing more at the end
    }

    [Fact]
    public async Task Failed_Access_send_is_retried_on_the_next_change()
    {
        var h = new Harness();
        await h.ActivateAsync(new ConsentDecision(true, true));
        ChannelMessageKind kind;
        do (kind, _) = await h.NextSecureAsync(); while (kind != ChannelMessageKind.Tile); // capture send done

        h.Transport.FailNextCiphertextSends = 1;
        h.Session.Access.Revoke(AccessKind.Control);      // Access(V) send fails
        await Task.Delay(50);
        Assert.Equal(new byte[] { V | C }, h.AccessFlagsSent());

        h.Session.Access.Revoke(AccessKind.Control);      // same state, but V was never delivered
        await h.WaitForAccessCountAsync(2);
        Assert.Equal(new byte[] { V | C, V }, h.AccessFlagsSent());

        h.Session.Disconnect();
        await h.FinishAsync();
    }

    [Fact]
    public async Task Disconnect_sends_Access_none_before_Close()
    {
        var h = new Harness();
        await h.ActivateAsync(new ConsentDecision(true, true));
        h.Session.Disconnect();
        await h.FinishAsync();
        Assert.Equal(new byte[] { V | C, 0 }, h.AccessFlagsSent());
        Assert.Equal(MessageType.Close, h.Transport.Snapshot()[^1].Type);
    }

    [Fact]
    public async Task Revoke_attempts_Access_update_before_releasing_held_input()
    {
        var h = new Harness();
        await h.ActivateAsync(new ConsentDecision(true, true));
        ChannelMessageKind kind;
        do (kind, _) = await h.NextSecureAsync(); while (kind != ChannelMessageKind.Tile); // capture send done
        await PressButtonAndKeyAsync(h);

        int mark = h.Transport.Log.Count;
        h.Session.Access.Revoke(AccessKind.Control);
        var after = h.Transport.Log.Skip(mark).ToArray();
        Assert.Equal(new[] { "send:Ciphertext", "inject" }, after.Take(2));
        Assert.Equal(new byte[] { V | C, V }, h.AccessFlagsSent());

        h.Session.Disconnect();
        await h.FinishAsync();
    }

    [Fact]
    public async Task No_Access_update_before_the_channel_is_up_or_after_denial()
    {
        var h = new Harness();
        h.Start();
        Assert.True(await h.HandshakeAsync());
        await h.Consent.Asked.Task.WaitAsync(Timeout);
        h.Consent.Answer(ConsentDecision.None);
        await h.FinishAsync();
        Assert.Empty(h.AccessFlagsSent());
    }

    [Fact]
    public async Task Blocked_injection_is_reported_to_support()
    {
        var h = new Harness(send: _ => (0, 5));
        await h.ActivateAsync(new ConsentDecision(true, true));
        h.SendInput(KeyA);
        Assert.Equal(InjectionResult.Blocked, await h.NextProcessedAsync());
        ChannelMessageKind kind;
        do (kind, _) = await h.NextSecureAsync(); while (kind != ChannelMessageKind.InputBlocked);
        h.Session.Disconnect();
        await h.FinishAsync();
    }

    // ---------------- Ruling A / E: every clearing path ----------------

    [Fact]
    public async Task Disconnect_clears_access_sends_close_and_stops_capture()
    {
        var h = new Harness();
        await h.ActivateAsync(new ConsentDecision(true, true));
        Assert.True(h.Session.Access.ControlAllowed);

        h.Session.Disconnect();
        Assert.False(h.Session.Access.ControlAllowed); // synchronous, before cleanup finishes
        Assert.False(h.Session.Access.ViewAllowed);
        await h.FinishAsync();

        Assert.Equal(SessionEndReason.LocalDisconnect, h.Session.EndReason);
        Assert.Equal(MessageType.Close, h.Transport.Snapshot()[^1].Type);
        Assert.True(h.Frames.Stopped);
        Assert.True(h.Transport.Closed);
        Assert.Equal(ClientSessionState.Ended, h.Session.State);
    }

    [Fact]
    public async Task Disconnect_during_consent_prevents_any_grant()
    {
        var h = new Harness();
        h.Start();
        Assert.True(await h.HandshakeAsync());
        await h.Consent.Asked.Task.WaitAsync(Timeout);
        h.Session.Disconnect();
        h.Consent.Answer(new ConsentDecision(true, true)); // too late
        await h.FinishAsync();
        Assert.False(h.Session.Access.ControlAllowed);
        Assert.Equal(SessionEndReason.LocalDisconnect, h.Session.EndReason);
        Assert.Equal(0, h.Frames.Runs);
    }

    [Fact]
    public async Task Close_frame_clears_access()
    {
        var h = new Harness();
        await h.ActivateAsync(new ConsentDecision(true, true));
        h.Transport.Deliver(MessageType.Close);
        await h.FinishAsync();
        Assert.False(h.Session.Access.ControlAllowed);
        Assert.False(h.Session.Access.ViewAllowed);
        Assert.Equal(SessionEndReason.PeerLeft, h.Session.EndReason);
        Assert.True(h.Frames.Stopped);
    }

    [Fact]
    public async Task Relay_error_mid_session_clears_access()
    {
        var h = new Harness();
        await h.ActivateAsync(new ConsentDecision(true, true));
        h.Transport.Deliver(MessageType.Error, "boom"u8.ToArray());
        await h.FinishAsync();
        Assert.False(h.Session.Access.ControlAllowed);
        Assert.Equal(SessionEndReason.RelayError, h.Session.EndReason);
    }

    [Fact]
    public async Task Peer_disconnect_clears_access()
    {
        var h = new Harness();
        await h.ActivateAsync(new ConsentDecision(true, true));
        h.Transport.DeliverEndOfStream();
        await h.FinishAsync();
        Assert.False(h.Session.Access.ControlAllowed);
        Assert.Equal(SessionEndReason.PeerLeft, h.Session.EndReason);
    }

    [Fact]
    public async Task Network_exception_clears_access()
    {
        var h = new Harness();
        await h.ActivateAsync(new ConsentDecision(true, true));
        h.Transport.FailReceiveWith = new WebSocketException("reset");
        h.Transport.DeliverEndOfStream();
        await h.FinishAsync();
        Assert.False(h.Session.Access.ControlAllowed);
        Assert.Equal(SessionEndReason.NetworkError, h.Session.EndReason);
    }

    [Fact]
    public async Task Tampered_ciphertext_clears_access()
    {
        var h = new Harness();
        await h.ActivateAsync(new ConsentDecision(true, true));
        var sealedRecord = h.Support!.Seal(ChannelMessage.Encode(ChannelMessageKind.Input, KeyA.Serialize()));
        sealedRecord[^1] ^= 1;
        h.Transport.Deliver(MessageType.Ciphertext, sealedRecord);
        await h.FinishAsync();
        Assert.False(h.Session.Access.ControlAllowed);
        Assert.Equal(SessionEndReason.ProtocolError, h.Session.EndReason);
        Assert.Empty(h.Injected);
    }

    [Fact]
    public async Task Unexpected_message_kind_from_support_clears_access()
    {
        var h = new Harness();
        await h.ActivateAsync(new ConsentDecision(true, true));
        // Support may only send Input; a forged Access grant is a protocol violation.
        h.Transport.Deliver(MessageType.Ciphertext,
            h.Support!.Seal(ChannelMessage.Encode(ChannelMessageKind.Access, [3])));
        await h.FinishAsync();
        Assert.False(h.Session.Access.ControlAllowed);
        Assert.Equal(SessionEndReason.ProtocolError, h.Session.EndReason);
    }

    [Fact]
    public async Task External_cancellation_clears_access()
    {
        var h = new Harness();
        using var cts = new CancellationTokenSource();
        h.Start(cts.Token);
        Assert.True(await h.HandshakeAsync());
        await h.Consent.Asked.Task.WaitAsync(Timeout);
        h.Consent.Answer(new ConsentDecision(true, true));
        await h.NextSecureAsync();
        cts.Cancel();
        await h.FinishAsync();
        Assert.False(h.Session.Access.ControlAllowed);
        Assert.Equal(SessionEndReason.Cancelled, h.Session.EndReason);
    }

    [Fact]
    public async Task Ended_event_fires_once_after_access_is_cleared()
    {
        var h = new Harness();
        var seen = new List<(SessionEndReason, bool)>();
        h.Session.Ended += r => seen.Add((r, h.Session.Access.ControlAllowed));
        await h.ActivateAsync(new ConsentDecision(true, true));
        h.Session.Disconnect();
        h.Session.Disconnect();
        await h.FinishAsync();
        Assert.Equal(new[] { (SessionEndReason.LocalDisconnect, false) }, seen);
    }

    [Fact]
    public async Task A_session_runs_only_once()
    {
        var h = new Harness();
        await h.ActivateAsync(new ConsentDecision(true, false));
        h.Session.Disconnect();
        await h.FinishAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Session.RunAsync(h.Code, default));
    }
}
