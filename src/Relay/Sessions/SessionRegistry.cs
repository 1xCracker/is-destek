using System.Collections.Concurrent;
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
        => SessionCode.HashForRouting(code);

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
        return TryJoinByHash(Hash(code), connectionId);
    }

    /// <summary>Joins by routing hash (what the relay receives in Hello); the raw code is never needed.</summary>
    public JoinResult TryJoinByHash(string hash, Guid connectionId)
        => hash is not null && _sessions.TryGetValue(hash, out var s)
            ? s.TryPair(connectionId, _time.GetUtcNow())
            : JoinResult.NotFound;

    public bool ContainsByHash(string hash) => hash is not null && _sessions.ContainsKey(hash);

    /// <summary>Registers a client-generated session by routing hash. False if the hash already exists.</summary>
    public bool RegisterByHash(string hash, TimeSpan ttl, Guid hostConnectionId)
        => hash is not null
           && _sessions.TryAdd(hash, new PendingSession(hash, _time.GetUtcNow() + ttl) { HostConnectionId = hostConnectionId });

    public void Remove(string code)
    {
        if (code is null) return;
        RemoveByHash(Hash(code));
    }

    public void RemoveByHash(string hash)
    {
        if (hash is null) return;
        _sessions.TryRemove(hash, out _);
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
