using System.Drawing;
using System.Security.Cryptography;
using System.Text;
using Client.Input;
using Client.Session;
using Shared;
using Support.Session;
using Support.Viewer;

namespace EndToEnd;

/// <summary>
/// End-to-end: real relay (in-process) + real ClientSession (party A) + real SupportSession (party B), with fake
/// capture, recording input sender and scripted consent. See Harness.cs.
/// </summary>
public class EndToEndTests : IClassFixture<RelayFactory>
{
    // Native flag values from the Win32 SendInput contract (same as InputInjector's private constants).
    private const uint INPUT_MOUSE = 0, MOUSEEVENTF_LEFTDOWN = 0x2, MOUSEEVENTF_LEFTUP = 0x4;

    private static readonly ConsentDecision ViewOnly = new(true, false);
    private static readonly ConsentDecision ViewAndControl = new(true, true);

    private readonly RelayFactory _relay;
    private readonly FrameTape _tape = new();

    public EndToEndTests(RelayFactory relay) => _relay = relay;

    // ------------------------------------------------------------------ helpers

    private static string NewCode() => SessionCode.Generate();

    /// <summary>A second code guaranteed to differ from <paramref name="other"/>.</summary>
    private static string OtherCode(string other)
    {
        string c;
        do c = NewCode(); while (c == other);
        return c;
    }

    private Customer NewCustomer(ConsentDecision answer) => new(_relay, _tape, answer);

    private Supporter NewSupporter(string party = "supporter", Func<string, string>? hash = null) => new(_relay, _tape, party, hash);

    /// <summary>Customer registers <paramref name="code"/> and waits for Created (CodeReady).</summary>
    private static async Task<Customer> HostAsync(Customer c, string code)
    {
        c.Start(code);
        await Wait.For(c.CodeReady.Task, "customer CodeReady (relay Created)");
        return c;
    }

    /// <summary>Full pairing up to an active session with view (and control when granted) and one tile.</summary>
    private async Task<(Customer C, Supporter S)> ActiveSessionAsync(string code, ConsentDecision answer)
    {
        var c = await HostAsync(NewCustomer(answer), code);
        var s = NewSupporter();
        await s.ConnectAsync(code);
        await Wait.Until(() => c.Session.State == ClientSessionState.Active, "customer Active");
        await Wait.Until(() => s.Session.ViewAllowed && s.Session.ControlAllowed == answer.Control, "supporter got Access");
        await Wait.Until(() => !s.Tiles.IsEmpty, "first tile at supporter");
        return (c, s);
    }

    private static async Task StopAllAsync(Customer? c, params Supporter?[] supporters)
    {
        foreach (var s in supporters) if (s is not null) await s.StopAsync();
        if (c is not null) await c.StopAsync();
    }

    private TapedFrame[] Frames(string party, bool outgoing, MessageType type)
        => _tape.Snapshot().Where(f => f.Party == party && f.Outgoing == outgoing && f.Envelope.Type == type).ToArray();

    private static bool SameMouse(InputInjector.NativeInput a, InputInjector.NativeInput b)
        => a.type == b.type && a.u.mi.dx == b.u.mi.dx && a.u.mi.dy == b.u.mi.dy
           && a.u.mi.mouseData == b.u.mi.mouseData && a.u.mi.dwFlags == b.u.mi.dwFlags;

    private static bool IsMouseFlag(InputInjector.NativeInput n, uint flag) => n.type == INPUT_MOUSE && n.u.mi.dwFlags == flag;

    private static bool Contains(byte[] haystack, byte[] needle) => needle.Length > 0 && haystack.AsSpan().IndexOf(needle) >= 0;

    // ------------------------------------------------------------------ (a) pairing

