using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;

namespace Lunokub;

public partial class CharacterView : UserControl
{
    private sealed record Draft(PlayerAppearance Appearance, bool Dirty = false);

    private readonly Dictionary<string, Draft> drafts = new(StringComparer.OrdinalIgnoreCase);
    private CharacterStore? store;
    private Action<string[], string?>? savePlayers;
    private string[] players = [];
    private string? activePlayer;
    private bool updatingPickers;
    private Point? dragStart;

    internal bool HasUnsavedAppearance => drafts.Values.Any(draft => draft.Dirty);
    internal Func<Window, (string Message, bool Success)?>? SetupAppearance { get; set; }

    public CharacterView()
    {
        InitializeComponent();
        ModelPicker.ItemsSource = new[] { "Обычные руки", "Тонкие руки" };
    }

    internal void Initialize(CharacterStore characterStore, string[] knownPlayers, string? defaultPlayer,
        Action<string[], string?> persistPlayers)
    {
        store = characterStore;
        savePlayers = persistPlayers;
        players = knownPlayers;
        SetPlayerList(defaultPlayer);
    }

    private void ResizeAccountEditor(object sender, SizeChangedEventArgs e)
    {
        bool narrow = e.NewSize.Width < 550;
        PreviewColumn.Width = new GridLength(narrow ? 0 : 220);
        PanelGap.Width = new GridLength(narrow ? 0 : 16);
        Grid.SetRow(PreviewCard, narrow ? 1 : 0);
        Grid.SetColumn(PreviewCard, narrow ? 2 : 0);
    }

    private void SetPlayerList(string? selected)
    {
        updatingPickers = true;
        PlayerPicker.ItemsSource = players;
        PlayerPicker.SelectedItem = selected;
        updatingPickers = false;
        ActivatePlayer(selected);
    }

    private void ChangePlayer(object sender, SelectionChangedEventArgs e)
    {
        if (updatingPickers || PlayerPicker.SelectedItem is not string selected || selected == activePlayer)
            return;

        if (PersistPlayers(players, selected))
        {
            ActivatePlayer(selected);
            return;
        }

        updatingPickers = true;
        PlayerPicker.SelectedItem = activePlayer;
        updatingPickers = false;
    }

    private void ActivatePlayer(string? selected)
    {
        activePlayer = selected;
        Feedback.Text = "";
        if (selected is not null && !drafts.ContainsKey(selected))
        {
            try
            {
                drafts.Add(selected, new Draft(store!.Load(selected)));
            }
            catch (Exception error) when (IsFileError(error))
            {
                drafts.Add(selected, new Draft(new PlayerAppearance()));
                SetFeedback($"Не удалось прочитать внешний вид {selected}. Можно выбрать новые файлы.", false);
            }
        }
        UpdatePreview();
        if (selected is not null && drafts[selected].Dirty)
            SetFeedback($"У {selected} есть несохранённые изменения.", false);
    }

    private void AddPlayer(object sender, RoutedEventArgs e) => AddLocalPlayer();

    private void AddPlayerWithEnter(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;
        e.Handled = true;
        AddLocalPlayer();
    }

    private void AddLocalPlayer()
    {
        string nickname = NewPlayer.Text.Trim();
        if (!LauncherSettings.IsPlayerName(nickname))
        {
            SetFeedback("Введите ник из 3–16 латинских букв, цифр или знаков подчёркивания.", false);
            NewPlayer.Focus();
            return;
        }
        if (players.Contains(nickname, StringComparer.OrdinalIgnoreCase))
        {
            SetFeedback("Такой ник уже есть. Выберите его в списке.", false);
            return;
        }

        string[] updated = [.. players, nickname];
        if (!PersistPlayers(updated, nickname))
            return;

        players = updated;
        NewPlayer.Clear();
        SetPlayerList(nickname);
    }

    private void RemovePlayer(object sender, RoutedEventArgs e)
    {
        if (activePlayer is null)
            return;

        string removed = activePlayer;
        string[] updated = players.Where(nickname => nickname != removed).ToArray();
        string? selected = updated.FirstOrDefault();
        if (!PersistPlayers(updated, selected))
            return;

        players = updated;
        SetPlayerList(selected);
        SetFeedback($"Ник {removed} убран из списка. Сохранённый внешний вид можно вернуть, добавив тот же ник.", true);
    }

