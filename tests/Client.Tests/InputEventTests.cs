using System.Drawing;
using Client.Input;
using Shared;

namespace Client.Tests;

public class InputEventTests
{
    [Fact]
    public void Serialize_ProducesExactFixedLittleEndianBytes()
    {
        var e = new InputEvent(InputKind.Key, 0x01020304, 0x05060708, 2, 0x41, true);
        // Note: X/Y exceed the normalized range; Serialize does not validate, Parse does.
        byte[] expected =
        [
            3,
            0x04, 0x03, 0x02, 0x01,
            0x08, 0x07, 0x06, 0x05,
            0x02, 0x00, 0x00, 0x00,
            0x41, 0x00, 0x00, 0x00,
            1
        ];
        Assert.Equal(expected, e.Serialize());
    }

    [Theory]
    [InlineData(InputKind.MouseMove, 0, 65535, 0, 0, false)]
    [InlineData(InputKind.MouseButton, 100, 200, 1, 0, true)]
    [InlineData(InputKind.Wheel, 5, 6, -120, 0, false)]
    [InlineData(InputKind.Key, 0, 0, 0, 0x41, false)]
    [InlineData(InputKind.Text, 0, 0, 0, 0x20AC, true)]
    public void RoundTrip(InputKind k, int x, int y, int b, int kc, bool d)
    {
        var e = new InputEvent(k, x, y, b, kc, d);
        Assert.Equal(e, InputEvent.Parse(e.Serialize()));
    }

    [Fact]
    public void Parse_RejectsBadLengthKindFlagAndRange()
    {
        var good = new InputEvent(InputKind.Key, 1, 1, 0, 0x41, true).Serialize();
        Assert.Throws<FormatException>(() => InputEvent.Parse(good[..17]));
        var badKind = (byte[])good.Clone(); badKind[0] = 9;
        Assert.Throws<FormatException>(() => InputEvent.Parse(badKind));
        var badFlag = (byte[])good.Clone(); badFlag[17] = 2;
        Assert.Throws<FormatException>(() => InputEvent.Parse(badFlag));
        var badX = new InputEvent(InputKind.MouseMove, 70000, 0, 0, 0, false).Serialize();
        Assert.Throws<FormatException>(() => InputEvent.Parse(badX));
    }

    [Fact]
    public void ToScreen_MapsNormalizedOntoSecondMonitor()
    {
        var mon = new Rectangle(1920, 0, 1920, 1080);
        var p = InputInjector.ToScreen(new InputEvent(InputKind.MouseMove, 32767, 32767, 0, 0, false), mon);
        Assert.Equal(1920 + 960, p.X);
        Assert.InRange(p.Y, 539, 540);
    }

    [Fact]
    public void ToScreen_CornersStayInsideMonitor()
    {
        var mon = new Rectangle(-1920, 100, 1920, 1080);
        var tl = InputInjector.ToScreen(new InputEvent(InputKind.MouseMove, 0, 0, 0, 0, false), mon);
        var br = InputInjector.ToScreen(new InputEvent(InputKind.MouseMove, 65535, 65535, 0, 0, false), mon);
        Assert.Equal(new Point(-1920, 100), tl);
        Assert.Equal(new Point(-1, 1179), br);
    }

    [Fact]
    public void Inject_DoesNothingWhenControlNotAllowed()
    {
        int calls = 0;
        var inj = new InputInjector(_ => { calls++; return (1, 0); });
        var ev = new InputEvent(InputKind.Key, 0, 0, 0, 0x41, true);
        Assert.False(inj.Inject(ev, new Rectangle(0, 0, 100, 100), isControlAllowed: () => false));
        Assert.Equal(InjectionResult.NotAllowed, inj.TryInject(ev, new Rectangle(0, 0, 100, 100), () => false));
        Assert.Equal(0, calls);
    }

    [Fact]
    public void Inject_SendsWhenAllowed()
    {
        int calls = 0;
        var inj = new InputInjector(i => { calls++; return (i.Length, 0); });
        var ev = new InputEvent(InputKind.Text, 0, 0, 0, 'a', true);
        Assert.True(inj.Inject(ev, new Rectangle(0, 0, 100, 100), () => true));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void Inject_SendInputZero_RaisesInjectionBlockedAndDoesNotThrow()
    {
        var inj = new InputInjector(_ => (0, 5));
        InjectionBlockedInfo? seen = null;
        inj.InjectionBlocked += e => seen = e;
        var ev = new InputEvent(InputKind.MouseButton, 0, 0, 0, 0, true);
        Assert.Equal(InjectionResult.Blocked, inj.TryInject(ev, new Rectangle(0, 0, 100, 100), () => true));
        Assert.Equal(ev, seen!.Event);
        Assert.Equal(5, seen.LastError);
    }

    [Fact]
    public void Build_TextUsesUnicodeDownUp_AndStructSizeIsNative()
    {
        var inputs = InputInjector.Build(new InputEvent(InputKind.Text, 0, 0, 0, 'z', true), new Rectangle(0, 0, 10, 10));
        Assert.Equal(2, inputs.Length);
        Assert.Equal(0u, inputs[0].u.ki.wVk);
        Assert.Equal((ushort)'z', inputs[0].u.ki.wScan);
        Assert.Equal(0x4u, inputs[0].u.ki.dwFlags);
        Assert.Equal(0x6u, inputs[1].u.ki.dwFlags);
        Assert.Equal(40, System.Runtime.InteropServices.Marshal.SizeOf<InputInjector.NativeInput>());
    }

    [Fact]
    public void Inject_InvalidEvent_IsRejectedNotInjected()
    {
        int calls = 0;
        var inj = new InputInjector(_ => { calls++; return (1, 0); });
        var bad = new InputEvent(InputKind.Key, 0, 0, 0, 0, true);
        Assert.Equal(InjectionResult.Rejected, inj.TryInject(bad, new Rectangle(0, 0, 10, 10), () => true));
        Assert.False(inj.Inject(bad, new Rectangle(0, 0, 10, 10), () => true));
        Assert.Equal(0, calls);
    }

    [Fact]
    public void Inject_ThrowingHandlerDoesNotPropagate()
    {
        var inj = new InputInjector(_ => (0, 1));
        inj.InjectionBlocked += _ => throw new InvalidOperationException();
        var ev = new InputEvent(InputKind.MouseButton, 0, 0, 0, 0, true);
        Assert.Equal(InjectionResult.Blocked, inj.TryInject(ev, new Rectangle(0, 0, 10, 10), () => true));
    }

    [Theory]
    [InlineData(0x25, 0, true)]  // left arrow
    [InlineData(0x24, 0, true)]  // home
    [InlineData(0x2E, 0, true)]  // delete
    [InlineData(0xA3, 0, true)]  // right ctrl
    [InlineData(0xA5, 0, true)]  // right alt
    [InlineData(0x0D, 1, true)]  // numpad enter
    [InlineData(0x0D, 0, false)] // main enter
    [InlineData(0x41, 0, false)] // A
    public void Build_ExtendedKeyFlag(int vk, int button, bool extended)
    {
        foreach (var down in new[] { true, false })
        {
            var i = InputInjector.Build(new InputEvent(InputKind.Key, 0, 0, button, vk, down), new Rectangle(0, 0, 10, 10));
            Assert.Equal(extended, (i[0].u.ki.dwFlags & 0x1) != 0);
            Assert.Equal(!down, (i[0].u.ki.dwFlags & 0x2) != 0);
        }
    }
}
