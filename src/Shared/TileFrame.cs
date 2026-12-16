using System.Buffers.Binary;
using System.Drawing;

namespace Shared;

/// <summary>
/// Wire format for one screen tile: four little-endian int32 (x, y, width, height)
/// followed by the JPEG bytes of that region. Uses <see cref="Rectangle"/> from
/// System.Drawing.Primitives, which is part of the base net8.0 framework.
/// </summary>
public static class TileFrame
{
    public const int HeaderSize = 16;

    public static byte[] Encode(Rectangle r, byte[] jpeg)
    {
        ArgumentNullException.ThrowIfNull(jpeg);
        if (r.Width <= 0 || r.Height <= 0)
            throw new ArgumentException("Tile width and height must be positive.", nameof(r));
        if (jpeg.Length == 0)
            throw new ArgumentException("JPEG payload must not be empty.", nameof(jpeg));

        var result = new byte[HeaderSize + jpeg.Length];
        var span = result.AsSpan();
        BinaryPrimitives.WriteInt32LittleEndian(span, r.X);
        BinaryPrimitives.WriteInt32LittleEndian(span[4..], r.Y);
        BinaryPrimitives.WriteInt32LittleEndian(span[8..], r.Width);
        BinaryPrimitives.WriteInt32LittleEndian(span[12..], r.Height);
        jpeg.CopyTo(span[HeaderSize..]);
        return result;
    }

    public static (Rectangle rect, byte[] jpeg) Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length <= HeaderSize)
            throw new FormatException("Tile frame too short.");
        int x = BinaryPrimitives.ReadInt32LittleEndian(data);
        int y = BinaryPrimitives.ReadInt32LittleEndian(data[4..]);
        int w = BinaryPrimitives.ReadInt32LittleEndian(data[8..]);
        int h = BinaryPrimitives.ReadInt32LittleEndian(data[12..]);
        if (w <= 0 || h <= 0)
            throw new FormatException("Tile width and height must be positive.");
        return (new Rectangle(x, y, w, h), data[HeaderSize..].ToArray());
    }
}
