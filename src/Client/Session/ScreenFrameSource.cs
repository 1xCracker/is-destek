using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using Client.Capture;
using Shared;

namespace Client.Session;

/// <summary>
/// Captures one monitor at a time with <see cref="ScreenCapturer"/> and emits JPEG <see cref="TileFrame"/>s:
/// the whole frame first, then the changed regions DXGI reports, each split by <see cref="FrameTiler"/>
/// into tiles of at most 1024 px per side. <see cref="SelectMonitor"/> switches the captured monitor: the
/// current capture is cancelled, the new monitor's bounds are published through
/// <see cref="MonitorBoundsChanged"/>, and a whole frame is sent from it. The capturer exists only inside
/// <see cref="RunAsync"/> and is disposed when it returns (cancellation stops capture).
/// </summary>
public sealed class ScreenFrameSource : IFrameSource
{
    private const int MaxRectsBeforeFullFrame = 64;
    private static readonly ImageCodecInfo Jpeg = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);

    private readonly IReadOnlyList<Rectangle> _monitors;
    private readonly long _quality;
    private readonly object _switchGate = new();
    private int _pendingIndex = -1;                       // guarded by _switchGate
    private CancellationTokenSource? _captureCts;         // guarded by _switchGate
    private int _monitorIndex;                            // guarded by _switchGate
    private Rectangle _bounds;                            // guarded by _switchGate

    public ScreenFrameSource(int monitorIndex, long jpegQuality = 70)
    {
        var monitors = ScreenCapturer.EnumerateMonitors();
        if (monitorIndex < 0 || monitorIndex >= monitors.Count)
            throw new ArgumentOutOfRangeException(nameof(monitorIndex));
        _monitors = monitors.Select(m => m.Bounds).ToList();
        _monitorIndex = monitorIndex;
        _bounds = _monitors[monitorIndex];
        _quality = Math.Clamp(jpegQuality, 10, 95);
    }

    /// <summary>The captured monitor's rectangle; its size follows the frame after a display mode change.</summary>
    public Rectangle MonitorBounds { get { lock (_switchGate) return _bounds; } }

    public IReadOnlyList<Rectangle> Monitors => _monitors;

    public int MonitorIndex { get { lock (_switchGate) return _monitorIndex; } }

    public event Action<Rectangle>? MonitorBoundsChanged;

    /// <summary>Captures monitor <paramref name="index"/> from now on. Out-of-range indexes are ignored.</summary>
    public void SelectMonitor(int index)
    {
        if (index < 0 || index >= _monitors.Count) return;
        lock (_switchGate)
        {
            _pendingIndex = index;
            _captureCts?.Cancel();   // the running capture stops; RunAsync restarts on the new monitor
        }
    }

    public Task RunAsync(Func<byte[], CancellationToken, Task> sendTile, CancellationToken ct)
        => Task.Run(async () =>
        {
            bool first = true;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                int index;
                Rectangle? switched = null;
                CancellationTokenSource captureCts;
                lock (_switchGate)
                {
                    if (_pendingIndex >= 0)
                    {
                        _monitorIndex = _pendingIndex;
                        _bounds = _monitors[_monitorIndex];
                        _pendingIndex = -1;
                        switched = _bounds;
                        first = true;
                    }
                    index = _monitorIndex;
                    captureCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    _captureCts = captureCts;
                }
                if (switched is { } s) MonitorBoundsChanged?.Invoke(s);

                try
                {
                    using var capturer = new ScreenCapturer(index);
                    await CaptureLoop.RunAsync(capturer, async (frame, dirty) =>
                    {
                        var size = new Size(frame.Width, frame.Height);
                        if (size != MonitorBounds.Size)
                        {
                            // Display mode changed: keep the origin, follow the new size, resend the whole frame.
                            Rectangle changed;
                            lock (_switchGate) { _bounds = new Rectangle(_bounds.Location, size); changed = _bounds; }
                            first = true;
                            MonitorBoundsChanged?.Invoke(changed);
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
                    }, captureCts.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && captureCts.IsCancellationRequested)
                {
                    // Monitor switch: loop and capture the newly selected monitor.
                }
                finally
                {
                    lock (_switchGate) { if (ReferenceEquals(_captureCts, captureCts)) _captureCts = null; }
                    captureCts.Dispose();
                }
            }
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
