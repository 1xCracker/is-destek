using Microsoft.AspNetCore.HttpOverrides;
using Relay.Sessions;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<SessionRegistry>();
builder.Services.AddSingleton<RelayHub>();
builder.Services.AddSingleton(sp => new ConnectionLimiter(
    maxConcurrent: 2000, maxPerIpPerMinute: 60, sp.GetRequiredService<TimeProvider>()));
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    // TLS terminates at the reverse proxy in production.
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
});

var app = builder.Build();

app.UseForwardedHeaders();
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });

app.MapGet("/health", () => Results.Ok());

app.Map("/ws", async (HttpContext ctx, RelayHub hub, ConnectionLimiter limiter) =>
{
    if (!ctx.WebSockets.IsWebSocketRequest)
    {
        ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }
    // Checked before the upgrade: a refused client costs no WebSocket and no protocol work.
    var refusal = limiter.TryAcquire(ctx.Connection.RemoteIpAddress?.ToString() ?? "", out var lease);
    if (refusal != ConnectionLimiter.Refusal.None)
    {
        ctx.Response.StatusCode = refusal == ConnectionLimiter.Refusal.Busy
            ? StatusCodes.Status503ServiceUnavailable
            : StatusCodes.Status429TooManyRequests;
        return;
    }
    using (lease)
    {
        using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
        await hub.HandleAsync(ws, ctx.RequestAborted);
    }
});

app.Run();

public partial class Program { }
