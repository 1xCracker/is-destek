using System.Windows.Threading;
using Client.Session;

namespace Client.Consent;

/// <summary>
/// WPF side of a <see cref="ClientSession"/>: shows <see cref="ConsentWindow"/> when asked and keeps
/// <see cref="SessionBanner"/> on screen for as long as the session is Active.
/// Usage (Task 9): <c>var ui = new WpfSessionUi(Dispatcher); var s = new ClientSession(url, ui, injector, frames); ui.Attach(s);</c>
/// </summary>
public sealed class WpfSessionUi : IConsentPrompt
{
    private readonly Dispatcher _dispatcher;
    private SessionBanner? _banner;

    public WpfSessionUi(Dispatcher dispatcher)
        => _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));

    public void Attach(ClientSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        session.StateChanged += state =>
        {
            if (state == ClientSessionState.Active)
                _dispatcher.InvokeAsync(() =>
                {
                    if (_banner is not null || session.State == ClientSessionState.Ended) return;
                    _banner = new SessionBanner(session.Disconnect);
                    _banner.Show();
                });
        };
        session.Ended += _ => _dispatcher.InvokeAsync(() =>
        {
            _banner?.CloseForSessionEnd();
            _banner = null;
        });
    }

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
