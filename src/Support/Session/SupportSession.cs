using Shared.Transport;
using System.Drawing;
using System.IO;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Shared;
using Support.Viewer;

namespace Support.Session;

/// <summary>
/// One supporter-side session: SPAKE2 party B.
/// <para>Sequence (R1, the order defined by the customer client, party A): normalize and validate the typed
/// code, hash it off the caller's thread (R2), Hello(hash), wait for Joined, send our 65-byte point, receive the
/// peer's, Finish, send our 32-byte tag, receive and verify the peer's tag. The session key exists only after
/// <see cref="Spake2.VerifyPeerConfirmation"/> succeeds; it is zeroed right after the <see cref="SecureChannel"/>
/// is built. Any handshake failure ends the session without sending anything more.</para>
/// <para>Over the channel the customer sends Access, ScreenInfo, Tile and InputBlocked; this side sends only
/// Input. Input leaves only while the customer's latest Access grants control (and view) (R4); otherwise
/// events are dropped, never queued for later. Every way out (Disconnect, Close, relay error, peer gone,
/// network error, protocol error, cancellation) clears view and control first.</para>
/// <para>Nothing here logs the code, the hash, screen content or key material (R6).</para>
/// </summary>
public sealed class SupportSession
{
    /// <summary>Input events waiting for the network while control is on; beyond this they are dropped.</summary>
    public const int InputQueueCapacity = 1024;

    /// <summary>Largest accepted remote width or height in ScreenInfo; larger is a protocol error.</summary>
    public const int MaxScreenDimension = RemoteViewer.MaxDimension;

    // _endSet: 0 = running, 2 = end claimed (reason being written), 1 = ended (reason published).
    private const int EndRunning = 0, EndPublished = 1, EndClaimed = 2;

    /// <summary>True only once the end reason is published (never while it is still being written).</summary>
    internal bool HasEnded => Volatile.Read(ref _endSet) == EndPublished;

    /// <summary>Test hook: the cancellation source and send gate were disposed when the run finished.</summary>
    internal bool ResourcesReleased => Volatile.Read(ref _released) != 0;

    /// <summary>Test hook: runs inside End() after the end is claimed and before the reason is published.</summary>
    internal Action? EndClaimedHook;

    private int _released;

    private readonly Func<CancellationToken, Task<IRelayTransport>> _connect;
    private readonly Func<string, string> _hashForRouting;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    // Outgoing requests to the customer: remote input (dropped while control is off) and monitor selection.
    private readonly Channel<(ChannelMessageKind Kind, byte[] Body)> _input = Channel.CreateBounded<(ChannelMessageKind Kind, byte[] Body)>(
        new BoundedChannelOptions(InputQueueCapacity) { FullMode = BoundedChannelFullMode.Wait, SingleWriter = false, SingleReader = false });
    private readonly TaskCompletionSource _secured = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _accessLock = new();
    private int _started;
    private int _endSet;
    private SupportEndReason _endReason;
    private volatile SupportSessionState _state;
    private volatile bool _view, _control, _ended;
    private Size? _remoteSize;
    private Task _completion = Task.CompletedTask;

    public SupportSession(Uri relayUrl)
        : this(ct => WebSocketRelayTransport.ConnectAsync(relayUrl, ct))
    {
        ArgumentNullException.ThrowIfNull(relayUrl);
        if (!WebSocketRelayTransport.IsAllowedUrl(relayUrl))
            throw new ArgumentException("Relay URL must use wss:// (ws:// only for loopback).", nameof(relayUrl));
    }

    internal SupportSession(Func<CancellationToken, Task<IRelayTransport>> connect, Func<string, string>? hashForRouting = null)
    {
        _connect = connect ?? throw new ArgumentNullException(nameof(connect));
        _hashForRouting = hashForRouting ?? SessionCode.HashForRouting;
    }

    public SupportSessionState State => _state;

    /// <summary>None until the end is published; then the first reason. The reason is written before the flag.</summary>
    public SupportEndReason EndReason => Volatile.Read(ref _endSet) == EndPublished ? _endReason : SupportEndReason.None;

    /// <summary>The customer's latest Access grants view (cleared on any end).</summary>
    public bool ViewAllowed => _view;

    /// <summary>The customer's latest Access grants control together with view (cleared on any end).</summary>
    public bool ControlAllowed => _control;

    /// <summary>Remote monitor size from ScreenInfo, or null before it arrives.</summary>
    public Size? RemoteSize { get { lock (_accessLock) return _remoteSize; } }

    /// <summary>Completes when the session has fully ended (transport and channel disposed).</summary>
    public Task Completion => _completion;

    public event Action<SupportSessionState>? StateChanged;

    /// <summary>(view, control) after each Access message, and (false, false) when the session ends.</summary>
    public event Action<bool, bool>? AccessChanged;

