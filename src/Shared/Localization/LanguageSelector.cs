using System.Globalization;

namespace Shared.Localization;

public static class LanguageSelector
{
    /// <summary>Returns "tr" for Turkish cultures, "en" for everything else.</summary>
    public static string Resolve(CultureInfo culture) =>
        culture.TwoLetterISOLanguageName == "tr" ? "tr" : "en";

    public static CultureInfo ResourceCulture(CultureInfo culture) =>
        CultureInfo.GetCultureInfo(Resolve(culture) == "tr" ? "tr" : "en");
}
