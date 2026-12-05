using System.Windows;
using System.Windows.Automation;

namespace Lunokub;

public partial class LauncherDialog : Window
{
    private LauncherDialog(Window owner, string title, string message, string accept, bool confirm)
    {
        InitializeComponent();
        Owner = owner;
        Heading.Text = LauncherLanguage.Text(title);
        AutomationProperties.SetName(this, Heading.Text);
        Body.Text = LauncherLanguage.Text(message);
        Accept.Content = LauncherLanguage.Text(accept);
        Cancel.Visibility = confirm ? Visibility.Visible : Visibility.Collapsed;
        Cancel.IsDefault = confirm;
        Accept.IsDefault = !confirm;
        Loaded += (_, _) => (confirm ? Cancel : Accept).Focus();
    }

    internal static bool Confirm(Window owner, string title, string message, string accept) =>
        new LauncherDialog(owner, title, message, accept, confirm: true).ShowDialog() == true;

    internal static void Inform(Window owner, string title, string message) =>
        new LauncherDialog(owner, title, message, "Закрыть", confirm: false).ShowDialog();

    private void ConfirmChoice(object sender, RoutedEventArgs e) => DialogResult = true;
}
