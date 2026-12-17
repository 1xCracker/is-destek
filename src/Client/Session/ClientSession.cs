using Shared.Transport;
using System.IO;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using Client.Input;
using Shared;

namespace Client.Session;

/// <summary>
/// One customer-side support session (the consent enforcement point).
/// Sequence: hash the locally generated code, Create(hash) at the relay, raise <see cref="CodeReady"/>
/// only after Created, wait for Joined, SPAKE2 as party A, build the <see cref="SecureChannel"/> only
/// after the peer's confirmation tag verifies, ask for consent, then stream (view) and accept input
/// (control) strictly according to <see cref="Access"/>.
/// Every way out (Disconnect, Close frame, relay error, peer gone, cancellation, any exception)
/// closes <see cref="Access"/> first, so control is never left on.
/// </summary>
public sealed class ClientSession
{
    private readonly Func<CancellationToken, Task<IRelayTransport>> _connect;
    private readonly IConsentPrompt _consent;
    private readonly InputInjector _injector;
    private readonly IFrameSource _frames;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private int _started;
    private int _endSet;
    private SessionEndReason _endReason;
    private volatile ClientSessionState _state;

    public ClientSession(Uri relayUrl, IConsentPrompt consent, InputInjector injector, IFrameSource frames)
        : this(ct => WebSocketRelayTransport.ConnectAsync(relayUrl, ct), consent, injector, frames)
    {
        ArgumentNullException.ThrowIfNull(relayUrl);
        if (!WebSocketRelayTransport.IsAllowedUrl(relayUrl))
            throw new ArgumentException("Relay URL must use wss:// (ws:// only for loopback).", nameof(relayUrl));
    }

    internal ClientSession(Func<CancellationToken, Task<IRelayTransport>> connect, IConsentPrompt consent,
                           InputInjector injector, IFrameSource frames)
    {
        _connect = connect ?? throw new ArgumentNullException(nameof(connect));
        _consent = consent ?? throw new ArgumentNullException(nameof(consent));
        _injector = injector ?? throw new ArgumentNullException(nameof(injector));
        _frames = frames ?? throw new ArgumentNullException(nameof(frames));
        // Every change: first attempt the Access update to the supporter, then (if control is now off)
        // release held buttons and keys.
        Access.Changed += () =>
        {
            KickAccessUpdate();
            if (!Access.ControlAllowed) _injector.ReleaseAll();
        };
    }

    /// <summary>What the customer allowed. Fresh per session; closed for good when the session ends.</summary>
    public AccessState Access { get; } = new();

    internal InputInjector Injector => _injector;

    public ClientSessionState State => _state;

    public SessionEndReason EndReason => Volatile.Read(ref _endSet) == 0 ? SessionEndReason.None : _endReason;

    /// <summary>Display form of the code (1234-5678-9012). Raised once, only after the relay's Created frame.</summary>
    public event Action<string>? CodeReady;

    public event Action<ClientSessionState>? StateChanged;

    /// <summary>Raised once when the session is over; Access is already closed at that point.</summary>
    public event Action<SessionEndReason>? Ended;

    /// <summary>Test hook: result of every input event received from the support side.</summary>
    internal event Action<InjectionResult>? InputProcessed;

    /// <summary>Ends the session now: access is cleared synchronously, then Close is sent and capture stops.</summary>
    public void Disconnect() => End(SessionEndReason.LocalDisconnect);

