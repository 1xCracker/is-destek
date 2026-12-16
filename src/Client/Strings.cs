using System.Globalization;
using System.Resources;
using Shared.Localization;

namespace Client;

public static class Strings
{
    private static readonly ResourceManager Rm = new("Client.Resources.Strings", typeof(Strings).Assembly);

    private static string Get(string key) =>
        Rm.GetString(key, LanguageSelector.ResourceCulture(CultureInfo.CurrentUICulture)) ?? key;

    public static string CodeLabel => Get(nameof(CodeLabel));
    public static string Connect => Get(nameof(Connect));
    public static string ConsentPrompt => Get(nameof(ConsentPrompt));
    public static string Disconnect => Get(nameof(Disconnect));
    public static string AccessOn => Get(nameof(AccessOn));
    public static string ErrorCodeInvalid => Get(nameof(ErrorCodeInvalid));
    public static string ErrorCodeUsed => Get(nameof(ErrorCodeUsed));
    public static string ErrorCodeExpired => Get(nameof(ErrorCodeExpired));
    public static string ErrorNetwork => Get(nameof(ErrorNetwork));
    public static string ConsentTitle => Get(nameof(ConsentTitle));
    public static string ConsentShareScreen => Get(nameof(ConsentShareScreen));
    public static string ConsentAllowControl => Get(nameof(ConsentAllowControl));
    public static string ConsentAllow => Get(nameof(ConsentAllow));
    public static string ConsentDeny => Get(nameof(ConsentDeny));
    public static string AppTitle => Get(nameof(AppTitle));
    public static string CodeHint => Get(nameof(CodeHint));
    public static string CodeExpiresIn => Get(nameof(CodeExpiresIn));
    public static string CodePreparing => Get(nameof(CodePreparing));
    public static string CodePairing => Get(nameof(CodePairing));
    public static string ErrorRelayUnavailable => Get(nameof(ErrorRelayUnavailable));
    public static string TryAgain => Get(nameof(TryAgain));
    public static string SessionEndedNewCode => Get(nameof(SessionEndedNewCode));
    public static string ErrorRelayAddress => Get(nameof(ErrorRelayAddress));
    public static string ErrorCodeGeneration => Get(nameof(ErrorCodeGeneration));
}