    [Fact]
    public async Task A_pairing_with_correct_code_reaches_encrypted_channel_and_frames_flow_both_ways()
    {
        var code = NewCode();
        Customer? c = null; Supporter? s = null;
        try
        {
            c = await HostAsync(NewCustomer(ViewAndControl), code);

            // Only the 64-hex routing hash went to the relay, and Created came back before any supporter existed.
            var create = Assert.Single(Frames("customer", true, MessageType.Create));
            Assert.True(Encoding.ASCII.GetString(create.Envelope.Payload) == RouteHashCache.Of(code),
                $"Create payload is not the routing hash (fp {Fp.Of(Encoding.ASCII.GetString(create.Envelope.Payload))})");
            Assert.Single(Frames("customer", false, MessageType.Created));
            Assert.Equal(ClientSessionState.WaitingForPeer, c.Session.State);

            s = NewSupporter();
            await s.ConnectAsync(code);
            var created = Assert.Single(Frames("customer", false, MessageType.Created));
            var hello = Assert.Single(Frames("supporter", true, MessageType.Hello));
            Assert.True(created.Seq < hello.Seq, "customer must receive Created before the supporter says Hello");
            Assert.True(Encoding.ASCII.GetString(hello.Envelope.Payload) == RouteHashCache.Of(code), "Hello payload is not the routing hash");

            await Wait.Until(() => c.Session.State == ClientSessionState.Active, "customer Active");
            await Wait.Until(() => s.Session.State == SupportSessionState.Active && s.Session.ControlAllowed, "supporter Active with control");
            Assert.Equal(1, c.Consent.Calls);

            // Customer -> supporter: the fixed screen tile arrives intact through the encrypted channel.
            await Wait.Until(() => !s.Tiles.IsEmpty, "tile at supporter");
            Assert.True(s.Tiles.TryPeek(out var tile));
            Assert.Equal(FixedScreen.TileRect, tile.Rect);
            Assert.True(tile.Jpeg.AsSpan().SequenceEqual(FixedScreen.Jpeg), "tile JPEG differs from the captured bitmap");
            Assert.Equal(Customer.DefaultBounds.Size, s.Session.RemoteSize);

            // Supporter -> customer: one input event is decrypted and injected.
            s.Session.SendInput(new InputEvent(InputKind.MouseMove, 1000, 2000, 0, 0, false));
            await Wait.Until(() => c.InputResults.Count == 1, "input processed at customer");
            Assert.Equal(InjectionResult.Injected, Assert.Single(c.InputResults));
            Assert.Equal(1, c.Recorder.Count);

            // Everything after SPAKE2 travelled as Ciphertext, both directions.
            Assert.NotEmpty(Frames("supporter", false, MessageType.Ciphertext));
            Assert.NotEmpty(Frames("customer", false, MessageType.Ciphertext));
            Assert.Equal(2, Frames("customer", true, MessageType.Spake).Length);
            Assert.Equal(2, Frames("supporter", true, MessageType.Spake).Length);
        }
        finally { await StopAllAsync(c, s); }
    }

    // ------------------------------------------------------------------ (b) relay opacity

