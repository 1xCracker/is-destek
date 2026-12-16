using System.Windows.Threading;
using Client.Consent;
using Client.Session;

namespace Client.Tests;

public class WpfSessionUiTests
{
    /// <summary>
    /// Cancellation must complete the pending consent with None even if the UI thread never
    /// gets to run (busy, hung, or shut down). The dispatcher here belongs to a thread that has
    /// exited, so no window is ever created or shown.
    /// </summary>
    [Fact]
    public async Task Cancellation_completes_pending_consent_with_none_without_the_ui_thread()
    {
        Dispatcher? dispatcher = null;
        var t = new Thread(() => dispatcher = Dispatcher.CurrentDispatcher);
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();

        var ui = new WpfSessionUi(dispatcher!);
        using var cts = new CancellationTokenSource();
        var pending = ui.RequestAsync(cts.Token);
        Assert.False(pending.IsCompleted);

        cts.Cancel();
        var decision = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ConsentDecision.None, decision);
    }

    [Fact]
    public async Task Already_cancelled_token_returns_none()
    {
        Dispatcher? dispatcher = null;
        var t = new Thread(() => dispatcher = Dispatcher.CurrentDispatcher);
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();

        var ui = new WpfSessionUi(dispatcher!);
        var decision = await ui.RequestAsync(new CancellationToken(true)).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ConsentDecision.None, decision);
    }
}
