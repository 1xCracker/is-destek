namespace Relay.Sessions;

/// <summary>
/// Protects the relay from floods: a cap on simultaneous WebSocket connections and a per-IP limit on how many
/// connections one address may open per minute. Thread-safe. A rejected connection gets 429/503 before any
/// protocol work, so nothing is parsed or allocated for it beyond this check.
/// </summary>
public sealed class ConnectionLimiter
{
    private readonly int _maxConcurrent;
    private readonly int _maxPerIpPerMinute;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly Dictionary<string, (DateTimeOffset WindowStart, int Count)> _perIp = new();
    private int _active;

    public ConnectionLimiter(int maxConcurrent, int maxPerIpPerMinute, TimeProvider time)
    {
        if (maxConcurrent <= 0) throw new ArgumentOutOfRangeException(nameof(maxConcurrent));
        if (maxPerIpPerMinute <= 0) throw new ArgumentOutOfRangeException(nameof(maxPerIpPerMinute));
        _maxConcurrent = maxConcurrent;
        _maxPerIpPerMinute = maxPerIpPerMinute;
        _time = time ?? throw new ArgumentNullException(nameof(time));
    }

    public int Active { get { lock (_gate) return _active; } }

    public enum Refusal { None, Busy, TooManyFromAddress }

    /// <summary>Reserves a slot for <paramref name="ip"/>. Dispose the lease when the connection ends.</summary>
    public Refusal TryAcquire(string ip, out Lease? lease)
    {
        lock (_gate)
        {
            lease = null;
            if (_active >= _maxConcurrent) return Refusal.Busy;

            var now = _time.GetUtcNow();
            var key = string.IsNullOrEmpty(ip) ? "unknown" : ip;
            var (start, count) = _perIp.TryGetValue(key, out var entry) ? entry : (now, 0);
            if (now - start >= TimeSpan.FromMinutes(1)) { start = now; count = 0; }
            if (count >= _maxPerIpPerMinute)
            {
                _perIp[key] = (start, count);
                return Refusal.TooManyFromAddress;
            }
            _perIp[key] = (start, count + 1);
            if (_perIp.Count > 10_000) Prune(now);   // bounded memory under address churn
            _active++;
            lease = new Lease(this);
            return Refusal.None;
        }
    }

    private void Release()
    {
        lock (_gate) { if (_active > 0) _active--; }
    }

    private void Prune(DateTimeOffset now)
    {
        foreach (var key in _perIp.Where(kv => now - kv.Value.WindowStart >= TimeSpan.FromMinutes(1)).Select(kv => kv.Key).ToList())
            _perIp.Remove(key);
    }

    public sealed class Lease : IDisposable
    {
        private ConnectionLimiter? _owner;

        internal Lease(ConnectionLimiter owner) => _owner = owner;

        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            owner?.Release();
        }
    }
}
