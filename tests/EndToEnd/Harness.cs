using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Client.Input;
using Client.Session;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging;
using Shared;
using Support.Session;
using ClientTransport = Client.Session.IRelayTransport;
using SupportTransport = Support.Session.IRelayTransport;

namespace EndToEnd;

// ============================================================================================================
// Harness for the end-to-end suite. Only the platform edges are fakes (R2): the frame source (a fixed bitmap
// instead of DXGI), the SendInput sender (a recorder), and the consent prompt (scripted). The relay is the real
// ASP.NET Core app in-process; ClientSession, SupportSession, Spake2 and SecureChannel are the production code.
// The transport below is a thin WebSocket pipe to the in-process server (the production transport dials a real
// socket, which TestServer does not offer); it also tapes every frame on the wire.
// Nothing here writes a code, a routing hash or key material to test output (R5).
// ============================================================================================================

/// <summary>The real relay, in-process, with every log line captured.</summary>
public sealed class RelayFactory : WebApplicationFactory<Program>
{
    public CapturingLoggerProvider Logs { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
        => builder.ConfigureLogging(l => { l.ClearProviders(); l.SetMinimumLevel(LogLevel.Trace); l.AddProvider(Logs); });
}

public sealed class CapturingLoggerProvider : ILoggerProvider
{
    public readonly ConcurrentQueue<string> Lines = new();
    public ILogger CreateLogger(string categoryName) => new L(this, categoryName);
    public void Dispose() { }

    private sealed class L(CapturingLoggerProvider p, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                                Func<TState, Exception?, string> formatter)
            => p.Lines.Enqueue($"{category}: {formatter(state, exception)} {exception}");
    }
}

/// <summary>One frame seen on a party's socket. Incoming frames are exactly what the relay forwarded or produced.</summary>
public sealed record TapedFrame(long Seq, string Party, bool Outgoing, byte[] Bytes)
{
    public Envelope Envelope => Envelope.Parse(Bytes);

    /// <summary>Never the bytes: a failure message listing frames must not leak the routing hash (R5).</summary>
    public override string ToString() => $"#{Seq} {Party} {(Outgoing ? "out" : "in")} {(MessageType)Bytes[0]} ({Bytes.Length} B)";
}

public sealed class FrameTape
{
    private long _seq;
    private readonly ConcurrentQueue<TapedFrame> _frames = new();

    public void Add(string party, bool outgoing, byte[] bytes)
        => _frames.Enqueue(new TapedFrame(Interlocked.Increment(ref _seq), party, outgoing, (byte[])bytes.Clone()));

    public TapedFrame[] Snapshot() => _frames.OrderBy(f => f.Seq).ToArray();
}

/// <summary>WebSocket to the in-process relay; implements both apps' transport contracts and tapes every frame.</summary>
public sealed class TestTransport : ClientTransport, SupportTransport
{
    private const int MaxFrameBytes = 4 * 1024 * 1024;
    private readonly WebSocket _ws;
    private readonly FrameTape _tape;
    private readonly string _party;
    private readonly SemaphoreSlim _sendGate = new(1, 1);

    private TestTransport(WebSocket ws, FrameTape tape, string party) { _ws = ws; _tape = tape; _party = party; }

    public static async Task<TestTransport> ConnectAsync(RelayFactory relay, FrameTape tape, string party, CancellationToken ct)
    {
        var ws = await relay.Server.CreateWebSocketClient().ConnectAsync(new Uri(relay.Server.BaseAddress, "/ws"), ct);
        return new TestTransport(ws, tape, party);
    }

    public async Task SendAsync(byte[] frame, CancellationToken ct)
    {
        await _sendGate.WaitAsync(ct);
        try
        {
            _tape.Add(_party, outgoing: true, frame);
            await _ws.SendAsync(frame, WebSocketMessageType.Binary, true, ct);
        }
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
            if (ms.Length + r.Count > MaxFrameBytes) throw new WebSocketException(WebSocketError.Faulted, "Frame too large.");
            ms.Write(buf, 0, r.Count);
            if (r.EndOfMessage)
            {
                var frame = ms.ToArray();
                _tape.Add(_party, outgoing: false, frame);
                return frame;
            }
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
        return ValueTask.CompletedTask;
    }
}