    private bool PersistPlayers(string[] updated, string? selection)
    {
        try
        {
            savePlayers?.Invoke(updated, selection);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            SetFeedback("Не удалось сохранить список локальных игроков.", false);
            return false;
        }
    }

    private void ChangeModel(object sender, SelectionChangedEventArgs e)
    {
        if (updatingPickers || activePlayer is null || ModelPicker.SelectedIndex < 0)
            return;
        UpdateDraft(drafts[activePlayer].Appearance with { Slim = ModelPicker.SelectedIndex == 1 });
    }

    private void ImportSkin(object sender, RoutedEventArgs e) => ChooseFile(TextureKind.Skin);

    private void ImportCape(object sender, RoutedEventArgs e) => ChooseFile(TextureKind.Cape);

    private void ChooseFile(TextureKind kind)
    {
        if (activePlayer is null)
            return;

        var picker = new OpenFileDialog
        {
            Title = kind == TextureKind.Skin ? "Выберите скин (PNG 64×64 или 64×32)" : "Выберите плащ (PNG 64×32, 128×64 или 256×128)",
            Filter = "Изображения PNG (*.png)|*.png",
            CheckFileExists = true
        };
        if (picker.ShowDialog(Window.GetWindow(this)) == true)
            ImportTexture(kind, picker.FileName);
    }

    private void ImportTexture(TextureKind kind, string path)
    {
        if (activePlayer is null)
            return;

        try
        {
            byte[] png = CharacterStore.Import(kind, path);
            PlayerAppearance appearance = drafts[activePlayer].Appearance;
            UpdateDraft(kind == TextureKind.Skin ? appearance with { Skin = png } : appearance with { Cape = png });
        }
        catch (InvalidDataException error)
        {
            SetFeedback(error.Message, false);
        }
        catch (Exception error) when (IsFileError(error))
        {
            SetFeedback("Не удалось открыть PNG. Проверьте файл и повторите.", false);
        }
    }

    private void ClearSkin(object sender, RoutedEventArgs e)
    {
        if (activePlayer is not null)
            UpdateDraft(drafts[activePlayer].Appearance with { Skin = null });
    }

    private void ClearCape(object sender, RoutedEventArgs e)
    {
        if (activePlayer is not null)
            UpdateDraft(drafts[activePlayer].Appearance with { Cape = null });
    }

    private void UpdateDraft(PlayerAppearance appearance)
    {
        if (activePlayer is null || appearance == drafts[activePlayer].Appearance)
            return;

        drafts[activePlayer] = new Draft(appearance, Dirty: true);
        UpdatePreview();
        SetFeedback($"Внешний вид {activePlayer} изменён. Нажмите «Сохранить».", false);
    }

    private void SaveAppearance(object sender, RoutedEventArgs e)
    {
        if (store is null || activePlayer is null || !drafts[activePlayer].Dirty)
            return;
        Draft draft = drafts[activePlayer];
        try
        {
            store.Save(activePlayer, draft.Appearance);
            drafts[activePlayer] = draft with { Dirty = false };
            SaveAppearanceButton.IsEnabled = false;
            Feedback.Text = "";
            SavedNotice.Show("Внешний вид сохранён");
        }
        catch (Exception error) when (IsFileError(error))
        {
            SetFeedback("Не удалось сохранить внешний вид. Изменения остались в открытом окне.", false);
        }
    }

