using System.Drawing;
using System.Drawing.Imaging;
using Client.Capture;

namespace Client.Tests;

public class FrameDiffTests
{
    private static Bitmap Solid(int w, int h, Color c)
    {
        var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.Clear(c);
        return bmp;
    }

    [Fact]
    public void FrameDiff_identical_frames_yield_no_rects()
    {
        using var a = Solid(256, 192, Color.CornflowerBlue);
        using var b = Solid(256, 192, Color.CornflowerBlue);

        Assert.Empty(FrameDiff.Diff(a, b, 64));
    }

    [Fact]
    public void FrameDiff_single_pixel_change_yields_only_its_tile()
    {
        using var a = Solid(256, 192, Color.White);
        using var b = Solid(256, 192, Color.White);
        b.SetPixel(130, 70, Color.Black); // tile column 2, row 1

        var rects = FrameDiff.Diff(a, b, 64);

        Assert.Equal(new[] { new Rectangle(128, 64, 64, 64) }, rects);
    }

    [Fact]
    public void FrameDiff_edge_tile_is_clipped_to_frame()
    {
        using var a = Solid(100, 70, Color.White);
        using var b = Solid(100, 70, Color.White);
        b.SetPixel(99, 69, Color.Red);

        var rects = FrameDiff.Diff(a, b, 64);

        Assert.Equal(new[] { new Rectangle(64, 64, 36, 6) }, rects);
    }

    [Fact]
    public void FrameDiff_adjacent_changed_tiles_in_a_row_are_merged()
    {
        using var a = Solid(256, 128, Color.White);
        using var b = Solid(256, 128, Color.White);
        b.SetPixel(10, 10, Color.Black);   // tile (0,0)
        b.SetPixel(70, 10, Color.Black);   // tile (1,0)
        b.SetPixel(200, 100, Color.Black); // tile (3,1)

        var rects = FrameDiff.Diff(a, b, 64);

        Assert.Equal(
            new[] { new Rectangle(0, 0, 128, 64), new Rectangle(192, 64, 64, 64) },
            rects);
    }

    [Fact]
    public void FrameDiff_vertically_aligned_runs_are_merged()
    {
        using var a = Solid(128, 192, Color.White);
        using var b = Solid(128, 192, Color.White);
        b.SetPixel(5, 5, Color.Black);    // tile (0,0)
        b.SetPixel(5, 70, Color.Black);   // tile (0,1)
        b.SetPixel(5, 130, Color.Black);  // tile (0,2)

        var rects = FrameDiff.Diff(a, b, 64);

        Assert.Equal(new[] { new Rectangle(0, 0, 64, 192) }, rects);
    }

    [Fact]
    public void FrameDiff_rejects_size_mismatch_and_bad_tile_size()
    {
        using var a = Solid(64, 64, Color.White);
        using var b = Solid(65, 64, Color.White);

        Assert.Throws<ArgumentException>(() => FrameDiff.Diff(a, b, 64));
        Assert.Throws<ArgumentOutOfRangeException>(() => FrameDiff.Diff(a, a, 0));
    }

    [Fact]
    public void FrameDiff_compares_non_argb_formats()
    {
        using var a = new Bitmap(64, 64, PixelFormat.Format24bppRgb);
        using var b = new Bitmap(64, 64, PixelFormat.Format24bppRgb);
        b.SetPixel(63, 63, Color.Red);

        Assert.Equal(new[] { new Rectangle(0, 0, 64, 64) }, FrameDiff.Diff(a, b, 64));
    }
}
