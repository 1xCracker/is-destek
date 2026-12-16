using Shared;

namespace Shared.Tests;

public class SessionCodeTests
{
    [Fact]
    public void Generate_returns_twelve_digits()
    {
        var code = SessionCode.Generate();
        Assert.Matches(@"^[0-9]{12}$", code);
        Assert.Equal(12, code.Length);
    }

    [Fact]
    public void Generate_output_is_valid_format()
        => Assert.True(SessionCode.IsValidFormat(SessionCode.Generate()));

    [Theory]
    [InlineData("123456789")]      // 9 hane
    [InlineData("12345678901")]    // 11 hane
    [InlineData("1234567890123")]  // 13 hane
    [InlineData("12345678901a")]   // harf
    [InlineData("")]
    [InlineData("١٢٣٤٥٦٧٨٩٠١٢")]   // Arabic-Indic digits
    [InlineData("１２３４５６７８９０１２")] // fullwidth digits
    public void IsValidFormat_rejects(string code) => Assert.False(SessionCode.IsValidFormat(code));

    [Fact]
    public void IsValidFormat_rejects_null() => Assert.False(SessionCode.IsValidFormat(null!));

    [Fact]
    public void IsValidFormat_accepts_leading_zeros() => Assert.True(SessionCode.IsValidFormat("000000000001"));

    [Fact]
    public void FormatForDisplay_groups_by_four() => Assert.Equal("1234-5678-9012", SessionCode.FormatForDisplay("123456789012"));

    [Theory]
    [InlineData("1234-5678-9012")]
    [InlineData("1234 5678 9012")]
    [InlineData(" 1234-5678 9012 ")]
    [InlineData("123456789012")]
    public void Normalize_strips_hyphens_and_spaces(string input)
    {
        var n = SessionCode.Normalize(input);
        Assert.Equal("123456789012", n);
        Assert.True(SessionCode.IsValidFormat(n));
    }
}