    private void ConnectAppearance(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is Window owner && SetupAppearance?.Invoke(owner) is { } result)
            SetFeedback(LauncherLanguage.Text(result.Message), result.Success);
    }

    private void UpdatePreview()
    {
        Draft? draft = activePlayer is null ? null : drafts[activePlayer];
        PlayerAppearance appearance = draft?.Appearance ?? new PlayerAppearance();
        updatingPickers = true;
        ModelPicker.SelectedIndex = appearance.Slim ? 1 : 0;
        updatingPickers = false;
        AppearancePanel.IsEnabled = RemovePlayerButton.IsEnabled = draft is not null;
        ClearSkinButton.IsEnabled = appearance.Skin is not null;
        ClearCapeButton.IsEnabled = appearance.Cape is not null;
        SaveAppearanceButton.IsEnabled = draft?.Dirty == true;
        AppearanceOwner.Text = activePlayer is null ? "Добавьте локальный ник, чтобы сохранить внешний вид."
            : $"{activePlayer} · скин {(appearance.Skin is null ? "по умолчанию" : "из PNG")} · {(appearance.Cape is null ? "без плаща" : "с плащом")}";
        Avatar.Content = AvatarModel.Create(appearance, out bool legacySkin);
        LegacySkinHint.Visibility = legacySkin && appearance.Slim ? Visibility.Visible : Visibility.Collapsed;
    }

    private void StartDrag(object sender, MouseButtonEventArgs e)
    {
        AvatarStage.Focus();
        if (!AvatarStage.CaptureMouse())
            return;
        dragStart = e.GetPosition(AvatarStage);
        e.Handled = true;
    }

    private void EndDrag(object sender, MouseButtonEventArgs e) => AvatarStage.ReleaseMouseCapture();

    private void LostDrag(object sender, MouseEventArgs e) => dragStart = null;

    private void RotateWithMouse(object sender, MouseEventArgs e)
    {
        if (dragStart is not Point previous || e.LeftButton != MouseButtonState.Pressed)
            return;
        Point current = e.GetPosition(AvatarStage);
        Rotate((current.X - previous.X) * 0.9, (current.Y - previous.Y) * 0.65);
        dragStart = current;
    }

    private void RotateWithKeyboard(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Left: Rotate(-15, 0); break;
            case Key.Right: Rotate(15, 0); break;
            case Key.Up: Rotate(0, -10); break;
            case Key.Down: Rotate(0, 10); break;
            case Key.Home: SetAngle(-27, 12); break;
            default: return;
        }
        e.Handled = true;
    }

    private void RotateLeft(object sender, RoutedEventArgs e) => Rotate(-30, 0);

    private void RotateRight(object sender, RoutedEventArgs e) => Rotate(30, 0);

    private void ViewBack(object sender, RoutedEventArgs e)
    {
        if (Math.Abs(Yaw.Angle) >= 160)
            SetAngle(-27, 12);
        else
            SetAngle(180, 8);
    }

    private void Rotate(double yaw, double pitch) => SetAngle(Yaw.Angle + yaw, Pitch.Angle + pitch);

    private void SetAngle(double yaw, double pitch)
    {
        Yaw.Angle = Math.IEEERemainder(yaw, 360);
        Pitch.Angle = Math.Clamp(pitch, -45, 50);
        BackViewButton.Content = Math.Abs(Yaw.Angle) >= 160 ? "Лицо" : "Спина";
        System.Windows.Automation.AutomationProperties.SetName(BackViewButton,
            Math.Abs(Yaw.Angle) >= 160 ? "Посмотреть спереди" : "Посмотреть со спины");
    }

    private void OpenMinecraftProfile(object sender, RoutedEventArgs e)
    {
        try
        {
            using var browser = Process.Start(new ProcessStartInfo("https://www.minecraft.net/en-us/msaprofile/mygames/editskin")
            {
                UseShellExecute = true
            });
        }
        catch (Win32Exception error)
        {
            SetFeedback($"Не удалось открыть браузер. {error.Message}", false);
        }
    }

    private void SetFeedback(string message, bool success)
    {
        Feedback.SetResourceReference(TextBlock.ForegroundProperty, success ? "Mint" : "Warning");
        Feedback.Text = message;
        (UIElementAutomationPeer.FromElement(Feedback) ?? UIElementAutomationPeer.CreatePeerForElement(Feedback))
            ?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private static bool IsFileError(Exception error) =>
        error is IOException or UnauthorizedAccessException or FormatException or NotSupportedException or
            InvalidDataException or JsonException;
}
