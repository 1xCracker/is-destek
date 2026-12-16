namespace Relay.Sessions;

public enum JoinResult { Paired, NotFound, Expired, AlreadyUsed }

/// <summary>A session waiting for (or already holding) its joiner. Identified by the client-computed Argon2id routing hash; never holds the raw code.</summary>
public sealed class PendingSession
{
    private readonly object _gate = new();

    public PendingSession(string hash, DateTimeOffset expiresAt)
    {
        Hash = hash;
        ExpiresAt = expiresAt;
    }

    public string Hash { get; }
    public DateTimeOffset ExpiresAt { get; }
    public Guid? JoinerConnectionId { get; private set; }
    public Guid? HostConnectionId { get; init; }

    public bool IsExpired(DateTimeOffset now) => now >= ExpiresAt;

    public JoinResult TryPair(Guid connectionId, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (JoinerConnectionId is not null) return JoinResult.AlreadyUsed;
            if (IsExpired(now)) return JoinResult.Expired;
            JoinerConnectionId = connectionId;
            return JoinResult.Paired;
        }
    }
}
