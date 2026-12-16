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

    [Fact]
    public void HashForRouting_is_deterministic_64_lower_hex_and_differs_per_code()
    {
        var a1 = SessionCode.HashForRouting("123456789012");
        var a2 = SessionCode.HashForRouting("1234-5678-9012"); // normalized to the same code
        var b = SessionCode.HashForRouting("123456789013");
        Assert.Equal(a1, a2);
        Assert.NotEqual(a1, b);
        Assert.True(SessionCode.IsValidRoutingHash(a1));
    }

    [Fact]
    public void HashForRouting_rejects_nine_digit_code_with_ArgumentException()
    {
        Assert.Throws<ArgumentException>(() => SessionCode.HashForRouting("123456789"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("ABC")]
    public void IsValidRoutingHash_rejects_bad_input(string? h) => Assert.False(SessionCode.IsValidRoutingHash(h));

    [Fact]
    public void IsValidRoutingHash_rejects_uppercase_and_wrong_length()
    {
        Assert.False(SessionCode.IsValidRoutingHash(new string('A', 64)));
        Assert.False(SessionCode.IsValidRoutingHash(new string('a', 63)));
        Assert.True(SessionCode.IsValidRoutingHash(new string('a', 64)));
    }

    [Fact]
    public void FormatForDisplay_throws_on_nine_digits()
        => Assert.Throws<ArgumentException>(() => SessionCode.FormatForDisplay("123456789"));

    [Fact]
    public void FormatForDisplay_throws_on_null()
        => Assert.Throws<ArgumentNullException>(() => SessionCode.FormatForDisplay(null!));

    [Fact]
    public void FormatForDisplay_throws_on_non_ascii_digits()
        => Assert.Throws<ArgumentException>(() => SessionCode.FormatForDisplay("１２３４５６７８９０１２"));
}
