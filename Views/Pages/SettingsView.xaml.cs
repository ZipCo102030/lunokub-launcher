using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Microsoft.Win32;

namespace Lunokub;

public partial class SettingsView : UserControl
{
    private sealed record ThemeOption(LauncherTheme Value, string Label);
    private readonly FrameworkElement[] sections;
    private Action<LauncherSettings>? save;
    private Action? showJournal;
    private string? wallpaperPath;
    private LauncherTheme SelectedTheme => (ThemePicker.SelectedItem as ThemeOption)?.Value ?? LauncherTheme.Dark;
    internal CharacterView AccountEditor => AccountsSection;

    public SettingsView()
    {
        InitializeComponent();
        sections = [GeneralSection, AppearanceSection, MinecraftSection, JavaSection,
            AccountsSection, LanguageSection, ServicesSection, ToolsSection, ProxySection];
        ProxyPicker.ItemsSource = new[] { "Как в Windows", "Без прокси", "HTTP", "SOCKS5" };
        ThemePicker.ItemsSource = Enum.GetValues<LauncherTheme>().Select(theme => new ThemeOption(theme, LauncherAppearance.ThemeName(theme))).ToArray();
        LanguagePicker.ItemsSource = LauncherLanguage.Options;
        AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler(ClearSaveStatus));
        AddHandler(ToggleButton.CheckedEvent, new RoutedEventHandler(ClearSaveStatus));
        AddHandler(ToggleButton.UncheckedEvent, new RoutedEventHandler(ClearSaveStatus));
    }

    internal void Initialize(LauncherSettings settings, string? warning, Action<LauncherSettings> saveSettings,
        Action openJournal)
    {
        save = saveSettings;
        showJournal = openJournal;
        ProfilesFolder.Text = settings.ProfilesFolder;
        RememberProfile.IsChecked = settings.RememberProfile;
        ShowPanorama.IsChecked = settings.ShowPanorama;
        CompactPanorama.IsChecked = settings.CompactPanorama;
        wallpaperPath = settings.WallpaperPath;
        ShowWallpaper.IsChecked = settings.ShowWallpaper;
        EnableMeteors.IsChecked = settings.EnableMeteors;
        ThemePicker.SelectedIndex = (int)settings.Theme;
        RefreshWallpaperPreview();
        EnableAnimations.IsChecked = settings.EnableAnimations;
        Fullscreen.IsChecked = settings.Fullscreen;
        GameWidth.Text = settings.GameWidth.ToString(CultureInfo.InvariantCulture);
        GameHeight.Text = settings.GameHeight.ToString(CultureInfo.InvariantCulture);
        MinimizeOnLaunch.IsChecked = settings.MinimizeOnLaunch;
        RestoreAfterGame.IsChecked = settings.RestoreAfterGame;
        ShowJournalOnCrash.IsChecked = settings.ShowJournalOnCrash;
        AutomaticJava.IsChecked = settings.AutomaticJava;
        JavaPath.Text = settings.JavaPath;
        MaxMemory.Text = settings.MaxMemoryMiB.ToString(CultureInfo.InvariantCulture);
        UseSystemFormats.IsChecked = settings.UseSystemFormats;
        LanguagePicker.SelectedItem = LauncherLanguage.Options.First(option => option.Code == settings.Language);
        MetadataUrl.Text = settings.MetadataUrl;
        ResourcesUrl.Text = settings.ResourcesUrl;
        ProxyHost.Text = settings.ProxyHost;
        ProxyPort.Text = settings.ProxyPort.ToString(CultureInfo.InvariantCulture);
        ProxyPicker.SelectedIndex = (int)settings.Proxy;
        if (warning is not null)
            SetFeedback(SaveStatus, warning, success: false);
    }

    private void SelectSection(object sender, RoutedEventArgs e)
    {
        int selected = int.Parse((string)((RadioButton)sender).Tag, CultureInfo.InvariantCulture);
        SelectSection(selected);
    }

    internal void ShowAccounts()
    {
        AccountsTab.IsChecked = true;
        SelectSection(4);
    }

    internal void ShowJava()
    {
        JavaTab.IsChecked = true;
        SelectSection(3);
    }

    private void SelectSection(int selected)
    {
        bool accounts = sections[selected] == AccountsSection;
        for (int index = 0; index < sections.Length; index++)
            sections[index].Visibility = index == selected ? Visibility.Visible : Visibility.Collapsed;
        SectionScroll.Visibility = SettingsFooter.Visibility = accounts ? Visibility.Collapsed : Visibility.Visible;
        SectionScroll.ScrollToTop();
        LauncherAppearance.Enter(accounts ? AccountsSection : SectionScroll, 115);
    }

    private void ClearSaveStatus(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is TextBox or CheckBox)
            SaveStatus.Text = "";

        if (e.OriginalSource == JavaPath || e.OriginalSource == AutomaticJava)
            JavaResult.Text = "";
    }

    private void BrowseProfilesFolder(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = "Папка профилей Lunokub" };
        if (Directory.Exists(ProfilesFolder.Text))
            picker.InitialDirectory = ProfilesFolder.Text;
        if (picker.ShowDialog(Window.GetWindow(this)) == true)
            ProfilesFolder.Text = picker.FolderName;
    }

    private void WallpaperThemeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (WallpaperPreview is not null)
            RefreshWallpaperPreview();
    }

    private void ChooseWallpaper(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog
        {
            Title = "Выберите обои Lunokub",
            Filter = "Изображения (*.png, *.jpg, *.jpeg, *.bmp)|*.png;*.jpg;*.jpeg;*.bmp",
            CheckFileExists = true
        };
        if (picker.ShowDialog(Window.GetWindow(this)) != true)
            return;
        try
        {
            var preview = LauncherWallpaper.LoadLocal(picker.FileName);
            wallpaperPath = picker.FileName;
            WallpaperPreview.ImageSource = preview;
            WallpaperCaption.Text = Path.GetFileName(wallpaperPath);
            ResetWallpaperButton.IsEnabled = true;
        }
        catch (Exception error) when (LauncherWallpaper.IsImageError(error))
        {
            SetFeedback(SaveStatus, "Не удалось открыть выбранное изображение. " + error.Message, success: false);
        }
    }

    private void ResetWallpaper(object sender, RoutedEventArgs e)
    {
        wallpaperPath = null;
        RefreshWallpaperPreview();
    }

    private void RefreshWallpaperPreview()
    {
        ResetWallpaperButton.IsEnabled = wallpaperPath is not null;
        if (wallpaperPath is string path)
        {
            try
            {
                WallpaperPreview.ImageSource = LauncherWallpaper.LoadLocal(path);
                WallpaperCaption.Text = Path.GetFileName(path);
                return;
            }
            catch (Exception error) when (LauncherWallpaper.IsImageError(error))
            {
                WallpaperPreview.ImageSource = LauncherWallpaper.LoadTheme(SelectedTheme);
                WallpaperCaption.Text = "Картинка недоступна · показан фон темы";
                return;
            }
        }
        WallpaperPreview.ImageSource = LauncherWallpaper.LoadTheme(SelectedTheme);
        WallpaperCaption.Text = LauncherAppearance.ThemeName(SelectedTheme);
    }

    private void OpenProfilesFolder(object sender, RoutedEventArgs e)
    {
        string path = ProfilesFolder.Text.Trim();
        if (!Path.IsPathFullyQualified(path) || !Directory.Exists(path))
        {
            SetFeedback(SaveStatus, "Выберите существующую папку, чтобы открыть её.", success: false);
            return;
        }

        OpenFolder(path);
    }

    private void BrowseJava(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog
        {
            Title = "Выберите исполняемый файл Java",
            Filter = "Java (java.exe, javaw.exe)|java.exe;javaw.exe",
            CheckFileExists = true
        };
        if (picker.ShowDialog(Window.GetWindow(this)) == true)
            JavaPath.Text = picker.FileName;
    }

    private async void CheckJava(object sender, RoutedEventArgs e)
    {
        bool automatic = AutomaticJava.IsChecked == true;
        string manualPath = JavaPath.Text.Trim();
        string? executable = automatic ? JavaRuntime.Find() : manualPath;
        if (executable is null)
        {
            SetFeedback(JavaResult, "Java не найдена. Укажите файл вручную.", success: false);
            return;
        }

        JavaCheckButton.IsEnabled = false;
        SetFeedback(JavaResult, "Проверяем Java…", success: true);
        try
        {
            var result = await JavaRuntime.CheckAsync(executable);
            if (automatic == (AutomaticJava.IsChecked == true) && manualPath == JavaPath.Text.Trim())
                SetFeedback(JavaResult, result.Message, result.Success);
        }
        finally
        {
            JavaCheckButton.IsEnabled = true;
        }
    }

    private void ResetSources(object sender, RoutedEventArgs e)
    {
        MetadataUrl.Clear();
        ResourcesUrl.Clear();
        SetFeedback(SaveStatus, "Выбраны стандартные источники. Нажмите «Сохранить».", success: true);
    }

    private void OpenLauncherJournal(object sender, RoutedEventArgs e) => showJournal?.Invoke();

    private void OpenLauncherFolder(object sender, RoutedEventArgs e) => OpenFolder(AppContext.BaseDirectory);

    private void OpenFolder(string path)
    {
        try
        {
            using var folder = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception error) when (error is Win32Exception or IOException)
        {
            SetFeedback(SaveStatus, $"Не удалось открыть папку. {error.Message}", success: false);
        }
    }

    private void ProxySelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ProxyAddress.IsEnabled = (ProxyMode)ProxyPicker.SelectedIndex is ProxyMode.Http or ProxyMode.Socks5;
        SaveStatus.Text = "";
    }

    private void SaveSettings(object sender, RoutedEventArgs e)
    {
        string folder = ProfilesFolder.Text.Trim();
        string java = JavaPath.Text.Trim();
        bool automatic = AutomaticJava.IsChecked == true;

        try
        {
            if (!Path.IsPathFullyQualified(folder))
                throw new FormatException("Общие · укажите полный путь к папке профилей.");

            folder = Path.GetFullPath(folder);
            if (File.Exists(folder))
                throw new FormatException("Общие · путь к профилям указывает на файл. Выберите папку.");

            int width = ReadInteger(GameWidth.Text, 320, 16384, "Minecraft · ширина окна");
            int height = ReadInteger(GameHeight.Text, 240, 16384, "Minecraft · высота окна");
            int memory = ReadInteger(MaxMemory.Text, 512, 262144, "Java · максимальная память");
            if (!automatic && (!JavaRuntime.IsJavaPath(java) || !File.Exists(java)))
                throw new FormatException("Java · выберите существующий файл java.exe или javaw.exe.");

            string metadata = ReadSource(MetadataUrl.Text, "сервер метаданных");
            string resources = ReadSource(ResourcesUrl.Text, "сервер ресурсов");
            var proxyMode = (ProxyMode)ProxyPicker.SelectedIndex;
            string proxyHost = ProxyHost.Text.Trim();
            bool manualProxy = proxyMode is ProxyMode.Http or ProxyMode.Socks5;
            if (manualProxy && Uri.CheckHostName(proxyHost) == UriHostNameType.Unknown)
                throw new FormatException("Прокси-сервер · введите имя хоста или IP-адрес без порта.");
            int proxyPort = manualProxy
                ? ReadInteger(ProxyPort.Text, 1, 65535, "Прокси-сервер · порт")
                : int.TryParse(ProxyPort.Text, out int port) && port is >= 1 and <= 65535 ? port : 8080;

            save?.Invoke(new LauncherSettings
            {
                ProfilesFolder = folder,
                RememberProfile = RememberProfile.IsChecked == true,
                ShowPanorama = ShowPanorama.IsChecked == true,
                CompactPanorama = CompactPanorama.IsChecked == true,
                Theme = SelectedTheme,
                ShowWallpaper = ShowWallpaper.IsChecked == true,
                WallpaperPath = wallpaperPath,
                EnableMeteors = EnableMeteors.IsChecked == true,
                EnableAnimations = EnableAnimations.IsChecked == true,
                Fullscreen = Fullscreen.IsChecked == true,
                GameWidth = width,
                GameHeight = height,
                MinimizeOnLaunch = MinimizeOnLaunch.IsChecked == true,
                RestoreAfterGame = RestoreAfterGame.IsChecked == true,
                ShowJournalOnCrash = ShowJournalOnCrash.IsChecked == true,
                AutomaticJava = automatic,
                JavaPath = java,
                MaxMemoryMiB = memory,
                UseSystemFormats = UseSystemFormats.IsChecked == true,
                Language = (LanguagePicker.SelectedItem as LanguageOption)?.Code ?? "ru",
                MetadataUrl = metadata,
                ResourcesUrl = resources,
                Proxy = proxyMode,
                ProxyHost = proxyHost,
                ProxyPort = proxyPort
            });
            SaveStatus.Text = "";
            string selectedLanguage = (LanguagePicker.SelectedItem as LanguageOption)?.Code ?? "ru";
            SavedNotice.Show(LauncherLanguage.Text(selectedLanguage == LauncherLanguage.Current
                ? "Настройки сохранены" : "Язык изменится после перезапуска Lunokub."));
        }
        catch (FormatException error)
        {
            SetFeedback(SaveStatus, error.Message, success: false);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException)
        {
            SetFeedback(SaveStatus, "Общие · путь к папке профилей указан неверно.", success: false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            SetFeedback(SaveStatus, $"Не удалось сохранить настройки. {error.Message}", success: false);
        }
    }

    private static string ReadSource(string value, string name)
    {
        string url = value.Trim();
        if (url.Length == 0)
            return url;

        if (!Uri.TryCreate(url, UriKind.Absolute, out var address) || address.Scheme is not ("http" or "https") ||
            string.IsNullOrEmpty(address.Host) || address.UserInfo.Length != 0)
            throw new FormatException($"Службы · {name} должен быть адресом HTTP или HTTPS без логина и пароля.");

        return url;
    }

    private static int ReadInteger(string text, int min, int max, string field)
    {
        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) || value < min || value > max)
            throw new FormatException($"{field} — введите целое число от {min} до {max}.");
        return value;
    }

    private static void SetFeedback(TextBlock target, string message, bool success)
    {
        target.SetResourceReference(TextBlock.ForegroundProperty, success ? "Mint" : "Warning");
        target.Text = message;
        if (target.Name == "JavaResult")
            target.Margin = new Thickness(0, 9, 0, 0);
        (UIElementAutomationPeer.FromElement(target) ?? UIElementAutomationPeer.CreatePeerForElement(target))
            ?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
}
