using System.Globalization;
using System.Reflection;
using System.Xml.Linq;

namespace Client.Tests;

/// <summary>Every <see cref="Strings"/> property must have a non-empty entry in both resx files.</summary>
public class StringsTests
{
    private static Dictionary<string, string> Load(string file)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "src")))
            dir = dir.Parent;
        var path = Path.Combine(dir!.FullName, "src", "Client", "Resources", file);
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
    public void Resolves_per_ui_language()
    {
        var saved = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            Assert.Equal(Load("Strings.resx")["CodePreparing"], Strings.CodePreparing);
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("tr-TR");
            Assert.Equal(Load("Strings.tr.resx")["CodePreparing"], Strings.CodePreparing);
        }
        finally { CultureInfo.CurrentUICulture = saved; }
    }
}
