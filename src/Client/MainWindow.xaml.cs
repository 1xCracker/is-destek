using System.ComponentModel;
using Shared.Transport;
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

    private readonly Uri? _relayUrl;   // null: the configured relay address is malformed; nothing connects
    private readonly CodeLifecycle _life;
    private readonly DispatcherTimer _timer;
    private readonly Dictionary<long, RunningSession> _sessions = new();   // until each reports Ended
    private bool _shutDown;

    private sealed record RunningSession(ClientSession Session, Task Run);

    public MainWindow(RelayAddress relay)
    {
        ArgumentNullException.ThrowIfNull(relay);
        _relayUrl = relay.Url;
        InitializeComponent();
        Title = Strings.AppTitle;
        TitleText.Text = Strings.AppTitle;
        CodeLabelText.Text = Strings.CodeLabel;
        AccessText.Text = Strings.AccessOn;
        DisconnectButton.Content = Strings.Disconnect;
        RetryButton.Content = Strings.TryAgain;

        _life = new CodeLifecycle(this, () => DateTimeOffset.UtcNow);
        _life.Changed += Render;
        _timer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher) { Interval = TimeSpan.FromMilliseconds(250) };
        _timer.Tick += (_, _) => _life.Tick();

        Loaded += (_, _) =>
        {
            Render();
            if (_relayUrl is null) return;   // Render shows ErrorRelayAddress; no code, no connection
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
            if (_relayUrl is null) throw new InvalidOperationException("No usable relay address.");   // not reached: Start is skipped
            var consent = new AutoConsentPrompt();   // no prompt: the one-time code is the authorisation
            session = new ClientSession(_relayUrl, consent, new InputInjector(), new ScreenFrameSource(PrimaryMonitorIndex()));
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

        // Access panel replaces the code card while a supporter is connected.
        bool active = _life.Phase == CodePhase.Active;
        AccessPanel.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        CodeCard.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
        if (active && WindowState == WindowState.Minimized) WindowState = WindowState.Normal;

        // A finished session's end reason is never rendered under a new code: after a session with a supporter
        // the new code carries only the neutral SessionEndedNewCode text.
        (string status, bool error) = _life.Phase switch
        {
            CodePhase.Idle when _relayUrl is null => (Strings.ErrorRelayAddress, true),
            CodePhase.Generating or CodePhase.WaitingForCreated or CodePhase.Ended => (Strings.CodePreparing, false),
            CodePhase.Showing => (_life.NewCodeAfterSession ? Strings.SessionEndedNewCode : "", false),
            CodePhase.Pairing => (Strings.CodePairing, false),
            CodePhase.Active => ("", false),   // the access panel carries the message
            CodePhase.Failed => (_life.Failure switch
            {
                CodeFailure.CodeGenerationFailed => Strings.ErrorCodeGeneration,
                CodeFailure.CreatedTimeout or CodeFailure.RegistrationFailed => Strings.ErrorRelayUnavailable,
                _ => SessionEndText.For(_life.LastEndReason) ?? Strings.ErrorRelayUnavailable,
            }, true),
            _ => ("", false),
        };
        StatusText.Text = status;
        StatusText.Foreground = error ? (Brush)FindResource("DangerBrush") : (Brush)FindResource("InkBrush");
    }

    private void OnRetry(object sender, RoutedEventArgs e) => _life.Retry();

    /// <summary>The customer ends the access from here. Every running session is disconnected (one per process).</summary>
    private void OnDisconnect(object sender, RoutedEventArgs e)
    {
        foreach (var running in _sessions.Values) running.Session.Disconnect();
    }

    /// <summary>
    /// While access is live the window cannot be minimised: the access panel with Disconnect must stay in view.
    /// Restoring is done here so the rule also covers the taskbar, Win+Down and "show desktop".
    /// </summary>
    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (_life.Phase == CodePhase.Active && WindowState == WindowState.Minimized)
            Dispatcher.BeginInvoke(() => { if (_life.Phase == CodePhase.Active) WindowState = WindowState.Normal; });
    }

    private static int PrimaryMonitorIndex()
    {
        var monitors = ScreenCapturer.EnumerateMonitors();
        for (int i = 0; i < monitors.Count; i++)
            if (monitors[i].Bounds.X == 0 && monitors[i].Bounds.Y == 0) return i;
        return 0;
    }
}
