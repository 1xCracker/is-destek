using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Shared;
using Shared.Transport;
using Support.Session;
using Support.Viewer;
using DrawingRectangle = System.Drawing.Rectangle;
using DrawingSize = System.Drawing.Size;
using PointF = System.Drawing.PointF;

namespace Support;

/// <summary>
/// Supporter main screen: type the customer's code, connect, watch the remote screen and, when the customer
/// granted control, send mouse and keyboard input. Several customers can be connected at once; each one is a
/// tab with its own session, bitmap and held input, and the active tab is the one shown and controlled.
/// All protocol and gate logic lives in <see cref="SupportSession"/> and <see cref="RemoteViewer"/> (unit-tested);
/// this class only wires the UI. Everything here runs on the UI thread; session events are marshalled with the
/// dispatcher. The code is never displayed back or logged once connecting starts; the hash never reaches the UI.
/// </summary>
public partial class MainWindow : Window
{
    private static readonly TimeSpan ShutdownWait = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan NoticeDuration = TimeSpan.FromSeconds(4);
    // The customer's side pauses remote input for about a second after their own input and reports it at most once
    // a second, so the paused look is held a little longer than that and refreshed while the reports arrive.
    private static readonly TimeSpan PausedLook = TimeSpan.FromSeconds(1.5);

    private readonly Uri? _relayUrl;   // null: the configured relay address is malformed; nothing connects
    private readonly DispatcherTimer _noticeTimer;
    private readonly DispatcherTimer _pausedLookTimer;
    private readonly RecentSessionStore _recent = RecentSessionStore.Default();   // last four digits + outcome only
    private readonly List<ConnectionTab> _tabs = new();
    private ConnectionTab? _active;   // the tab shown and controlled; null: the start screen
    private bool _shutDown;

    private sealed record RecentRow(string Title, string Subtitle);

    /// <summary>One customer connection: its session, its own bitmap and held input, and its screens.</summary>
    private sealed class ConnectionTab
    {
        public ConnectionTab(SupportSession session, string codeTail)
        {
            Session = session;
            CodeTail = codeTail;
        }

        public SupportSession Session { get; }
        public string CodeTail { get; }
        public Guid? RecentId { get; set; }   // the recent-list entry of this connection
        public RemoteViewer Viewer { get; } = new();
        public HeldInput Held { get; } = new();   // buttons/keys held remotely (released on leaving the tab)
        public ImageSource? Canvas { get; set; }
        public IReadOnlyList<DrawingRectangle> Screens { get; set; } = Array.Empty<DrawingRectangle>();
        public int SelectedScreen { get; set; }
        public bool Removed { get; set; }   // ended or shut down: session events are ignored from now on
        public DateTime PausedUntil { get; set; }   // the customer is using their own input until then
        public bool Paused => DateTime.UtcNow < PausedUntil;
    }

