using System.Drawing;
using Shared;

namespace Shared.Tests;

public class MonitorListTests
{
    private static readonly Rectangle Primary = new(0, 0, 1920, 1080);
    private static readonly Rectangle Second = new(1920, -180, 2560, 1440);   // second screen, left of the origin above it

    [Fact]
    public void Monitor_list_roundtrips_with_the_current_index()
    {
        var info = ChannelMessage.DecodeMonitorList(ChannelMessage.MonitorListBody([Primary, Second], 1));

        Assert.Equal(1, info.Current);
        Assert.Equal(new[] { Primary, Second }, info.Screens);
    }

    [Fact]
    public void Monitor_list_keeps_negative_origins()
    {
        var info = ChannelMessage.DecodeMonitorList(ChannelMessage.MonitorListBody([Second], 0));

        Assert.Equal(new Rectangle(1920, -180, 2560, 1440), info.Screens[0]);
    }

    [Fact]
    public void Monitor_list_rejects_empty_and_too_many()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ChannelMessage.MonitorListBody([], 0));
        var many = Enumerable.Range(0, ChannelMessage.MaxMonitors + 1).Select(i => new Rectangle(i, 0, 10, 10)).ToList();
        Assert.Throws<ArgumentOutOfRangeException>(() => ChannelMessage.MonitorListBody(many, 0));
    }

    [Fact]
    public void Monitor_list_rejects_current_index_outside_the_list()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ChannelMessage.MonitorListBody([Primary], 1));
    }

    [Fact]
    public void Decode_rejects_malformed_bodies()
    {
        var good = ChannelMessage.MonitorListBody([Primary, Second], 0);

        Assert.Throws<FormatException>(() => ChannelMessage.DecodeMonitorList(good.AsSpan(0, good.Length - 1)));   // truncated
        Assert.Throws<FormatException>(() => ChannelMessage.DecodeMonitorList(ReadOnlySpan<byte>.Empty));
        Assert.Throws<FormatException>(() => ChannelMessage.DecodeMonitorList([0, 0]));                             // zero screens

        var badCurrent = (byte[])good.Clone();
        badCurrent[1] = 2;   // only two screens
        Assert.Throws<FormatException>(() => ChannelMessage.DecodeMonitorList(badCurrent));

        var zeroWidth = (byte[])good.Clone();
        zeroWidth[2 + 8] = 0; zeroWidth[2 + 9] = 0; zeroWidth[2 + 10] = 0; zeroWidth[2 + 11] = 0;   // width of screen 0 := 0
        Assert.Throws<FormatException>(() => ChannelMessage.DecodeMonitorList(zeroWidth));
    }

    [Fact]
    public void Select_monitor_roundtrips_and_rejects_bad_indexes()
    {
        Assert.Equal(3, ChannelMessage.DecodeSelectMonitor(ChannelMessage.SelectMonitorBody(3)));
        Assert.Throws<ArgumentOutOfRangeException>(() => ChannelMessage.SelectMonitorBody(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => ChannelMessage.SelectMonitorBody(ChannelMessage.MaxMonitors));
        Assert.Throws<FormatException>(() => ChannelMessage.DecodeSelectMonitor([1, 2]));
        Assert.Throws<FormatException>(() => ChannelMessage.DecodeSelectMonitor([ChannelMessage.MaxMonitors]));
    }
}