    public event Action<Size>? ScreenInfoReceived;

    /// <summary>A decoded tile header and its JPEG. Not bound-checked: the consumer must clamp (R3, <see cref="RemoteViewer.PlanTile"/>).</summary>
    public event Action<Rectangle, byte[]>? TileReceived;

    /// <summary>The monitors the customer can share, in order; the index is what <see cref="SelectMonitor"/> takes.</summary>
    public event Action<ChannelMessage.MonitorListInfo>? MonitorListReceived;

    /// <summary>The customer side could not inject the last input (UAC / secure desktop).</summary>
    public event Action? InputBlocked;

    /// <summary>The customer is using their own mouse or keyboard; remote input is paused for a moment.</summary>
    public event Action? InputPaused;

    /// <summary>Raised once when the session is over; view and control are already cleared.</summary>
    public event Action<SupportEndReason>? Ended;

    /// <summary>
    /// Starts the session. Validates the code synchronously (ArgumentException, nothing hashed or sent), sets
    /// <see cref="SupportSessionState.Connecting"/> before returning, and runs everything else on the thread pool.
    /// The returned task completes once the secure channel is up or the session has ended (see
    /// <see cref="EndReason"/>); the session then keeps running until <see cref="Completion"/>.
    /// </summary>
    public Task ConnectAsync(string code, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(code);
        string normalized = SessionCode.Normalize(code);
        if (!SessionCode.IsValidFormat(normalized))
            throw new ArgumentException($"Session code must be {SessionCode.Length} digits.", nameof(code));
        if (Interlocked.Exchange(ref _started, 1) != 0)
            throw new InvalidOperationException("A SupportSession can connect only once.");

        SetState(SupportSessionState.Connecting);
        // Off the caller's (UI) thread: Argon2id hashing and the loops never touch the caller's context,
        // so the app can block briefly on Completion at exit without deadlocking.
        _completion = Task.Run(() => RunAsync(normalized, ct));
        return Task.WhenAny(_secured.Task, _completion);
    }

    /// <summary>
    /// Sends one input event if, and only if, the customer currently grants control. Otherwise the event is
    /// dropped (never queued). Throws only for an event the customer side would reject as malformed.
    /// </summary>
    public void SendInput(InputEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        try { InputEvent.Parse(e.Serialize()); }
        catch (FormatException ex) { throw new ArgumentException("Input event is not valid on the wire.", nameof(e), ex); }
        if (!_control || _ended) return;
        _input.Writer.TryWrite((ChannelMessageKind.Input, e.Serialize()));   // full queue: dropped
    }

    /// <summary>Asks the customer to share another monitor (its MonitorList index). Ignored after the session ends.</summary>
    public void SelectMonitor(int index)
    {
        if (_ended) return;
        _input.Writer.TryWrite((ChannelMessageKind.SelectMonitor, ChannelMessage.SelectMonitorBody(index)));
    }

    /// <summary>Ends the session now: view/control are cleared synchronously, then Close is sent if the channel is up.</summary>
    public void Disconnect() => End(SupportEndReason.LocalDisconnect);

