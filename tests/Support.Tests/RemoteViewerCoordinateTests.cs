using System.Drawing;
using Shared;
using Support.Viewer;

namespace Support.Tests;

/// <summary>Ruling R5: displayed (letterboxed) image coordinates to remote screen coordinates.</summary>
public class RemoteViewerCoordinateTests
{
    private static readonly Size Remote = new(1920, 1080);
    private readonly RemoteViewer _viewer = new();

    private static void AssertPoint(float x, float y, PointF actual)
    {
        Assert.Equal(x, actual.X, 3);
        Assert.Equal(y, actual.Y, 3);
    }

    [Fact]
    public void Center_of_exact_aspect_view_maps_to_center_of_remote()   // plan Step 1
        => AssertPoint(960, 540, _viewer.ToRemote(new PointF(400, 225), new Size(800, 450), Remote));

    [Fact]
    public void Exact_aspect_view_scales_corners()
    {
        AssertPoint(0, 0, _viewer.ToRemote(new PointF(0, 0), new Size(800, 450), Remote));
        AssertPoint(480, 270, _viewer.ToRemote(new PointF(200, 112.5f), new Size(800, 450), Remote));
    }

    [Fact]
    public void Wide_view_has_side_bars_and_subtracts_horizontal_offset()
    {
        // 1000x450 view: image is 800x450, centred, so 100 px bars left and right.
        var view = new Size(1000, 450);
        AssertPoint(960, 540, _viewer.ToRemote(new PointF(500, 225), view, Remote));
        AssertPoint(0, 0, _viewer.ToRemote(new PointF(100, 0), view, Remote));
        AssertPoint(480, 270, _viewer.ToRemote(new PointF(300, 112.5f), view, Remote));
    }

    [Fact]
    public void Tall_view_has_top_and_bottom_bars_and_subtracts_vertical_offset()
    {
        // 800x600 view: image is 800x450, centred, so 75 px bars top and bottom.
        var view = new Size(800, 600);
        AssertPoint(960, 540, _viewer.ToRemote(new PointF(400, 300), view, Remote));
        AssertPoint(0, 0, _viewer.ToRemote(new PointF(0, 75), view, Remote));
        AssertPoint(1440, 810, _viewer.ToRemote(new PointF(600, 412.5f), view, Remote));
    }

    [Fact]
    public void Points_in_the_bars_or_outside_are_clamped_to_the_remote_screen()
    {
        var view = new Size(1000, 450);
        AssertPoint(0, 540, _viewer.ToRemote(new PointF(20, 225), view, Remote));       // left bar
        AssertPoint(1919, 540, _viewer.ToRemote(new PointF(990, 225), view, Remote));   // right bar
        AssertPoint(1919, 1079, _viewer.ToRemote(new PointF(5000, 5000), view, Remote));
        AssertPoint(0, 0, _viewer.ToRemote(new PointF(-50, -50), view, Remote));
        AssertPoint(0, 0, _viewer.ToRemote(new PointF(float.NaN, float.NaN), view, Remote));
    }

    [Theory]
    [InlineData(500, 225, true)]
    [InlineData(100, 0, true)]      // image corner
    [InlineData(899.9, 449.9, true)]
    [InlineData(99, 225, false)]    // left bar
    [InlineData(901, 225, false)]   // right bar
    [InlineData(500, -1, false)]
    [InlineData(double.NaN, 1, false)]
    public void Inside_image_excludes_the_letterbox_bars(double x, double y, bool inside)
        => Assert.Equal(inside, RemoteViewer.IsInsideImage(new PointF((float)x, (float)y), new Size(1000, 450), Remote));

    [Fact]
    public void Portrait_remote_in_landscape_view()
    {
        // remote 1080x1920 in 800x450: scale 450/1920, image width 253.125, offset 273.4375
        var remote = new Size(1080, 1920);
        AssertPoint(540, 960, _viewer.ToRemote(new PointF(400, 225), new Size(800, 450), remote));
    }

    [Fact]
    public void Non_positive_sizes_are_rejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => _viewer.ToRemote(new PointF(1, 1), new Size(0, 450), Remote));
        Assert.Throws<ArgumentOutOfRangeException>(() => _viewer.ToRemote(new PointF(1, 1), new Size(800, 450), new Size(0, 10)));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(960, 540)]
    [InlineData(1919, 1079)]
    [InlineData(1, 1)]
    [InlineData(1234, 777)]
    public void Normalized_coordinates_round_trip_through_the_client_formula(int x, int y)
    {
        var (nx, ny) = RemoteViewer.ToNormalized(new PointF(x, y), Remote);
        Assert.InRange(nx, 0, InputEvent.NormMax);
        Assert.InRange(ny, 0, InputEvent.NormMax);
        // Same formula as Client.Input.InputInjector (monitor at origin).
        long px = ((long)nx * Remote.Width + InputEvent.NormMax / 2) / InputEvent.NormMax;
        long py = ((long)ny * Remote.Height + InputEvent.NormMax / 2) / InputEvent.NormMax;
        Assert.Equal(x, px);
        Assert.Equal(y, py);
    }

    [Fact]
    public void Normalized_coordinates_are_always_in_range()
    {
        var (nx, ny) = RemoteViewer.ToNormalized(new PointF(1e9f, -1e9f), Remote);
        Assert.Equal(InputEvent.NormMax, nx);
        Assert.Equal(0, ny);
    }
}
