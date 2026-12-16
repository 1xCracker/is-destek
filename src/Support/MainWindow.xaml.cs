using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Shared;
using Support.Session;
using Support.Viewer;
using DrawingRectangle = System.Drawing.Rectangle;
using DrawingSize = System.Drawing.Size;
using PointF = System.Drawing.PointF;

namespace Support;

/// <summary>
/// Supporter main screen: type the customer's code, connect, watch the remote screen and, when the customer
/// granted control, send mouse and keyboard input. All protocol and gate logic lives in
/// <see cref="SupportSession"/> and <see cref="RemoteViewer"/> (unit-tested); this class only wires the UI.
/// Everything here runs on the UI thread; session events are marshalled with the dispatcher.
/// The code is never displayed back or logged once connecting starts; the hash never reaches the UI (R2, R6).
/// </summary>
public partial class MainWindow : Window
{
    private static readonly TimeSpan ShutdownWait = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan NoticeDuration = TimeSpan.FromSeconds(4);

    private readonly Uri? _relayUrl;   // null: the configured relay address is malformed; nothing connects
    private readonly RemoteViewer _viewer = new();
    private readonly DispatcherTimer _noticeTimer;
    private readonly HashSet<int> _keysDown = new();
    private readonly HashSet<int> _buttonsDown = new();
    private SupportSession? _session;
    private bool _shutDown;

    public MainWindow(RelayAddress relay)
    {
        ArgumentNullException.ThrowIfNull(relay);
        _relayUrl = relay.Url;
        InitializeComponent();
        Title = Strings.AppTitle;
        CodeLabelText.Text = Strings.CodeLabel;
        ConnectButton.Content = Strings.Connect;
        DisconnectButton.Content = Strings.Disconnect;
        _noticeTimer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher) { Interval = NoticeDuration };
        _noticeTimer.Tick += (_, _) => { _noticeTimer.Stop(); NoticeText.Visibility = Visibility.Collapsed; };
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
        if (_session is not null || _shutDown) return;
        if (_relayUrl is null) { ShowStatus(Strings.ErrorRelayAddress, error: true); return; }

        string normalized = SessionCode.Normalize(CodeBox.Text);
        if (!SessionCode.IsValidFormat(normalized)) { ShowStatus(Strings.ErrorCodeFormat, error: true); return; }

        SupportSession session;
        try { session = new SupportSession(_relayUrl); }
        catch (ArgumentException) { ShowStatus(Strings.ErrorRelayAddress, error: true); return; }

        session.StateChanged += _ => Dispatcher.InvokeAsync(() => { if (_session == session) Render(); });
        session.AccessChanged += (_, control) => Dispatcher.InvokeAsync(() =>
        {
            if (_session != session) return;
            if (!control) { _keysDown.Clear(); _buttonsDown.Clear(); }   // nothing can be sent any more
            Render();
        });
        session.ScreenInfoReceived += size => Dispatcher.InvokeAsync(() =>
        {
            if (_session != session) return;
            RemoteImage.Source = _viewer.EnsureCanvas(size);   // size already bounded by the session
        });
        // Runs on the session's receive loop: decoding here gives natural back-pressure; only the pixel copy
        // is posted to the UI thread. The viewer clips or drops every tile (R3).
        session.TileReceived += (rect, jpeg) => OnTile(session, rect, jpeg);
        session.InputBlocked += () => Dispatcher.InvokeAsync(() => { if (_session == session) ShowNotice(Strings.InputBlockedNotice); });
        session.Ended += reason => Dispatcher.InvokeAsync(() => OnEnded(session, reason));

