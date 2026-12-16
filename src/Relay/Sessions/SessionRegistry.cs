using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Shared;

namespace Relay.Sessions;

public sealed class SessionRegistry : IDisposable
{
    public static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(30);

    /// <summary>Expired entries linger this long so late joiners get Expired rather than NotFound.</summary>
    public static readonly TimeSpan ExpiredRetention = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<string, PendingSession> _sessions = new();
    private readonly TimeProvider _time;
    private readonly ITimer _sweeper;

    public SessionRegistry(TimeProvider time)
    {
        _time = time;
        _sweeper = time.CreateTimer(_ => Sweep(), null, SweepInterval, SweepInterval);
    }

    public int Count => _sessions.Count;
    public IReadOnlyCollection<string> KeysForTesting => _sessions.Keys.ToArray();

    /// <summary>Hex SHA-256 of the raw UTF-8 code; the only identity the relay keeps.</summary>
    public static string Hash(string code)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code))).ToLowerInvariant();

    public string Create(TimeSpan ttl)
    {
        while (true)
        {
            var code = SessionCode.Generate();
            var hash = Hash(code);
            if (_sessions.TryAdd(hash, new PendingSession(hash, _time.GetUtcNow() + ttl)))
                return code;
        }
    }

    public JoinResult TryJoin(string code, Guid connectionId)
    {
        if (!SessionCode.IsValidFormat(code)) return JoinResult.NotFound;
        return _sessions.TryGetValue(Hash(code), out var s)
            ? s.TryPair(connectionId, _time.GetUtcNow())
            : JoinResult.NotFound;
    }

    public void Remove(string code)
    {
        if (code is null) return;
        _sessions.TryRemove(Hash(code), out _);
    }

    /// <summary>Drops unjoined sessions whose TTL has elapsed. Paired sessions are removed explicitly via Remove.</summary>
    public void Sweep()
    {
        var now = _time.GetUtcNow();
        foreach (var (key, s) in _sessions)
            if (s.JoinerConnectionId is null && s.IsExpired(now - ExpiredRetention))
                _sessions.TryRemove(key, out _);
    }

    public void Dispose() => _sweeper.Dispose();
}
