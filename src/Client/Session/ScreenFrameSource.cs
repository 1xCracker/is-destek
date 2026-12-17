using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using Client.Capture;
using Shared;

namespace Client.Session;

/// <summary>
/// Captures one monitor with <see cref="ScreenCapturer"/> and emits JPEG <see cref="TileFrame"/>s:
/// the whole frame first, then the changed regions DXGI reports, each split by <see cref="FrameTiler"/>
/// into tiles of at most 1024 px per side. The capturer exists only inside
/// <see cref="RunAsync"/> and is disposed when it returns (cancellation stops capture).
/// </summary>
public sealed class ScreenFrameSource : IFrameSource
{
    private const int MaxRectsBeforeFullFrame = 64;
    private static readonly ImageCodecInfo Jpeg = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);

    private readonly int _monitorIndex;
    private readonly long _quality;

    public ScreenFrameSource(int monitorIndex, long jpegQuality = 70)
    {
        var monitors = ScreenCapturer.EnumerateMonitors();
        if (monitorIndex < 0 || monitorIndex >= monitors.Count)
            throw new ArgumentOutOfRangeException(nameof(monitorIndex));
        _monitorIndex = monitorIndex;
        _quality = Math.Clamp(jpegQuality, 10, 95);
        _bounds = monitors[monitorIndex].Bounds;
    }

    private Rectangle _bounds;

    /// <summary>The monitor rectangle; its size follows the captured frame after a display mode change.</summary>
    public Rectangle MonitorBounds => _bounds;

    public event Action<Rectangle>? MonitorBoundsChanged;

    public Task RunAsync(Func<byte[], CancellationToken, Task> sendTile, CancellationToken ct)
        => Task.Run(async () =>
        {
            using var capturer = new ScreenCapturer(_monitorIndex);
            bool first = true;
            await CaptureLoop.RunAsync(capturer, async (frame, dirty) =>
            {
                var size = new Size(frame.Width, frame.Height);
                if (size != _bounds.Size)
                {
                    // Display mode changed: keep the origin, follow the new size, and resend the whole frame.
                    _bounds = new Rectangle(_bounds.Location, size);
                    first = true;
                    MonitorBoundsChanged?.Invoke(_bounds);
                }
                Rectangle[] regions = first || dirty.Length == 0 || dirty.Length > MaxRectsBeforeFullFrame
                    ? [new Rectangle(Point.Empty, size)]
                    : dirty;
                first = false;
                // Clip to the frame and split anything over 1024 px a side so no tile nears the 4 MiB relay limit.
                foreach (var r in regions.SelectMany(region => FrameTiler.Split(region, size)))
                {
                    ct.ThrowIfCancellationRequested();
                    await sendTile(TileFrame.Encode(r, EncodeJpeg(frame, r, _quality)), ct);
                }
            }, ct);
        }, ct);

    internal static byte[] EncodeJpeg(Bitmap frame, Rectangle r, long quality)
    {
        using var tile = frame.Clone(r, PixelFormat.Format24bppRgb);
        using var ms = new MemoryStream();
        using var p = new EncoderParameters(1);
        p.Param[0] = new EncoderParameter(Encoder.Quality, quality);
        tile.Save(ms, Jpeg, p);
        return ms.ToArray();
    }
}
