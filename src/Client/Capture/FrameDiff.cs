using System.Drawing;
using System.Drawing.Imaging;

namespace Client.Capture;

/// <summary>
/// Compares two frames tile by tile (raw bytes via LockBits) and returns the
/// changed tiles merged into rectangles: horizontally adjacent changed tiles in a
/// tile row form one run, and runs spanning the same columns in consecutive rows
/// are stacked into one rectangle. Edge tiles are clipped to the frame bounds.
/// Results are ordered by Y, then X.
/// </summary>
public static class FrameDiff
{
    private const int BytesPerPixel = 4;

    public static Rectangle[] Diff(Bitmap previous, Bitmap current, int tileSize)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(current);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tileSize);
        if (previous.Width != current.Width || previous.Height != current.Height)
            throw new ArgumentException("Frames must have the same size.", nameof(current));

        int width = current.Width, height = current.Height;
        int cols = (width + tileSize - 1) / tileSize;
        int rows = (height + tileSize - 1) / tileSize;
        var changed = new bool[rows, cols];

        var bounds = new Rectangle(0, 0, width, height);
        var a = previous.LockBits(bounds, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var b = current.LockBits(bounds, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                MarkChangedTiles(a, b, tileSize, changed);
            }
            finally { current.UnlockBits(b); }
        }
        finally { previous.UnlockBits(a); }

        return Merge(changed, tileSize, width, height);
    }

    private static unsafe void MarkChangedTiles(BitmapData a, BitmapData b, int tileSize, bool[,] changed)
    {
        int rows = changed.GetLength(0), cols = changed.GetLength(1);
        for (int ty = 0; ty < rows; ty++)
        {
            int y0 = ty * tileSize;
            int y1 = Math.Min(y0 + tileSize, a.Height);
            for (int tx = 0; tx < cols; tx++)
            {
                int x0 = tx * tileSize;
                int spanBytes = (Math.Min(x0 + tileSize, a.Width) - x0) * BytesPerPixel;
                for (int y = y0; y < y1; y++)
                {
                    var rowA = new ReadOnlySpan<byte>((byte*)a.Scan0 + (long)y * a.Stride + x0 * BytesPerPixel, spanBytes);
                    var rowB = new ReadOnlySpan<byte>((byte*)b.Scan0 + (long)y * b.Stride + x0 * BytesPerPixel, spanBytes);
                    if (!rowA.SequenceEqual(rowB))
                    {
                        changed[ty, tx] = true;
                        break;
                    }
                }
            }
        }
    }

    private static Rectangle[] Merge(bool[,] changed, int tileSize, int width, int height)
    {
        int rows = changed.GetLength(0), cols = changed.GetLength(1);
        var result = new List<Rectangle>();
        // Open rectangles from the previous tile row, keyed by (startCol, endCol).
        var open = new Dictionary<(int, int), Rectangle>();

        for (int ty = 0; ty < rows; ty++)
        {
            var next = new Dictionary<(int, int), Rectangle>();
            int rowY = ty * tileSize;
            int rowH = Math.Min(tileSize, height - rowY);
            int tx = 0;
            while (tx < cols)
            {
                if (!changed[ty, tx]) { tx++; continue; }
                int start = tx;
                while (tx < cols && changed[ty, tx]) tx++;
                var key = (start, tx);
                if (open.Remove(key, out var above))
                {
                    next[key] = new Rectangle(above.X, above.Y, above.Width, above.Height + rowH);
                }
                else
                {
                    int x = start * tileSize;
                    next[key] = new Rectangle(x, rowY, Math.Min(tx * tileSize, width) - x, rowH);
                }
            }
            result.AddRange(open.Values); // runs that did not continue are closed
            open = next;
        }
        result.AddRange(open.Values);
        result.Sort((p, q) => p.Y != q.Y ? p.Y.CompareTo(q.Y) : p.X.CompareTo(q.X));
        return result.ToArray();
    }
}
