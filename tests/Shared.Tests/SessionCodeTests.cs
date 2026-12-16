using Shared;

namespace Shared.Tests;

public class SessionCodeTests
{
    [Fact]
    public void Generate_returns_nine_digits()
    {
        var code = SessionCode.Generate();
        Assert.Matches(@"^\d{9}$", code);
    }

    [Fact]
    public void Generate_output_is_valid_format()
        => Assert.True(SessionCode.IsValidFormat(SessionCode.Generate()));

    [Theory]
    [InlineData("12345678")]   // 8 hane
    [InlineData("1234567890")] // 10 hane
    [InlineData("12345678a")]  // harf
    [InlineData("")]
    public void IsValidFormat_rejects(string code) => Assert.False(SessionCode.IsValidFormat(code));

    [Fact]
    public void IsValidFormat_rejects_null() => Assert.False(SessionCode.IsValidFormat(null!));

    [Fact]
    public void IsValidFormat_accepts_leading_zeros() => Assert.True(SessionCode.IsValidFormat("000000001"));
}
