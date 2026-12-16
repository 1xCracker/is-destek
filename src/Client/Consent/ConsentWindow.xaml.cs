using System.Windows;
using Client.Session;

namespace Client.Consent;

/// <summary>
/// Asks the customer what to allow. View and control are separate toggles, both off; control can
/// only be ticked after view. Closing the window any way other than "Allow" yields
/// <see cref="ConsentDecision.None"/>.
/// </summary>
public partial class ConsentWindow : Window
{
    private bool _confirmed;

    public ConsentWindow()
    {
        InitializeComponent();
        Title = Strings.ConsentTitle;
        PromptText.Text = Strings.ConsentPrompt;
        ViewText.Text = Strings.ConsentShareScreen;
        ControlText.Text = Strings.ConsentAllowControl;
        AllowButton.Content = Strings.ConsentAllow;
        DenyButton.Content = Strings.ConsentDeny;
        Loaded += (_, _) => DenyButton.Focus();
    }

    /// <summary>The customer's answer; valid after the window has closed.</summary>
    public ConsentDecision Decision =>
        ConsentDecision.FromUser(ViewToggle.IsChecked == true, ControlToggle.IsChecked == true, _confirmed);

    private void OnToggleChanged(object sender, RoutedEventArgs e)
    {
        bool view = ViewToggle.IsChecked == true;
        if (!view) ControlToggle.IsChecked = false;
        ControlToggle.IsEnabled = view;
        AllowButton.IsEnabled = view;
    }

    private void OnAllow(object sender, RoutedEventArgs e)
    {
        _confirmed = true;
        Close();
    }

    private void OnDeny(object sender, RoutedEventArgs e)
    {
        _confirmed = false;
        Close();
    }
}