    private async Task RunAsync(string normalized, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        var token = linked.Token;
        IRelayTransport? transport = null;
        SecureChannel? channel = null;
        Task? receiveTask = null, sendTask = null;
        bool sendCloseOnExit = false;

        try
        {
            token.ThrowIfCancellationRequested();
            // Both are Argon2id (~260 ms each).
            var hashTask = Task.Run(() => _hashForRouting(normalized), token);
            var spakeTask = Task.Run(() => new Spake2(normalized, isClient: false), token);

            string hash = await hashTask;
            transport = await _connect(token);
            sendCloseOnExit = true;
            await SendFrameAsync(transport, MessageType.Hello, Encoding.ASCII.GetBytes(hash), token);
            await ExpectAsync(transport, MessageType.Joined, beforeJoin: true, token);

            // ---- SPAKE2 (party B). Until the channel exists, a failure sends nothing more. ----
            SetState(SupportSessionState.Securing);
            sendCloseOnExit = false;
            var spake = await spakeTask;
            await SendFrameAsync(transport, MessageType.Spake, spake.Start(), token);
            byte[] peerMessage = await ExpectAsync(transport, MessageType.Spake, beforeJoin: false, token);
            SpakeResult mine;
            try { mine = spake.Finish(peerMessage); }
            catch (CryptographicException) { throw new SessionEndException(SupportEndReason.AuthenticationFailed); }
            await SendFrameAsync(transport, MessageType.Spake, mine.ConfirmationTag, token);
            byte[] peerTag = await ExpectAsync(transport, MessageType.Spake, beforeJoin: false, token);

            // R1: the key exists for us only if the customer proved knowledge of the code.
            if (!spake.VerifyPeerConfirmation(peerTag, out var key))
                throw new SessionEndException(SupportEndReason.AuthenticationFailed);
            try { channel = new SecureChannel(key, isClient: false); }
            finally { CryptographicOperations.ZeroMemory(key); }
            sendCloseOnExit = true;

            token.ThrowIfCancellationRequested();
            SetState(SupportSessionState.WaitingForAccess);
            var t = transport; var c = channel;
            receiveTask = ReceiveLoopAsync(t, c, token);
            sendTask = SendLoopAsync(t, c, token);
            _secured.TrySetResult();

            // Both loops call End() when they stop for a reason; that cancels the token.
            await Task.Delay(Timeout.Infinite, token);
        }
        catch (SessionEndException e) { End(e.Reason); }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            End(ct.IsCancellationRequested ? SupportEndReason.Cancelled : SupportEndReason.LocalDisconnect);
        }
        catch (Exception e) when (e is WebSocketException or IOException or System.Net.Http.HttpRequestException) { End(SupportEndReason.NetworkError); }
        catch (Exception e) when (e is CryptographicException or FormatException) { End(SupportEndReason.ProtocolError); }
        catch (Exception) { End(SupportEndReason.Error); }
        finally
        {
            ClearAccess();
            try { linked.Cancel(); } catch (ObjectDisposedException) { }
            await ObserveAsync(receiveTask);
            await ObserveAsync(sendTask);
            _input.Writer.TryComplete();
            while (_input.Reader.TryRead(out _)) { }
            var reason = AwaitPublishedEndReason();

            if (transport is not null)
            {
                if (sendCloseOnExit && reason is not SupportEndReason.AuthenticationFailed)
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
            // Nothing uses these after this point: End() returns early once the end is claimed, and the send
            // loop (the only gate user) has been observed above.
            linked.Dispose();
            _stop.Dispose();
            _sendGate.Dispose();
            Volatile.Write(ref _released, 1);
            SetState(SupportSessionState.Ended);
            _secured.TrySetResult();
            try { Ended?.Invoke(reason); } catch { }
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
                if (data is null) { End(SupportEndReason.PeerLeft); return; }
                var env = Envelope.Parse(data);
                switch (env.Type)
                {
                    case MessageType.Ciphertext: break;
                    case MessageType.Close: End(SupportEndReason.PeerLeft); return;
                    case MessageType.Error: End(MapRelayError(env.Payload)); return;
                    default: End(SupportEndReason.ProtocolError); return;
                }

                var (kind, body) = ChannelMessage.Decode(channel.Open(env.Payload));
                if (!Handle(kind, body)) { End(SupportEndReason.ProtocolError); return; }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e) when (e is WebSocketException or IOException) { End(SupportEndReason.NetworkError); }
        catch (Exception e) when (e is CryptographicException or FormatException) { End(SupportEndReason.ProtocolError); }
        catch (Exception) { End(SupportEndReason.Error); }
    }

    /// <summary>One plaintext channel message from the customer. False means protocol violation.</summary>
    private bool Handle(ChannelMessageKind kind, byte[] body)
    {
        switch (kind)
        {
            case ChannelMessageKind.Access:
            {
                if (body.Length != 1 || (body[0] & ~(ChannelMessage.ViewFlag | ChannelMessage.ControlFlag)) != 0) return false;
                bool view = (body[0] & ChannelMessage.ViewFlag) != 0;
                bool control = view && (body[0] & ChannelMessage.ControlFlag) != 0;   // control without view = none
                lock (_accessLock)
                {
                    if (_ended) return true;
                    // Never a moment with control on and view just cleared.
                    if (!control) _control = false;
                    _view = view;
                    _control = control;
                }
                if (!control) DrainInput();
                SetState(view ? SupportSessionState.Active : SupportSessionState.WaitingForAccess);
                try { AccessChanged?.Invoke(view, control); } catch { }
                return true;
            }
            case ChannelMessageKind.ScreenInfo:
            {
                var size = ChannelMessage.DecodeScreenInfo(body);   // FormatException: protocol error
                if (size.Width > RemoteViewer.MaxDimension || size.Height > RemoteViewer.MaxDimension) return false;
                lock (_accessLock) _remoteSize = size;
                try { ScreenInfoReceived?.Invoke(size); } catch { }
                return true;
            }
            case ChannelMessageKind.Tile:
            {
                var (rect, jpeg) = TileFrame.Decode(body);          // FormatException: protocol error
                if (!_view) return true;                            // not granted: dropped
                try { TileReceived?.Invoke(rect, jpeg); } catch { }
                return true;
            }
            case ChannelMessageKind.InputBlocked:
                if (body.Length != 0) return false;
                try { InputBlocked?.Invoke(); } catch { }
                return true;
            case ChannelMessageKind.MonitorList:
            {
                var info = ChannelMessage.DecodeMonitorList(body);   // FormatException: protocol error
                try { MonitorListReceived?.Invoke(info); } catch { }
                return true;
            }
            case ChannelMessageKind.InputPaused:
                if (body.Length != 0) return false;
                try { InputPaused?.Invoke(); } catch { }
                return true;
            default:
                return false;   // Input (or anything else) never comes from the customer
        }
    }

