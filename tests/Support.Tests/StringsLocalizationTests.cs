using System.Globalization;
using Support;

namespace Support.Tests;

public class StringsLocalizationTests
{
    private static string[] Keys() => typeof(Strings).GetProperties()
        .Where(p => p.PropertyType == typeof(string)).Select(p => p.Name).ToArray();

    private static string Read(string key) =>
        (string)typeof(Strings).GetProperty(key)!.GetValue(null)!;

    private static Dictionary<string, string> With(string culture)
    {
        var old = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            return Keys().ToDictionary(k => k, Read);
        }
        finally { CultureInfo.CurrentUICulture = old; }
    }

    [Fact]
    public void Localization_UnknownCultureFallsBackToNeutralEnglish()
    {
        var en = With("en-US");
        var de = With("de-DE");
        Assert.True(de.Count >= 9);
        Assert.Equal(en, de);
        Assert.All(de, kv => Assert.False(string.IsNullOrWhiteSpace(kv.Value)));
    }

    [Fact]
    public void Localization_TurkishSatelliteStillUsed()
    {
        var tr = With("tr-TR");
        var en = With("en-US");
        Assert.Equal("Bağlan", tr["Connect"]);
        Assert.All(tr, kv => Assert.NotEqual(en[kv.Key], kv.Value));
    }
}
