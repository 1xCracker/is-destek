namespace Shared.Transport;

/// <summary>
/// Where the client connects: <c>--relay &lt;url&gt;</c>, else the <c>REMOTE_SUPPORT_RELAY</c> environment variable,
/// else the local development relay. A value that is given but unusable (not an absolute URL, or not wss://,
/// with ws:// allowed only for loopback) is an error: it never falls back to localhost.
/// </summary>
public sealed record RelayAddress(Uri? Url)
{
    public const string EnvironmentVariable = "REMOTE_SUPPORT_RELAY";
    public static readonly Uri DevelopmentDefault = new("ws://localhost:5113/ws");

    public bool IsValid => Url is not null;

    public static RelayAddress FromEnvironment(string[] args)
        => Resolve(args, Environment.GetEnvironmentVariable(EnvironmentVariable));

    public static RelayAddress Resolve(string[] args, string? environmentValue)
    {
        ArgumentNullException.ThrowIfNull(args);
        string? value = null;
        bool given = false;
        for (int i = 0; i < args.Length; i++)
        {
            if (!string.Equals(args[i], "--relay", StringComparison.OrdinalIgnoreCase)) continue;
            given = true;
            value = i + 1 < args.Length ? args[i + 1] : null;
        }
        if (!given && environmentValue is not null)
        {
            given = true;
            value = environmentValue;
        }
        if (!given) return new RelayAddress(DevelopmentDefault);

        return !string.IsNullOrWhiteSpace(value)
               && Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)
               && WebSocketRelayTransport.IsAllowedUrl(uri)
            ? new RelayAddress(uri)
            : new RelayAddress((Uri?)null);
    }
}
