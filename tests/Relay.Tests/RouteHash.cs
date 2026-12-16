using System.Collections.Concurrent;
using Relay.Sessions;
using Shared;

namespace Relay.Tests;

/// <summary>Memoizes the (slow, Argon2id) routing hash so each code is hashed once per test run.</summary>
internal static class RouteHash
{
    private static readonly ConcurrentDictionary<string, string> Cache = new();
    public static string Of(string code) => Cache.GetOrAdd(code, SessionCode.HashForRouting);
}

/// <summary>Test-only raw-code conveniences: the relay itself exposes hash-based methods only.</summary>
internal static class RegistryTestExtensions
{
    public static string Create(this SessionRegistry reg, TimeSpan ttl)
    {
        var code = SessionCode.Generate();
        Assert.True(reg.RegisterByHash(RouteHash.Of(code), ttl, Guid.NewGuid()));
        return code;
    }

    public static JoinResult TryJoin(this SessionRegistry reg, string code, Guid id)
        => reg.TryJoinByHash(RouteHash.Of(code), id);

    public static void Remove(this SessionRegistry reg, string code) => reg.RemoveByHash(RouteHash.Of(code));
}