    [Fact]
    public async Task B_relay_sees_no_code_no_plaintext_and_cannot_open_records()
    {
        var code = NewCode();
        string hash = RouteHashCache.Of(code);
        var (c, s) = await ActiveSessionAsync(code, ViewAndControl);
        var move = new InputEvent(InputKind.MouseMove, 12345, 23456, 0, 0, false);
        try
        {
            s.Session.SendInput(move);
            await Wait.Until(() => c.InputResults.Count == 1, "input processed");
            c.Frames.EmitAnotherTile();
            await Wait.Until(() => s.Tiles.Count >= 2, "second tile");
        }
        finally { await StopAllAsync(c, s); }

        var all = _tape.Snapshot();
        var forwarded = all.Where(f => !f.Outgoing).ToArray();   // every frame the relay delivered to a party
        Assert.NotEmpty(forwarded);

        // 1. The raw code (plain, display form, UTF-16) is in no frame on the wire, in either direction.
        byte[][] codeForms =
        [
            Encoding.ASCII.GetBytes(code),
            Encoding.ASCII.GetBytes(SessionCode.FormatForDisplay(code)),
            Encoding.Unicode.GetBytes(code),
        ];
        foreach (var f in all)
            foreach (var form in codeForms)
                Assert.False(Contains(f.Bytes, form), $"raw code found in frame #{f.Seq} ({f.Envelope.Type}, code fp {Fp.Of(code)})");

        // 2. The routing hash is only in the two first frames the parties sent (Create, Hello), never forwarded.
        var hashBytes = Encoding.ASCII.GetBytes(hash);
        var withHash = all.Where(f => Contains(f.Bytes, hashBytes)).Select(f => f.Envelope.Type).OrderBy(t => t).ToArray();
        Assert.Equal(new[] { MessageType.Create, MessageType.Hello }.OrderBy(t => t).ToArray(), withHash);

        // 3. No relay log line contains the code (any form) or the hash.
        var logs = _relay.Logs.Lines.ToArray();
        Assert.NotEmpty(logs);
        string[] secrets = [code, SessionCode.FormatForDisplay(code), hash, hash.ToUpperInvariant()];
        foreach (var line in logs)
            foreach (var secret in secrets)
                Assert.False(line.Contains(secret, StringComparison.Ordinal), $"relay log leaks a secret (fp {Fp.Of(secret)})");

        // 4. SPAKE2 transcript: two 65-byte uncompressed points and two 32-byte tags; no plaintext structure.
        var spake = forwarded.Where(f => f.Envelope.Type == MessageType.Spake).Select(f => f.Envelope.Payload).ToArray();
        Assert.Equal(4, spake.Length);
        Assert.Equal(2, spake.Count(p => p.Length == 65 && p[0] == 0x04));
        Assert.Equal(2, spake.Count(p => p.Length == 32));

        // 5. No plaintext screen or input bytes in any forwarded frame: the tile body, any 24-byte window of the
        //    JPEG, the serialized input event.
        var records = forwarded.Where(f => f.Envelope.Type == MessageType.Ciphertext).Select(f => f.Envelope.Payload).ToArray();
        Assert.True(records.Length >= 5, "expected Access, ScreenInfo, 2 tiles and 1 input record");
        var needles = new List<byte[]> { FixedScreen.Tile, move.Serialize() };
        for (int off = 0; off + 24 <= FixedScreen.Jpeg.Length; off += 16) needles.Add(FixedScreen.Jpeg.AsSpan(off, 24).ToArray());
        foreach (var f in forwarded)
            foreach (var n in needles)
                Assert.False(Contains(f.Bytes, n), $"plaintext screen/input bytes visible in frame #{f.Seq}");

        // 6. An observer that has every frame cannot open a record: AES-GCM with each guessable key fails the tag
        //    check for both direction prefixes. Guesses include keys built from everything on the wire, plus the
        //    raw code itself (more than a frame-only observer has).
        var spakeConcat = spake.SelectMany(p => p).ToArray();
        var points = spake.Where(p => p.Length == 65).SelectMany(p => p).ToArray();
        byte[][] guesses =
        [
            new byte[32],
            Convert.FromHexString(hash),
            SHA256.HashData(spakeConcat),
            SHA256.HashData(points),
            HKDF.DeriveKey(HashAlgorithmName.SHA256, points, 32, [], Encoding.ASCII.GetBytes("remote-support-v1")),
            HKDF.DeriveKey(HashAlgorithmName.SHA256, SHA256.HashData(spakeConcat)[..16], 32, [], Encoding.ASCII.GetBytes("remote-support-v1")),
            SHA256.HashData(Encoding.ASCII.GetBytes(code)),
        ];
        byte[][] prefixes = ["C2S1"u8.ToArray(), "S2C1"u8.ToArray()];
        int attempts = 0;
        foreach (var key in guesses)
        {
            using var aes = new AesGcm(key, 16);
            foreach (var rec in records)
                foreach (var prefix in prefixes)
                {
                    var nonce = new byte[12];
                    prefix.CopyTo(nonce, 0);
                    rec.AsSpan(0, 8).CopyTo(nonce.AsSpan(4));
                    int ctLen = rec.Length - 24;
                    var plain = new byte[ctLen];
                    Assert.ThrowsAny<CryptographicException>(() =>
                        aes.Decrypt(nonce, rec.AsSpan(8, ctLen), rec.AsSpan(8 + ctLen, 16), plain));
                    attempts++;
                }
        }
        Assert.Equal(guesses.Length * records.Length * 2, attempts);
    }

