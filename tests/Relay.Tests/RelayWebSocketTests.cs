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

    private string NewCode() => _factory.Services.GetRequiredService<SessionRegistry>().Create(TimeSpan.FromMinutes(5));

    private async Task<WebSocket> ConnectAsync(string code, bool sendHello = true)
    {
        var client = _factory.Server.CreateWebSocketClient();
        var ws = await client.ConnectAsync(new Uri(_factory.Server.BaseAddress, "/ws"), CancellationToken.None);
        if (sendHello)
        {
            var hello = new Envelope(MessageType.Hello, "", Encoding.ASCII.GetBytes(SessionCode.HashForRouting(code)));
            await ws.SendAsync(hello.Serialize(), WebSocketMessageType.Binary, true, CancellationToken.None);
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
        using var a = await ConnectAsync(code);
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
        using var a = await ConnectAsync(code);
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
        using var a = await ConnectAsync("123456789");
        Assert.Equal(MessageType.Error, (await ReceiveAsync(a)).Type);
    }

    [Fact]
    public async Task Raw_code_is_never_logged()
    {
        var code = NewCode();
        using var a = await ConnectAsync(code);
        using var b = await ConnectAsync(code);
        await ReceiveAsync(a); await ReceiveAsync(b);
        await SendAsync(a, new Envelope(MessageType.Ciphertext, "s", new byte[] { 1 }));
        await ReceiveAsync(b);
        using var c = await ConnectAsync(code);
        await ReceiveAsync(c);
        using var d = await ConnectAsync("123456789");
        await ReceiveAsync(d);

        Assert.DoesNotContain(_factory.Logs.Lines, l => l.Contains(code));
        Assert.DoesNotContain(_factory.Logs.Lines, l => l.Contains(SessionCode.HashForRouting(code)));
    }

    [Fact]
    public async Task Peer_disconnect_closes_other_side_and_code_is_dead()
    {
        var code = NewCode();
        using var a = await ConnectAsync(code);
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
