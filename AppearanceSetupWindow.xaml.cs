using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace Lunokub;

public partial class AppearanceSetupWindow : Window
{
    private sealed record Choice(GameProfile Profile)
    {
        public override string ToString() => $"{Profile.Name} · {Profile.Summary}";
    }

    private readonly Func<GameProfile, CancellationToken, Task<GameProfile>> connect;
    private CancellationTokenSource? activeInstall;
    private bool closeRequested;

    internal AppearanceSetupWindow(GameProfile[] profiles, GameProfile? selected, bool launching,
        Func<GameProfile, CancellationToken, Task<GameProfile>> connect)
    {
        this.connect = connect;
        InitializeComponent();
        Cancel.Content = LauncherLanguage.Text(launching ? "Играть без скина" : "Отмена");
        Install.Content = LauncherLanguage.Text(launching ? "Подключить и играть" : "Подключить");
        var choices = profiles.Select(profile => new Choice(profile)).ToArray();
        Profiles.ItemsSource = choices;
        Profiles.Visibility = launching ? Visibility.Collapsed : Visibility.Visible;
        Profiles.SelectedItem = choices.FirstOrDefault(choice => choice.Profile.Id == selected?.Id) ?? choices.FirstOrDefault();
        UpdateHint();
    }

    internal GameProfile? ConnectedProfile { get; private set; }

    internal static bool IsSetupError(Exception error) => error is IOException or UnauthorizedAccessException or InvalidDataException or
        HttpRequestException or JsonException or InvalidOperationException or FormatException or ArgumentException or
        KeyNotFoundException or TimeoutException or Win32Exception;

    private void ChangeProfile(object sender, SelectionChangedEventArgs e) => UpdateHint();

    private void UpdateHint()
    {
        if (Hint is null || Install is null)
            return;
        GameProfile? profile = (Profiles.SelectedItem as Choice)?.Profile;
        Install.IsEnabled = profile is not null;
        Hint.Text = profile is null ? LauncherLanguage.Text("Сначала установите версию Minecraft или сборку.") :
            string.Format(LauncherLanguage.Text(profile.Loader == ModLoader.Vanilla
                ? "Чтобы скин и плащ появились в «{0}», Lunokub подключит Fabric и CustomSkinLoader."
                : "Чтобы скин и плащ появились в «{0}», Lunokub проверит или подключит CustomSkinLoader."), profile.Name);
        Status.Visibility = Visibility.Collapsed;
    }

    private async void Connect(object sender, RoutedEventArgs e)
    {
        if (activeInstall is not null || Profiles.SelectedItem is not Choice choice)
            return;
        using var request = new CancellationTokenSource();
        activeInstall = request;
        Profiles.IsEnabled = Install.IsEnabled = false;
        Progress.Visibility = Status.Visibility = Visibility.Visible;
        Status.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        Status.Text = LauncherLanguage.Text("Готовим скин и плащ для Minecraft…");
        try
        {
            ConnectedProfile = await connect(choice.Profile, request.Token);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
        }
        catch (Exception error) when (IsSetupError(error) || error is OperationCanceledException)
        {
            Status.SetResourceReference(TextBlock.ForegroundProperty, "Warning");
            Status.Text = $"{LauncherLanguage.Text("Не удалось подключить внешность.")} {error.Message}";
        }
        finally
        {
            activeInstall = null;
            Profiles.IsEnabled = Install.IsEnabled = true;
            Progress.Visibility = Visibility.Collapsed;
        }
        if (ConnectedProfile is not null)
            DialogResult = true;
        else if (closeRequested)
            DialogResult = false;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (activeInstall is not null)
        {
            closeRequested = true;
            activeInstall.Cancel();
            e.Cancel = true;
        }
        base.OnClosing(e);
    }
}