/// <summary>Stands in for SendInput: records every native input and reports it as sent.</summary>
public sealed class RecordingSender
{
    private readonly List<InputInjector.NativeInput> _inputs = new();

    internal (int Sent, int Error) Send(InputInjector.NativeInput[] inputs)
    {
        lock (_inputs) _inputs.AddRange(inputs);
        return (inputs.Length, 0);
    }

    internal InputInjector.NativeInput[] Snapshot() { lock (_inputs) return _inputs.ToArray(); }

    public int Count { get { lock (_inputs) return _inputs.Count; } }
}

/// <summary>Answers the consent question as the test says, at once.</summary>
public sealed class ScriptedConsent(ConsentDecision answer) : IConsentPrompt
{
    private int _calls;
    public int Calls => Volatile.Read(ref _calls);

    public Task<ConsentDecision> RequestAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref _calls);
        return Task.FromResult(answer);
    }
}

/// <summary>Stands in for DXGI capture: one fixed bitmap, sent once at start and again whenever the test asks.</summary>
public sealed class FakeFrameSource(Rectangle bounds) : IFrameSource
{
    private readonly Channel<bool> _more = Channel.CreateUnbounded<bool>();
    private int _offered;

    public Rectangle MonitorBounds { get; } = bounds;
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Tiles handed to the session (it decides per tile whether view allows sending).</summary>
    public int Offered => Volatile.Read(ref _offered);

    public void EmitAnotherTile() => _more.Writer.TryWrite(true);

    public async Task RunAsync(Func<byte[], CancellationToken, Task> sendTile, CancellationToken ct)
    {
        Started.TrySetResult();
        try
        {
            Interlocked.Increment(ref _offered);
            await sendTile(FixedScreen.Tile, ct);
            await foreach (var _ in _more.Reader.ReadAllAsync(ct))
            {
                Interlocked.Increment(ref _offered);
                await sendTile(FixedScreen.Tile, ct);
            }
        }
        finally { Stopped.TrySetResult(); }
    }
}

/// <summary>The fixed "screen": a noisy 64x48 bitmap (so its JPEG bytes are distinctive), as one tile.</summary>
public static class FixedScreen
{
    public static readonly Rectangle TileRect = new(16, 8, 64, 48);
    public static readonly byte[] Jpeg = MakeJpeg();
    public static readonly byte[] Tile = TileFrame.Encode(TileRect, Jpeg);

    private static byte[] MakeJpeg()
    {
        using var bmp = new Bitmap(TileRect.Width, TileRect.Height, PixelFormat.Format24bppRgb);
        for (int y = 0; y < bmp.Height; y++)
            for (int x = 0; x < bmp.Width; x++)
                bmp.SetPixel(x, y, Color.FromArgb((x * 37 + y * 11) & 255, (x * 5 ^ y * 13) & 255, (y * 9 + x * x) & 255));
        var jpeg = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
        using var p = new EncoderParameters(1);
        p.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 90L);
        using var ms = new MemoryStream();
        bmp.Save(ms, jpeg, p);
        return ms.ToArray();
    }
}

/// <summary>Argon2id once per distinct code for everything the test itself hashes (R4).</summary>
public static class RouteHashCache
{
    private static readonly ConcurrentDictionary<string, string> Cache = new();
    public static string Of(string code) => Cache.GetOrAdd(SessionCode.Normalize(code), SessionCode.HashForRouting);
}

/// <summary>Short SHA-256 fingerprint: the only form in which secrets may appear in a failure message (R5).</summary>
public static class Fp
{
    public static string Of(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..12];
}

