using System.Net.WebSockets;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Relay.Sessions;
using Shared;

namespace Relay.Tests;

public class RelayWebSocketTests : IClassFixture<RelayWebSocketTests.Factory>
{
    public sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public readonly System.Collections.Concurrent.ConcurrentQueue<string> Lines = new();
        public ILogger CreateLogger(string categoryName) => new L(this);
        public void Dispose() { }
        private sealed class L(CapturingLoggerProvider p) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => p.Lines.Enqueue(formatter(state, exception) + exception);
        }
    }

    public sealed class Factory : WebApplicationFactory<Program>
    {
        public CapturingLoggerProvider Logs { get; } = new();
        protected override void ConfigureWebHost(IWebHostBuilder builder)
            => builder.ConfigureLogging(l => { l.ClearProviders(); l.SetMinimumLevel(LogLevel.Trace); l.AddProvider(Logs); });
    }

    private readonly Factory _factory;
    public RelayWebSocketTests(Factory factory) => _factory = factory;

    private static string NewCode() => SessionCode.Generate();

    /// <summary>A real host waits for its registration before showing the code; tests do the same.</summary>
    public static async Task WaitRegisteredAsync(Factory f, string code)
    {
        var reg = f.Services.GetRequiredService<SessionRegistry>();
        var hash = RouteHash.Of(code);
        for (var i = 0; i < 500 && !reg.ContainsByHash(hash); i++) await Task.Delay(10);
    }

    private async Task<WebSocket> ConnectAsync(string code, bool host = false, bool sendHello = true)
    {
        var client = _factory.Server.CreateWebSocketClient();
        var ws = await client.ConnectAsync(new Uri(_factory.Server.BaseAddress, "/ws"), CancellationToken.None);
        if (sendHello)
        {
            var hello = new Envelope(host ? MessageType.Create : MessageType.Hello, "", Encoding.ASCII.GetBytes(RouteHash.Of(code)));
            await ws.SendAsync(hello.Serialize(), WebSocketMessageType.Binary, true, CancellationToken.None);
            if (host) await WaitRegisteredAsync(_factory, code);
        }
        return ws;
    }

    private static async Task<Envelope> ReceiveAsync(WebSocket ws)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var buf = new byte[64 * 1024];
        using var ms = new MemoryStream();
        WebSocketReceiveResult r;
        do
        {
            r = await ws.ReceiveAsync(buf, cts.Token);
            if (r.MessageType == WebSocketMessageType.Close) throw new InvalidOperationException("closed");
            ms.Write(buf, 0, r.Count);
        } while (!r.EndOfMessage);
        return Envelope.Parse(ms.ToArray());
    }

    private static Task SendAsync(WebSocket ws, Envelope e)
        => ws.SendAsync(e.Serialize(), WebSocketMessageType.Binary, true, CancellationToken.None);

    [Fact]
    public async Task Two_clients_pair_and_ciphertext_is_relayed_unchanged()
    {
        var code = NewCode();
        using var a = await ConnectAsync(code, host: true);
        using var b = await ConnectAsync(code);
        Assert.Equal(MessageType.Joined, (await ReceiveAsync(a)).Type);
        Assert.Equal(MessageType.Joined, (await ReceiveAsync(b)).Type);

        var payload = new byte[] { 1, 2, 3, 250, 0, 7 };
        var frame = new Envelope(MessageType.Ciphertext, "s1", payload);
        await SendAsync(a, frame);
        Assert.Equal(frame, await ReceiveAsync(b));

        var spake = new Envelope(MessageType.Spake, "s1", new byte[] { 9, 9 });
        await SendAsync(b, spake);
        Assert.Equal(spake, await ReceiveAsync(a));
    }

    [Fact]
    public async Task Third_connection_with_same_code_gets_error_and_is_closed()
    {
        var code = NewCode();
        using var a = await ConnectAsync(code, host: true);
        using var b = await ConnectAsync(code);
        await ReceiveAsync(a); await ReceiveAsync(b);

        using var c = await ConnectAsync(code);
        var err = await ReceiveAsync(c);
        Assert.Equal(MessageType.Error, err.Type);
        var buf = new byte[1024];
        var r = await c.ReceiveAsync(buf, new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);
        Assert.Equal(WebSocketMessageType.Close, r.MessageType);
    }

    [Fact]
    public async Task Unknown_code_gets_error()
    {
        using var a = await ConnectAsync("123456789012");
        Assert.Equal(MessageType.Error, (await ReceiveAsync(a)).Type);
    }

    [Fact]
    public async Task Raw_code_is_never_logged()
    {
        var code = NewCode();
        using var a = await ConnectAsync(code, host: true);
        using var b = await ConnectAsync(code);
        await ReceiveAsync(a); await ReceiveAsync(b);
        await SendAsync(a, new Envelope(MessageType.Ciphertext, "s", new byte[] { 1 }));
        await ReceiveAsync(b);
        using var c = await ConnectAsync(code);
        await ReceiveAsync(c);
        using var d = await ConnectAsync("123456789012");
        await ReceiveAsync(d);

        Assert.DoesNotContain(_factory.Logs.Lines, l => l.Contains(code));
        Assert.DoesNotContain(_factory.Logs.Lines, l => l.Contains(RouteHash.Of(code)));
    }

    [Fact]
    public async Task Peer_disconnect_closes_other_side_and_code_is_dead()
    {
        var code = NewCode();
        using var a = await ConnectAsync(code, host: true);
        using var b = await ConnectAsync(code);
        await ReceiveAsync(a); await ReceiveAsync(b);
        await a.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        var buf = new byte[1024];
        var r = await b.ReceiveAsync(buf, new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);
        Assert.Equal(WebSocketMessageType.Close, r.MessageType);

        using var c = await ConnectAsync(code);
        Assert.Equal(MessageType.Error, (await ReceiveAsync(c)).Type);
    }

    [Fact]
    public async Task Health_returns_ok()
    {
        var resp = await _factory.CreateClient().GetAsync("/health");
        Assert.Equal(System.Net.HttpStatusCode.OK, resp.StatusCode);
    }
}

