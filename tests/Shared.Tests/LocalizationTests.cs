using System.Globalization;
using System.Xml.Linq;
using Shared.Localization;

namespace Shared.Tests;

public class LocalizationTests
{
    private static readonly string[] RequiredKeys =
    {
        "CodeLabel", "Connect", "ConsentPrompt", "Disconnect", "AccessOn",
        "ErrorCodeInvalid", "ErrorCodeUsed", "ErrorCodeExpired", "ErrorNetwork",
    };

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "src")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }

    private static Dictionary<string, string> Load(string app, string file)
    {
        var path = Path.Combine(RepoRoot(), "src", app, "Resources", file);
        return XDocument.Load(path).Root!.Elements("data")
            .ToDictionary(d => (string)d.Attribute("name")!, d => (string?)d.Element("value") ?? "");
    }

    [Theory]
    [InlineData("Client")]
    [InlineData("Support")]
    public void Localization_EveryKeyExistsInBothLanguages(string app)
    {
        var en = Load(app, "Strings.resx");
        var tr = Load(app, "Strings.tr.resx");
        Assert.Equal(en.Keys.OrderBy(k => k), tr.Keys.OrderBy(k => k));
        foreach (var key in RequiredKeys)
        {
            Assert.False(string.IsNullOrWhiteSpace(en[key]), $"en {key}");
            Assert.False(string.IsNullOrWhiteSpace(tr[key]), $"tr {key}");
        }
    }

    [Theory]
    [InlineData("tr", "tr")]
    [InlineData("tr-TR", "tr")]
    [InlineData("en-US", "en")]
    [InlineData("de-DE", "en")]
    [InlineData("", "en")]
    public void Localization_CultureMapsToLanguage(string culture, string expected)
    {
        Assert.Equal(expected, LanguageSelector.Resolve(CultureInfo.GetCultureInfo(culture)));
    }
}
