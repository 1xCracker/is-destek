using System.Drawing;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Support.Viewer;

namespace Support.Tests;

/// <summary>
/// Ruling R3: a decoded tile rectangle is clamped to the canvas before any draw. A rectangle that does not
/// fit is clipped or dropped; the render path never throws and never writes outside the bitmap.
/// </summary>
public class RemoteViewerTileTests
{
    private static readonly Size Canvas = new(1920, 1080);

    // ---------------- pure placement ----------------

    [Fact]
    public void In_bounds_tile_is_placed_unchanged()
    {
        var plan = RemoteViewer.PlanTile(new Rectangle(10, 20, 64, 32), new Size(64, 32), Canvas);
        Assert.NotNull(plan);
        Assert.Equal(new Rectangle(0, 0, 64, 32), plan.Value.Source);
        Assert.Equal(new Rectangle(10, 20, 64, 32), plan.Value.Destination);
    }

    [Fact]
    public void Oversized_tile_crossing_the_right_and_bottom_edges_is_clipped()
    {
        var plan = RemoteViewer.PlanTile(new Rectangle(1900, 1050, 64, 64), new Size(64, 64), Canvas);
        Assert.NotNull(plan);
        Assert.Equal(new Rectangle(1900, 1050, 20, 30), plan.Value.Destination);
        Assert.Equal(new Rectangle(0, 0, 20, 30), plan.Value.Source);
    }

    [Fact]
    public void Tile_with_negative_origin_is_clipped_and_source_is_offset()
    {
        var plan = RemoteViewer.PlanTile(new Rectangle(-10, -20, 64, 64), new Size(64, 64), Canvas);
        Assert.NotNull(plan);
        Assert.Equal(new Rectangle(0, 0, 54, 44), plan.Value.Destination);
        Assert.Equal(new Rectangle(10, 20, 54, 44), plan.Value.Source);
    }

    [Theory]
    [InlineData(1920, 0, 64, 64)]           // starts right of the canvas
    [InlineData(0, 1080, 64, 64)]           // starts below the canvas
    [InlineData(-64, 0, 64, 64)]            // ends exactly at the left edge
    [InlineData(5000, 5000, 10, 10)]
    [InlineData(int.MaxValue - 10, 0, int.MaxValue, 10)]   // x + width overflows int
    [InlineData(int.MinValue, int.MinValue, int.MaxValue, int.MaxValue)]
    public void Out_of_bounds_tile_is_dropped(int x, int y, int w, int h)
        => Assert.Null(RemoteViewer.PlanTile(new Rectangle(x, y, w, h), new Size(64, 64), Canvas));

    [Fact]
    public void Header_larger_than_the_decoded_image_only_draws_the_decoded_pixels()
    {
        var plan = RemoteViewer.PlanTile(new Rectangle(0, 0, 100, 100), new Size(64, 48), Canvas);
        Assert.NotNull(plan);
        Assert.Equal(new Rectangle(0, 0, 64, 48), plan.Value.Destination);
    }

    [Fact]
    public void Decoded_image_larger_than_the_canvas_is_dropped()
        => Assert.Null(RemoteViewer.PlanTile(new Rectangle(0, 0, 64, 64), new Size(4000, 10), Canvas));

    [Fact]
    public void Invalid_canvas_or_empty_sizes_are_dropped()
    {
        Assert.Null(RemoteViewer.PlanTile(new Rectangle(0, 0, 64, 64), new Size(64, 64), new Size(0, 0)));
        Assert.Null(RemoteViewer.PlanTile(new Rectangle(0, 0, 64, 64), new Size(0, 64), Canvas));
        Assert.Null(RemoteViewer.PlanTile(new Rectangle(0, 0, 0, 64), new Size(64, 64), Canvas));
    }

    // ---------------- decode and draw ----------------

