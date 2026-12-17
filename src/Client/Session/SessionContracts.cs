using System.Drawing;

namespace Client.Session;

/// <summary>Asks the customer what to allow. Must return <see cref="ConsentDecision.None"/> on deny/close
/// and must honour cancellation (close the prompt).</summary>
public interface IConsentPrompt
{
    Task<ConsentDecision> RequestAsync(CancellationToken ct);
}

/// <summary>Produces encoded <see cref="Shared.TileFrame"/>s for one monitor until cancelled.</summary>
public interface IFrameSource
{
    /// <summary>Bounds of the captured monitor in virtual-desktop pixels (also used to place input).</summary>
    Rectangle MonitorBounds { get; }

    /// <summary>Raised when the captured size changes (display mode change). Default: never raised.</summary>
    event Action<Rectangle>? MonitorBoundsChanged
    {
        add { }
        remove { }
    }

    /// <summary>Every monitor that can be captured, in the order the supporter's MonitorList uses. Default: just this one.</summary>
    IReadOnlyList<Rectangle> Monitors => [MonitorBounds];

    /// <summary>Index into <see cref="Monitors"/> of the captured monitor.</summary>
    int MonitorIndex => 0;

    /// <summary>Capture another monitor from now on. Default: not supported.</summary>
    void SelectMonitor(int index) { }

    Task RunAsync(Func<byte[], CancellationToken, Task> sendTile, CancellationToken ct);
}

public enum ClientSessionState { Idle, Connecting, WaitingForPeer, Securing, AwaitingConsent, Active, Ended }

public enum SessionEndReason
{
    None,
    LocalDisconnect,
    Cancelled,
    ConsentDenied,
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

public static class SessionEndText
{
    /// <summary>User-facing message for an end reason, or null when no message is needed.</summary>
    public static string? For(SessionEndReason reason) => reason switch
    {
        SessionEndReason.CodeUsed => Strings.ErrorCodeUsed,
        SessionEndReason.CodeExpired => Strings.ErrorCodeExpired,
        SessionEndReason.CodeInvalid or SessionEndReason.AuthenticationFailed => Strings.ErrorCodeInvalid,
        SessionEndReason.PeerLeft or SessionEndReason.NetworkError or SessionEndReason.RelayError
            or SessionEndReason.ProtocolError or SessionEndReason.Error => Strings.ErrorNetwork,
        _ => null,
    };
}
