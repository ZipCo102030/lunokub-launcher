using System;
using System.Windows;

namespace Lunokub;

public partial class App : Application
{
    public App()
    {
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler(WindowLoaded));
    }

    private static void WindowLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is Window window && ReferenceEquals(sender, e.OriginalSource))
        {
            LauncherAppearance.ApplyCaption(window);
            if (window is not global::Lunokub.MainWindow && window.Content is FrameworkElement content)
                LauncherAppearance.Enter(content, 125);
        }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var window = new MainWindow();
        MainWindow = window;
        if (e.Args.Length == 2 && e.Args[0] == "--profile" && Guid.TryParseExact(e.Args[1], "N", out Guid profile))
            window.Loaded += async (_, _) => await window.OpenShortcutAsync(profile);
        else
            window.PrepareStartupSplash();
        window.Show();
    }
}
