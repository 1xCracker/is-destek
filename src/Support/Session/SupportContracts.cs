namespace Support.Session;

/// <summary>One relay connection carrying serialized <see cref="Shared.Envelope"/> frames.</summary>
public interface IRelayTransport : IAsyncDisposable
{
    Task SendAsync(byte[] frame, CancellationToken ct);

    /// <summary>One whole frame, or null when the connection was closed by the other end.</summary>
    Task<byte[]?> ReceiveAsync(CancellationToken ct);

    Task CloseAsync();
}

/// <summary>
/// Idle → Connecting (hash, connect, Hello) → Securing (SPAKE2 as party B) → WaitingForAccess (channel up,
/// customer has not granted view) → Active (view granted; control only if also granted) → Ended.
/// Any step may go straight to Ended.
/// </summary>
public enum SupportSessionState { Idle, Connecting, Securing, WaitingForAccess, Active, Ended }

public enum SupportEndReason
{
    None,
    LocalDisconnect,
    Cancelled,
    PeerLeft,
    CodeUsed,
    CodeExpired,
    CodeInvalid,
    RelayError,
    AuthenticationFailed,
    ProtocolError,
    NetworkError,
    Error,
}

public static class SupportEndText
{
    /// <summary>User-facing message for an end reason (always from resources).</summary>
    public static string For(SupportEndReason reason) => reason switch
    {
        SupportEndReason.CodeUsed => Strings.ErrorCodeUsed,
        SupportEndReason.CodeExpired => Strings.ErrorCodeExpired,
        SupportEndReason.CodeInvalid or SupportEndReason.AuthenticationFailed => Strings.ErrorCodeInvalid,
        SupportEndReason.PeerLeft => Strings.StatusPeerLeft,
        SupportEndReason.LocalDisconnect or SupportEndReason.Cancelled or SupportEndReason.None => Strings.StatusEnded,
        _ => Strings.ErrorNetwork,
    };
}