    // ------------------------------------------------------------------ (c) wrong code

    [Fact]
    public async Task C1_wrong_code_gets_NotFound_and_no_session_starts()
    {
        var code = NewCode();
        var wrong = OtherCode(code);
        Customer? c = null; Supporter? s = null;
        try
        {
            c = await HostAsync(NewCustomer(ViewAndControl), code);
            s = NewSupporter();
            await s.ConnectAsync(wrong);
            Assert.Equal(SupportEndReason.CodeInvalid, await Wait.For(s.Ended.Task, "supporter end"));

            var err = Assert.Single(Frames("supporter", false, MessageType.Error));
            Assert.Equal("NotFound", Encoding.UTF8.GetString(err.Envelope.Payload));
            Assert.DoesNotContain(SupportSessionState.Securing, s.States);
            Assert.False(s.Session.ViewAllowed || s.Session.ControlAllowed);

            // The customer was never paired: still waiting, nothing asked, no SPAKE2, no channel, no capture.
            Assert.Equal(ClientSessionState.WaitingForPeer, c.Session.State);
            Assert.DoesNotContain(ClientSessionState.Securing, c.States);
            Assert.Equal(0, c.Consent.Calls);
            Assert.Empty(_tape.Snapshot().Where(f => f.Envelope.Type is MessageType.Spake or MessageType.Ciphertext or MessageType.Joined));
            Assert.False(c.Frames.Started.Task.IsCompleted);
            Assert.Equal(0, c.Recorder.Count);
        }
        finally { await StopAllAsync(c, s); }
    }

    [Fact]
    public async Task C2_supporter_with_known_hash_but_wrong_code_gets_no_key()
    {
        // Stronger than C1: the supporter presents the right routing hash (as if the hash had leaked) but runs
        // SPAKE2 with a different code. The relay pairs them; SPAKE2 confirmation must fail on both sides.
        var code = NewCode();
        var wrong = OtherCode(code);
        string rightHash = RouteHashCache.Of(code);
        Customer? c = null; Supporter? s = null;
        try
        {
            c = await HostAsync(NewCustomer(ViewAndControl), code);
            s = NewSupporter(hash: _ => rightHash);
            await s.ConnectAsync(wrong);

            Assert.Equal(SupportEndReason.AuthenticationFailed, await Wait.For(s.Ended.Task, "supporter end"));
            Assert.Equal(SessionEndReason.AuthenticationFailed, await Wait.For(c.Ended.Task, "customer end"));

            // SPAKE2 ran (2 points + 2 tags), but no key was released on either side: a SecureChannel is built only
            // after VerifyPeerConfirmation returns true, and either party's first act with a channel is to send a
            // Ciphertext record. None exists. Nothing was asked, captured or injected.
            var tape = _tape.Snapshot();
            Assert.Equal(4, tape.Count(f => f.Outgoing && f.Envelope.Type == MessageType.Spake));
            Assert.DoesNotContain(tape, f => f.Envelope.Type == MessageType.Ciphertext);
            Assert.DoesNotContain(ClientSessionState.AwaitingConsent, c.States);
            Assert.DoesNotContain(SupportSessionState.WaitingForAccess, s.States);
            Assert.Equal(0, c.Consent.Calls);
            Assert.False(c.Frames.Started.Task.IsCompleted);
            Assert.Equal(0, c.Recorder.Count);
            Assert.Empty(s.Tiles);
        }
        finally { await StopAllAsync(c, s); }

        // The same property at the primitive both sessions call: VerifyPeerConfirmation returns false and an
        // empty key for both parties when the codes differ.
        var a = new Spake2(code, isClient: true);
        var b = new Spake2(wrong, isClient: false);
        var ra = a.Finish(b.Start());
        var rb = b.Finish(a.Start());
        Assert.False(a.VerifyPeerConfirmation(rb.ConfirmationTag, out var keyA));
        Assert.False(b.VerifyPeerConfirmation(ra.ConfirmationTag, out var keyB));
        Assert.Empty(keyA);
        Assert.Empty(keyB);
    }

    // ------------------------------------------------------------------ (d) single use

