using System;
using System.ComponentModel;
using System.Windows;

namespace Lunokub;

public partial class SettingsWindow : Window
{
    internal SettingsWindow(LauncherSettings settings, string? warning, Action<LauncherSettings> saveSettings,
        Action<string[], string?> savePlayers, CharacterStore store, Action<Window> openJournal,
        Func<Window, (string Message, bool Success)?> setupAppearance, bool accounts)
    {
        InitializeComponent();
        SettingsPage.Initialize(settings, warning, saveSettings, () => openJournal(this));
        SettingsPage.AccountEditor.Initialize(store, settings.LocalPlayers, settings.DefaultPlayer, savePlayers);
        SettingsPage.AccountEditor.SetupAppearance = setupAppearance;
        if (accounts)
            SettingsPage.ShowAccounts();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (SettingsPage.AccountEditor.HasUnsavedAppearance &&
            !LauncherDialog.Confirm(this, "Несохранённые изменения",
                "Есть несохранённые скины или плащи. Закрыть параметры без сохранения?", "Закрыть без сохранения"))
            e.Cancel = true;
        base.OnClosing(e);
    }

    internal void ShowJava() => SettingsPage.ShowJava();
}
