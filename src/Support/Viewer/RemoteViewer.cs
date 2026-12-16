using System.Drawing;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Shared;
using Size = System.Drawing.Size;

namespace Support.Viewer;

/// <summary>Where a tile's pixels come from (in the decoded image) and where they go (on the canvas).</summary>
public readonly record struct TilePlan(Rectangle Source, Rectangle Destination);

/// <summary>
/// A tile already decoded and clipped off the UI thread: Bgr32 pixels for <see cref="Destination"/>,
/// computed for a canvas of size <see cref="Canvas"/>. <see cref="RemoteViewer.Apply"/> re-checks it.
/// </summary>
public sealed record DecodedTile(Size Canvas, Rectangle Destination, byte[] Pixels, int Stride);

/// <summary>
/// Supporter-side view of the remote screen.
/// <list type="bullet">
/// <item>Coordinates (R5): <see cref="ToRemote"/> maps a point in the view area, where the image is shown
/// uniformly scaled and centred (letterboxed), to remote screen pixels; <see cref="ToNormalized"/> turns those
/// into the <see cref="InputEvent"/> 0..65535 range.</item>
/// <item>Tiles (R3): <see cref="TileFrame.Decode"/> does not bound-check against the canvas, so every tile is
/// clipped to the canvas (<see cref="PlanTile"/>) before any pixel is copied, and <see cref="Apply"/> checks the
/// destination against the live bitmap once more. Tiles that do not fit are clipped or dropped; nothing in the
/// render path throws and nothing writes outside the bitmap.</item>
/// </list>
/// The bitmap lives on the UI thread (<see cref="EnsureCanvas"/>, <see cref="Apply"/>, <see cref="Dispose"/>);
/// <see cref="DecodeTile"/> is pure and runs on any thread. Pixel content is never logged.
/// </summary>
public sealed class RemoteViewer : IDisposable
{
    /// <summary>Largest accepted remote width or height (also bounds the bitmap allocation).</summary>
    public const int MaxDimension = 16384;

    private WriteableBitmap? _bitmap;
    private Size _canvas;

    public WriteableBitmap? Bitmap => _bitmap;

    public Size CanvasSize => _canvas;

    // ---------------- coordinates (R5) ----------------

    /// <summary>
    /// Maps <paramref name="viewPoint"/> (relative to a view area of <paramref name="viewSize"/> in which the
    /// remote image is drawn with uniform scaling, centred) to remote pixels. Points in the letterbox bars or
    /// outside the view are clamped to the remote screen edge.
    /// </summary>
    public PointF ToRemote(PointF viewPoint, Size viewSize, Size remoteSize)
    {
        if (viewSize.Width <= 0 || viewSize.Height <= 0) throw new ArgumentOutOfRangeException(nameof(viewSize));
        if (remoteSize.Width <= 0 || remoteSize.Height <= 0) throw new ArgumentOutOfRangeException(nameof(remoteSize));

        double scale = Math.Min((double)viewSize.Width / remoteSize.Width, (double)viewSize.Height / remoteSize.Height);
        double offsetX = (viewSize.Width - remoteSize.Width * scale) / 2;
        double offsetY = (viewSize.Height - remoteSize.Height * scale) / 2;
        double x = (viewPoint.X - offsetX) / scale;
        double y = (viewPoint.Y - offsetY) / scale;
        return new PointF((float)ClampAxis(x, remoteSize.Width), (float)ClampAxis(y, remoteSize.Height));
    }

    /// <summary>
    /// True when <paramref name="viewPoint"/> lies on the displayed image, not in a letterbox bar or outside the
    /// view. Used so that clicks and wheel turns in the bars are not sent as clicks on the remote screen edge.
    /// </summary>
    public static bool IsInsideImage(PointF viewPoint, Size viewSize, Size remoteSize)
    {
        if (viewSize.Width <= 0 || viewSize.Height <= 0 || remoteSize.Width <= 0 || remoteSize.Height <= 0) return false;
        if (float.IsNaN(viewPoint.X) || float.IsNaN(viewPoint.Y)) return false;
        double scale = Math.Min((double)viewSize.Width / remoteSize.Width, (double)viewSize.Height / remoteSize.Height);
        double w = remoteSize.Width * scale, h = remoteSize.Height * scale;
        double x = viewPoint.X - (viewSize.Width - w) / 2, y = viewPoint.Y - (viewSize.Height - h) / 2;
        return x >= 0 && y >= 0 && x < w && y < h;
    }

    private static double ClampAxis(double v, int length) => double.IsNaN(v) ? 0 : Math.Clamp(v, 0, length - 1);

    /// <summary>Remote pixels to the 0..<see cref="InputEvent.NormMax"/> range the client injector expects.</summary>
    public static (int X, int Y) ToNormalized(PointF remote, Size remoteSize)
    {
        if (remoteSize.Width <= 0 || remoteSize.Height <= 0) throw new ArgumentOutOfRangeException(nameof(remoteSize));
        return (NormalizeAxis(remote.X, remoteSize.Width), NormalizeAxis(remote.Y, remoteSize.Height));
    }

