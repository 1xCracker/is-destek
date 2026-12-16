using System.Windows;

namespace Client;

/// <summary>
/// Starts the customer main screen. Relay address: <c>--relay &lt;url&gt;</c>, else the
/// <c>REMOTE_SUPPORT_RELAY</c> environment variable, else the local development relay.
/// ClientSession accepts only wss:// (ws:// for loopback); anything else ends as a failed attempt on screen.
/// On exit (window closed, app shutdown, Windows logoff) every session is disconnected (Ruling J).
/// </summary>
public partial class App : Application
{
    private const string DefaultRelay = "ws://localhost:5113/ws";
    private const string RelayEnvVar = "REMOTE_SUPPORT_RELAY";

    private MainWindow? _main;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        _main = new MainWindow(ResolveRelayUrl(e.Args));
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
        base.OnExit(e);
    }

    internal static Uri ResolveRelayUrl(string[] args)
    {
        string? value = null;
        for (int i = 0; i < args.Length - 1; i++)
            if (string.Equals(args[i], "--relay", StringComparison.OrdinalIgnoreCase)) value = args[i + 1];
        value ??= Environment.GetEnvironmentVariable(RelayEnvVar);
        if (string.IsNullOrWhiteSpace(value) || !Uri.TryCreate(value, UriKind.Absolute, out var uri))
            uri = new Uri(DefaultRelay);
        return uri;
    }
}
