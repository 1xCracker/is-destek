using System.ComponentModel;
using System.Windows;

namespace Client.Consent;

/// <summary>
/// Always-on-top strip across the top of the primary screen: "Remote access is active" and a
/// Disconnect button. It cannot be closed by the user while the session runs; only
/// <see cref="CloseForSessionEnd"/> (called when the session has ended) removes it.
/// </summary>
public partial class SessionBanner : Window
{
    private readonly Action _disconnect;
    private bool _sessionEnded;

    public SessionBanner(Action disconnect)
    {
        _disconnect = disconnect ?? throw new ArgumentNullException(nameof(disconnect));
        InitializeComponent();
        Title = Strings.AccessOn;
        AccessText.Text = Strings.AccessOn;
        DisconnectButton.Content = Strings.Disconnect;
        Left = SystemParameters.WorkArea.Left;
        Top = SystemParameters.WorkArea.Top;
        Width = SystemParameters.WorkArea.Width;
    }

    public void CloseForSessionEnd()
    {
        _sessionEnded = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // Alt+F4 must not hide the indicator while access is live; treat it as Disconnect instead.
        if (!_sessionEnded)
        {
            e.Cancel = true;
            _disconnect();
        }
        base.OnClosing(e);
    }

    protected override void OnStateChanged(EventArgs e)
    {
        // Task 8 Minor 4: the indicator must stay visible while access is live; undo any minimize
        // (taskbar, Win+Down, "show desktop").
        if (!_sessionEnded && WindowState != WindowState.Normal)
            Dispatcher.BeginInvoke(() => { if (!_sessionEnded) WindowState = WindowState.Normal; });
        base.OnStateChanged(e);
    }

    private void OnDisconnect(object sender, RoutedEventArgs e) => _disconnect();
}
