using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace Lunokub;

public partial class App : Application
{
    public App()
    {
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler(WindowLoaded));
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, error) =>
            CrashLog.Write(error.ExceptionObject as Exception ?? new Exception(error.ExceptionObject?.ToString()),
                "AppDomain.UnhandledException");
        TaskScheduler.UnobservedTaskException += (_, error) =>
        {
            CrashLog.Write(error.Exception, "UnobservedTaskException");
            error.SetObserved();
        };
    }

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        CrashLog.Write(e.Exception, "DispatcherUnhandledException");
        if (!IsRecoverable(e.Exception))
            return; // Let the process terminate instead of running in a corrupted state.
        e.Handled = true;
        try
        {
            const string message = "Произошла непредвиденная ошибка. Приложение продолжит работу, подробности сохранены в журнале.";
            if (Current.MainWindow is Window owner)
                LauncherDialog.Inform(owner, "Ошибка Lunokub", message);
            else
                MessageBox.Show(message, "Ошибка Lunokub", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch
        {
            // A broken UI must not turn error reporting into a second crash.
        }
    }

    private static bool IsRecoverable(Exception error)
    {
        for (Exception? current = error; current is not null; current = current.InnerException)
            if (current is OutOfMemoryException or AccessViolationException or StackOverflowException
                or InsufficientExecutionStackException)
                return false;
        return true;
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