    public MainWindow(RelayAddress relay)
    {
        ArgumentNullException.ThrowIfNull(relay);
        _relayUrl = relay.Url;
        InitializeComponent();
        Title = Strings.AppTitle;
        CodeLabelText.Text = Strings.CodeLabel;
        HomeTitleText.Text = Strings.AppTitle;
        HomeHintText.Text = Strings.HomeHint;
        RecentTitleText.Text = Strings.RecentTitle;
        RecentEmptyText.Text = Strings.RecentEmpty;
        RefreshRecent();
        RebuildTabs();
        RebuildScreens();
        UpdateHome();
        ConnectButton.Content = Strings.Connect;
        DisconnectButton.Content = Strings.Disconnect;
        _noticeTimer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher) { Interval = NoticeDuration };
        _noticeTimer.Tick += (_, _) => { _noticeTimer.Stop(); NoticeText.Visibility = Visibility.Collapsed; };
        _pausedLookTimer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher) { Interval = TimeSpan.FromMilliseconds(200) };
        _pausedLookTimer.Tick += (_, _) => ApplyPausedLook();
        _pausedLookTimer.Start();
        if (_relayUrl is null) ShowStatus(Strings.ErrorRelayAddress, error: true);
        Loaded += (_, _) => CodeBox.Focus();
    }

    // ---------------- connect / disconnect ----------------

    private void OnCodeKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { OnConnect(sender, e); e.Handled = true; }
    }

    private void OnConnect(object sender, RoutedEventArgs e)
    {
        if (_shutDown) return;
        if (_relayUrl is null) { ShowStatus(Strings.ErrorRelayAddress, error: true); return; }

        string normalized = SessionCode.Normalize(CodeBox.Text);
        if (!SessionCode.IsValidFormat(normalized)) { ShowStatus(Strings.ErrorCodeFormat, error: true); return; }

        SupportSession session;
        try { session = new SupportSession(_relayUrl); }
        catch (ArgumentException) { ShowStatus(Strings.ErrorRelayAddress, error: true); return; }

        var tab = new ConnectionTab(session, normalized[^4..]);
        WireSession(tab);
        CodeBox.Clear();   // the code is not kept on screen once used
        try
        {
            _ = session.ConnectAsync(normalized, CancellationToken.None);   // Connecting is set before this returns
        }
        catch (ArgumentException)
        {
            ShowStatus(Strings.ErrorCodeFormat, error: true);
            return;
        }
        _tabs.Add(tab);
        tab.RecentId = _recent.Start(tab.CodeTail, DateTimeOffset.UtcNow);
        RefreshRecent();
        SetActive(tab);
    }

    private void OnDisconnect(object sender, RoutedEventArgs e) => _active?.Session.Disconnect();

    /// <summary>Session events for one tab. Every handler runs on the dispatcher and ignores a removed tab.</summary>
    private void WireSession(ConnectionTab tab)
    {
        var s = tab.Session;
        s.StateChanged += _ => Dispatcher.InvokeAsync(() => { if (!tab.Removed) Render(); });
        s.AccessChanged += (_, control) => Dispatcher.InvokeAsync(() =>
        {
            if (tab.Removed) return;
            if (!control) tab.Held.Clear();   // nothing can be sent any more
            Render();
        });
        s.ScreenInfoReceived += size => Dispatcher.InvokeAsync(() =>
        {
            if (tab.Removed) return;
            tab.Canvas = tab.Viewer.EnsureCanvas(size);   // size already bounded by the session
            if (_active == tab) RemoteImage.Source = tab.Canvas;
            UpdateHome();
        });
        s.MonitorListReceived += info => Dispatcher.InvokeAsync(() =>
        {
            if (tab.Removed) return;
            tab.Screens = info.Screens;
            tab.SelectedScreen = info.Current;
            if (_active == tab) RebuildScreens();
        });
        // Runs on the session's receive loop: decoding here gives natural back-pressure; only the pixel copy
        // is posted to the UI thread. The viewer clips or drops every tile.
        s.TileReceived += (rect, jpeg) => OnTile(tab, rect, jpeg);
        s.InputBlocked += () => Dispatcher.InvokeAsync(() => { if (_active == tab) ShowNotice(Strings.InputBlockedNotice); });
        s.InputPaused += () => Dispatcher.InvokeAsync(() =>
        {
            if (tab.Removed) return;
            tab.PausedUntil = DateTime.UtcNow + PausedLook;
            if (_active != tab) return;
            ShowNotice(Strings.InputPausedNotice);
            ApplyPausedLook();
        });
        s.Ended += reason => Dispatcher.InvokeAsync(() => OnEnded(tab, reason));
    }

    private void OnTile(ConnectionTab tab, DrawingRectangle rect, byte[] jpeg)
    {
        if (tab.Session.RemoteSize is not { } canvas) return;   // no ScreenInfo yet: nothing to draw on
        var decoded = RemoteViewer.DecodeTile(rect, jpeg, canvas);
        if (decoded is null) return;
        Dispatcher.InvokeAsync(() => { if (!tab.Removed) tab.Viewer.Apply(decoded); });
    }

    private void OnEnded(ConnectionTab tab, SupportEndReason reason)
    {
        if (tab.Removed) return;
        tab.Removed = true;
        _tabs.Remove(tab);
        tab.Held.Clear();
        tab.Viewer.Dispose();
        if (tab.RecentId is { } recentId)
        {
            _recent.Finish(recentId, reason);
            tab.RecentId = null;
        }
        RefreshRecent();

        bool wasActive = _active == tab;
        if (wasActive)
        {
            _active = null;   // nothing to release on a session that is already gone
            SetActive(_tabs.Count > 0 ? _tabs[^1] : null);
        }
        else
        {
            RebuildTabs();
        }

        string text = SupportEndText.For(reason);
        if (_tabs.Count == 0)
            ShowStatus(text, error: reason is not (SupportEndReason.LocalDisconnect or SupportEndReason.Cancelled or SupportEndReason.PeerLeft));
        else
            ShowNotice(text);   // the other customers stay connected; say which one ended
    }

    // ---------------- tabs and screens ----------------

    /// <summary>Shows <paramref name="tab"/> (null: the start screen). The tab being left gets its held input released.</summary>
    private void SetActive(ConnectionTab? tab)
    {
        if (!ReferenceEquals(_active, tab))
        {
            if (_active is not null) ReleaseHeld(_active, keys: true);
            _active = tab;
        }
        RemoteImage.Source = _active?.Canvas;
        RebuildTabs();
        RebuildScreens();
        UpdateHome();
        ApplyPausedLook();
        Render();
    }

    /// <summary>While the active customer uses their own mouse or keyboard: faded screen and a "not allowed" pointer,
    /// because remote clicks and keys are not delivered during the pause.</summary>
    private void ApplyPausedLook()
    {
        bool paused = _active is not null && _active.Paused;
        var cursor = paused ? Cursors.No : null;
        if (!ReferenceEquals(ViewArea.Cursor, cursor)) ViewArea.Cursor = cursor;
        double opacity = paused ? 0.45 : 1.0;
        if (RemoteImage.Opacity != opacity) RemoteImage.Opacity = opacity;
    }

    private void RebuildTabs()
    {
        TabStrip.Children.Clear();
        TabBar.Visibility = _tabs.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var tab in _tabs)
        {
            var target = tab;
            var title = new Button
            {
                Content = string.Format(CultureInfo.CurrentUICulture, Strings.RecentCodeFormat, tab.CodeTail),
                Margin = new Thickness(0, 0, 4, 0),
            };
            if (tab == _active) title.Style = (Style)FindResource("PrimaryButton");
            title.Click += (_, _) => SetActive(target);

            var close = new Button
            {
                Content = "×",   // multiplication sign: a plain close mark
                ToolTip = Strings.CloseTabTooltip,
                Padding = new Thickness(8, 2, 8, 2),
                Margin = new Thickness(0, 0, 12, 0),
            };
            close.Click += (_, _) => target.Session.Disconnect();

            var pair = new StackPanel { Orientation = Orientation.Horizontal };
            pair.Children.Add(title);
            pair.Children.Add(close);
            TabStrip.Children.Add(pair);
        }
        if (_tabs.Count > 0)
        {
            var add = new Button { Content = Strings.NewConnectionTab, Margin = new Thickness(0, 0, 0, 0) };
            add.Click += (_, _) => { SetActive(null); CodeBox.Focus(); };
            TabStrip.Children.Add(add);
        }
    }

    /// <summary>One button per customer screen, shown only when the active customer has more than one.</summary>
    private void RebuildScreens()
    {
        ScreenBar.Children.Clear();
        var tab = _active;
        bool show = tab is not null && tab.Screens.Count > 1;
        ScreenBar.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show || tab is null) return;
        for (int i = 0; i < tab.Screens.Count; i++)
        {
            var target = tab;
            int index = i;
            var button = new Button
            {
                Content = string.Format(CultureInfo.CurrentUICulture, Strings.MonitorFormat, i + 1),
                Margin = new Thickness(6, 0, 0, 0),
            };
            if (i == tab.SelectedScreen) button.Style = (Style)FindResource("PrimaryButton");
            button.Click += (_, _) => SelectScreen(target, index);
            ScreenBar.Children.Add(button);
        }
    }

    private void SelectScreen(ConnectionTab tab, int index)
    {
        if (tab.Removed || index == tab.SelectedScreen) return;
        ReleaseHeld(tab, keys: true);   // held buttons and keys refer to the screen being left
        tab.SelectedScreen = index;
        tab.Session.SelectMonitor(index);   // the customer answers with ScreenInfo for the new screen
        RebuildScreens();
    }

    // ---------------- shutdown (R7) ----------------

    /// <summary>Disconnects every customer (Close is sent if the channel is up), waits briefly for the transports,
    /// and releases the viewer bitmaps. Idempotent.</summary>
    public void ShutdownSession()
    {
        if (_shutDown) return;
        _shutDown = true;
        _noticeTimer.Stop();
        _pausedLookTimer.Stop();
        var tabs = _tabs.ToList();
        foreach (var tab in tabs) tab.Session.Disconnect();
        // The sessions run on the thread pool and only post (never block on) the dispatcher: safe to wait.
        foreach (var tab in tabs)
        {
            try { tab.Session.Completion.Wait(ShutdownWait); } catch { }
        }
        foreach (var tab in tabs)
        {
            tab.Removed = true;
            tab.Viewer.Dispose();
        }
        _tabs.Clear();
        _active = null;
        RemoteImage.Source = null;
        RebuildTabs();
        RebuildScreens();
        UpdateHome();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!e.Cancel) ShutdownSession();
    }

    // ---------------- start screen and recent connections ----------------

    /// <summary>The start screen (recent connections) shows until the active customer's screen arrives; the view replaces it then.</summary>
    private void UpdateHome()
    {
        bool remote = RemoteImage.Source is not null;
        ViewArea.Visibility = remote ? Visibility.Visible : Visibility.Collapsed;
        HomePanel.Visibility = remote ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RefreshRecent()
    {
        var rows = _recent.Load()
            .Select(e => new RecentRow(
                e.Outcome is { } reason ? SupportEndText.For(reason) : Strings.RecentInProgress,
                $"{e.StartedAt.ToLocalTime():g}    {string.Format(CultureInfo.CurrentUICulture, Strings.RecentCodeFormat, e.CodeTail)}"))
            .ToList();
        RecentList.ItemsSource = rows;
        RecentEmptyText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---------------- rendering ----------------

    private void Render()
    {
        var s = _active?.Session;
        ConnectButton.IsEnabled = !_shutDown;   // a new customer can always be added
        CodeBox.IsEnabled = !_shutDown;
        DisconnectButton.IsEnabled = s is not null;
        if (s is null) { StatusText.Text = string.Empty; return; }
        string text = s.State switch
        {
            SupportSessionState.Connecting => Strings.StatusConnecting,
            SupportSessionState.Securing => Strings.StatusSecuring,
            SupportSessionState.WaitingForAccess => Strings.StatusWaitingForAccess,
            SupportSessionState.Active => s.ControlAllowed ? Strings.StatusControl : Strings.StatusViewOnly,
            _ => StatusText.Text,
        };
        ShowStatus(text, error: false);
    }

    private void ShowStatus(string text, bool error)
    {
        StatusText.Text = text;
        StatusText.Foreground = error ? (Brush)FindResource("DangerBrush") : (Brush)FindResource("InkBrush");
    }

    private void ShowNotice(string text)
    {
        NoticeText.Text = text;
        NoticeText.Visibility = Visibility.Visible;
        _noticeTimer.Stop();
        _noticeTimer.Start();
    }

    // ---------------- input (R4, R5) ----------------

    /// <summary>The active session if it currently allows control and the remote size is known.</summary>
    private bool TryControl(out SupportSession session, out DrawingSize remote, out DrawingSize view)
    {
        session = _active?.Session!;
        remote = default;
        view = new DrawingSize((int)Math.Round(ViewArea.ActualWidth), (int)Math.Round(ViewArea.ActualHeight));
        if (_active is null || _active.Paused || !_active.Session.ControlAllowed || _active.Session.RemoteSize is not { } r) return false;
        if (view.Width <= 0 || view.Height <= 0) return false;
        remote = r;
        return true;
    }

    private (int X, int Y, bool Inside) Map(MouseEventArgs e, DrawingSize view, DrawingSize remote)
    {
        var p = e.GetPosition(ViewArea);   // device-independent units, same as ActualWidth/Height
        var vp = new PointF((float)p.X, (float)p.Y);
        var (x, y) = RemoteViewer.ToNormalized(_active!.Viewer.ToRemote(vp, view, remote), remote);
        return (x, y, RemoteViewer.IsInsideImage(vp, view, remote));
    }

    private void OnViewMouseMove(object sender, MouseEventArgs e)
    {
        if (!TryControl(out var s, out var remote, out var view)) return;
        var held = _active!.Held;
        var (x, y, inside) = Map(e, view, remote);
        if (!inside && !held.AnyButtonDown) return;   // hovering in the bars: nothing to do
        held.NoteMove(x, y);
        s.SendInput(new InputEvent(InputKind.MouseMove, x, y, 0, 0, false));
    }

    private void OnViewMouseDown(object sender, MouseButtonEventArgs e)
    {
        ViewArea.Focus();
        if (ButtonIndex(e.ChangedButton) is not { } button) return;
        if (!TryControl(out var s, out var remote, out var view)) return;
        var (x, y, inside) = Map(e, view, remote);
        if (!inside) return;   // a click in a letterbox bar is not a click on the remote screen edge
        var down = _active!.Held.ButtonDown(button, x, y);
        ViewArea.CaptureMouse();
        s.SendInput(down);
        e.Handled = true;
    }

    private void OnViewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (ButtonIndex(e.ChangedButton) is not { } button) return;
        InputEvent? up = null;
        if (TryControl(out var s, out var remote, out var view))
        {
            var (x, y, _) = Map(e, view, remote);
            up = _active!.Held.ButtonUp(button, x, y);
            if (up is not null) s.SendInput(up);
        }
        if (_active is null || !_active.Held.AnyButtonDown) ViewArea.ReleaseMouseCapture();   // the set is already updated
        if (up is not null) e.Handled = true;
    }

    private void OnViewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!TryControl(out var s, out var remote, out var view)) return;
        var (x, y, inside) = Map(e, view, remote);
        if (!inside) return;
        s.SendInput(new InputEvent(InputKind.Wheel, x, y, e.Delta, 0, false));
        e.Handled = true;
    }

    private void OnViewKeyDown(object sender, KeyEventArgs e) => SendKey(e, down: true);

    private void OnViewKeyUp(object sender, KeyEventArgs e) => SendKey(e, down: false);

    private void SendKey(KeyEventArgs e, bool down)
    {
        if (!TryControl(out var s, out _, out _)) return;
        Key key = e.Key switch
        {
            Key.System => e.SystemKey,
            Key.ImeProcessed => e.ImeProcessedKey,
            _ => e.Key,
        };
        int vk = KeyInterop.VirtualKeyFromKey(key);
        if (vk <= 0) return;
        var held = _active!.Held;
        var ev = down ? held.KeyDown(vk) : held.KeyUp(vk);   // never an up without a down
        if (ev is not null) s.SendInput(ev);
        e.Handled = true;   // keep Tab, arrows, Alt in the remote session
    }

    // ---------------- releasing held input ----------------

    /// <summary>Capture lost (another window, Alt+Tab, a system dialog): release every held button.</summary>
    private void OnViewLostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_active is not null) ReleaseHeld(_active, keys: false);
    }

    /// <summary>Keyboard focus left the view: release held keys and buttons.</summary>
    private void OnViewLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_active is not null) ReleaseHeld(_active, keys: true);
    }

    /// <summary>Window deactivated: release everything so nothing stays stuck on the customer's machine.</summary>
    protected override void OnDeactivated(EventArgs e)
    {
        base.OnDeactivated(e);
        if (_active is not null) ReleaseHeld(_active, keys: true);
    }

    /// <summary>Sends the up events for what this tab holds (the session drops them when control is off).</summary>
    private void ReleaseHeld(ConnectionTab tab, bool keys)
    {
        var ups = new List<InputEvent>(tab.Held.ReleaseButtons());
        if (keys) ups.AddRange(tab.Held.ReleaseKeys());
        foreach (var up in ups) tab.Session.SendInput(up);
        if (Mouse.Captured == ViewArea) ViewArea.ReleaseMouseCapture();
    }

    private static int? ButtonIndex(MouseButton b) => b switch
    {
        MouseButton.Left => 0,
        MouseButton.Right => 1,
        MouseButton.Middle => 2,
        _ => null,
    };
}
