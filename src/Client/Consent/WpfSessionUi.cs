using System.Windows.Threading;
using Client.Session;

namespace Client.Consent;

/// <summary>
/// WPF side of a <see cref="Session.ClientSession"/> for the consent prompt. The access indicator is not a
/// separate window any more: the main screen shows its access panel with the Disconnect button while the
/// session is Active (see <see cref="MainWindow"/>).
/// Usage: <c>var ui = new WpfSessionUi(Dispatcher); var s = new ClientSession(url, ui, injector, frames);</c>
/// </summary>
public sealed class WpfSessionUi : IConsentPrompt
{
    private readonly Dispatcher _dispatcher;

    public WpfSessionUi(Dispatcher dispatcher)
        => _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));

    public Task<ConsentDecision> RequestAsync(CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<ConsentDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Cancellation completes the decision with None at once, independent of the UI thread
        // (the first TrySetResult wins, so a later window result is ignored).
        var cancelReg = ct.Register(() => tcs.TrySetResult(ConsentDecision.None));
        tcs.Task.ContinueWith(_ => cancelReg.Dispose(), TaskScheduler.Default);
        _dispatcher.InvokeAsync(() =>
        {
            if (ct.IsCancellationRequested || tcs.Task.IsCompleted) { tcs.TrySetResult(ConsentDecision.None); return; }
            var window = new ConsentWindow();
            var reg = ct.Register(() => _dispatcher.InvokeAsync(() => { if (window.IsVisible) window.Close(); }));
            window.Closed += (_, _) =>
            {
                reg.Dispose();
                // A cancelled prompt never grants, whatever the toggles show.
                tcs.TrySetResult(ct.IsCancellationRequested ? ConsentDecision.None : window.Decision);
            };
            window.Show();
            window.Activate();
        });
        return tcs.Task;
    }
}
