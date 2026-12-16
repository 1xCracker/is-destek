using System.Globalization;
using System.IO;
using System.Reflection;
using System.Xml.Linq;

namespace Support.Tests;

/// <summary>Ruling R6: every <see cref="Strings"/> property has a non-empty entry in both resx files, and the files have the same keys.</summary>
public class StringsTests
{
    private static Dictionary<string, string> Load(string file)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "src")))
            dir = dir.Parent;
        var path = Path.Combine(dir!.FullName, "src", "Support", "Resources", file);
        return XDocument.Load(path).Root!.Elements("data")
            .ToDictionary(d => (string)d.Attribute("name")!, d => (string?)d.Element("value") ?? "");
    }

    [Theory]
    [InlineData("Strings.resx")]
    [InlineData("Strings.tr.resx")]
    public void Every_wrapper_property_has_a_resource(string file)
    {
        var res = Load(file);
        var props = typeof(Strings).GetProperties(BindingFlags.Public | BindingFlags.Static);
        Assert.NotEmpty(props);
        foreach (var p in props)
        {
            Assert.True(res.ContainsKey(p.Name), $"{file} lacks {p.Name}");
            Assert.False(string.IsNullOrWhiteSpace(res[p.Name]), $"{file} {p.Name} empty");
        }
    }

    [Fact]
    public void Both_languages_have_the_same_keys()
        => Assert.Equal(Load("Strings.resx").Keys.Order(), Load("Strings.tr.resx").Keys.Order());

    [Fact]
    public void Resolves_per_ui_language()
    {
        var saved = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            Assert.Equal(Load("Strings.resx")["StatusConnecting"], Strings.StatusConnecting);
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("tr-TR");
            Assert.Equal(Load("Strings.tr.resx")["StatusConnecting"], Strings.StatusConnecting);
        }
        finally { CultureInfo.CurrentUICulture = saved; }
    }
}
