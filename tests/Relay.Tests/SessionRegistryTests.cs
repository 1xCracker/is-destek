using Microsoft.Extensions.Time.Testing;
using Relay.Sessions;
using Shared;

namespace Relay.Tests;

public class SessionRegistryTests
{
    [Fact]
    public void Second_join_with_same_code_is_rejected()
    {
        using var reg = new SessionRegistry(TimeProvider.System);
        var code = reg.Create(TimeSpan.FromMinutes(5));
        Assert.True(SessionCode.IsValidFormat(code));
        Assert.Equal(JoinResult.Paired, reg.TryJoin(code, Guid.NewGuid()));
        Assert.Equal(JoinResult.AlreadyUsed, reg.TryJoin(code, Guid.NewGuid()));
    }

    [Fact]
    public void Join_after_ttl_is_expired()
    {
        var time = new FakeTimeProvider();
        using var reg = new SessionRegistry(time);
        var code = reg.Create(TimeSpan.FromMinutes(5));
        time.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(JoinResult.Expired, reg.TryJoin(code, Guid.NewGuid()));
    }

    [Fact]
    public void Join_just_before_ttl_is_paired()
    {
        var time = new FakeTimeProvider();
        using var reg = new SessionRegistry(time);
        var code = reg.Create(TimeSpan.FromMinutes(5));
        time.Advance(TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(1));
        Assert.Equal(JoinResult.Paired, reg.TryJoin(code, Guid.NewGuid()));
    }

    [Fact]
    public void Unknown_code_is_not_found()
    {
        using var reg = new SessionRegistry(TimeProvider.System);
        Assert.Equal(JoinResult.NotFound, reg.TryJoin("000000000", Guid.NewGuid()));
    }

    [Fact]
    public void Malformed_code_is_not_found()
    {
        using var reg = new SessionRegistry(TimeProvider.System);
        Assert.Equal(JoinResult.NotFound, reg.TryJoin("abc", Guid.NewGuid()));
    }

    [Fact]
    public void Removed_code_cannot_be_reused()
    {
        using var reg = new SessionRegistry(TimeProvider.System);
        var code = reg.Create(TimeSpan.FromMinutes(5));
        Assert.Equal(JoinResult.Paired, reg.TryJoin(code, Guid.NewGuid()));
        reg.Remove(code);
        Assert.NotEqual(JoinResult.Paired, reg.TryJoin(code, Guid.NewGuid()));
    }

    [Fact]
    public void Expired_entries_are_swept_in_background()
    {
        var time = new FakeTimeProvider();
        using var reg = new SessionRegistry(time);
        var code = reg.Create(TimeSpan.FromMinutes(5));
        time.Advance(TimeSpan.FromMinutes(5) + SessionRegistry.ExpiredRetention + SessionRegistry.SweepInterval);
        Assert.Equal(0, reg.Count);
        Assert.Equal(JoinResult.NotFound, reg.TryJoin(code, Guid.NewGuid()));
    }

    [Fact]
    public void Registry_keys_are_sha256_hashes_not_raw_codes()
    {
        using var reg = new SessionRegistry(TimeProvider.System);
        var code = reg.Create(TimeSpan.FromMinutes(5));
        Assert.DoesNotContain(code, reg.KeysForTesting);
        Assert.Contains(SessionRegistry.Hash(code), reg.KeysForTesting);
        Assert.All(reg.KeysForTesting, k => Assert.Equal(64, k.Length));
    }

    [Fact]
    public void Concurrent_joins_pair_exactly_once()
    {
        using var reg = new SessionRegistry(TimeProvider.System);
        var code = reg.Create(TimeSpan.FromMinutes(5));
        var results = new JoinResult[32];
        Parallel.For(0, results.Length, i => results[i] = reg.TryJoin(code, Guid.NewGuid()));
        Assert.Equal(1, results.Count(r => r == JoinResult.Paired));
        Assert.Equal(31, results.Count(r => r == JoinResult.AlreadyUsed));
    }
}

public class SessionRegistryHashTests
{
    [Fact]
    public void TryJoinByHash_pairs_once_then_rejects()
    {
        using var reg = new SessionRegistry(TimeProvider.System);
        var code = reg.Create(TimeSpan.FromMinutes(5));
        var hash = SessionCode.HashForRouting(code);
        Assert.Equal(SessionRegistry.Hash(code), hash);
        Assert.True(reg.ContainsByHash(hash));
        Assert.Equal(JoinResult.Paired, reg.TryJoinByHash(hash, Guid.NewGuid()));
        Assert.Equal(JoinResult.AlreadyUsed, reg.TryJoinByHash(hash, Guid.NewGuid()));
        reg.RemoveByHash(hash);
        Assert.False(reg.ContainsByHash(hash));
        Assert.Equal(JoinResult.NotFound, reg.TryJoinByHash(hash, Guid.NewGuid()));
    }
}
