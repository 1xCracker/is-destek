using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Client.Capture;
using Client.Consent;
using Client.Input;
using Client.Session;

namespace Client;

/// <summary>
/// Customer main screen: shows the session code (only after the relay confirmed it with Created), its
/// 5-minute countdown, and runs one <see cref="ClientSession"/> per code. All lifecycle decisions live in
/// <see cref="CodeLifecycle"/>; this class only renders it and starts/stops sessions on its behalf.
/// Everything here runs on the UI thread; session events are marshalled with the dispatcher.
/// Nothing is logged (Ruling K).
/// </summary>
public partial class MainWindow : Window, ICodeSessionHost
{
    private static readonly TimeSpan ShutdownWait = TimeSpan.FromSeconds(3);

    private readonly Uri _relayUrl;
    private readonly CodeLifecycle _life;
    private readonly DispatcherTimer _timer;
    private readonly Dictionary<long, RunningSession> _sessions = new();   // until each reports Ended
    private bool _shutDown;

    private sealed record RunningSession(ClientSession Session, Task Run);

    public MainWindow(Uri relayUrl)
    {
        _relayUrl = relayUrl ?? throw new ArgumentNullException(nameof(relayUrl));
        InitializeComponent();
        Title = Strings.AppTitle;
        CodeLabelText.Text = Strings.CodeLabel;
        RetryButton.Content = Strings.TryAgain;

        _life = new CodeLifecycle(this, () => DateTimeOffset.UtcNow);
        _life.Changed += Render;
        _timer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher) { Interval = TimeSpan.FromMilliseconds(250) };
        _timer.Tick += (_, _) => _life.Tick();

        Loaded += (_, _) =>
        {
            Render();
            _timer.Start();
            _life.Start();
        };
    }

    // ---------------- ICodeSessionHost ----------------

    void ICodeSessionHost.Launch(long attempt, string code)
    {
        // Ruling I: one session per process. CodeLifecycle stops the previous attempt first; this is a backstop.
        foreach (var running in _sessions.Values) running.Session.Disconnect();

        ClientSession session;
        try
        {
            var ui = new WpfSessionUi(Dispatcher);
            session = new ClientSession(_relayUrl, ui, new InputInjector(), new ScreenFrameSource(PrimaryMonitorIndex()));
            ui.Attach(session);   // Ruling J: consent window + banner for this session
        }
        catch (Exception)
        {
            // Bad relay URL or no capturable monitor: report it as a failed attempt (after Launch returns).
            Dispatcher.InvokeAsync(() => _life.OnSessionEnded(attempt, SessionEndReason.Error));
            return;
        }

        session.CodeReady += _ => Dispatcher.InvokeAsync(() => _life.OnCodeReady(attempt));
        session.StateChanged += s => Dispatcher.InvokeAsync(() => _life.OnSessionState(attempt, s));
        session.Ended += reason => Dispatcher.InvokeAsync(() =>
        {
            _sessions.Remove(attempt);
            _life.OnSessionEnded(attempt, reason);
        });

        // Off the UI thread: Argon2id hashing and the whole session loop never block the dispatcher,
        // and shutdown can wait for it without deadlocking.
        var run = Task.Run(async () =>
        {
            try { await session.RunAsync(code, CancellationToken.None); }
            catch { /* the reason was already reported through Ended */ }
        });
        _sessions[attempt] = new RunningSession(session, run);
    }

    void ICodeSessionHost.Stop(long attempt)
    {
        if (_sessions.TryGetValue(attempt, out var running))
            running.Session.Disconnect();
    }

    // ---------------- shutdown (Ruling J) ----------------

    /// <summary>Disconnects every session and waits briefly so transport and capture are disposed. Idempotent.</summary>
    public void ShutdownSessions()
    {
        if (_shutDown) return;
        _shutDown = true;
        _timer.Stop();
        _life.Shutdown();
        var runs = _sessions.Values.Select(r => { r.Session.Disconnect(); return r.Run; }).ToArray();
        // RunAsync runs on the thread pool and only posts (never blocks on) the dispatcher, so this wait is safe.
        try { Task.WaitAll(runs, ShutdownWait); } catch { }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!e.Cancel) ShutdownSessions();
    }

    // ---------------- rendering ----------------

    private void Render()
    {
        var code = _life.DisplayCode;          // non-null only while Showing (after Created)
        var remaining = _life.Remaining;
        CodeText.Text = code ?? "";
        CountdownText.Text = remaining is { } r
            ? string.Format(Strings.CodeExpiresIn, TimeSpan.FromSeconds(Math.Ceiling(r.TotalSeconds)).ToString(@"m\:ss"))
            : "";
        HintText.Text = code is null ? "" : Strings.CodeHint;
        RetryButton.Visibility = _life.Phase == CodePhase.Failed ? Visibility.Visible : Visibility.Collapsed;

        (string status, bool error) = _life.Phase switch
        {
            CodePhase.Generating or CodePhase.WaitingForCreated or CodePhase.Ended
                => (Join(SessionEndText.For(_life.LastEndReason), Strings.CodePreparing), false),
            CodePhase.Showing => (SessionEndText.For(_life.LastEndReason) ?? "", false),
            CodePhase.Pairing => (Strings.CodePairing, false),
            CodePhase.Active => (Strings.AccessOn, false),
            CodePhase.Failed => (_life.Failure is CodeFailure.CreatedTimeout or CodeFailure.RegistrationFailed
                ? Strings.ErrorRelayUnavailable
                : SessionEndText.For(_life.LastEndReason) ?? Strings.ErrorRelayUnavailable, true),
            _ => ("", false),
        };
        StatusText.Text = status;
        StatusText.Foreground = error ? Brushes.Firebrick : Brushes.Black;
    }

    private static string Join(string? first, string second) => first is null ? second : first + " " + second;

    private void OnRetry(object sender, RoutedEventArgs e) => _life.Retry();

    private static int PrimaryMonitorIndex()
    {
        var monitors = ScreenCapturer.EnumerateMonitors();
        for (int i = 0; i < monitors.Count; i++)
            if (monitors[i].Bounds.X == 0 && monitors[i].Bounds.Y == 0) return i;
        return 0;
    }
}
