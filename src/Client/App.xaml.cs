using System.Windows;
using Shared.Transport;
using Client.Input;
using Client.Session;

namespace Client;

/// <summary>
/// Starts the customer main screen with the relay address from <see cref="RelayAddress"/>
/// (<c>--relay &lt;url&gt;</c>, else <c>REMOTE_SUPPORT_RELAY</c>, else the local development relay).
/// A malformed address is shown as an error and nothing connects.
/// On exit (window closed, app shutdown, Windows logoff) every session is disconnected (Ruling J).
/// </summary>
public partial class App : Application
{
    private MainWindow? _main;
    private LocalInputHook? _localInput;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        // The customer's own mouse/keyboard pauses remote control (1 s after their last input). If the hooks cannot
        // be installed, remote control still works; only the local-priority pause is missing.
        _localInput = new LocalInputHook(LocalInputPriority.Shared);
        _localInput.Start();
        _main = new MainWindow(RelayAddress.FromEnvironment(e.Args));
        MainWindow = _main;
        _main.Show();
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        _main?.ShutdownSessions();
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _main?.ShutdownSessions();   // idempotent; covers Shutdown() paths that skip Closing
        _localInput?.Dispose();
        base.OnExit(e);
    }
}
