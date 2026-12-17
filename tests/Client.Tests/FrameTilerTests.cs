using Shared.Transport;
using System.Drawing;
using System.Drawing.Imaging;
using Client.Capture;
using Client.Session;
using Shared;
using Xunit.Abstractions;

namespace Client.Tests;

public class FrameTilerTests
{
    private const int RelayFrameLimit = WebSocketRelayTransport.MaxFrameBytes;
    private readonly ITestOutputHelper _out;
    public FrameTilerTests(ITestOutputHelper output) => _out = output;

    private static void AssertExactCover(Rectangle area, Rectangle[] tiles)
    {
        long sum = 0;
        foreach (var t in tiles)
        {
            Assert.True(t.Width is > 0 and <= FrameTiler.MaxTileSide, $"width {t}");
            Assert.True(t.Height is > 0 and <= FrameTiler.MaxTileSide, $"height {t}");
            Assert.True(area.Contains(t), $"{t} outside {area}");
            sum += (long)t.Width * t.Height;
        }
        for (int i = 0; i < tiles.Length; i++)
            for (int j = i + 1; j < tiles.Length; j++)
                Assert.False(tiles[i].IntersectsWith(tiles[j]), $"{tiles[i]} overlaps {tiles[j]}");
        Assert.Equal((long)area.Width * area.Height, sum); // disjoint + inside + same area => exact cover
    }

    [Fact]
    public void Full_3000x2000_frame_splits_into_bounded_tiles_covering_it_exactly_once()
    {
        var frame = new Size(3000, 2000);
        var tiles = FrameTiler.Split(new Rectangle(Point.Empty, frame), frame);

        Assert.Equal(6, tiles.Length); // 3 columns (1024, 1024, 952) x 2 rows (1024, 976)
        AssertExactCover(new Rectangle(Point.Empty, frame), tiles);
    }

    [Fact]
    public void Small_rectangle_is_not_split()
    {
        var r = new Rectangle(100, 200, 640, 480);
        Assert.Equal(new[] { r }, FrameTiler.Split(r, new Size(1920, 1080)));
    }

    [Fact]
    public void Exactly_1024_square_is_not_split()
    {
        var r = new Rectangle(0, 0, 1024, 1024);
        Assert.Equal(new[] { r }, FrameTiler.Split(r, new Size(1920, 1080)));
    }

    [Fact]
    public void Large_dirty_rect_is_clipped_to_the_frame_then_split()
    {
        var frame = new Size(1920, 1080);
        var tiles = FrameTiler.Split(new Rectangle(-100, 500, 2500, 1000), frame);

        AssertExactCover(new Rectangle(0, 500, 1920, 580), tiles);
    }

    [Fact]
    public void Rect_outside_the_frame_yields_nothing()
    {
        Assert.Empty(FrameTiler.Split(new Rectangle(2000, 0, 50, 50), new Size(1920, 1080)));
    }

    [Fact]
    public void Noise_1024_tile_frame_payload_is_well_below_relay_limit()
    {
        using var bmp = new Bitmap(1024, 1024, PixelFormat.Format32bppRgb);
        var data = bmp.LockBits(new Rectangle(0, 0, 1024, 1024), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
        var bytes = new byte[data.Stride * data.Height];
        new Random(42).NextBytes(bytes); // worst case for JPEG
        System.Runtime.InteropServices.Marshal.Copy(bytes, 0, data.Scan0, bytes.Length);
        bmp.UnlockBits(data);

        // Highest quality ScreenFrameSource allows (clamped to 95).
        var payload = TileFrame.Encode(new Rectangle(0, 0, 1024, 1024),
            ScreenFrameSource.EncodeJpeg(bmp, new Rectangle(0, 0, 1024, 1024), 95));

        _out.WriteLine($"noise 1024x1024 @q95 TileFrame payload: {payload.Length} bytes");
        Assert.True(payload.Length < RelayFrameLimit / 2, $"{payload.Length} bytes");
    }
}
