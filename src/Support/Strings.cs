using Shared.Transport;
using System.Globalization;
using System.Resources;

namespace Support;

public static class Strings
{
    private static readonly ResourceManager Rm = new("Support.Resources.Strings", typeof(Strings).Assembly);

    private static string Get(string key) =>
        Rm.GetString(key, CultureInfo.CurrentUICulture) ?? key;

    public static string CodeLabel => Get(nameof(CodeLabel));
    public static string Connect => Get(nameof(Connect));
    public static string ConsentPrompt => Get(nameof(ConsentPrompt));
    public static string Disconnect => Get(nameof(Disconnect));
    public static string AccessOn => Get(nameof(AccessOn));
    public static string ErrorCodeInvalid => Get(nameof(ErrorCodeInvalid));
    public static string ErrorCodeUsed => Get(nameof(ErrorCodeUsed));
    public static string ErrorCodeExpired => Get(nameof(ErrorCodeExpired));
    public static string ErrorNetwork => Get(nameof(ErrorNetwork));
    public static string AppTitle => Get(nameof(AppTitle));
    public static string StatusConnecting => Get(nameof(StatusConnecting));
    public static string StatusSecuring => Get(nameof(StatusSecuring));
    public static string StatusWaitingForAccess => Get(nameof(StatusWaitingForAccess));
    public static string StatusViewOnly => Get(nameof(StatusViewOnly));
    public static string StatusControl => Get(nameof(StatusControl));
    public static string StatusEnded => Get(nameof(StatusEnded));
    public static string StatusPeerLeft => Get(nameof(StatusPeerLeft));
    public static string InputBlockedNotice => Get(nameof(InputBlockedNotice));
    public static string ErrorCodeFormat => Get(nameof(ErrorCodeFormat));
    public static string ErrorRelayAddress => Get(nameof(ErrorRelayAddress));
    public static string HomeHint => Get(nameof(HomeHint));
    public static string RecentTitle => Get(nameof(RecentTitle));
    public static string RecentEmpty => Get(nameof(RecentEmpty));
    public static string RecentCodeFormat => Get(nameof(RecentCodeFormat));
    public static string RecentInProgress => Get(nameof(RecentInProgress));
    public static string InputPausedNotice => Get(nameof(InputPausedNotice));
    public static string NewConnectionTab => Get(nameof(NewConnectionTab));
    public static string MonitorFormat => Get(nameof(MonitorFormat));
    public static string CloseTabTooltip => Get(nameof(CloseTabTooltip));
}