    public async Task RunAsync(string code, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(code);
        string normalized = SessionCode.Normalize(code);
        if (!SessionCode.IsValidFormat(normalized))
            throw new ArgumentException($"Session code must be {SessionCode.Length} digits.", nameof(code));
        if (Interlocked.Exchange(ref _started, 1) != 0)
            throw new InvalidOperationException("A ClientSession can run only once.");

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        var token = linked.Token;
        IRelayTransport? transport = null;
        SecureChannel? channel = null;
        Task? receiveTask = null, captureTask = null;
        bool sendCloseOnExit = false;

        try
        {
            SetState(ClientSessionState.Connecting);
            // Both are Argon2id (~260 ms each): run them off the caller's thread.
            var hashTask = Task.Run(() => SessionCode.HashForRouting(normalized), token);
            var spakeTask = Task.Run(() => new Spake2(normalized, isClient: true), token);

            string hash = await hashTask;
            transport = await _connect(token);
            sendCloseOnExit = true;
            await SendFrameAsync(transport, MessageType.Create, Encoding.ASCII.GetBytes(hash), token);

            await ExpectAsync(transport, MessageType.Created, beforeJoin: true, token);
            RaiseCodeReady(SessionCode.FormatForDisplay(normalized));   // Ruling D: only after Created
            SetState(ClientSessionState.WaitingForPeer);

            await ExpectAsync(transport, MessageType.Joined, beforeJoin: true, token);

            // ---- SPAKE2 (party A). Until the channel exists, a failure sends nothing more. ----
            SetState(ClientSessionState.Securing);
            sendCloseOnExit = false;
            var spake = await spakeTask;
            await SendFrameAsync(transport, MessageType.Spake, spake.Start(), token);
            byte[] peerMessage = await ExpectAsync(transport, MessageType.Spake, beforeJoin: false, token);
            SpakeResult mine;
            try { mine = spake.Finish(peerMessage); }
            catch (CryptographicException) { throw new SessionEndException(SessionEndReason.AuthenticationFailed); }
            await SendFrameAsync(transport, MessageType.Spake, mine.ConfirmationTag, token);
            byte[] peerTag = await ExpectAsync(transport, MessageType.Spake, beforeJoin: false, token);

            // Ruling C: the key exists for us only if the peer proved knowledge of the code.
            if (!spake.VerifyPeerConfirmation(peerTag, out var key))
                throw new SessionEndException(SessionEndReason.AuthenticationFailed);
            try { channel = new SecureChannel(key, isClient: true); }
            finally { CryptographicOperations.ZeroMemory(key); }
            sendCloseOnExit = true;

            // ---- Consent. Input arriving meanwhile is read and dropped (ControlAllowed is false). ----
            SetState(ClientSessionState.AwaitingConsent);
            receiveTask = ReceiveLoopAsync(transport, channel, token);
            ConsentDecision decision = await _consent.RequestAsync(token);
            token.ThrowIfCancellationRequested();
            if (!decision.GrantsAnything)
                throw new SessionEndException(SessionEndReason.ConsentDenied);
            decision.ApplyTo(Access);   // no-op if Access was closed in the meantime
            token.ThrowIfCancellationRequested();

            SetState(ClientSessionState.Active);
            // From here on every Access change is sent to the supporter; this is the first one.
            _liveTransport = transport;
            _liveChannel = channel;
            await SendAccessUpdateAsync(transport, channel, null, token);
            if (Access.ViewAllowed)
            {
                await SendSecureAsync(transport, channel, ChannelMessageKind.ScreenInfo,
                    ChannelMessage.ScreenInfoBody(_frames.MonitorBounds.Size), token);
                await SendSecureAsync(transport, channel, ChannelMessageKind.MonitorList,
                    ChannelMessage.MonitorListBody(_frames.Monitors.Take(ChannelMessage.MaxMonitors).ToList(), _frames.MonitorIndex), token);
                var t = transport; var c = channel;
                _frames.MonitorBoundsChanged += _ => Volatile.Write(ref _screenInfoPending, 1);
                captureTask = Task.Run(() => CaptureLoopAsync(t, c, token), CancellationToken.None);
            }

            // Both loops call End() when they stop for a reason; that cancels the token.
            await Task.Delay(Timeout.Infinite, token);
        }
        catch (SessionEndException e) { End(e.Reason); }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            End(ct.IsCancellationRequested ? SessionEndReason.Cancelled : SessionEndReason.LocalDisconnect);
        }
        catch (WebSocketException) { End(SessionEndReason.NetworkError); }
        catch (IOException) { End(SessionEndReason.NetworkError); }
        catch (Exception e) when (e is CryptographicException or FormatException) { End(SessionEndReason.ProtocolError); }
        catch (Exception)
        {
            End(SessionEndReason.Error);
            throw;
        }
        finally
        {
            _injector.ReleaseAll();
            Access.Close();
            try { linked.Cancel(); } catch (ObjectDisposedException) { }
            await ObserveAsync(receiveTask);
            await ObserveAsync(captureTask);
            await ObserveAsync(PendingAccessSends());   // the final Access(0) goes out before Close
            _liveChannel = null;
            _liveTransport = null;

            if (transport is not null)
            {
                if (sendCloseOnExit && EndReason is not SessionEndReason.AuthenticationFailed)
                {
                    try
                    {
                        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        await transport.SendAsync(new Envelope(MessageType.Close, "", []).Serialize(), cts.Token);
                    }
                    catch { /* connection already gone */ }
                }
                try { await transport.CloseAsync(); } catch { }
                try { await transport.DisposeAsync(); } catch { }
            }
            channel?.Dispose();
            SetState(ClientSessionState.Ended);
            try { Ended?.Invoke(EndReason); } catch { }
        }
    }

    private async Task ReceiveLoopAsync(IRelayTransport transport, SecureChannel channel, CancellationToken token)
    {
        await Task.Yield();
        try
        {
            while (true)
            {
                byte[]? data = await transport.ReceiveAsync(token);
                if (data is null) { End(SessionEndReason.PeerLeft); return; }
                var env = Envelope.Parse(data);
                switch (env.Type)
                {
                    case MessageType.Ciphertext: break;
                    case MessageType.Close: End(SessionEndReason.PeerLeft); return;
                    case MessageType.Error: End(MapRelayError(env.Payload)); return;
                    default: End(SessionEndReason.ProtocolError); return;
                }

                var (kind, body) = ChannelMessage.Decode(channel.Open(env.Payload));
                if (kind == ChannelMessageKind.SelectMonitor)
                {
                    int index = ChannelMessage.DecodeSelectMonitor(body);   // FormatException: protocol error
                    if (Access.ViewAllowed && index < _frames.Monitors.Count) _frames.SelectMonitor(index);
                    continue;
                }
                if (kind != ChannelMessageKind.Input) { End(SessionEndReason.ProtocolError); return; }
                await HandleInputAsync(transport, channel, InputEvent.Parse(body), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e) when (e is WebSocketException or IOException) { End(SessionEndReason.NetworkError); }
        catch (Exception e) when (e is CryptographicException or FormatException) { End(SessionEndReason.ProtocolError); }
        catch (Exception) { End(SessionEndReason.Error); }
    }

    // The supporter is told at most once per second that their input is paused (keeps the channel quiet).
    private long _lastPausedNoticeTicks = long.MinValue;

    private bool ShouldNotifyPaused()
    {
        long now = DateTimeOffset.UtcNow.UtcTicks;
        long last = Interlocked.Read(ref _lastPausedNoticeTicks);
        if (last != long.MinValue && now - last < TimeSpan.TicksPerSecond) return false;
        Interlocked.Exchange(ref _lastPausedNoticeTicks, now);
        return true;
    }

    private async Task HandleInputAsync(IRelayTransport transport, SecureChannel channel, InputEvent e, CancellationToken token)
    {
        // Ruling G: the single injection path; consent is read live (and re-read under the injector's
        // held-input gate right before SendInput), never cached.
        var result = _injector.TryInject(e, _frames.MonitorBounds, () => Access.ControlAllowed);
        // Belt and braces: if control went off around this event, release anything held.
        if (!Access.ControlAllowed) _injector.ReleaseAll();
        try { InputProcessed?.Invoke(result); } catch { }
        if (result == InjectionResult.Blocked)
            await SendSecureAsync(transport, channel, ChannelMessageKind.InputBlocked, [], token);
        else if (result == InjectionResult.LocalBusy && ShouldNotifyPaused())
            await SendSecureAsync(transport, channel, ChannelMessageKind.InputPaused, [], token);
    }

    private int _screenInfoPending;   // set when the captured size changed; cleared when ScreenInfo is sent

    private async Task CaptureLoopAsync(IRelayTransport transport, SecureChannel channel, CancellationToken token)
    {
        try
        {
            await _frames.RunAsync(async (tile, ct) =>
            {
                if (!Access.ViewAllowed) return;   // checked per tile, not once
                if (Interlocked.Exchange(ref _screenInfoPending, 0) == 1)
                    await SendSecureAsync(transport, channel, ChannelMessageKind.ScreenInfo,
                        ChannelMessage.ScreenInfoBody(_frames.MonitorBounds.Size), ct);
                await SendSecureAsync(transport, channel, ChannelMessageKind.Tile, tile, ct);
            }, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e) when (e is WebSocketException or IOException) { End(SessionEndReason.NetworkError); }
        catch (Exception) { End(SessionEndReason.Error); }
    }

    /// <summary>Seal and send under one lock so record counters go out in order.</summary>
    private async Task SendSecureAsync(IRelayTransport transport, SecureChannel channel, ChannelMessageKind kind,
                                       byte[] body, CancellationToken token)
    {
        await _sendGate.WaitAsync(token);
        try
        {
            byte[] record = channel.Seal(ChannelMessage.Encode(kind, body));
            await transport.SendAsync(new Envelope(MessageType.Ciphertext, "", record).Serialize(), token);
        }
        finally { _sendGate.Release(); }
    }

    // ---- Access updates (ChannelMessage.Access, format unchanged) ----
    private volatile IRelayTransport? _liveTransport;   // set once the first Access message may be sent
    private volatile SecureChannel? _liveChannel;
    private int _lastAccessFlags = -1;                  // guarded by _sendGate
    private readonly object _accessSendLock = new();
    private Task _accessSends = Task.CompletedTask;

    /// <summary>
    /// Starts sending the current flags (or <paramref name="flagsOverride"/>) if the channel is live.
    /// Synchronous up to the send gate, so the attempt is made before the caller continues
    /// (e.g. before held input is released). Never throws; nothing is logged.
    /// </summary>
    private void KickAccessUpdate(byte? flagsOverride = null)
    {
        var t = _liveTransport;
        var c = _liveChannel;
        if (t is null || c is null) return;
        var send = SendAccessUpdateQuietlyAsync(t, c, flagsOverride);
        lock (_accessSendLock) _accessSends = Task.WhenAll(_accessSends, send);
    }

    private Task PendingAccessSends()
    {
        lock (_accessSendLock) return _accessSends;
    }

    private async Task SendAccessUpdateQuietlyAsync(IRelayTransport t, SecureChannel c, byte? flagsOverride)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await SendAccessUpdateAsync(t, c, flagsOverride, cts.Token);
        }
        catch { /* connection or channel already gone; the session is ending */ }
    }

    /// <summary>
    /// Sends Access with the flags as they are when the send gate is held (latest state wins), and
    /// only if they differ from the last flags sent, so an unchanged state sends nothing. Goes through
    /// the same gate as Tile/InputBlocked, keeping record order.
    /// </summary>
    private async Task SendAccessUpdateAsync(IRelayTransport transport, SecureChannel channel, byte? flagsOverride,
                                             CancellationToken token)
    {
        await _sendGate.WaitAsync(token);
        try
        {
            if (_liveChannel is null) return;   // channel torn down
            byte flags = flagsOverride ?? ChannelMessage.AccessBody(Access.ViewAllowed, Access.ControlAllowed)[0];
            if (flags == _lastAccessFlags) return;
            byte[] record = channel.Seal(ChannelMessage.Encode(ChannelMessageKind.Access, [flags]));
            await transport.SendAsync(new Envelope(MessageType.Ciphertext, "", record).Serialize(), token);
            _lastAccessFlags = flags;   // only after a successful send, so a failed one is retried on the next change
        }
        finally { _sendGate.Release(); }
    }

    private static Task SendFrameAsync(IRelayTransport transport, MessageType type, byte[] payload, CancellationToken token)
        => transport.SendAsync(new Envelope(type, "", payload).Serialize(), token);

    private static async Task<byte[]> ExpectAsync(IRelayTransport transport, MessageType expected, bool beforeJoin,
                                                  CancellationToken token)
    {
        byte[]? data = await transport.ReceiveAsync(token);
        if (data is null)
            throw new SessionEndException(beforeJoin ? SessionEndReason.NetworkError : SessionEndReason.PeerLeft);
        var env = Envelope.Parse(data);
        if (env.Type == MessageType.Error) throw new SessionEndException(MapRelayError(env.Payload));
        if (env.Type == MessageType.Close) throw new SessionEndException(SessionEndReason.PeerLeft);
        if (env.Type != expected) throw new SessionEndException(SessionEndReason.ProtocolError);
        return env.Payload;
    }

    internal static SessionEndReason MapRelayError(byte[] payload)
    {
        string reason;
        try { reason = Encoding.UTF8.GetString(payload); } catch { return SessionEndReason.RelayError; }
        return reason switch
        {
            "AlreadyUsed" => SessionEndReason.CodeUsed,
            "Expired" => SessionEndReason.CodeExpired,
            "NotFound" or "InvalidHello" => SessionEndReason.CodeInvalid,
            _ => SessionEndReason.RelayError,
        };
    }

    /// <summary>First reason wins. Access is closed on every call, before anything else.</summary>
    private void End(SessionEndReason reason)
    {
        KickAccessUpdate(0);       // tell the supporter first (attempt), then
        _injector.ReleaseAll();   // release held input before access is closed
        Access.Close();
        _injector.ReleaseAll();   // and anything a racing injection pressed meanwhile
        if (Interlocked.CompareExchange(ref _endSet, 2, 0) != 0) return;
        _endReason = reason;
        Volatile.Write(ref _endSet, 1);
        // Callbacks run off the caller's thread (Disconnect is called from the UI thread).
        try { _ = _stop.CancelAsync(); } catch (ObjectDisposedException) { }
    }

    private void SetState(ClientSessionState s)
    {
        _state = s;
        try { StateChanged?.Invoke(s); } catch { }
    }

    private void RaiseCodeReady(string display)
    {
        try { CodeReady?.Invoke(display); } catch { }
    }

    private static async Task ObserveAsync(Task? t)
    {
        if (t is null) return;
        try { await t; } catch { }
    }

    private sealed class SessionEndException(SessionEndReason reason) : Exception
    {
        public SessionEndReason Reason { get; } = reason;
    }
}
