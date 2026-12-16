using System.Drawing;
using Shared;

namespace Shared.Tests;

public class ChannelMessageTests
{
    [Fact]
    public void Encode_decode_roundtrips()
    {
        var (kind, body) = ChannelMessage.Decode(ChannelMessage.Encode(ChannelMessageKind.Input, [1, 2, 3]));
        Assert.Equal(ChannelMessageKind.Input, kind);
        Assert.Equal(new byte[] { 1, 2, 3 }, body);
    }

    [Fact]
    public void Decode_rejects_empty_and_unknown_kind()
    {
        Assert.Throws<FormatException>(() => ChannelMessage.Decode([]));
        Assert.Throws<FormatException>(() => ChannelMessage.Decode([0]));
        Assert.Throws<FormatException>(() => ChannelMessage.Decode([99, 1]));
    }

    [Fact]
    public void Access_flags_are_independent()
    {
        Assert.Equal(new byte[] { 0 }, ChannelMessage.AccessBody(false, false));
        Assert.Equal(new byte[] { 1 }, ChannelMessage.AccessBody(true, false));
        Assert.Equal(new byte[] { 3 }, ChannelMessage.AccessBody(true, true));
    }

    [Fact]
    public void ScreenInfo_roundtrips_and_rejects_bad_input()
    {
        Assert.Equal(new Size(2560, 1440), ChannelMessage.DecodeScreenInfo(ChannelMessage.ScreenInfoBody(new Size(2560, 1440))));
        Assert.Throws<FormatException>(() => ChannelMessage.DecodeScreenInfo(new byte[7]));
        Assert.Throws<FormatException>(() => ChannelMessage.DecodeScreenInfo(new byte[8]));
    }
}
