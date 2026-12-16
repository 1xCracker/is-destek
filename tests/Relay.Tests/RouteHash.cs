using System.Collections.Concurrent;
using Shared;

namespace Relay.Tests;

/// <summary>Memoizes the (slow, Argon2id) routing hash so each code is hashed once per test run.</summary>
internal static class RouteHash
{
    private static readonly ConcurrentDictionary<string, string> Cache = new();
    public static string Of(string code) => Cache.GetOrAdd(code, SessionCode.HashForRouting);
}
