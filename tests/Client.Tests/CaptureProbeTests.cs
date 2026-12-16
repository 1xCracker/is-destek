using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using Client.Capture;
using Xunit.Abstractions;

namespace Client.Tests;

/// <summary>
/// Manual verification probe for real Desktop Duplication (needs an interactive desktop).
/// Runs only when CAPTURE_PROBE_SECONDS is set, e.g.:
///   $env:CAPTURE_PROBE_SECONDS=10; dotnet test tests/Client.Tests --filter CaptureProbe --logger "console;verbosity=detailed"
/// Prints, per second, the frames captured and the 64x64 tiles FrameDiff found changed.
/// Expected: 0 tiles while idle, non-zero while a window is moved.
/// </summary>
public class CaptureProbeTests
{
    private readonly ITestOutputHelper _out;
    public CaptureProbeTests(ITestOutputHelper output) => _out = output;

    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    [Fact]
    [Trait("Category", "Manual")]
    public void CaptureProbe_prints_changed_tiles_per_second()
    {
        if (!int.TryParse(Environment.GetEnvironmentVariable("CAPTURE_PROBE_SECONDS"), out int seconds) || seconds <= 0)
            return; // manual probe; not part of the automated suite

        // The test host has no manifest; mirror the Client app's PerMonitorV2 manifest so
        // DXGI_OUTPUT_DESC reports physical (not DPI-virtualized) monitor bounds.
        SetProcessDpiAwarenessContext(new IntPtr(-4));

        foreach (var m in ScreenCapturer.EnumerateMonitors())
            _out.WriteLine($"monitor {m.Index}: {m.DeviceName} {m.Bounds} {m.Rotation}");

        int monitor = int.TryParse(Environment.GetEnvironmentVariable("CAPTURE_PROBE_MONITOR"), out int m0) ? m0 : 0;
        using var capturer = new ScreenCapturer(monitor);
        _out.WriteLine($"capturing monitor {monitor}: bounds={capturer.MonitorBounds}");
        Bitmap? previous = null;
        try
        {
            for (int s = 0; s < seconds; s++)
            {
                int frames = 0, tiles = 0, dirty = 0;
                var second = Stopwatch.StartNew();
                while (second.ElapsedMilliseconds < 1000)
                {
                    if (!capturer.TryCaptureFrame(out var frame, out var rects, 100))
                        continue;
                    if (frames++ == 0 && s == 0)
                        _out.WriteLine($"frame size={frame!.Width}x{frame.Height}");
                    dirty += rects.Length;
                    if (previous is not null)
                        tiles += FrameDiff.Diff(previous, frame!, 64).Sum(r => (r.Width + 63) / 64 * ((r.Height + 63) / 64));
                    previous?.Dispose();
                    previous = frame;
                }
                _out.WriteLine($"t={s + 1}s frames={frames} changedTiles={tiles} dxgiDirtyRects={dirty}");
            }
        }
        finally { previous?.Dispose(); }
    }
}
