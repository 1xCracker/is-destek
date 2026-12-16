using System.Globalization;
using System.Resources;
using Shared.Localization;

namespace Support;

public static class Strings
{
    private static readonly ResourceManager Rm = new("Support.Resources.Strings", typeof(Strings).Assembly);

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
}
