using System.Drawing;
using Client.Capture;

namespace Client.Tests;

public class CaptureLoopTests
{
    /// <summary>Fake duplication: unavailable (UAC / secure desktop) for the first N attempts, then delivers frames.</summary>
    private sealed class FailingSource : ICaptureSource
    {
        private readonly int _failures;
        private readonly Func<TimeSpan> _now;
        public readonly List<TimeSpan> Attempts = new();

        public FailingSource(int failures, Func<TimeSpan> now) { _failures = failures; _now = now; }

        public bool IsDuplicationAvailable => Attempts.Count > _failures;

        public bool TryCaptureFrame(out Bitmap? frame, out Rectangle[] dirtyRects, int timeoutMs)
        {
            Attempts.Add(_now());
            if (Attempts.Count > 10_000)
                throw new InvalidOperationException("Capture loop is spinning without back-off.");
            dirtyRects = Array.Empty<Rectangle>();
            frame = IsDuplicationAvailable ? new Bitmap(8, 8) : null;
            return frame is not null;
        }

        public void Dispose() { }
    }

    [Fact]
    public async Task Unavailable_duplication_is_retried_at_most_5_times_per_second_of_fake_time()
    {
        var clock = TimeSpan.Zero;
        var source = new FailingSource(failures: 40, () => clock);
        using var cts = new CancellationTokenSource();
        int frames = 0;

        Task Delay(TimeSpan d, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            clock += d; // fake time: advances instantly
            return Task.CompletedTask;
        }

        Task OnFrame(Bitmap f, Rectangle[] r)
        {
            frames++;
            cts.Cancel();
            return Task.CompletedTask;
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CaptureLoop.RunAsync(source, OnFrame, cts.Token, Delay));

        Assert.Equal(1, frames); // recovers once duplication comes back
        Assert.Equal(41, source.Attempts.Count);
        // Every one-second window (sliding, 250 ms steps) up to the last attempt holds at most 5 attempts.
        for (var from = TimeSpan.Zero; from <= source.Attempts[^1]; from += TimeSpan.FromMilliseconds(250))
        {
            int inSecond = source.Attempts.Count(t => t >= from && t < from + TimeSpan.FromSeconds(1));
            Assert.InRange(inSecond, 1, 5);
        }
        Assert.Equal(TimeSpan.FromMilliseconds(250), CaptureLoop.UnavailableBackoff);
    }

    [Fact]
    public async Task Backoff_delay_is_cancellable()
    {
        var source = new FailingSource(failures: int.MaxValue, () => TimeSpan.Zero);
        using var cts = new CancellationTokenSource();
        var loop = CaptureLoop.RunAsync(source, (_, _) => Task.CompletedTask, cts.Token); // real Task.Delay
        await Task.Delay(50);
        cts.Cancel();

        var done = await Task.WhenAny(loop, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(loop, done);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loop);
        Assert.InRange(source.Attempts.Count, 1, 2); // ~50 ms elapsed: no spinning
    }

    [Fact]
    public async Task Timeout_while_available_does_not_back_off()
    {
        // Available but no new image (WaitTimeout): the 100 ms AcquireNextFrame wait already paces the loop.
        var source = new IdleSource();
        using var cts = new CancellationTokenSource();
        int delays = 0;
        Task Delay(TimeSpan d, CancellationToken ct) { delays++; return Task.CompletedTask; }
        source.OnAttempt = n => { if (n == 3) cts.Cancel(); };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CaptureLoop.RunAsync(source, (_, _) => Task.CompletedTask, cts.Token, Delay));
        Assert.Equal(0, delays);
    }

    private sealed class IdleSource : ICaptureSource
    {
        private int _n;
        public Action<int>? OnAttempt;
        public bool IsDuplicationAvailable => true;
        public bool TryCaptureFrame(out Bitmap? frame, out Rectangle[] dirtyRects, int timeoutMs)
        {
            frame = null;
            dirtyRects = Array.Empty<Rectangle>();
            OnAttempt?.Invoke(++_n);
            return false;
        }
        public void Dispose() { }
    }
}