    [Fact]
    public async Task D_second_joiner_with_correct_code_gets_AlreadyUsed_and_first_session_continues()
    {
        var code = NewCode();
        var (c, s) = await ActiveSessionAsync(code, ViewAndControl);
        var intruder = NewSupporter("intruder");
        try
        {
            await intruder.ConnectAsync(code);
            Assert.Equal(SupportEndReason.CodeUsed, await Wait.For(intruder.Ended.Task, "intruder end"));
            var err = Assert.Single(Frames("intruder", false, MessageType.Error));
            Assert.Equal("AlreadyUsed", Encoding.UTF8.GetString(err.Envelope.Payload));
            Assert.Empty(Frames("intruder", false, MessageType.Ciphertext));
            Assert.Empty(intruder.Tiles);

            // The first session is untouched: still active, still streaming, still controllable.
            int tiles = s.Tiles.Count;
            c.Frames.EmitAnotherTile();
            await Wait.Until(() => s.Tiles.Count == tiles + 1, "another tile after the intrusion attempt");
            s.Session.SendInput(new InputEvent(InputKind.MouseMove, 100, 100, 0, 0, false));
            await Wait.Until(() => c.InputResults.Count == 1, "input after the intrusion attempt");
            Assert.Equal(InjectionResult.Injected, Assert.Single(c.InputResults));
            Assert.Equal(ClientSessionState.Active, c.Session.State);
            Assert.Equal(SupportSessionState.Active, s.Session.State);
            Assert.Equal(SessionEndReason.None, c.Session.EndReason);
            Assert.Equal(1, c.Consent.Calls);
        }
        finally { await StopAllAsync(c, s, intruder); }
    }

    // ------------------------------------------------------------------ (e) consent

    [Fact]
    public async Task E1_consent_denied_no_tile_no_input()
    {
        var code = NewCode();
        Customer? c = null; Supporter? s = null;
        try
        {
            c = await HostAsync(NewCustomer(ConsentDecision.None), code);
            s = NewSupporter();
            await s.ConnectAsync(code);
            // The supporter tries to send input as early as it can; the session must drop it.
            s.Session.SendInput(new InputEvent(InputKind.MouseButton, 10, 10, 0, 0, true));

            Assert.Equal(SessionEndReason.ConsentDenied, await Wait.For(c.Ended.Task, "customer end"));
            Assert.Equal(SupportEndReason.PeerLeft, await Wait.For(s.Ended.Task, "supporter end"));
            Assert.Equal(1, c.Consent.Calls);

            Assert.Empty(s.Tiles);
            Assert.DoesNotContain(s.AccessLog, a => a.View || a.Control);
            Assert.False(c.Frames.Started.Task.IsCompleted, "capture must not start without consent");
            Assert.Equal(0, c.Frames.Offered);
            Assert.Equal(0, c.Recorder.Count);
            Assert.Empty(c.InputResults);
            // Nothing at all crossed the encrypted channel in either direction.
            Assert.Empty(Frames("supporter", true, MessageType.Ciphertext));
            Assert.Empty(Frames("customer", true, MessageType.Ciphertext));
        }
        finally { await StopAllAsync(c, s); }
    }

    [Fact]
    public async Task E2_view_only_tiles_flow_but_no_input_is_injected_even_from_a_forged_supporter()
    {
        var code = NewCode();
        var (c, s) = await ActiveSessionAsync(code, ViewOnly);
        try
        {
            Assert.Contains(s.AccessLog, a => a is { View: true, Control: false });
            Assert.False(s.Session.ControlAllowed);
            Assert.True(s.Tiles.TryPeek(out var t) && t.Jpeg.AsSpan().SequenceEqual(FixedScreen.Jpeg));

            // Honest supporter: SendInput drops the event before the network (nothing sealed, nothing sent).
            s.Session.SendInput(new InputEvent(InputKind.MouseButton, 10, 10, 0, 0, true));
            Assert.Empty(Frames("supporter", true, MessageType.Ciphertext));

            // Forged supporter: the event is sealed and sent; the customer must refuse it (NotAllowed).
            s.ForgeControlFlag();
            s.Session.SendInput(new InputEvent(InputKind.MouseButton, 10, 10, 0, 0, true));
            s.Session.SendInput(new InputEvent(InputKind.Key, 0, 0, 0, 0x41, true));
            await Wait.Until(() => c.InputResults.Count == 2, "forged input reached the customer");
            Assert.All(c.InputResults, r => Assert.Equal(InjectionResult.NotAllowed, r));
            Assert.Equal(2, Frames("supporter", true, MessageType.Ciphertext).Length);
            Assert.Equal(0, c.Recorder.Count);
            Assert.Equal(ClientSessionState.Active, c.Session.State);
        }
        finally { await StopAllAsync(c, s); }
    }