    private static int NormalizeAxis(float v, int length)
    {
        if (float.IsNaN(v)) return 0;
        double n = Math.Round((double)v * InputEvent.NormMax / length, MidpointRounding.AwayFromZero);
        return (int)Math.Clamp(n, 0, InputEvent.NormMax);
    }

    // ---------------- tiles (R3) ----------------

    /// <summary>
    /// Clips a tile to the canvas. The drawn area is the header rectangle limited to the decoded image size,
    /// intersected with the canvas (64-bit arithmetic, so hostile int values cannot overflow). Returns null to
    /// drop the tile: empty intersection, invalid sizes, or a decoded image larger than the canvas.
    /// </summary>
    public static TilePlan? PlanTile(Rectangle header, Size decoded, Size canvas)
    {
        if (canvas.Width <= 0 || canvas.Height <= 0 || canvas.Width > MaxDimension || canvas.Height > MaxDimension) return null;
        if (header.Width <= 0 || header.Height <= 0 || decoded.Width <= 0 || decoded.Height <= 0) return null;
        if (decoded.Width > canvas.Width || decoded.Height > canvas.Height) return null;

        long w = Math.Min(header.Width, decoded.Width);
        long h = Math.Min(header.Height, decoded.Height);
        long left = Math.Max(header.X, 0L);
        long top = Math.Max(header.Y, 0L);
        long right = Math.Min(header.X + w, canvas.Width);
        long bottom = Math.Min(header.Y + h, canvas.Height);
        if (right <= left || bottom <= top) return null;

        var dest = new Rectangle((int)left, (int)top, (int)(right - left), (int)(bottom - top));
        var src = new Rectangle((int)(left - header.X), (int)(top - header.Y), dest.Width, dest.Height);
        return new TilePlan(src, dest);
    }

    /// <summary>
    /// Decodes one tile's JPEG and copies only the clipped region (Bgr32). Never throws: any malformed, oversized
    /// or out-of-bounds tile yields null (dropped). The image header is read first, so an image larger than the
    /// canvas is rejected before its pixels are decoded. Safe on any thread.
    /// </summary>
    public static DecodedTile? DecodeTile(Rectangle header, byte[] jpeg, Size canvas)
    {
        try
        {
            if (jpeg is null || jpeg.Length == 0) return null;
            using var ms = new MemoryStream(jpeg, writable: false);
            var decoder = new JpegBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile,
                                                BitmapCacheOption.None);
            if (decoder.Frames.Count < 1) return null;
            BitmapSource frame = decoder.Frames[0];
            if (PlanTile(header, new Size(frame.PixelWidth, frame.PixelHeight), canvas) is not { } plan) return null;

            BitmapSource bgr = frame.Format == PixelFormats.Bgr32 ? frame : new FormatConvertedBitmap(frame, PixelFormats.Bgr32, null, 0);
            int stride = plan.Destination.Width * 4;
            var pixels = new byte[(long)stride * plan.Destination.Height];
            bgr.CopyPixels(new Int32Rect(plan.Source.X, plan.Source.Y, plan.Source.Width, plan.Source.Height), pixels, stride, 0);
            return new DecodedTile(canvas, plan.Destination, pixels, stride);
        }
        catch (Exception)
        {
            return null;   // malformed JPEG or decoder failure: drop the tile, never break the render path
        }
    }

    /// <summary>Creates (or recreates on a size change) the Bgr32 canvas for the remote screen. UI thread.</summary>
    public WriteableBitmap EnsureCanvas(Size remoteSize)
    {
        if (remoteSize.Width <= 0 || remoteSize.Height <= 0 || remoteSize.Width > MaxDimension || remoteSize.Height > MaxDimension)
            throw new ArgumentOutOfRangeException(nameof(remoteSize));
        if (_bitmap is null || _canvas != remoteSize)
        {
            _bitmap = new WriteableBitmap(remoteSize.Width, remoteSize.Height, 96, 96, PixelFormats.Bgr32, null);
            _canvas = remoteSize;
        }
        return _bitmap;
    }

    /// <summary>
    /// Writes a decoded tile. UI thread. Returns false (and draws nothing) unless the tile was planned for the
    /// current canvas, its destination lies fully inside the bitmap, and its buffer is large enough.
    /// </summary>
    public bool Apply(DecodedTile tile)
    {
        try
        {
            if (tile is null || _bitmap is not { } bmp) return false;
            if (tile.Canvas != _canvas) return false;
            var d = tile.Destination;
            if (d.Width <= 0 || d.Height <= 0 || d.X < 0 || d.Y < 0) return false;
            if ((long)d.X + d.Width > bmp.PixelWidth || (long)d.Y + d.Height > bmp.PixelHeight) return false;
            if (tile.Stride < d.Width * 4 || tile.Pixels is null || tile.Pixels.LongLength < (long)tile.Stride * d.Height) return false;
            bmp.WritePixels(new Int32Rect(d.X, d.Y, d.Width, d.Height), tile.Pixels, tile.Stride, 0);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Releases the canvas (R7). WriteableBitmap has no Dispose; dropping the reference frees it.</summary>
    public void Dispose()
    {
        _bitmap = null;
        _canvas = Size.Empty;
    }
}
