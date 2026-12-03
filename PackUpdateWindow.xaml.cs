using System.Windows;

namespace Lunokub;

public partial class PackUpdateWindow : Window
{
    internal PackUpdateWindow(GameProfile profile, PackFile[] files)
    {
        InitializeComponent();
        PackName.Text = profile.Name;
        Releases.ItemsSource = files;
        Releases.SelectedIndex = 0;
    }

    internal PackFile? SelectedRelease => Releases.SelectedItem as PackFile;

    private void Install(object sender, RoutedEventArgs e)
    {
        if (SelectedRelease is not null)
            DialogResult = true;
    }
}
