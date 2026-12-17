using System.Drawing;

namespace Client.Capture;

/// <summary>
/// Splits a region to send (the full first frame or a DXGI dirty rectangle) into tiles of at most
/// <see cref="MaxTileSide"/> px per side, so each JPEG <c>TileFrame</c> stays far below the relay's
/// 4 MiB frame limit (a noise-filled 1024x1024 tile at quality 95 encodes to about 1.1 MB).
/// The region is first clipped to the frame; tiles are disjoint and cover it exactly, row-major.
/// </summary>
public static class FrameTiler
{
    public const int MaxTileSide = 1024;

    public static Rectangle[] Split(Rectangle region, Size frame, int maxSide = MaxTileSide)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxSide);
        var clipped = Rectangle.Intersect(region, new Rectangle(Point.Empty, frame));
        if (clipped.Width <= 0 || clipped.Height <= 0)
            return Array.Empty<Rectangle>();

        var tiles = new List<Rectangle>();
        for (int y = clipped.Top; y < clipped.Bottom; y += maxSide)
        {
            int h = Math.Min(maxSide, clipped.Bottom - y);
            for (int x = clipped.Left; x < clipped.Right; x += maxSide)
                tiles.Add(new Rectangle(x, y, Math.Min(maxSide, clipped.Right - x), h));
        }
        return tiles.ToArray();
    }
}
