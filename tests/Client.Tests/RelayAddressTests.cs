using Shared.Transport;
using Client.Session;

namespace Client.Tests;

public class RelayAddressTests
{
    [Fact]
    public void Nothing_configured_uses_the_local_development_relay()
    {
        var r = RelayAddress.Resolve([], null);
        Assert.True(r.IsValid);
        Assert.Equal(new Uri("ws://localhost:5113/ws"), r.Url);
    }

    [Fact]
    public void Argument_wins_over_environment()
    {
        var r = RelayAddress.Resolve(["--relay", "wss://relay.example/ws"], "wss://other.example/ws");
        Assert.True(r.IsValid);
        Assert.Equal(new Uri("wss://relay.example/ws"), r.Url);
    }

    [Fact]
    public void Environment_is_used_when_no_argument()
    {
        var r = RelayAddress.Resolve([], "wss://env.example/ws");
        Assert.Equal(new Uri("wss://env.example/ws"), r.Url);
    }

    [Theory]
    [InlineData("not a url")]
    [InlineData("relay.example/ws")]
    [InlineData("http://relay.example/ws")]
    [InlineData("ws://relay.example/ws")]     // plain ws only for loopback
    [InlineData("")]
    public void Malformed_argument_is_an_error_not_a_fallback(string value)
    {
        var r = RelayAddress.Resolve(["--relay", value], null);
        Assert.False(r.IsValid);
        Assert.Null(r.Url);
    }

    [Theory]
    [InlineData("not a url")]
    [InlineData("https://relay.example")]
    [InlineData("   ")]
    public void Malformed_environment_value_is_an_error_not_a_fallback(string value)
    {
        var r = RelayAddress.Resolve([], value);
        Assert.False(r.IsValid);
        Assert.Null(r.Url);
    }

    [Fact]
    public void Relay_flag_without_a_value_is_an_error()
    {
        var r = RelayAddress.Resolve(["--relay"], "wss://env.example/ws");
        Assert.False(r.IsValid);
    }
}