        _session = session;
        CodeBox.Clear();   // the code is not kept on screen once used
        try
        {
            _ = session.ConnectAsync(normalized, CancellationToken.None);   // Connecting is set before this returns
        }
        catch (ArgumentException)
        {
            _session = null;
            ShowStatus(Strings.ErrorCodeFormat, error: true);
            return;
        }
        Render();
    }

    private void OnDisconnect(object sender, RoutedEventArgs e) => _session?.Disconnect();

    private void OnTile(SupportSession session, DrawingRectangle rect, byte[] jpeg)
    {
        if (session.RemoteSize is not { } canvas) return;   // no ScreenInfo yet: nothing to draw on
        var tile = RemoteViewer.DecodeTile(rect, jpeg, canvas);
        if (tile is null) return;
        Dispatcher.InvokeAsync(() => { if (_session == session) _viewer.Apply(tile); });
    }

    private void OnEnded(SupportSession session, SupportEndReason reason)
    {
        if (_session != session) return;
        _session = null;
        _keysDown.Clear();
        _buttonsDown.Clear();
        RemoteImage.Source = null;
        _viewer.Dispose();
        ShowStatus(SupportEndText.For(reason), error: reason is not (SupportEndReason.LocalDisconnect
            or SupportEndReason.Cancelled or SupportEndReason.PeerLeft));
        ConnectButton.IsEnabled = !_shutDown;
        DisconnectButton.IsEnabled = false;
        CodeBox.IsEnabled = !_shutDown;
    }

    // ---------------- shutdown (R7) ----------------

    /// <summary>Disconnects (Close is sent if the channel is up), waits briefly for the transport to be disposed,
    /// and releases the viewer bitmap. Idempotent.</summary>
    public void ShutdownSession()
    {
        if (_shutDown) return;
        _shutDown = true;
        _noticeTimer.Stop();
        var session = _session;
        if (session is not null)
        {
            session.Disconnect();
            // The session runs on the thread pool and only posts (never blocks on) the dispatcher: safe to wait.
            try { session.Completion.Wait(ShutdownWait); } catch { }
        }
        _session = null;
        RemoteImage.Source = null;
        _viewer.Dispose();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!e.Cancel) ShutdownSession();
    }

    // ---------------- rendering ----------------

    private void Render()
    {
        var s = _session;
        bool running = s is not null;
        ConnectButton.IsEnabled = !running && !_shutDown;
        CodeBox.IsEnabled = !running && !_shutDown;
        DisconnectButton.IsEnabled = running;
        if (s is null) return;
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
        StatusText.Foreground = error ? Brushes.Firebrick : Brushes.Black;
    }

    private void ShowNotice(string text)
    {
        NoticeText.Text = text;
        NoticeText.Visibility = Visibility.Visible;
        _noticeTimer.Stop();
        _noticeTimer.Start();
    }

    // ---------------- input (R4, R5) ----------------

    /// <summary>The live session if it currently allows control and the remote size is known.</summary>
    private bool TryControl(out SupportSession session, out DrawingSize remote, out DrawingSize view)
    {
        session = _session!;
        remote = default;
        view = new DrawingSize((int)Math.Round(ViewArea.ActualWidth), (int)Math.Round(ViewArea.ActualHeight));
        if (_session is null || !_session.ControlAllowed || _session.RemoteSize is not { } r) return false;
        if (view.Width <= 0 || view.Height <= 0) return false;
        remote = r;
        return true;
    }

    private (int X, int Y, bool Inside) Map(MouseEventArgs e, DrawingSize view, DrawingSize remote)
    {
        var p = e.GetPosition(ViewArea);   // device-independent units, same as ActualWidth/Height
        var vp = new PointF((float)p.X, (float)p.Y);
        var (x, y) = RemoteViewer.ToNormalized(_viewer.ToRemote(vp, view, remote), remote);
        return (x, y, RemoteViewer.IsInsideImage(vp, view, remote));
    }

    private void OnViewMouseMove(object sender, MouseEventArgs e)
    {
        if (!TryControl(out var s, out var remote, out var view)) return;
        var (x, y, inside) = Map(e, view, remote);
        if (!inside && _buttonsDown.Count == 0) return;   // hovering in the bars: nothing to do
        s.SendInput(new InputEvent(InputKind.MouseMove, x, y, 0, 0, false));
    }

    private void OnViewMouseDown(object sender, MouseButtonEventArgs e)
    {
        ViewArea.Focus();
        if (ButtonIndex(e.ChangedButton) is not { } button) return;
        if (!TryControl(out var s, out var remote, out var view)) return;
        var (x, y, inside) = Map(e, view, remote);
        if (!inside) return;   // a click in a letterbox bar is not a click on the remote screen edge
        ViewArea.CaptureMouse();
        _buttonsDown.Add(button);
        s.SendInput(new InputEvent(InputKind.MouseButton, x, y, button, 0, true));
        e.Handled = true;
    }

    private void OnViewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (ButtonIndex(e.ChangedButton) is not { } button) return;
        bool wasDown = _buttonsDown.Remove(button);
        if (_buttonsDown.Count == 0) ViewArea.ReleaseMouseCapture();
        if (!wasDown || !TryControl(out var s, out var remote, out var view)) return;
        var (x, y, _) = Map(e, view, remote);
        s.SendInput(new InputEvent(InputKind.MouseButton, x, y, button, 0, false));
        e.Handled = true;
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
        if (down) _keysDown.Add(vk);
        else if (!_keysDown.Remove(vk)) { e.Handled = true; return; }   // never send an up without a down
        s.SendInput(new InputEvent(InputKind.Key, 0, 0, 0, vk, down));
        e.Handled = true;   // keep Tab, arrows, Alt in the remote session
    }

    /// <summary>Leaving the view releases what is still held remotely, so no key or button stays stuck.</summary>
    private void OnViewLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (TryControl(out var s, out _, out _))
            foreach (int vk in _keysDown) s.SendInput(new InputEvent(InputKind.Key, 0, 0, 0, vk, false));
        _keysDown.Clear();
    }

    private static int? ButtonIndex(MouseButton b) => b switch
    {
        MouseButton.Left => 0,
        MouseButton.Right => 1,
        MouseButton.Middle => 2,
        _ => null,
    };
}