    [Fact]
    public async Task E3_view_and_control_input_reaches_sender_mapped_to_customer_screen()
    {
        var code = NewCode();
        var (c, s) = await ActiveSessionAsync(code, ViewAndControl);
        try
        {
            var bounds = Customer.DefaultBounds;
            var remote = s.Session.RemoteSize;
            Assert.Equal(bounds.Size, remote);

            // The supporter's viewer shows the 1280x720 screen in a 640x360 area; it clicks the point (320, 90),
            // which is remote pixel (640, 180), i.e. customer virtual-desktop pixel (100+640, 50+180).
            var viewer = new RemoteViewer();
            var remotePoint = viewer.ToRemote(new PointF(320, 90), new Size(640, 360), remote!.Value);
            Assert.Equal(new PointF(640, 180), remotePoint);
            var (nx, ny) = RemoteViewer.ToNormalized(remotePoint, remote.Value);
            var held = new HeldInput();
            var move = new InputEvent(InputKind.MouseMove, nx, ny, 0, 0, false);
            var down = held.ButtonDown(0, nx, ny);
            var up = held.ButtonUp(0, nx, ny)!;

            s.Session.SendInput(move);
            s.Session.SendInput(down);
            s.Session.SendInput(up);
            await Wait.Until(() => c.InputResults.Count == 3, "three inputs processed");
            Assert.All(c.InputResults, r => Assert.Equal(InjectionResult.Injected, r));

            var rec = c.Recorder.Snapshot();
            Assert.Equal(3, rec.Length);
            // Exactly what the injector builds for these events on this monitor...
            Assert.True(SameMouse(rec[0], Assert.Single(InputInjector.Build(move, bounds))), "move not mapped as the injector maps it");
            Assert.True(IsMouseFlag(rec[1], MOUSEEVENTF_LEFTDOWN), "left down expected");
            Assert.True(IsMouseFlag(rec[2], MOUSEEVENTF_LEFTUP), "left up expected");
            // ...and that mapping lands on the intended customer pixel (+-1 for rounding).
            var p = InputInjector.ToScreen(move, bounds);
            Assert.InRange(p.X, bounds.X + 640 - 1, bounds.X + 640 + 1);
            Assert.InRange(p.Y, bounds.Y + 180 - 1, bounds.Y + 180 + 1);
        }
        finally { await StopAllAsync(c, s); }
    }

    // ------------------------------------------------------------------ (f) revoke