public class RelayCreateTests : IClassFixture<RelayWebSocketTests.Factory>
{
    private readonly RelayWebSocketTests.Factory _factory;
    public RelayCreateTests(RelayWebSocketTests.Factory f) => _factory = f;

    private async Task<(WebSocket ws, List<byte[]> sent)> OpenAsync(MessageType type, string code, byte[]? extra = null)
    {
        var ws = await _factory.Server.CreateWebSocketClient()
            .ConnectAsync(new Uri(_factory.Server.BaseAddress, "/ws"), CancellationToken.None);
        var payload = Encoding.ASCII.GetBytes(RouteHash.Of(code)).Concat(extra ?? []).ToArray();
        var bytes = new Envelope(type, "", payload).Serialize();
        await ws.SendAsync(bytes, WebSocketMessageType.Binary, true, CancellationToken.None);
        if (type == MessageType.Create) await RelayWebSocketTests.WaitRegisteredAsync(_factory, code);
        return (ws, new List<byte[]> { bytes });
    }

    private static async Task<Envelope> RecvAsync(WebSocket ws)
    {
        var buf = new byte[64 * 1024];
        var r = await ws.ReceiveAsync(buf, new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);
        return Envelope.Parse(buf.AsSpan(0, r.Count).ToArray());
    }

    [Fact]
    public async Task Create_registers_hash_and_joiner_pairs()
    {
        var code = SessionCode.Generate();
        var (host, _) = await OpenAsync(MessageType.Create, code, new byte[] { 0, 0, 1, 44 });
        var (joiner, _) = await OpenAsync(MessageType.Hello, code);
        Assert.Equal(MessageType.Joined, (await RecvAsync(host)).Type);
        Assert.Equal(MessageType.Joined, (await RecvAsync(joiner)).Type);
        var reg = _factory.Services.GetRequiredService<SessionRegistry>();
        Assert.True(reg.ContainsByHash(RouteHash.Of(code)));
    }

    [Fact]
    public async Task Second_create_with_same_hash_is_rejected()
    {
        var code = SessionCode.Generate();
        var (host, _) = await OpenAsync(MessageType.Create, code);
        var (dup, _) = await OpenAsync(MessageType.Create, code);
        var err = await RecvAsync(dup);
        Assert.Equal(MessageType.Error, err.Type);
        Assert.Equal("AlreadyUsed", Encoding.UTF8.GetString(err.Payload));
        // original host session still usable
        var (joiner, _) = await OpenAsync(MessageType.Hello, code);
        Assert.Equal(MessageType.Joined, (await RecvAsync(joiner)).Type);
        Assert.Equal(MessageType.Joined, (await RecvAsync(host)).Type);
    }

    [Fact]
    public async Task Join_without_create_is_not_found()
    {
        var (joiner, _) = await OpenAsync(MessageType.Hello, SessionCode.Generate());
        var err = await RecvAsync(joiner);
        Assert.Equal("NotFound", Encoding.UTF8.GetString(err.Payload));
    }

    [Fact]
    public async Task Raw_code_never_appears_in_frames_or_logs()
    {
        var code = SessionCode.Generate();
        var raw = Encoding.ASCII.GetBytes(code);
        var (host, sent1) = await OpenAsync(MessageType.Create, code);
        var (joiner, sent2) = await OpenAsync(MessageType.Hello, code);
        var received = new[] { await RecvAsync(host), await RecvAsync(joiner) };
        foreach (var f in sent1.Concat(sent2).Concat(received.Select(e => e.Serialize())))
            Assert.False(f.AsSpan().IndexOf(raw) >= 0, "raw code present in a frame");
        Assert.DoesNotContain(_factory.Logs.Lines, l => l.Contains(code));
    }
}