    private async Task SendLoopAsync(IRelayTransport transport, SecureChannel channel, CancellationToken token)
    {
        try
        {
            await foreach (var (kind, body) in _input.Reader.ReadAllAsync(token))
            {
                if (kind == ChannelMessageKind.Input && (!_control || _ended)) continue;   // control went away while queued: dropped
                await SendSecureAsync(transport, channel, kind, body, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (ChannelClosedException) { }
        catch (Exception e) when (e is WebSocketException or IOException) { End(SupportEndReason.NetworkError); }
        catch (Exception) { End(SupportEndReason.Error); }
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

    private static Task SendFrameAsync(IRelayTransport transport, MessageType type, byte[] payload, CancellationToken token)
        => transport.SendAsync(new Envelope(type, "", payload).Serialize(), token);

    private static async Task<byte[]> ExpectAsync(IRelayTransport transport, MessageType expected, bool beforeJoin,
                                                  CancellationToken token)
    {
        byte[]? data = await transport.ReceiveAsync(token);
        if (data is null)
            throw new SessionEndException(beforeJoin ? SupportEndReason.NetworkError : SupportEndReason.PeerLeft);
        var env = Envelope.Parse(data);
        if (env.Type == MessageType.Error) throw new SessionEndException(MapRelayError(env.Payload));
        if (env.Type == MessageType.Close) throw new SessionEndException(SupportEndReason.PeerLeft);
        if (env.Type != expected) throw new SessionEndException(SupportEndReason.ProtocolError);
        return env.Payload;
    }

    internal static SupportEndReason MapRelayError(byte[] payload)
    {
        string reason;
        try { reason = Encoding.UTF8.GetString(payload); } catch { return SupportEndReason.RelayError; }
        return reason switch
        {
            "AlreadyUsed" => SupportEndReason.CodeUsed,
            "Expired" => SupportEndReason.CodeExpired,
            "NotFound" or "InvalidHello" => SupportEndReason.CodeInvalid,
            _ => SupportEndReason.RelayError,
        };
    }

    /// <summary>First reason wins. View and control are cleared on every call, before anything else.</summary>
    private void End(SupportEndReason reason)
    {
        ClearAccess();
        if (Interlocked.CompareExchange(ref _endSet, EndClaimed, EndRunning) != EndRunning) return;
        EndClaimedHook?.Invoke();
        _endReason = reason;   // written before the flag is published: a reader never sees "ended" with None
        // Callbacks run off the caller's thread (Disconnect is called from the UI thread).
        try { _ = _stop.CancelAsync(); } catch (ObjectDisposedException) { }
        // Published last: the run's finally waits for this before disposing _stop, so the cancel above never
        // races with that dispose.
        Volatile.Write(ref _endSet, EndPublished);
    }

    /// <summary>Waits out a concurrent End() that has claimed the end but not yet published its reason.</summary>
    private SupportEndReason AwaitPublishedEndReason()
    {
        var spin = new SpinWait();
        while (Volatile.Read(ref _endSet) == EndClaimed) spin.SpinOnce();
        return EndReason;
    }

    private void ClearAccess()
    {
        bool changed;
        lock (_accessLock)
        {
            changed = _view || _control;
            _ended = true;
            _control = false;
            _view = false;
        }
        DrainInput();
        if (changed) { try { AccessChanged?.Invoke(false, false); } catch { } }
    }

    /// <summary>Drops queued remote input; monitor selection requests are kept.</summary>
    private void DrainInput()
    {
        var keep = new List<(ChannelMessageKind Kind, byte[] Body)>();
        while (_input.Reader.TryRead(out var item))
            if (item.Kind != ChannelMessageKind.Input) keep.Add(item);
        foreach (var item in keep) _input.Writer.TryWrite(item);
    }

    private void SetState(SupportSessionState s)
    {
        if (_state == SupportSessionState.Ended) return;
        _state = s;
        try { StateChanged?.Invoke(s); } catch { }
    }

    private static async Task ObserveAsync(Task? t)
    {
        if (t is null) return;
        try { await t; } catch { }
    }

    private sealed class SessionEndException(SupportEndReason reason) : Exception
    {
        public SupportEndReason Reason { get; } = reason;
    }
}