    [Fact]
    public async Task F_revoke_releases_held_button_and_blocks_further_input()
    {
        var code = NewCode();
        var (c, s) = await ActiveSessionAsync(code, ViewAndControl);
        try
        {
            s.Session.SendInput(new InputEvent(InputKind.MouseButton, 30000, 30000, 0, 0, true));
            await Wait.Until(() => c.InputResults.Count == 1, "button down processed");
            Assert.Equal(InjectionResult.Injected, Assert.Single(c.InputResults));
            Assert.True(IsMouseFlag(Assert.Single(c.Recorder.Snapshot()), MOUSEEVENTF_LEFTDOWN));

            // Revoke driven by the test. (The customer's banner only calls Disconnect; the production revoke path
            // is the AccessState/consent logic, which this call exercises directly.)
            c.Session.Access.Revoke(AccessKind.Control);

            // The held button is released at once, through the same sender.
            var rec = c.Recorder.Snapshot();
            Assert.Equal(2, rec.Length);
            Assert.True(IsMouseFlag(rec[1], MOUSEEVENTF_LEFTUP), "revoke must send the left-button up");

            // The revoke reaches the supporter as an Access update (view on, control off).
            await WaitForAccessAsync(s, view: true, control: false, "Access(view, no control) at supporter after revoke");
            Assert.False(s.Session.ControlAllowed);
            Assert.True(s.Session.ViewAllowed);

            // An honest supporter now drops input before the network...
            int sealedBefore = Frames("supporter", true, MessageType.Ciphertext).Length;
            s.Session.SendInput(new InputEvent(InputKind.MouseButton, 30000, 30000, 1, 0, true));
            Assert.Equal(sealedBefore, Frames("supporter", true, MessageType.Ciphertext).Length);

            // ...and input that does arrive (forged supporter) is still refused by the customer.
            s.ForgeControlFlag();
            s.Session.SendInput(new InputEvent(InputKind.MouseButton, 30000, 30000, 1, 0, true));
            await Wait.Until(() => c.InputResults.Count == 2, "post-revoke input processed");
            Assert.Equal(InjectionResult.NotAllowed, c.InputResults.Last());
            Assert.Equal(2, c.Recorder.Count);   // nothing new injected
            Assert.True(c.Session.Access.ViewAllowed);   // view is untouched by a control revoke
        }
        finally { await StopAllAsync(c, s); }
    }

    [Fact]
    public async Task F2_granting_control_reaches_supporter_via_Access_and_revoke_flips_it_back()
    {
        var code = NewCode();
        var (c, s) = await ActiveSessionAsync(code, ViewOnly);
        try
        {
            Assert.False(s.Session.ControlAllowed);

            // Test-only path: production has no mid-session grant (consent is asked once, before Active). The test
            // calls the internal ConsentDecision.ApplyTo, the only grant path, to show the Access update both ways.
            new ConsentDecision(true, true).ApplyTo(c.Session.Access);
            await WaitForAccessAsync(s, view: true, control: true, "Access(view, control) at supporter after grant");
            Assert.True(s.Session.ControlAllowed);

            s.Session.SendInput(new InputEvent(InputKind.MouseMove, 100, 100, 0, 0, false));
            await Wait.Until(() => c.InputResults.Count == 1, "input after grant processed");
            Assert.Equal(InjectionResult.Injected, Assert.Single(c.InputResults));
            Assert.Equal(1, c.Recorder.Count);

            c.Session.Access.Revoke(AccessKind.Control);
            await WaitForAccessAsync(s, view: true, control: false, "Access(view, no control) at supporter after revoke");
            Assert.False(s.Session.ControlAllowed);
        }
        finally { await StopAllAsync(c, s); }
    }

    /// <summary>Waits (bounded) until the supporter's latest received Access message has these flags.</summary>
    private static Task WaitForAccessAsync(Supporter s, bool view, bool control, string what)
        => Wait.Until(() => s.AccessLog.LastOrDefault() is var a && a.View == view && a.Control == control
                            && s.Session.ViewAllowed == view && s.Session.ControlAllowed == control, what);

    // ------------------------------------------------------------------ (g) disconnect + code lifecycle

    private sealed class LifecycleHost(EndToEndTests t, ConsentDecision answer) : ICodeSessionHost
    {
        public readonly object Gate = new();
        public CodeLifecycle Life = null!;
        public readonly Dictionary<long, Customer> Sessions = new();
        public readonly List<(CodePhase Phase, SessionEndReason LastEnd, bool NewAfterSession, string? Display)> Log = new();

        public void Launch(long attempt, string code)
        {
            var c = t.NewCustomer(answer);
            // Mirrors MainWindow: every event is reported with its attempt, serialized (here by a lock, there by the dispatcher).
            c.Session.CodeReady += _ => { lock (Gate) Life.OnCodeReady(attempt); };
            c.Session.StateChanged += st => { lock (Gate) Life.OnSessionState(attempt, st); };
            c.Session.Ended += r => { lock (Gate) Life.OnSessionEnded(attempt, r); };
            Sessions[attempt] = c;
            c.Start(code);
        }

