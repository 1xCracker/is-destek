namespace Client.Input;

/// <summary>
/// The customer's own mouse or keyboard has priority over the supporter. Every local input (not one we or the
/// supporter injected) calls <see cref="NoteLocalInput"/>; while the customer was active within
/// <see cref="Hold"/>, remote input is refused. When the customer goes idle for longer than <see cref="Hold"/>,
/// the supporter can take control again. Thread-safe: the hook thread writes, the session reads.
/// </summary>
public sealed class LocalInputPriority
{
    /// <summary>How long remote input stays paused after the last local input.</summary>
    public static readonly TimeSpan Hold = TimeSpan.FromSeconds(1);

    /// <summary>The instance the app uses; the low-level hook feeds it.</summary>
    public static readonly LocalInputPriority Shared = new();

    private long _lastLocalTicks = long.MinValue;

    public void NoteLocalInput(DateTimeOffset at)
    {
        long ticks = at.UtcTicks;
        // Keep the most recent time only (a late-arriving older note must not shorten the hold).
        long seen = Interlocked.Read(ref _lastLocalTicks);
        while (ticks > seen)
        {
            long before = Interlocked.CompareExchange(ref _lastLocalTicks, ticks, seen);
            if (before == seen) break;
            seen = before;
        }
    }

    /// <summary>True while the customer's own input is inside the hold window at <paramref name="now"/>.</summary>
    public bool IsLocalBusy(DateTimeOffset now)
    {
        long last = Interlocked.Read(ref _lastLocalTicks);
        if (last == long.MinValue) return false;
        return now.UtcTicks - last < Hold.Ticks;
    }
}
