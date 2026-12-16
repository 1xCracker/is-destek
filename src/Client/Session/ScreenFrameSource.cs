using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using Client.Capture;
using Shared;

namespace Client.Session;

/// <summary>
/// Captures one monitor with <see cref="ScreenCapturer"/> and emits JPEG <see cref="TileFrame"/>s:
/// the whole frame first, then the changed regions DXGI reports. The capturer exists only inside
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
        MonitorBounds = monitors[monitorIndex].Bounds;
    }

    public Rectangle MonitorBounds { get; }

    public Task RunAsync(Func<byte[], CancellationToken, Task> sendTile, CancellationToken ct)
        => Task.Run(async () =>
        {
            using var capturer = new ScreenCapturer(_monitorIndex);
            bool first = true;
            while (!ct.IsCancellationRequested)
            {
                if (!capturer.TryCaptureFrame(out var frame, out var dirty, 100) || frame is null) continue;
                using (frame)
                {
                    var full = new Rectangle(0, 0, frame.Width, frame.Height);
                    IEnumerable<Rectangle> regions = first || dirty.Length == 0 || dirty.Length > MaxRectsBeforeFullFrame
                        ? [full]
                        : dirty.Select(r => Rectangle.Intersect(r, full)).Where(r => r.Width > 0 && r.Height > 0);
                    first = false;
                    foreach (var r in regions)
                    {
                        ct.ThrowIfCancellationRequested();
                        await sendTile(TileFrame.Encode(r, EncodeJpeg(frame, r)), ct);
                    }
                }
            }
            ct.ThrowIfCancellationRequested();
        }, ct);

    private byte[] EncodeJpeg(Bitmap frame, Rectangle r)
    {
        using var tile = frame.Clone(r, PixelFormat.Format24bppRgb);
        using var ms = new MemoryStream();
        using var p = new EncoderParameters(1);
        p.Param[0] = new EncoderParameter(Encoder.Quality, _quality);
        tile.Save(ms, Jpeg, p);
        return ms.ToArray();
    }
}