    private static byte[] Jpeg(int w, int h, byte b, byte g, byte r)
    {
        var px = new byte[w * h * 4];
        for (int i = 0; i < px.Length; i += 4) { px[i] = b; px[i + 1] = g; px[i + 2] = r; px[i + 3] = 255; }
        var src = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr32, null, px, w * 4);
        var enc = new JpegBitmapEncoder { QualityLevel = 100 };
        enc.Frames.Add(BitmapFrame.Create(src));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    [Fact]
    public void Garbage_jpeg_is_dropped_without_throwing()
    {
        Assert.Null(RemoteViewer.DecodeTile(new Rectangle(0, 0, 8, 8), [1, 2, 3, 4, 5], Canvas));
        Assert.Null(RemoteViewer.DecodeTile(new Rectangle(0, 0, 8, 8), [], Canvas));
    }

    [Fact]
    public void Oversized_tile_decodes_to_the_clipped_region_only()
    {
        var tile = RemoteViewer.DecodeTile(new Rectangle(1900, 1050, 64, 64), Jpeg(64, 64, 0, 0, 255), Canvas);
        Assert.NotNull(tile);
        Assert.Equal(new Rectangle(1900, 1050, 20, 30), tile.Destination);
        Assert.Equal(20 * 4, tile.Stride);
        Assert.Equal(20 * 4 * 30, tile.Pixels.Length);
    }

    [Fact]
    public void Out_of_bounds_tile_decodes_to_nothing()
        => Assert.Null(RemoteViewer.DecodeTile(new Rectangle(4000, 4000, 64, 64), Jpeg(64, 64, 0, 0, 255), Canvas));

    [Fact]
    public void Drawing_a_clipped_tile_writes_inside_the_bitmap_only()
    {
        using var viewer = new RemoteViewer();
        var bmp = viewer.EnsureCanvas(Canvas);
        var tile = RemoteViewer.DecodeTile(new Rectangle(1900, 1050, 64, 64), Jpeg(64, 64, 0, 0, 255), Canvas);
        Assert.True(viewer.Apply(tile!));

        var corner = new byte[4];
        bmp.CopyPixels(new System.Windows.Int32Rect(1919, 1079, 1, 1), corner, 4, 0);
        Assert.True(corner[2] > 200, "red channel at the bottom-right corner");
        var outside = new byte[4];
        bmp.CopyPixels(new System.Windows.Int32Rect(1899, 1049, 1, 1), outside, 4, 0);
        Assert.Equal(0, outside[2]);
    }

    [Fact]
    public void Apply_rejects_a_tile_that_does_not_fit_the_current_canvas()
    {
        using var viewer = new RemoteViewer();
        viewer.EnsureCanvas(new Size(100, 100));
        // Built for a bigger canvas: its destination lies outside this bitmap.
        var stale = new DecodedTile(Canvas, new Rectangle(1900, 1050, 20, 30), new byte[20 * 4 * 30], 20 * 4);
        Assert.False(viewer.Apply(stale));
        // Forged: destination outside even with a matching canvas.
        var forged = new DecodedTile(new Size(100, 100), new Rectangle(90, 90, 20, 20), new byte[20 * 4 * 20], 20 * 4);
        Assert.False(viewer.Apply(forged));
        // Short pixel buffer.
        var shortBuf = new DecodedTile(new Size(100, 100), new Rectangle(0, 0, 10, 10), new byte[10], 40);
        Assert.False(viewer.Apply(shortBuf));
    }

    [Fact]
    public void Apply_without_a_canvas_is_a_no_op()
    {
        using var viewer = new RemoteViewer();
        Assert.False(viewer.Apply(new DecodedTile(Canvas, new Rectangle(0, 0, 1, 1), new byte[4], 4)));
    }

    [Fact]
    public void Dispose_releases_the_bitmap()
    {
        var viewer = new RemoteViewer();
        viewer.EnsureCanvas(Canvas);
        Assert.NotNull(viewer.Bitmap);
        viewer.Dispose();
        Assert.Null(viewer.Bitmap);
    }

    [Fact]
    public void Canvas_size_is_bounded()
    {
        using var viewer = new RemoteViewer();
        Assert.Throws<ArgumentOutOfRangeException>(() => viewer.EnsureCanvas(new Size(RemoteViewer.MaxDimension + 1, 10)));
    }
}
