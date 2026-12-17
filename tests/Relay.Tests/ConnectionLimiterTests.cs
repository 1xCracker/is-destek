using Microsoft.Extensions.Time.Testing;
using Relay.Sessions;

namespace Relay.Tests;

public class ConnectionLimiterTests
{
    [Fact]
    public void Refuses_when_the_concurrent_cap_is_reached_and_frees_on_release()
    {
        var limiter = new ConnectionLimiter(maxConcurrent: 2, maxPerIpPerMinute: 100, new FakeTimeProvider());
        Assert.Equal(ConnectionLimiter.Refusal.None, limiter.TryAcquire("1.1.1.1", out var a));
        Assert.Equal(ConnectionLimiter.Refusal.None, limiter.TryAcquire("2.2.2.2", out var b));
        Assert.Equal(ConnectionLimiter.Refusal.Busy, limiter.TryAcquire("3.3.3.3", out _));

        a!.Dispose();
        Assert.Equal(ConnectionLimiter.Refusal.None, limiter.TryAcquire("3.3.3.3", out _));
        b!.Dispose();
    }

    [Fact]
    public void One_address_is_limited_per_minute_and_the_window_resets()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.Zero));
        var limiter = new ConnectionLimiter(maxConcurrent: 100, maxPerIpPerMinute: 3, time);

        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(ConnectionLimiter.Refusal.None, limiter.TryAcquire("9.9.9.9", out var l));
            l!.Dispose();
        }
        Assert.Equal(ConnectionLimiter.Refusal.TooManyFromAddress, limiter.TryAcquire("9.9.9.9", out _));

        // Another address is not affected.
        Assert.Equal(ConnectionLimiter.Refusal.None, limiter.TryAcquire("8.8.8.8", out var other));
        other!.Dispose();

        time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(ConnectionLimiter.Refusal.None, limiter.TryAcquire("9.9.9.9", out var again));
        again!.Dispose();
    }

    [Fact]
    public void Disposing_a_lease_twice_releases_only_once()
    {
        var limiter = new ConnectionLimiter(maxConcurrent: 5, maxPerIpPerMinute: 100, new FakeTimeProvider());
        limiter.TryAcquire("4.4.4.4", out var lease);
        lease!.Dispose();
        lease.Dispose();
        Assert.Equal(0, limiter.Active);
    }
}
