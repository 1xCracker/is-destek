using System.Buffers.Binary;
using System.Drawing;
using Shared;

namespace Shared.Tests;

public class TileFrameTests
{
    [Fact]
    public void Encode_then_decode_roundtrips()
    {
        var rect = new Rectangle(64, 128, 192, 64);
        var jpeg = new byte[] { 0xFF, 0xD8, 1, 2, 3, 0xFF, 0xD9 };

        var (back, data) = TileFrame.Decode(TileFrame.Encode(rect, jpeg));

        Assert.Equal(rect, back);
        Assert.Equal(jpeg, data);
    }

    [Fact]
    public void Header_is_four_little_endian_int32_then_jpeg()
    {
        var bytes = TileFrame.Encode(new Rectangle(1, 2, 3, 4), new byte[] { 9, 8 });

        Assert.Equal(18, bytes.Length);
        Assert.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(0)));
        Assert.Equal(2, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4)));
        Assert.Equal(3, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(8)));
        Assert.Equal(4, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(12)));
        Assert.Equal(new byte[] { 9, 8 }, bytes[16..]);
    }

    [Fact]
    public void Negative_origin_roundtrips_for_secondary_monitors()
    {
        var rect = new Rectangle(-1920, -64, 64, 64);
        var (back, _) = TileFrame.Decode(TileFrame.Encode(rect, new byte[] { 1 }));
        Assert.Equal(rect, back);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(15)]
    [InlineData(16)] // header only, no JPEG bytes
    public void Decode_rejects_short_input(int length)
    {
        Assert.Throws<FormatException>(() => TileFrame.Decode(new byte[length]));
    }

    [Theory]
    [InlineData(0, 4)]
    [InlineData(4, 0)]
    [InlineData(-1, 4)]
    [InlineData(4, -1)]
    public void Decode_rejects_non_positive_size(int width, int height)
    {
        var bytes = new byte[17];
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8), width);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(12), height);
        Assert.Throws<FormatException>(() => TileFrame.Decode(bytes));
    }

    [Fact]
    public void Encode_rejects_non_positive_size_and_null_jpeg()
    {
        Assert.Throws<ArgumentException>(() => TileFrame.Encode(new Rectangle(0, 0, 0, 1), new byte[] { 1 }));
        Assert.Throws<ArgumentNullException>(() => TileFrame.Encode(new Rectangle(0, 0, 1, 1), null!));
        Assert.Throws<ArgumentException>(() => TileFrame.Encode(new Rectangle(0, 0, 1, 1), Array.Empty<byte>()));
    }
}
