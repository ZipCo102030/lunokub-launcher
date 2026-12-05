using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Lunokub;

public partial class ProfileEditorWindow : Window
{
    private readonly ProfileLibrary library;
    private readonly ProfileFiles files;
    private readonly WorldBackups worldBackups;
    private readonly LauncherSettings defaults;
    private readonly FrameworkElement[] pages;
    private readonly Func<GameProfile, bool> canLaunch;
    private readonly bool canModifyFiles;
    private readonly ObservableCollection<ServerBookmark> servers;
    private readonly DispatcherTimer logTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private GameProfile profile;
    private bool ready;
    private bool dirty;
    private bool importing;
    private bool followingRead;
    private int logRequest;

    internal GameProfile? SavedProfile { get; private set; }
    internal QuickPlayTarget? PlayTarget { get; private set; }

    internal ProfileEditorWindow(ProfileLibrary library, GameProfile profile, LauncherSettings defaults,
        Func<GameProfile, bool> canLaunch, bool canModifyFiles, MinecraftVersionEntry[]? refreshedVersions = null)
    {
        this.library = library;
        this.profile = profile;
        this.defaults = defaults;
        this.canLaunch = canLaunch;
        this.canModifyFiles = canModifyFiles;
        files = new ProfileFiles(library.GameFolder(profile));
        worldBackups = new WorldBackups(library.GameFolder(profile));
        servers = new ObservableCollection<ServerBookmark>((profile.Servers ?? []).Where(server => server is not null));
        InitializeComponent();
        pages = [VersionPage, LaunchPage, ContentPage, WorldPage, ScreensPage, NotesPage, LogsPage];
        logTimer.Tick += FollowTick;
        LoadForm(refreshedVersions);
    }

    internal void FocusGroup() => Loaded += (_, _) =>
    {
        GroupBox.BringIntoView();
        GroupBox.Focus();
        GroupBox.SelectAll();
    };

    internal void FocusLaunch()
    {
        LaunchTab.IsChecked = true;
        Navigate(LaunchTab, new RoutedEventArgs());
    }

    internal void FocusMods()
    {
        ModsTab.IsChecked = true;
        Navigate(ModsTab, new RoutedEventArgs());
    }

    private void LoadForm(MinecraftVersionEntry[]? refreshedVersions)
    {
        Header.Text = profile.Name;
        Summary.Text = profile.Summary;
        NameBox.Text = profile.Name;
        GroupBox.Text = profile.Group ?? "";
        NotesBox.Text = profile.Notes ?? "";
        var catalog = refreshedVersions ?? GameCatalog.OfflineVersions();
        var current = catalog.FirstOrDefault(entry => entry.Id == profile.MinecraftVersion)
            ?? new MinecraftVersionEntry(profile.MinecraftVersion, "", default, false, false);
        VersionPicker.ItemsSource = new[] { current }.Concat(catalog.Where(entry => entry.Id != current.Id && entry.Kind == "release")).ToArray();
        VersionPicker.SelectedItem = current;
        SetLoaderChoices(current, profile.Loader);
        VersionPicker.IsEnabled = LoaderPicker.IsEnabled = profile.Pack is null;
        VersionInfo.Text = profile.Pack is PackReference pack
            ? $"{pack.Provider} · {pack.ReleaseName}. Версия и загрузчик указаны в архиве сборки."
            : "При смене версии папка игры сохраняется. Перед запуском старых миров в другой версии пригодится резервная копия.";

        var overrides = profile.Overrides ?? new ProfilePreferences();
        var effective = overrides.Apply(defaults);
        OverrideJava.IsChecked = overrides.Java is not null;
        AutoJava.IsChecked = effective.AutomaticJava;
        JavaPath.Text = effective.JavaPath;
        OverrideMemory.IsChecked = overrides.MemoryMiB is not null;
        MemoryBox.Text = Number(effective.MaxMemoryMiB);
        OverrideWindow.IsChecked = overrides.Window is not null;
        Fullscreen.IsChecked = effective.Fullscreen;
        WidthBox.Text = Number(effective.GameWidth);
        HeightBox.Text = Number(effective.GameHeight);
        MinimizeCheck.IsChecked = overrides.MinimizeOnLaunch;
        CrashCheck.IsChecked = overrides.ShowJournalOnCrash;

        ServerList.ItemsSource = servers;
        ManualJavaRow.IsEnabled = !effective.AutomaticJava;
        GameSize.IsEnabled = !effective.Fullscreen;
        PlayWorldButton.IsEnabled = ConnectButton.IsEnabled = RemoveServerButton.IsEnabled = false;
        ExportButton.IsEnabled = DuplicateButton.IsEnabled = canModifyFiles;
        ready = true;
    }

