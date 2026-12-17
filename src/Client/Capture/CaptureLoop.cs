using System.Drawing;

namespace Client.Capture;

/// <summary>The capture surface the loop drives; <see cref="ScreenCapturer"/> in production.</summary>
public interface ICaptureSource : IDisposable
{
    /// <summary>False while the duplication is lost or cannot be created (UAC, secure desktop, mode change).</summary>
    bool IsDuplicationAvailable { get; }

    bool TryCaptureFrame(out Bitmap? frame, out Rectangle[] dirtyRects, int timeoutMs);
}

public static class CaptureLoop
{
    /// <summary>Wait between attempts while the duplication is unavailable (at most 4 attempts per second).</summary>
    public static readonly TimeSpan UnavailableBackoff = TimeSpan.FromMilliseconds(250);

    /// <summary>AcquireNextFrame wait; paces the loop while the duplication is healthy but idle.</summary>
    public const int AcquireTimeoutMs = 100;

    /// <summary>
    /// Captures until <paramref name="ct"/> is cancelled, handing each new frame (disposed after the
    /// callback) to <paramref name="onFrame"/>. While the duplication is unavailable it waits
    /// <see cref="UnavailableBackoff"/> through <paramref name="delay"/> (default <see cref="Task.Delay(TimeSpan, CancellationToken)"/>)
    /// before the next attempt, so a UAC prompt does not peg a core. Ends with OperationCanceledException.
    /// </summary>
    public static async Task RunAsync(ICaptureSource source, Func<Bitmap, Rectangle[], Task> onFrame, CancellationToken ct,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(onFrame);
        delay ??= Task.Delay;

        while (!ct.IsCancellationRequested)
        {
            if (source.TryCaptureFrame(out var frame, out var dirty, AcquireTimeoutMs) && frame is not null)
            {
                using (frame) await onFrame(frame, dirty);
                continue;
            }
            if (!source.IsDuplicationAvailable)
                await delay(UnavailableBackoff, ct);
        }
        ct.ThrowIfCancellationRequested();
    }
}