        public void Stop(long attempt)
        {
            if (Sessions.TryGetValue(attempt, out var c)) c.Session.Disconnect();
        }

        public T Read<T>(Func<CodeLifecycle, T> f) { lock (Gate) return f(Life); }
    }

    [Fact]
    public async Task G_supporter_disconnect_closes_access_stops_capture_and_rolls_to_a_new_code()
    {
        var code1 = NewCode();
        var code2 = OtherCode(code1);
        var codes = new Queue<string>([code1, code2]);
        var host = new LifecycleHost(this, ViewAndControl);
        host.Life = new CodeLifecycle(host, () => DateTimeOffset.UtcNow, () => { lock (codes) return codes.Dequeue(); });
        host.Life.Changed += () => host.Log.Add((host.Life.Phase, host.Life.LastEndReason, host.Life.NewCodeAfterSession, host.Life.DisplayCode));
        Supporter? s = null, late = null;
        try
        {
            lock (host.Gate) host.Life.Start();
            await Wait.Until(() => host.Read(l => l.Phase) == CodePhase.Showing, "first code shown");
            Assert.True(host.Read(l => l.DisplayCode) == SessionCode.FormatForDisplay(code1), "first shown code is not the first generated code");

            s = NewSupporter();
            await s.ConnectAsync(code1);
            await Wait.Until(() => host.Read(l => l.Phase) == CodePhase.Active, "lifecycle Active");
            await Wait.Until(() => !s.Tiles.IsEmpty, "tile at supporter");
            var first = host.Read(_ => host.Sessions[1]);
            Assert.True(first.Session.Access.ControlAllowed);

            // ---- the supporter closes ----
            s.Session.Disconnect();
            Assert.Equal(SupportEndReason.LocalDisconnect, await Wait.For(s.Ended.Task, "supporter end"));
            Assert.Equal(SessionEndReason.PeerLeft, await Wait.For(first.Ended.Task, "customer end"));

            // Customer: access is none and closed for good; capture stopped.
            Assert.False(first.Session.Access.ViewAllowed);
            Assert.False(first.Session.Access.ControlAllowed);
            Assert.True(first.Session.Access.IsClosed);
            await Wait.For(first.Frames.Stopped.Task, "capture stopped");
            Assert.Equal(ClientSessionState.Ended, first.Session.State);

            // Lifecycle (Task 9 design): Ended -> a new code at once -> shown after its own Created.
            await Wait.Until(() => host.Read(l => l.Phase == CodePhase.Showing && l.DisplayCode == SessionCode.FormatForDisplay(code2)),
                             "second code shown");
            var log = host.Read(_ => host.Log.ToArray());
            int ended = Array.FindIndex(log, e => e.Phase == CodePhase.Ended);
            Assert.True(ended >= 0, "lifecycle never passed through Ended");
            Assert.Equal(SessionEndReason.PeerLeft, log[ended].LastEnd);
            Assert.True(log[ended].Display is null, "no code may be displayed while Ended");
            Assert.True(log.Skip(ended).Any(e => e.Phase == CodePhase.WaitingForCreated && e.Display is null),
                        "no WaitingForCreated (without a shown code) after Ended");
            Assert.True(log[^1] is { Phase: CodePhase.Showing, NewAfterSession: true }, "new code must be flagged as after-session");
            Assert.True(host.Read(_ => host.Sessions.Count) == 2, "exactly one new session expected");

            // The used code is dead at the relay: a late joiner with it is refused.
            late = NewSupporter("late");
            await late.ConnectAsync(code1);
            Assert.Equal(SupportEndReason.CodeInvalid, await Wait.For(late.Ended.Task, "late joiner end"));
            Assert.Empty(Frames("late", false, MessageType.Joined));
        }
        finally
        {
            lock (host.Gate) host.Life.Shutdown();
            foreach (var c in host.Read(_ => host.Sessions.Values.ToArray())) await Wait.For(c.Run, "lifecycle session to finish");
            await StopAllAsync(null, s, late);
        }
        Assert.Equal(CodePhase.Idle, host.Read(l => l.Phase));
    }
}