    private void Navigate(object sender, RoutedEventArgs e)
    {
        int index = int.Parse((string)((RadioButton)sender).Tag, CultureInfo.InvariantCulture);
        if (index is 2 or 7 or 8)
        {
            ContentKind = index switch { 7 => ProfileFileKind.Resources, 8 => ProfileFileKind.Shaders, _ => ProfileFileKind.Mods };
            ContentSearch.Clear();
            index = 2;
        }
        for (int i = 0; i < pages.Length; i++)
            pages[i].Visibility = i == index ? Visibility.Visible : Visibility.Collapsed;
        LauncherAppearance.Enter(pages[index], 115);
        switch (index)
        {
            case 2: ReloadContent(); break;
            case 3: RefreshWorlds(); break;
            case 4: ReloadShots(); break;
            case 6: ReloadLogs(); break;
        }
        UpdateLogFollow();
    }

    private void MarkDirty(object sender, RoutedEventArgs e) => MarkDirty();

    private void MarkDirty()
    {
        if (!ready)
            return;
        dirty = true;
        SaveButton.IsEnabled = true;
        Feedback.Text = LauncherLanguage.Text("Есть несохранённые изменения.");
        Feedback.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
    }

    private void VersionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || VersionPicker.SelectedItem is not MinecraftVersionEntry entry)
            return;
        SetLoaderChoices(entry, LoaderPicker.SelectedItem as ModLoader? ?? profile.Loader);
        MarkDirty();
    }

    private void SetLoaderChoices(MinecraftVersionEntry entry, ModLoader selected)
    {
        var loaders = entry.Options.ToArray();
        if (entry.Id == profile.MinecraftVersion && !loaders.Contains(profile.Loader))
            loaders = [.. loaders, profile.Loader];
        LoaderPicker.ItemsSource = loaders;
        LoaderPicker.SelectedItem = loaders.Contains(selected) ? selected : ModLoader.Vanilla;
    }

    private void LaunchChanged(object sender, RoutedEventArgs e)
    {
        ManualJavaRow.IsEnabled = AutoJava.IsChecked != true;
        GameSize.IsEnabled = Fullscreen.IsChecked != true;
        MarkDirty();
    }

    private void BrowseJava(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog
        {
            Title = "Выберите Java для этой сборки",
            Filter = "Java (java.exe, javaw.exe)|java.exe;javaw.exe",
            CheckFileExists = true
        };
        if (picker.ShowDialog(this) == true)
            JavaPath.Text = picker.FileName;
    }

    private void Save(object sender, RoutedEventArgs e)
    {
        if (dirty && TrySave())
        {
            Feedback.Text = "";
            SavedNotice.Show("Настройки сборки сохранены");
        }
    }

    private async void DuplicateProfile(object sender, RoutedEventArgs e)
    {
        if (!canModifyFiles || importing || !TrySave())
            return;

        GameProfile? copy = null;
        await BackupWork(async () => copy = await Task.Run(() => library.DuplicateAsync(profile, CancellationToken.None)),
            "Копия сборки создана.");
        if (copy is not null)
        {
            SavedProfile = copy;
            DialogResult = true;
        }
    }

    private async void ExportProfile(object sender, RoutedEventArgs e)
    {
        if (!canModifyFiles || importing || !TrySave())
            return;
        var picker = new SaveFileDialog { Filter = "Резервная копия ZIP (*.zip)|*.zip", FileName = "Lunokub-profile.zip",
            Title = "Сохранить резервную копию сборки", OverwritePrompt = true };
        if (picker.ShowDialog(this) != true)
            return;
        await BackupWork(() => Task.Run(() => library.ExportAsync(profile, picker.FileName, CancellationToken.None)),
            "Резервная копия сохранена.");
    }

    private async Task BackupWork(Func<Task> action, string message)
    {
        importing = true;
        ExportButton.IsEnabled = DuplicateButton.IsEnabled = false;
        SetFeedback("Копируем файлы сборки…", false);
        try
        {
            await action();
            SetFeedback(message, false);
        }
        catch (Exception error) when (IsFileError(error))
        {
            SetFeedback(error.Message, true);
        }
        finally
        {
            importing = false;
            ExportButton.IsEnabled = DuplicateButton.IsEnabled = canModifyFiles;
        }
    }

    private bool TrySave()
    {
        if (!dirty)
            return true;
        try
        {
            string name = NameBox.Text.Trim();
            if (!GameProfile.IsValidName(name))
                throw new FormatException("Введите название сборки в разделе «Версия».");
            string group = GroupBox.Text.Trim();
            if (group.Length > 48 || group.Any(char.IsControl))
                throw new FormatException("Введите корректное название группы.");

            var version = (MinecraftVersionEntry)VersionPicker.SelectedItem;
            var loader = (ModLoader)LoaderPicker.SelectedItem;
            ProfileJava? java = null;
            if (OverrideJava.IsChecked == true)
            {
                string path = JavaPath.Text.Trim();
                if (AutoJava.IsChecked != true && (!JavaRuntime.IsJavaPath(path) || !File.Exists(path)))
                    throw new FormatException("Выберите существующий java.exe или javaw.exe в разделе «Запуск».");
                java = new ProfileJava(AutoJava.IsChecked == true, path);
            }

            int? memory = OverrideMemory.IsChecked == true ? ReadNumber(MemoryBox.Text, 512, 262144, "Лимит памяти") : null;
            var previousWindow = (profile.Overrides ?? new ProfilePreferences()).Apply(defaults);
            ProfileWindow? gameWindow = OverrideWindow.IsChecked == true
                ? new ProfileWindow(Fullscreen.IsChecked == true,
                    Fullscreen.IsChecked == true ? previousWindow.GameWidth : ReadNumber(WidthBox.Text, 320, 16384, "Ширина"),
                    Fullscreen.IsChecked == true ? previousWindow.GameHeight : ReadNumber(HeightBox.Text, 240, 16384, "Высота"))
                : null;
            var preferences = new ProfilePreferences(java, memory, gameWindow, MinimizeCheck.IsChecked, CrashCheck.IsChecked);
            profile = library.Update(profile, latest => latest with
            {
                Name = name,
                MinecraftVersion = version.Id,
                Loader = loader,
                LoaderVersion = latest.MinecraftVersion == version.Id && latest.Loader == loader ? latest.LoaderVersion : null,
                Group = group,
                Notes = NotesBox.Text,
                Servers = servers.ToArray(),
                Overrides = preferences
            });
            SavedProfile = profile;
            Header.Text = profile.Name;
            Summary.Text = profile.Summary;
            dirty = false;
            SaveButton.IsEnabled = false;
            SetFeedback("Настройки сборки сохранены.", false);
            UpdateWorldActions();
            return true;
        }
        catch (Exception error) when (IsFileError(error) || error is FormatException)
        {
            SetFeedback(error.Message, true);
            return false;
        }
    }

    private ProfileFileKind ContentKind { get; set; }

    private void RefreshFiles(object sender, RoutedEventArgs e) => ReloadContent();
    private void ContentSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (ready)
            ReloadContent();
    }

    private void ReloadContent(string? selectedPath = null)
    {
        string query = ContentSearch.Text.Trim();
        ContentList.ItemsSource = ReadList(ContentKind)
            .Where(item => item.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToArray();
        if (selectedPath is not null)
            ContentList.SelectedItem = ContentList.Items.OfType<ProfileFileEntry>().FirstOrDefault(item => item.Path == selectedPath);
        ContentHint.Text = LauncherLanguage.Text(ContentKind switch
        {
            ProfileFileKind.Mods => "Локальные JAR-файлы. Моды загружаются в игре только с совместимым загрузчиком.",
            ProfileFileKind.Resources => "Доступные ZIP-ресурспаки можно выбрать в настройках самой игры.",
            _ => "Для работы шейдеров нужен совместимый мод в сборке."
        });
        if (!canModifyFiles)
            ContentHint.Text += " " + LauncherLanguage.Text("Закройте игру перед изменением файлов.");
        if (ContentKind == ProfileFileKind.Mods && profile.Loader == ModLoader.Vanilla)
            ContentHint.Text = LauncherLanguage.Text("При открытии каталога Lunokub предложит совместимый загрузчик.");
        ModCatalogButton.Content = LauncherLanguage.Text(ContentKind switch
        {
            ProfileFileKind.Mods => "Скачать моды",
            ProfileFileKind.Resources => "Скачать ресурспаки",
            _ => "Скачать шейдеры"
        });
        ModCatalogButton.IsEnabled = canModifyFiles && !importing;
        SetupIrisButton.Visibility = ContentKind == ProfileFileKind.Shaders && profile.Loader == ModLoader.Vanilla
            ? Visibility.Visible : Visibility.Collapsed;
        SetupIrisButton.IsEnabled = canModifyFiles && !importing;
        AddFilesButton.IsEnabled = canModifyFiles && !importing;
        UpdateFileAction();
    }

    private async void BrowseMods(object sender, RoutedEventArgs e)
    {
        if (!canModifyFiles || importing || !TrySave())
            return;
        var kind = ContentKind;
        if (profile.Loader == ModLoader.Vanilla && kind == ProfileFileKind.Mods && !await AddContentLoaderAsync(kind))
            return;
        var dialog = new ModCatalogWindow(profile, files, library.DownloadCache, kind) { Owner = this };
        dialog.FilesInstalled += () => ReloadContent((ContentList.SelectedItem as ProfileFileEntry)?.Path);
        dialog.ShowDialog();
        ReloadContent();
    }

    private async void SetupIris(object sender, RoutedEventArgs e)
    {
        if (canModifyFiles && !importing && profile.Loader == ModLoader.Vanilla && TrySave())
            await AddContentLoaderAsync(ProfileFileKind.Shaders);
    }

    private async Task<bool> AddContentLoaderAsync(ProfileFileKind kind)
    {
        bool shaders = kind == ProfileFileKind.Shaders;
        var known = VersionPicker.SelectedItem as MinecraftVersionEntry;
        var candidates = known?.Options.Where(loader => loader != ModLoader.Vanilla).ToArray() ?? [];
        if (candidates.Length == 0 && VanillaInstaller.Supports(profile))
            candidates = [ModLoader.Fabric, ModLoader.NeoForge];
        var loaders = candidates.Where(loader => loader is ModLoader.Fabric or ModLoader.Forge or ModLoader.NeoForge)
            .Where(loader => !shaders || loader != ModLoader.Forge)
            .Where(loader => ModLoaderInstaller.Supports(profile with { Loader = loader }))
            .OrderBy(loader => loader == ModLoader.Fabric ? 0 : 1).ToArray();
        if (loaders.Length == 0)
        {
            SetFeedback("Для этой версии Minecraft нет поддерживаемого загрузчика.", true);
            return false;
        }
        var picker = new ContentLoaderWindow(loaders, shaders) { Owner = this };
        if (picker.ShowDialog() != true || picker.Loader is not ModLoader selected)
            return false;
        importing = true;
        ReloadContent();
        try
        {
            var candidate = profile with { Loader = selected, LoaderVersion = null };
            if (shaders)
            {
                SetFeedback("Ищем совместимую версию Iris…", false);
                using var client = new System.Net.Http.HttpClient(new System.Net.Http.HttpClientHandler { AllowAutoRedirect = false });
                var catalog = new GameCatalog(client) { DownloadCache = library.DownloadCache };
                using var request = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                const string iris = "YL57xq9U";
                var versions = await catalog.ContentReleasesAsync(PackProvider.Modrinth, ProfileFileKind.Mods, candidate, iris, null, request.Token);
                var release = versions.FirstOrDefault() ?? throw new InvalidDataException("Совместимая версия Iris не найдена.");
                var installed = InstalledMods.From(files, candidate.Loader);
                var dependencies = await catalog.ResolveContentAsync(PackProvider.Modrinth, ProfileFileKind.Mods, candidate,
                    iris, release.Id, null, request.Token, installed);
                await files.InstallCatalogFilesAsync(ProfileFileKind.Mods, catalog, dependencies, null, request.Token,
                    installed, candidate.Loader);
            }
            profile = library.Update(profile, current => current with { Loader = selected, LoaderVersion = null });
            SavedProfile = profile;
            LoadForm(VersionPicker.ItemsSource as MinecraftVersionEntry[]);
            dirty = false;
            SetFeedback(shaders ? "Iris добавлен. Загрузчик установится при запуске." : "Загрузчик выбран. Он установится при запуске.", false);
            return true;
        }
        catch (Exception error) when (IsFileError(error) || error is System.Net.Http.HttpRequestException or
            OperationCanceledException or KeyNotFoundException or FormatException or InvalidOperationException)
        {
            SetFeedback(error.Message, true);
            return false;
        }
        finally
        {
            importing = false;
            ReloadContent();
        }
    }

    private void ContentSelection(object sender, SelectionChangedEventArgs e) => UpdateFileAction();

    private void UpdateFileAction()
    {
        if (ToggleFileButton is null)
            return;
        var item = ContentList.SelectedItem as ProfileFileEntry;
        ToggleFileButton.IsEnabled = item is not null && canModifyFiles && !importing;
        ToggleFileButton.Content = LauncherLanguage.Text(item?.Disabled == true ? "Включить" : "Отключить");
        if (DeleteFileButton is not null)
            DeleteFileButton.IsEnabled = item is not null && canModifyFiles && !importing;
        if (TrashButton is not null)
            TrashButton.IsEnabled = !importing;
        if (CheckModsButton is null)
            return;
        bool mods = ContentKind == ProfileFileKind.Mods;
        CheckModsButton.Visibility = UpdateModButton.Visibility = RestoreModButton.Visibility = mods ? Visibility.Visible : Visibility.Collapsed;
        UpdateAllModsButton.Visibility = RemoveDuplicatesButton.Visibility = mods ? Visibility.Visible : Visibility.Collapsed;
        ModHistoryButton.Visibility = mods && profile.BackupOwnerId is not null ? Visibility.Visible : Visibility.Collapsed;
        CheckModsButton.IsEnabled = !importing;
        UpdateModButton.IsEnabled = item is not null && canModifyFiles && !importing && profile.Loader != ModLoader.Vanilla;
        UpdateAllModsButton.IsEnabled = mods && canModifyFiles && !importing && profile.Loader != ModLoader.Vanilla;
        RemoveDuplicatesButton.IsEnabled = mods && canModifyFiles && !importing;
        RestoreModButton.IsEnabled = mods && item is not null && canModifyFiles && !importing && files.HasModBackup(item);
        ShowSelectedMod(mods ? item : null);
    }

    private async void ImportFiles(object sender, RoutedEventArgs e)
    {
        if (!canModifyFiles || importing)
            return;
        var kind = ContentKind;
        var picker = new OpenFileDialog
        {
            Multiselect = true, CheckFileExists = true, Title = "Добавить файлы в сборку",
            Filter = kind == ProfileFileKind.Mods ? "Моды (*.jar)|*.jar" : "ZIP-архивы (*.zip)|*.zip"
        };
        if (picker.ShowDialog(this) != true)
            return;
        importing = true;
        AddFilesButton.IsEnabled = ToggleFileButton.IsEnabled = false;
        int added = 0;
        string? failure = null;
        try
        {
            foreach (string path in picker.FileNames)
            {
                try
                {
                    await files.ImportAsync(kind, path, CancellationToken.None);
                    added++;
                }
                catch (Exception error) when (IsFileError(error))
                {
                    failure ??= error.Message;
                }
            }
        }
        finally
        {
            importing = false;
        }
        ReloadContent();
        SetFeedback($"Добавлено файлов: {added}." + (failure is null ? "" : $" {failure}"), failure is not null);
    }

    private void ToggleFile(object sender, RoutedEventArgs e)
    {
        if (!canModifyFiles || importing || ContentList.SelectedItem is not ProfileFileEntry item)
            return;
        try
        {
            files.Toggle(ContentKind, item);
            ReloadContent(item.Disabled ? item.Path[..^".disabled".Length] : item.Path + ".disabled");
            SetFeedback(item.Disabled ? "Файл доступен игре." : "Файл отключён.", false);
        }
        catch (Exception error) when (IsFileError(error))
        {
            SetFeedback(error.Message, true);
        }
    }

    private async void DeleteFile(object sender, RoutedEventArgs e)
    {
        if (!canModifyFiles || importing || ContentList.SelectedItem is not ProfileFileEntry item)
            return;
        var kind = ContentKind;
        string message = string.Format(LauncherLanguage.Text("Удалить «{0}» из сборки? Файл можно будет восстановить из корзины."), item.Name);
        if (!LauncherDialog.Confirm(this, "Удалить файл", message, "Удалить"))
            return;
        await RunMaintenanceAsync("Удаляем файл…", async () =>
        {
            await files.DeleteAsync(kind, item, CancellationToken.None);
            SetFeedback("Файл перемещён в корзину.", false);
        });
    }

    private void RefreshWorlds()
    {
        WorldList.ItemsSource = ReadList(ProfileFileKind.Worlds);
        try { WorldBackupPicker.ItemsSource = worldBackups.List(); }
        catch (Exception error) when (IsFileError(error)) { SetFeedback(error.Message, true); WorldBackupPicker.ItemsSource = null; }
        UpdateWorldActions();
    }

    private void WorldSelection(object sender, SelectionChangedEventArgs e) => UpdateWorldActions();
    private void ServerSelection(object sender, SelectionChangedEventArgs e) => UpdateWorldActions();

    private void UpdateWorldActions()
    {
        if (!ready)
            return;
        bool launchable = canLaunch(profile);
        PlayWorldButton.IsEnabled = launchable && WorldList.SelectedItem is ProfileFileEntry;
        SaveWorldButton.IsEnabled = canModifyFiles && !importing && WorldList.SelectedItem is ProfileFileEntry;
        RestoreWorldButton.IsEnabled = canModifyFiles && !importing && WorldBackupPicker.SelectedItem is WorldBackup;
        ConnectButton.IsEnabled = launchable && ServerList.SelectedItem is ServerBookmark;
        RemoveServerButton.IsEnabled = ServerList.SelectedItem is ServerBookmark;
    }

    private void PlayWorld(object sender, RoutedEventArgs e)
    {
        if (WorldList.SelectedItem is ProfileFileEntry world)
        {
            if (File.Exists(Path.Combine(world.Path, "level.dat")))
                QuickPlay(new QuickPlayTarget(QuickPlayKind.World, world.Name));
            else
                SetFeedback("Мир перемещён или удалён.", true);
        }
    }

    private void ConnectServer(object sender, RoutedEventArgs e)
    {
        if (ServerList.SelectedItem is ServerBookmark server && ValidAddress(server.Address))
            QuickPlay(new QuickPlayTarget(QuickPlayKind.Server, server.Address));
    }

    private void QuickPlay(QuickPlayTarget target)
    {
        if (!TrySave())
            return;
        if (!canLaunch(profile))
        {
            SetFeedback("Сначала установите выбранную версию Minecraft.", true);
            return;
        }
        PlayTarget = target;
        SavedProfile ??= profile;
        DialogResult = true;
    }

    private void AddServer(object sender, RoutedEventArgs e)
    {
        string address = ServerAddress.Text.Trim();
        if (!ValidAddress(address))
        {
            SetFeedback("Введите адрес сервера, например localhost:25565.", true);
            return;
        }
        if (servers.Any(server => string.Equals(server.Address, address, StringComparison.OrdinalIgnoreCase)))
        {
            SetFeedback("Этот сервер уже есть в списке.", true);
            return;
        }
        string label = ServerName.Text.Trim();
        var bookmark = new ServerBookmark(label.Length == 0 ? address : label, address);
        servers.Add(bookmark);
        ServerList.SelectedItem = bookmark;
        ServerName.Clear();
        ServerAddress.Clear();
        MarkDirty();
    }

    private static bool ValidAddress(string address) =>
        address.Length is > 0 and <= 255 && !address.Any(character => char.IsWhiteSpace(character) || character is '/' or '\\' or '@' or '?' or '#') &&
        Uri.TryCreate("minecraft://" + address, UriKind.Absolute, out var uri) && uri.HostNameType != UriHostNameType.Unknown &&
        uri.Port is -1 or >= 1 and <= 65535;

    private void RemoveServer(object sender, RoutedEventArgs e)
    {
        if (ServerList.SelectedItem is ServerBookmark server)
        {
            servers.Remove(server);
            MarkDirty();
        }
    }

    private void RefreshShots(object sender, RoutedEventArgs e) => ReloadShots();

    private void ReloadShots()
    {
        ShotList.ItemsSource = ReadList(ProfileFileKind.Screenshots);
        ShotList.SelectedIndex = ShotList.Items.Count == 0 ? -1 : 0;
        if (ShotList.Items.Count == 0)
            ShotMessage.Text = LauncherLanguage.Text("Здесь появится предпросмотр снимка из игры.");
    }

    private void ShotSelected(object sender, SelectionChangedEventArgs e)
    {
        ShotPreview.Source = null;
        ShotMessage.Text = LauncherLanguage.Text(ShotList.Items.Count == 0
            ? "Здесь появится предпросмотр снимка из игры." : "Выберите снимок.");
        if (ShotList.SelectedItem is not ProfileFileEntry file)
            return;
        try
        {
            using var input = File.OpenRead(file.Path);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 640;
            image.StreamSource = input;
            image.EndInit();
            ShotPreview.Source = image;
            ShotMessage.Text = "";
        }
        catch (Exception error) when (IsFileError(error) || error is FormatException)
        {
            ShotMessage.Text = "Не удалось открыть снимок.";
        }
    }

    private void RefreshLogs(object sender, RoutedEventArgs e) => ReloadLogs();

    private void ReloadLogs()
    {
        string? current = (LogPicker.SelectedItem as ProfileFileEntry)?.Path;
        var logs = ReadList(ProfileFileKind.Logs);
        LogPicker.ItemsSource = logs;
        LogPicker.SelectedItem = logs.FirstOrDefault(file => file.Path == current)
            ?? logs.FirstOrDefault(file => file.Name == "latest.log") ?? logs.FirstOrDefault();
        if (logs.Length == 0)
            LogText.Text = LauncherLanguage.Text("Журналы появятся после запуска игры.");
    }

    private async void LogSelected(object sender, SelectionChangedEventArgs e) => await ReadSelectedLogAsync();

    private void ChangeLogFollow(object sender, RoutedEventArgs e) => UpdateLogFollow();

    private void UpdateLogFollow() => logTimer.IsEnabled = LogsPage.IsVisible && FollowLog.IsChecked == true;

    private async void FollowTick(object? sender, EventArgs e)
    {
        if (followingRead)
            return;
        followingRead = true;
        try
        {
            if (LogPicker.SelectedItem is ProfileFileEntry)
                await ReadSelectedLogAsync();
            else
                ReloadLogs();
        }
        finally
        {
            followingRead = false;
        }
    }

    private async Task ReadSelectedLogAsync()
    {
        int request = ++logRequest;
        if (LogPicker.SelectedItem is not ProfileFileEntry file)
            return;
        try
        {
            string log = await ProfileFiles.ReadLogAsync(file.Path);
            if (request == logRequest && LogText.Text != log)
            {
                LogText.Text = log;
                LogText.ScrollToEnd();
            }
        }
        catch (Exception error) when (IsFileError(error))
        {
            if (request == logRequest)
                LogText.Text = "Не удалось прочитать журнал.";
        }
    }

    private void FindLog(object sender, RoutedEventArgs e)
    {
        string query = LogQuery.Text.Trim();
        if (query.Length == 0)
            return;
        int offset = LogText.Text.IndexOf(query, LogText.SelectionStart + LogText.SelectionLength, StringComparison.OrdinalIgnoreCase);
        if (offset < 0)
            offset = LogText.Text.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        if (offset < 0)
        {
            SetFeedback("В журнале нет совпадений.", true);
            return;
        }
        LogText.Focus();
        LogText.Select(offset, query.Length);
        LogText.ScrollToLine(LogText.GetLineIndexFromCharacterIndex(offset));
    }

    private void CopyLog(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(LogText.Text); }
        catch (System.Runtime.InteropServices.ExternalException) { SetFeedback("Буфер обмена занят.", true); }
    }

    private ProfileFileEntry[] ReadList(ProfileFileKind kind)
    {
        try { return files.List(kind); }
        catch (Exception error) when (IsFileError(error))
        {
            SetFeedback(error.Message, true);
            return [];
        }
    }

    private void OpenGameFolder(object sender, RoutedEventArgs e) => OpenFolder(library.GameFolder(profile));
    private void OpenContentFolder(object sender, RoutedEventArgs e) => OpenFolder(files.Folder(ContentKind));
    private void OpenWorldFolder(object sender, RoutedEventArgs e) => OpenFolder(files.Folder(ProfileFileKind.Worlds));
    private void OpenScreenshotFolder(object sender, RoutedEventArgs e) => OpenFolder(files.Folder(ProfileFileKind.Screenshots));

    private void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            using var explorer = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception error) when (IsFileError(error) || error is Win32Exception)
        {
            SetFeedback(error.Message, true);
        }
    }

    private void SetFeedback(string message, bool error)
    {
        Feedback.SetResourceReference(TextBlock.ForegroundProperty, error ? "Warning" : "Mint");
        Feedback.Text = LauncherLanguage.Text(message);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (importing)
        {
            SetFeedback("Дождитесь завершения копирования файлов.", true);
            e.Cancel = true;
        }
        else if (dirty && !LauncherDialog.Confirm(this, "Несохранённые изменения",
                     "Закрыть настройки без сохранения изменений?", "Закрыть без сохранения"))
        {
            e.Cancel = true;
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        logTimer.Stop();
        logRequest++;
        base.OnClosed(e);
    }

    private static bool IsFileError(Exception error) =>
        error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or NotSupportedException or ArgumentException;

    private static string Number(int number) => number.ToString(CultureInfo.InvariantCulture);

    private static int ReadNumber(string value, int minimum, int maximum, string label) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int result) && result >= minimum && result <= maximum
            ? result : throw new FormatException($"{label}: укажите число от {minimum} до {maximum}.");
}
