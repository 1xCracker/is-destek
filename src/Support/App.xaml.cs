using System.Windows;
using Shared.Transport;
using Support.Session;

namespace Support;

/// <summary>
/// Starts the supporter main screen with the relay address from <see cref="RelayAddress"/>
/// (<c>--relay &lt;url&gt;</c>, else <c>REMOTE_SUPPORT_RELAY</c>, else the local development relay).
/// A malformed address is shown as an error and nothing connects.
/// On exit (window closed, app shutdown, Windows logoff) the session is closed cleanly: Close is sent if the
/// channel is up, the transport is disposed and the viewer bitmap is released (R7).
/// </summary>
public partial class App : Application
{
    private MainWindow? _main;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        _main = new MainWindow(RelayAddress.FromEnvironment(e.Args));
        MainWindow = _main;
        _main.Show();
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        _main?.ShutdownSession();
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _main?.ShutdownSession();   // idempotent; covers Shutdown() paths that skip Closing
        base.OnExit(e);
    }
}