public static class Wait
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    /// <summary>Bounded poll: fails with <paramref name="what"/> if the condition is not met in time.</summary>
    public static async Task Until(Func<bool> condition, string what)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.Elapsed > Timeout) throw new Xunit.Sdk.XunitException($"Timed out after {Timeout.TotalSeconds:0}s waiting for: {what}");
            await Task.Delay(10);
        }
    }

    public static async Task<T> For<T>(Task<T> task, string what)
    {
        try { return await task.WaitAsync(Timeout); }
        catch (TimeoutException) { throw new Xunit.Sdk.XunitException($"Timed out after {Timeout.TotalSeconds:0}s waiting for: {what}"); }
    }

    public static async Task For(Task task, string what)
    {
        try { await task.WaitAsync(Timeout); }
        catch (TimeoutException) { throw new Xunit.Sdk.XunitException($"Timed out after {Timeout.TotalSeconds:0}s waiting for: {what}"); }
    }
}

/// <summary>The customer side: a real <see cref="ClientSession"/> over the real relay, with fake platform edges.</summary>
public sealed class Customer
{
    public static readonly Rectangle DefaultBounds = new(100, 50, 1280, 720);

    public ClientSession Session { get; }
    public RecordingSender Recorder { get; } = new();
    public FakeFrameSource Frames { get; }
    public ScriptedConsent Consent { get; }
    public ConcurrentQueue<ClientSessionState> States { get; } = new();
    public ConcurrentQueue<InjectionResult> InputResults { get; } = new();
    public TaskCompletionSource CodeReady { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<SessionEndReason> Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task Run { get; private set; } = Task.CompletedTask;

    public Customer(RelayFactory relay, FrameTape tape, ConsentDecision answer, Rectangle? bounds = null)
    {
        Frames = new FakeFrameSource(bounds ?? DefaultBounds);
        Consent = new ScriptedConsent(answer);
        Session = new ClientSession(
            async ct => (ClientTransport)await TestTransport.ConnectAsync(relay, tape, "customer", ct),
            Consent, new InputInjector(Recorder.Send), Frames);
        Session.StateChanged += s => States.Enqueue(s);
        Session.CodeReady += _ => CodeReady.TrySetResult();   // the display code itself is not kept
        Session.InputProcessed += r => InputResults.Enqueue(r);
        Session.Ended += r => Ended.TrySetResult(r);
    }

    public void Start(string code) => Run = Task.Run(() => Session.RunAsync(code, CancellationToken.None));

    public async Task StopAsync()
    {
        Session.Disconnect();
        await Wait.For(Run, "customer session to finish");
    }
}

/// <summary>The support side: a real <see cref="SupportSession"/> over the real relay.</summary>
public sealed class Supporter
{
    public SupportSession Session { get; }
    public ConcurrentQueue<(Rectangle Rect, byte[] Jpeg)> Tiles { get; } = new();
    public ConcurrentQueue<(bool View, bool Control)> AccessLog { get; } = new();
    public ConcurrentQueue<SupportSessionState> States { get; } = new();
    public TaskCompletionSource<SupportEndReason> Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <param name="hashForRouting">Defaults to the cached real routing hash of the typed code.</param>
    public Supporter(RelayFactory relay, FrameTape tape, string party = "supporter", Func<string, string>? hashForRouting = null)
    {
        Session = new SupportSession(
            async ct => (SupportTransport)await TestTransport.ConnectAsync(relay, tape, party, ct),
            hashForRouting ?? RouteHashCache.Of);
        Session.TileReceived += (r, j) => Tiles.Enqueue((r, j));
        Session.AccessChanged += (v, c) => AccessLog.Enqueue((v, c));
        Session.StateChanged += s => States.Enqueue(s);
        Session.Ended += r => Ended.TrySetResult(r);
    }

    public Task ConnectAsync(string code) => Wait.For(Session.ConnectAsync(code, CancellationToken.None), "supporter connect");

    public async Task StopAsync()
    {
        Session.Disconnect();
        await Wait.For(Session.Completion, "supporter session to finish");
    }

    /// <summary>
    /// Simulates a modified (malicious) supporter build: flips SupportSession's private control flag so input
    /// leaves even though the customer did not grant control. Used only to prove that the customer side is the
    /// enforcement point. Reflection on a test-only path; no production seam.
    /// </summary>
    public void ForgeControlFlag()
    {
        var f = typeof(SupportSession).GetField("_control", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                ?? throw new InvalidOperationException("SupportSession._control not found");
        f.SetValue(Session, true);
    }
}
