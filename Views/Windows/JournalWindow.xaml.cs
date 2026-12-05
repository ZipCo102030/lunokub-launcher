using System.Windows;

namespace Lunokub;

public partial class JournalWindow : Window
{
    public JournalWindow(string entries)
    {
        InitializeComponent();
        Journal.Text = entries;
        Journal.ScrollToEnd();
    }
}
