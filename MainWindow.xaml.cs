using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Lunokub;

public partial class MainWindow : Window
{
    private readonly List<string> journal = [];
    private readonly ConcurrentQueue<string> pendingGameLog = new();
    private int queuedLogLines;
    private int logDispatchScheduled;
    private static readonly HttpClient GameDownloads = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(30)
    };
    private readonly SettingsStore settingsStore;
    private readonly VanillaInstaller installer;
    private readonly LocalGameRunner localGame;
    private readonly ModLoaderInstaller modLoaderInstaller;
    private readonly string gameCache;
    private LauncherSettings settings;
    private ProfileLibrary library;
    private CancellationTokenSource? activeInstall;
    private CancellationTokenSource? activeLaunch;
    private readonly CancellationTokenSource windowLifetime = new();
    private Process? gameProcess;
    private Guid? runningProfileId;
    private Stopwatch? sessionClock;
    private bool closeAfterGame;
    private readonly DispatcherTimer playtimeTimer = new() { Interval = TimeSpan.FromSeconds(15) };
    private bool profileFileWork;
    private CancellationTokenSource? activeProfileUpdate;
    private bool refreshingCatalog;
    private GameProfile[] profiles = [];
    private string? libraryWarning;
    private bool canRememberSelection;
    private string? settingsWarning;
    private GameProfile? diagnosisProfile;
    private LaunchRepair launchRepair;
    private PackFile? manualCurseFile;

    public MainWindow() : this(new SettingsStore())
    {
    }

    internal MainWindow(SettingsStore settingsStore)
    {
        this.settingsStore = settingsStore;
        settings = settingsStore.Load(out string? warning);
        LauncherLanguage.Current = settings.Language;
        LauncherAppearance.Apply(settings);
        library = new ProfileLibrary(settings.ProfilesFolder);
        gameCache = Path.Combine(settingsStore.DataDirectory, "minecraft-cache");
        installer = new VanillaInstaller(gameCache, GameDownloads);
        var java = new JavaProvisioner(gameCache, GameDownloads);
        modLoaderInstaller = new ModLoaderInstaller(gameCache, GameDownloads) { RuntimeInstaller = java };
        localGame = new LocalGameRunner(gameCache) { RuntimeInstaller = java };
        InitializeComponent();
        InitializeWallpaper();
        LoadPackQueue();
        playtimeTimer.Tick += (_, _) => UpdatePlaytime();
        settingsWarning = warning;
        LibraryPage.SelectionUpdated += ProfileSelectionChanged;
        LibraryPage.RunRequested += RunSelectedProfile;
        LibraryPage.InstallRequested += InstallSelectedProfile;
        LibraryPage.ContinueRequested += ContinueProfile;
        LibraryPage.RepairRequested += RepairInstall;
        LibraryPage.PinRequested += TogglePin;
        LibraryPage.RestoreBackupRequested += RestoreBackup;
        LibraryPage.RollbackRequested += Rollback;
        LibraryPage.UpdatePackRequested += UpdateInstalledPack;
        LibraryPage.FolderRequested += OpenProfileFolder;
        LibraryPage.EditRequested += EditProfile;
        LibraryPage.GroupRequested += profile => EditProfile(profile, focusGroup: true);
        LibraryPage.ExportRequested += ExportProfile;
        LibraryPage.CopyRequested += CopyProfile;
        LibraryPage.DeleteRequested += DeleteProfile;
        LibraryPage.ShortcutRequested += CreateProfileShortcut;
        LibraryPage.StopRequested += StopGame;
        LoadLibrary(settings.RememberProfile ? settings.LastProfileId : null);
        ApplyAppearance();
        UpdateAccountButton();
        canRememberSelection = warning is null;
        WriteJournal("Открыт Lunokub.");
    }

    private void AddGame(object sender, RoutedEventArgs e) => CreateProfile();

    internal void PrepareStartupSplash()
    {
        if (!LauncherAppearance.AnimationsEnabled)
            return;
        LaunchSplash.Prepare(settings.Theme);
        ContentRendered += PlayStartupSplash;
    }

    private void PlayStartupSplash(object? sender, EventArgs e)
    {
        ContentRendered -= PlayStartupSplash;
        LaunchSplash.Play();
    }

    private void OpenSettings(object sender, RoutedEventArgs e) => ShowSettings();

    private string LogsFolder => Path.Combine(settingsStore.DataDirectory, "logs");

    private void OpenFolders(object sender, RoutedEventArgs e)
    {
        var menu = CreateToolbarMenu((Button)sender);
        void Folder(string caption, string path) => AddMenuAction(menu, caption, () => OpenDirectory(path, create: true));
        Folder("Данные Lunokub", settingsStore.DataDirectory);
        Folder("Экземпляры", settings.ProfilesFolder);
        Folder("Общие моды", Path.Combine(settingsStore.DataDirectory, "mods"));
        Folder("Скины и плащи", Path.Combine(settingsStore.DataDirectory, "character"));
        AddMenuAction(menu, "Java", () => OpenDirectory(JavaFolder(), create: true));
        Folder("Значки сборок", Path.Combine(settingsStore.DataDirectory, "icons"));
        AddMenuAction(menu, "Журналы", () =>
        {
            SaveJournalSnapshot();
            OpenDirectory(LogsFolder, create: true);
        });
        if (LibraryPage.SelectedProfile is GameProfile profile)
            AddMenuAction(menu, "Файлы выбранной сборки", () => OpenProfileFolder(profile));
        menu.Items.Add(new Separator());
        AddMenuAction(menu, "Восстановить сборку из корзины", RestoreProfile);
        menu.IsOpen = true;
    }

    private string JavaFolder()
    {
        string? executable = settings.AutomaticJava ? JavaRuntime.Find() : settings.JavaPath;
        if (!JavaRuntime.IsJavaPath(executable))
            return Path.Combine(settingsStore.DataDirectory, "java");
        string bin = Path.GetDirectoryName(executable!)!;
        return Path.GetFileName(bin).Equals("bin", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(bin) ?? bin : bin;
    }

    private void OpenHelp(object sender, RoutedEventArgs e)
    {
        var menu = CreateToolbarMenu((Button)sender);
        AddMenuAction(menu, "Очистить кэш метаданных", () =>
        {
            GameCatalog.ClearPackCache();
            SetLaunchStatus("Кэш метаданных очищен. Файлы Minecraft сохранены.");
        });
        AddMenuAction(menu, "Сообщить об ошибке или предложить функцию", OpenReport);
        AddMenuAction(menu, "Просмотр журналов", ShowJournal);
        menu.Items.Add(new Separator());
        AddMenuAction(menu, "Discord", () => OpenCommunityLink("LUNOKUB_DISCORD", "Ссылка на Discord ещё не настроена."));
        AddMenuAction(menu, "Новости Lunokub", () => _ = ShowReleaseAsync(showNews: true));
        AddMenuAction(menu, "Руководство Lunokub", ShowGuide);
        AddMenuAction(menu, "О Lunokub", () => LauncherDialog.Inform(this, "О Lunokub",
            $"Lunokub {LauncherRelease.Installed.ToString(3)}\n{LauncherLanguage.Text("Лаунчер Minecraft Java Edition.")}"));
        menu.IsOpen = true;
    }

    private ContextMenu CreateToolbarMenu(Button anchor)
    {
        var menu = new ContextMenu
        {
            PlacementTarget = anchor,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
            Style = (Style)FindResource("LauncherMenu"),
            MinWidth = 226,
            Padding = new Thickness(5)
        };
        menu.Resources.Add(typeof(MenuItem), FindResource("ToolbarMenuItem"));
        return menu;
    }

    private static void AddMenuAction(ContextMenu menu, string caption, Action action)
    {
        var item = new MenuItem { Header = LauncherLanguage.Text(caption) };
        item.Click += (_, _) =>
        {
            menu.IsOpen = false;
            action();
        };
        menu.Items.Add(item);
    }

    private void ShowGuide() => LauncherDialog.Inform(this, "Руководство Lunokub", string.Join("\n\n",
        LauncherLanguage.Text("Добавьте экземпляр и выберите версию Minecraft, каталог сборок или файл для импорта."),
        LauncherLanguage.Text("Настройки экземпляра и его файлы доступны справа от библиотеки. В верхнем меню можно сменить ник для игры."),
        LauncherLanguage.Text("Журнал запуска находится в меню «Справка».")));

    private void OpenReport()
    {
        if (LauncherRelease.Https(Environment.GetEnvironmentVariable("LUNOKUB_ISSUES")) is Uri issues)
        {
            OpenWebPage(issues);
            return;
        }

        string path = Path.Combine(settingsStore.DataDirectory, "feedback.txt");
        try
        {
            if (!File.Exists(path))
            {
                Directory.CreateDirectory(settingsStore.DataDirectory);
                using var draft = new FileStream(path, FileMode.CreateNew);
                using var writer = new StreamWriter(draft);
                writer.WriteLine($"Lunokub {LauncherRelease.Installed.ToString(3)}");
                writer.WriteLine("Что произошло или какую функцию нужно добавить");
                writer.WriteLine();
                writer.WriteLine("Шаги для повторения");
            }
            using var editor = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            SetLaunchStatus("Открыт локальный черновик обращения.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
        {
            SetLaunchStatus($"Не удалось открыть черновик. {error.Message}", warning: true);
        }
    }

    private void OpenCommunityLink(string variable, string missing)
    {
        if (LauncherRelease.Https(Environment.GetEnvironmentVariable(variable)) is Uri address)
            OpenWebPage(address);
        else
            SetLaunchStatus(missing);
    }

    private void OpenWebPage(Uri address)
    {
        try
        {
            using var browser = Process.Start(new ProcessStartInfo(address.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Win32Exception error)
        {
            SetLaunchStatus($"Не удалось открыть страницу. {error.Message}", warning: true);
        }
    }

    private async void CheckLauncherUpdates(object sender, RoutedEventArgs e) => await ShowReleaseAsync(showNews: false);

    private async Task ShowReleaseAsync(bool showNews)
    {
        if (refreshingCatalog)
            return;
        refreshingCatalog = true;
        RefreshButton.IsEnabled = false;
        SetLaunchStatus("Проверяем обновления Lunokub…");
        try
        {
            var release = await LauncherRelease.CheckAsync(GameDownloads, settingsStore.DataDirectory, windowLifetime.Token);
            if (release is null)
            {
                SetLaunchStatus("Канал публикации Lunokub пока не настроен.");
                return;
            }

            bool newer = release.Version > LauncherRelease.Installed;
            if (!newer && !showNews)
            {
                SetLaunchStatus($"Установлена актуальная версия Lunokub {LauncherRelease.Installed.ToString(3)}.");
                return;
            }
            if (!IsVisible)
                return;
            string message = $"Lunokub {release.Version.ToString(3)}";
            if (!string.IsNullOrWhiteSpace(release.Notes))
                message += "\n\n" + release.Notes[..Math.Min(1200, release.Notes.Length)];
            if (release.Page is Uri page)
            {
                if (LauncherDialog.Confirm(this, "Выпуск Lunokub", message, "Открыть страницу выпуска"))
                    OpenWebPage(page);
            }
            else
                LauncherDialog.Inform(this, "Выпуск Lunokub", message);
            SetLaunchStatus(newer ? "Доступна новая версия Lunokub." : "Сведения о выпуске загружены.");
        }
        catch (OperationCanceledException) when (!IsVisible)
        {
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidOperationException
            or JsonException or UnauthorizedAccessException or OperationCanceledException)
        {
            WriteJournal($"Ошибка проверки обновлений. {error.Message}");
            SetLaunchStatus("Не удалось проверить обновления Lunokub.", warning: true);
        }
        finally
        {
            refreshingCatalog = false;
            RefreshButton.IsEnabled = !IsBusy;
        }
    }

    private void ShowSettings(bool accounts = false, bool java = false)
    {
        var dialog = new SettingsWindow(settings, settingsWarning, SaveSettings, SaveLocalPlayers,
            new CharacterStore(Path.Combine(settingsStore.DataDirectory, "character")), ShowJournal, ShowAppearanceSetup, accounts)
        {
            Owner = this
        };
        if (java)
            dialog.ShowJava();
        dialog.ShowDialog();
    }

    private void OpenAccountMenu(object sender, RoutedEventArgs e)
    {
        PopulateAccountMenu();
        AccountsMenu.PlacementTarget = AccountButton;
        AccountsMenu.IsOpen = true;
    }

    private void PrepareAccountMenu(object sender, ContextMenuEventArgs e) => PopulateAccountMenu();

    private void PopulateAccountMenu()
    {
        AccountsMenu.Items.Clear();
        foreach (string player in settings.LocalPlayers)
            AddAccountChoice(player, $"{player} · локальный");

        AddAccountChoice(null, "Без аккаунта · Player");
        AccountsMenu.Items.Add(new Separator());
        var manage = new MenuItem { Header = LauncherLanguage.Text("Управление учётными записями…") };
        manage.Click += (_, _) =>
        {
            AccountsMenu.IsOpen = false;
            ShowSettings(accounts: true);
        };
        AccountsMenu.Items.Add(manage);
    }

    private void AddAccountChoice(string? player, string label)
    {
        var item = new MenuItem
        {
            Header = new TextBlock { Text = label },
            IsCheckable = true,
            IsChecked = string.Equals(player, settings.DefaultPlayer, StringComparison.OrdinalIgnoreCase)
        };
        item.Click += (_, _) =>
        {
            if (string.Equals(player, settings.DefaultPlayer, StringComparison.OrdinalIgnoreCase))
                return;
            try
            {
                SaveLocalPlayers(settings.LocalPlayers, player);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                SetLaunchStatus("Не удалось сохранить выбранную учётную запись.", warning: true);
                WriteJournal(error.Message);
            }
        };
        AccountsMenu.Items.Add(item);
    }

    private void UpdateAccountButton()
    {
        AccountLabel.Text = settings.DefaultPlayer is string player
            ? $"{player} · {LauncherLanguage.Text("локальный")}" : LauncherLanguage.Text("Учётные записи");
        AutomationProperties.SetName(AccountButton, AccountLabel.Text);
        AccountButton.ToolTip = $"Ник для запуска · {LocalNickname}";
    }

    private void ApplyAppearance()
    {
        LauncherAppearance.Apply(settings);
        LibraryPage.SetArtwork(settings.ShowPanorama, settings.CompactPanorama);
        ApplyWallpaper();
    }

    private void SaveSettings(LauncherSettings draft)
    {
        bool rootChanged = !string.Equals(
            Path.TrimEndingDirectorySeparator(settings.ProfilesFolder),
            Path.TrimEndingDirectorySeparator(draft.ProfilesFolder),
            StringComparison.OrdinalIgnoreCase);
        if (rootChanged && IsBusy)
            throw new FormatException("Дождитесь окончания установки или закройте Minecraft, чтобы изменить папку сборок.");

        var saved = draft with
        {
            LastProfileId = draft.RememberProfile && !rootChanged ? LibraryPage.SelectedProfile?.Id : null,
            LocalPlayers = settings.LocalPlayers,
            DefaultPlayer = settings.DefaultPlayer,
            AppearanceOfferSeen = settings.AppearanceOfferSeen
        };
        settingsStore.Save(saved);
        settings = saved;
        canRememberSelection = true;
        settingsWarning = null;
        if (rootChanged)
        {
            library = new ProfileLibrary(saved.ProfilesFolder);
            LoadLibrary(null);
        }
        ApplyAppearance();
    }

    private void SaveLocalPlayers(string[] players, string? defaultPlayer)
    {
        var saved = settings with { LocalPlayers = players, DefaultPlayer = defaultPlayer };
        settingsStore.Save(saved);
        settings = saved;
        UpdateAccountButton();
        if (activeInstall is null && activeLaunch is null)
            UpdateLaunchPanel();
    }

    private void LoadLibrary(Guid? preferredProfileId, bool reveal = false)
    {
        profiles = library.Load(out libraryWarning);
        RefreshLibrary(preferredProfileId, reveal);
        UpdateLaunchPanel();
    }

    private void RefreshLibrary(Guid? preferredProfileId = null, bool reveal = false)
    {
        var tiles = profiles.Select(profile =>
        {
            LibraryStatus status = profile.Pack is not null
                ? (File.Exists(Path.Combine(library.FilesFolder(profile), profile.Pack.ArchiveName))
                    ? LibraryStatus.Archive : LibraryStatus.MissingArchive)
                : IsProfileInstalled(profile) ? LibraryStatus.Installed
                : profile.HasGameContent ? LibraryStatus.FilesReady : LibraryStatus.Pending;
            return new LibraryTile(profile, status, SupportsLaunch(profile) || status == LibraryStatus.Archive);
        }).OrderBy(tile => tile.Status switch { LibraryStatus.Installed => 0, LibraryStatus.Archive => 1, _ => 2 })
            .ThenBy(tile => tile.Profile.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        LibraryPage.UpdateCollection(tiles, libraryWarning, preferredProfileId, reveal);
    }

    private void EditProfile(GameProfile profile) => EditProfile(profile, focusGroup: false);

    private async void EditProfile(GameProfile profile, bool focusGroup, LaunchRepair focus = LaunchRepair.None)
    {
        bool IsAvailable(GameProfile edited) => !IsBusy && IsProfileInstalled(edited);
        var editor = new ProfileEditorWindow(library, profile, settings, IsAvailable, !IsBusy)
        {
            Owner = this
        };
        if (focusGroup)
            editor.FocusGroup();
        if (focus is LaunchRepair.Java or LaunchRepair.Memory)
            editor.FocusLaunch();
        if (focus == LaunchRepair.Mods)
            editor.FocusMods();
        editor.ShowDialog();
        if (editor.SavedProfile is not GameProfile updated)
            return;

        LoadLibrary(updated.Id, reveal: true);
        RememberProfile(updated);
        if (editor.PlayTarget is QuickPlayTarget target && IsAvailable(updated))
            await LaunchLocalGameAsync(updated, target);
    }

    private async void CreateProfile()
    {
        var dialog = new CreateProfileWindow(library, GameDownloads) { Owner = this, QueueDownloads = true };
        if (dialog.ShowDialog() != true)
            return;
        if (dialog.QueuedJob is PackInstallJob job)
        {
            await EnqueuePackAsync(job);
            return;
        }
        if (dialog.CreatedProfile is not GameProfile profile)
            return;

        LoadLibrary(profile.Id, reveal: true);
        RememberProfile(profile);
        WriteJournal($"Создан профиль «{profile.Name}». {profile.Summary}.");
        if (profile.HasGameContent && SupportsLaunch(profile) && !IsProfileInstalled(profile))
            await InstallProfileAsync(profile);
    }

    private async void RunSelectedProfile(GameProfile profile) => await RunProfileAsync(profile);

    private async Task InstallSavedArchiveAsync(GameProfile profile, PackReference source)
    {
        GameProfile? installed = null;
        var catalog = CreateInstallationCatalog();
        string? key = CatalogCredential.Read();
        string path = Path.Combine(library.FilesFolder(profile), source.ArchiveName);
        var progress = new Progress<int>(value => ShowProfileProgress(profile, new("Устанавливаем из архива", value, 100)));
        await RunProfileFileWork("Читаем архив сборки…", "Установленная сборка добавлена в библиотеку.", async token =>
        {
            const string suffix = " — установлено";
            string name = profile.Name[..Math.Min(profile.Name.Length, 64 - suffix.Length)].TrimEnd() + suffix;
            installed = await library.CreateAsync(name, profile.MinecraftVersion, profile.Loader, source,
                (destination, cancellation) => PackArchive.CopyAsync(path, destination, cancellation), token,
                profile.Group, iconUrl: profile.IconUrl,
                installArchive: (archive, game, cancellation) => catalog.InstallCatalogArchiveAsync(source.Provider, archive, game, key, progress, cancellation));
        }, () => installed?.Id);
        if (installed is not null && SupportsLaunch(installed) && !IsProfileInstalled(installed))
            await InstallProfileAsync(installed);
    }

    internal async Task OpenShortcutAsync(Guid id)
    {
        if (profiles.FirstOrDefault(profile => profile.Id == id) is not GameProfile selected)
        {
            SetLaunchStatus("Сборка из ярлыка не найдена. Проверьте папку профилей.", warning: true);
            return;
        }

        RefreshLibrary(id, reveal: true);
        RememberProfile(selected);
        if (IsProfileInstalled(selected))
            await RunProfileAsync(selected);
        else
            UpdateLaunchPanel();
    }

    private void StopGame()
    {
        if (gameProcess is not Process process || runningProfileId != LibraryPage.SelectedProfile?.Id)
            return;
        try
        {
            if (!process.HasExited)
            {
                if (process.CloseMainWindow())
                    SetLaunchStatus("Закрываем Minecraft…");
                else
                    SetLaunchStatus("Minecraft занят. Закройте его окно или повторите попытку.", warning: true);
            }
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception)
        {
            WriteJournal(error.Message);
        }
    }

    private async void ExportProfile(GameProfile profile)
    {
        if (IsBusy)
            return;
        var picker = new SaveFileDialog { Filter = "Резервная копия ZIP (*.zip)|*.zip", FileName = "Lunokub-profile.zip",
            DefaultExt = ".zip", AddExtension = true };
        if (picker.ShowDialog(this) == true)
            await RunProfileFileWork("Экспортируем сборку…", "Резервная копия сохранена.",
                token => library.ExportAsync(profile, picker.FileName, token));
    }

    private async void CopyProfile(GameProfile profile)
    {
        if (IsBusy)
            return;
        GameProfile? copy = null;
        await RunProfileFileWork("Копируем сборку…", "Копия добавлена в библиотеку.", async token =>
        {
            copy = await library.DuplicateAsync(profile, token);
        }, () => copy?.Id);
    }

    private async void TogglePin(GameProfile profile)
    {
        await RunProfileFileWork("Сохраняем библиотеку…", profile.IsPinned ? "Сборка откреплена." : "Сборка закреплена.", _ =>
        {
            library.Update(profile, current => current with { IsPinned = !current.IsPinned });
            return Task.CompletedTask;
        }, () => profile.Id);
    }

    private async void RestoreBackup(GameProfile profile)
    {
        GameProfile? restored = null;
        await RunProfileFileWork("Восстанавливаем резервную копию…", "Восстановленная сборка добавлена в библиотеку.", async token =>
        {
            restored = await library.RestoreBackupAsync(profile, token);
        }, () => restored?.Id);
    }

    private async void Rollback(GameProfile profile)
    {
        GameProfile? previous = null;
        await RunProfileFileWork("Открываем предыдущую версию…", "Выбрана предыдущая версия. Обновлённая сборка доступна в библиотеке.", async token =>
        {
            previous = await library.RollbackAsync(profile, token);
        }, () => previous?.Id);
    }

    private async void UpdateInstalledPack(GameProfile profile)
    {
        if (IsBusy || profile.InstalledPack is not PackReference source)
            return;
        var catalog = CreateInstallationCatalog();
        string? key = CatalogCredential.Read();
        PackFile[] releases = [];
        var pack = new CatalogPack(source.Provider, source.ProjectId, profile.Name, "");
        await RunProfileFileWork("Проверяем версии сборки…", "Проверка обновлений завершена.", async token =>
        {
            var files = (await catalog.ReleasesAsync(pack, key, token))
                .Where(file => source.Provider == PackProvider.Ftb || file.CanDownload).ToArray();
            int current = Array.FindIndex(files, file => file.Id == source.ReleaseId);
            releases = current == 0 ? [] : current < 0 ? files : files[..current];
        });
        if (!IsVisible)
            return;
        if (releases.Length == 0)
        {
            if (Status.Text == LauncherLanguage.Text("Проверка обновлений завершена."))
                SetLaunchStatus("Доступных обновлений сборки нет.");
            return;
        }
        var picker = new PackUpdateWindow(profile, releases) { Owner = this };
        if (picker.ShowDialog() != true || picker.SelectedRelease is not PackFile release)
            return;

        GameProfile? updated = null;
        var reference = source with { ReleaseId = release.Id, ReleaseName = release.Title };
        var transfer = new PackInstallProgress();
        transfer.Begin("Создаём резервную копию…");
        catalog.TransferProgress = transfer;
        var updateTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        updateTimer.Tick += (_, _) =>
        {
            if (activeProfileUpdate?.IsCancellationRequested == true)
                return;
            var state = transfer.Read();
            string label = string.IsNullOrEmpty(state.Detail) ? state.Stage : $"{state.Stage} · {state.Detail}";
            ShowProfileProgress(profile, new(label, (int)(state.Percent ?? 0), state.Percent is null ? 0 : 100));
        };
        try
        {
            updateTimer.Start();
            await RunProfileFileWork("Создаём резервную копию…", "Обновлённая сборка добавлена в библиотеку.", async token =>
            {
                var progress = new Progress<int>();
                updated = source.Provider == PackProvider.Ftb
                    ? await library.UpdateFtbPackAsync(profile, reference, release,
                        (game, cancellation) => catalog.DownloadFtbPackAsync(pack, release, game, progress, cancellation), token)
                    : await library.UpdatePackAsync(profile, reference,
                        (path, cancellation) =>
                        {
                            transfer.Begin("Скачиваем архив обновления", download: true, size: release.Size);
                            return catalog.DownloadPackFileAsync(source.Provider, release, path, progress, cancellation);
                        },
                        (path, game, cancellation) => catalog.InstallCatalogArchiveAsync(source.Provider, path, game, key, progress, cancellation),
                        token);
            }, () => updated?.Id, cancellableUpdate: true);
        }
        finally
        {
            updateTimer.Stop();
        }
        if (updated is not null && SupportsLaunch(updated) && !IsProfileInstalled(updated))
            await InstallProfileAsync(updated);
    }

    private GameCatalog CreateInstallationCatalog()
    {
        string cache = library.DownloadCache;
        return new GameCatalog(GameDownloads)
        {
            DownloadCache = cache,
            RequestCurseFileAsync = (file, token) => CurseManualDownloadWindow.RequestAsync(this, file, cache, token),
            RequestCurseFilesAsync = (files, token) => CurseManualBatchWindow.RequestAsync(this, files, cache, token)
        };
    }

    private void ShowProfileProgress(GameProfile profile, VanillaInstaller.ProgressUpdate update)
    {
        if (!IsBusy)
            return;
        LibraryPage.ShowInstallProgress(profile.Id, update);
        InstallProgress.IsIndeterminate = update.Total == 0;
        if (update.Total > 0)
            InstallProgress.Maximum = update.Total;
        InstallProgress.Value = update.Completed;
        string stage = LauncherLanguage.Text(update.Stage);
        Status.Text = update.Total > 0 ? $"{stage} · {update.Completed} / {update.Total}" : stage;
    }

    private async void DeleteProfile(GameProfile profile)
    {
        if (IsBusy || !LauncherDialog.Confirm(this, "Переместить сборку в корзину?",
            string.Format(LauncherLanguage.Text("«{0}» попадёт в корзину Lunokub вместе с мирами и файлами. Восстановить сборку можно через меню «Папки»."), profile.Name),
            "В корзину"))
            return;

        await RunProfileFileWork("Перемещаем сборку в корзину…", "Сборка в корзине Lunokub. Восстановить её можно через меню «Папки».",
            _ =>
            {
                library.Recycle(profile);
                return Task.CompletedTask;
            });
    }

    private async void RestoreProfile()
    {
        if (IsBusy)
            return;

        Guid? id = null;
        await RunProfileFileWork("Проверяем корзину…", "Сборка восстановлена.", _ =>
        {
            id = library.RestoreLatest() ?? throw new IOException("Корзина Lunokub пуста.");
            return Task.CompletedTask;
        }, () => id);
    }

    private async Task RunProfileFileWork(string message, string success, Func<CancellationToken, Task> work,
        Func<Guid?>? select = null, bool cancellableUpdate = false)
    {
        if (IsBusy)
            return;

        using var update = cancellableUpdate ? CancellationTokenSource.CreateLinkedTokenSource(windowLifetime.Token) : null;
        activeProfileUpdate = update;
        profileFileWork = true;
        UpdateLaunchPanel();
        SetLaunchStatus(message);
        string? failure = null;
        PackFile? manual = null;
        try
        {
            CancellationToken token = update?.Token ?? windowLifetime.Token;
            await Task.Run(() => work(token), token);
        }
        catch (OperationCanceledException)
        {
            failure = "Операция отменена.";
        }
        catch (CurseManualFileException error)
        {
            failure = error.Message + " Укажите файл и повторите установку.";
            manual = error.File;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException or InvalidOperationException or InvalidDataException or Win32Exception or
            HttpRequestException or JsonException or KeyNotFoundException or FormatException)
        {
            failure = $"Не удалось выполнить операцию. {error.Message}";
        }
        finally
        {
            profileFileWork = false;
            activeProfileUpdate = null;
        }

        if (!IsVisible)
            return;
        Guid? selectedId = failure is null ? select?.Invoke() : null;
        LoadLibrary(selectedId ?? LibraryPage.SelectedProfile?.Id, reveal: selectedId is not null);
        if (selectedId is not null && LibraryPage.SelectedProfile is GameProfile selected)
            RememberProfile(selected);
        SetLaunchStatus(failure ?? success, warning: failure is not null);
        if (manual is not null)
        {
            manualCurseFile = manual;
            DiagnosisButton.Content = LauncherLanguage.Text("Указать файл…");
            DiagnosisButton.Visibility = Visibility.Visible;
        }
        WriteJournal(failure ?? success);
    }

    private void CreateProfileShortcut(GameProfile profile)
    {
        var picker = new SaveFileDialog { Filter = "Ярлык Windows (*.lnk)|*.lnk", DefaultExt = ".lnk", AddExtension = true,
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), FileName = $"Lunokub {profile.MinecraftVersion}.lnk" };
        if (picker.ShowDialog(this) != true)
            return;
        try
        {
            ProfileShortcut.Save(picker.FileName, profile, Path.Combine(AppContext.BaseDirectory, "Lunokub.exe"));
            SetLaunchStatus("Ярлык сборки сохранён.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or COMException or InvalidOperationException)
        {
            SetLaunchStatus($"Не удалось создать ярлык. {error.Message}", warning: true);
        }
    }

    private void OpenProfileFolder(GameProfile profile)
    {
        string path = library.FilesFolder(profile);
        if (!Directory.Exists(path))
        {
            LibraryPage.ShowFolderError("Папка профиля отсутствует. Возможно, её переместили или удалили.");
            return;
        }

        OpenDirectory(path);
    }

    private void OpenDirectory(string path, bool create = false)
    {
        try
        {
            if (create)
                Directory.CreateDirectory(path);
            using var folder = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException)
        {
            SetLaunchStatus($"Не удалось открыть папку. {error.Message}", warning: true);
        }
    }

    private void ProfileSelectionChanged(GameProfile? profile)
    {
        if (activeInstall is null && activeLaunch is null)
            UpdateLaunchPanel();
        else
            UpdatePlaytime();
        if (profile is not null)
            RememberProfile(profile);
    }

    private void UpdateLaunchPanel()
    {
        bool installing = activeInstall is not null;
        bool launching = activeLaunch is not null;
        LibraryPage.SetBusy(IsBusy, runningProfileId);
        LibraryPage.SetContinueProfile(profiles.Where(profile => profile.LastPlayed.HasValue)
            .OrderByDescending(profile => profile.LastPlayed).FirstOrDefault(IsProfileInstalled));
        RefreshButton.IsEnabled = !IsBusy && !refreshingCatalog;
        CancelInstallButton.Visibility = installing || (launching && gameProcess is null) || activeProfileUpdate is not null
            ? Visibility.Visible : Visibility.Collapsed;
        CancelInstallButton.IsEnabled = (activeInstall ?? activeLaunch ?? activeProfileUpdate)?.IsCancellationRequested == false;
        InstallProgress.Visibility = installing || activeProfileUpdate is not null ? Visibility.Visible : Visibility.Collapsed;
        UpdatePlaytime();

        if (!IsBusy)
        {
            string message = LibraryPage.SelectedProfile switch
            {
                null => profiles.Length == 0 ? "Добавьте первую игру." : "Выберите сборку.",
                { Pack: not null } profile => File.Exists(Path.Combine(library.FilesFolder(profile), profile.Pack.ArchiveName))
                    ? "Сборку можно установить из сохранённого архива."
                    : "Архив сборки не найден.",
                { HasGameContent: true } profile when !SupportsLaunch(profile) => "Файлы сборки готовы. Запуск с этим загрузчиком пока недоступен.",
                GameProfile profile when !SupportsLaunch(profile) => "Доступен запуск релизов Minecraft от 1.20.1 на Windows x64.",
                GameProfile profile when IsProfileInstalled(profile) => $"Локальный запуск · {LocalNickname}",
                GameProfile profile => $"Ожидает установки · {profile.Summary}"
            };
            SetLaunchStatus(message);
        }
    }

    private void UpdatePlaytime()
    {
        long liveSeconds = (long)(sessionClock?.Elapsed.TotalSeconds ?? 0);
        decimal total = profiles.Sum(profile => (decimal)Math.Max(0, profile.PlaySeconds)) + liveSeconds;
        TotalPlaytime.Text = $"{LauncherLanguage.Text("Общее время")} · {FormatPlaytime((long)Math.Min(total, long.MaxValue))}";
        var selected = LibraryPage.SelectedProfile;
        ProfilePlaytime.Visibility = selected is null ? Visibility.Collapsed : Visibility.Visible;
        if (selected is null)
            return;

        string last = selected.LastPlayed is DateTimeOffset launch ? launch.ToLocalTime().ToString("dd.MM.yyyy HH:mm") : "ещё не запускали";
        long session = selected.Id == runningProfileId ? liveSeconds : selected.LastSessionSeconds;
        decimal profileTotal = Math.Max(0, selected.PlaySeconds) + (selected.Id == runningProfileId ? (decimal)liveSeconds : 0);
        ProfilePlaytime.Text = $"{LauncherLanguage.Text("Последний запуск")} · {last}  |  {LauncherLanguage.Text("Сессия")} · {FormatPlaytime(session)}  |  {LauncherLanguage.Text("В сборке")} · {FormatPlaytime((long)Math.Min(profileTotal, long.MaxValue))}";
        int memory = (selected.Overrides?.Apply(settings) ?? settings).MaxMemoryMiB;
        ProfilePlaytime.Text += $"  |  RAM · {memory} МиБ";
        if (selected.RecommendedMemoryMiB is int recommended)
            ProfilePlaytime.Text += $" (рекомендуется {recommended} МиБ)";
        ProfilePlaytime.ToolTip = ProfilePlaytime.Text;
    }

    private static string FormatPlaytime(long seconds)
    {
        seconds = Math.Max(0, seconds);
        return seconds switch
        {
            >= 86400 => $"{Duration(seconds / 86400, "д")} {Duration(seconds / 3600 % 24, "ч")} {Duration(seconds / 60 % 60, "мин")}",
            >= 3600 => $"{Duration(seconds / 3600, "ч")} {Duration(seconds / 60 % 60, "мин")}",
            >= 60 => $"{Duration(seconds / 60, "мин")} {Duration(seconds % 60, "с")}",
            _ => Duration(seconds, "с")
        };

        static string Duration(long value, string unit) => $"{value} {LauncherLanguage.Text(unit)}";
    }

    private string LocalNickname => settings.DefaultPlayer ?? "Player";
    private bool IsBusy => activeInstall is not null || activeLaunch is not null || profileFileWork;

    private void RememberProfile(GameProfile profile)
    {
        if (!canRememberSelection || !settings.RememberProfile || profile.Id == settings.LastProfileId)
            return;

        var updated = settings with { LastProfileId = profile.Id };
        try
        {
            settingsStore.Save(updated);
            settings = updated;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            WriteJournal($"Не удалось запомнить профиль. {error.Message}");
        }
    }

    private static bool SupportsLaunch(GameProfile profile) =>
        VanillaInstaller.Supports(profile) || ModLoaderInstaller.Supports(profile);

    private bool IsProfileInstalled(GameProfile profile) => profile.Loader != ModLoader.Vanilla
        ? ModLoaderInstaller.FindInstallation(gameCache, profile) is not null &&
          installer.IsInstalled(ModLoaderInstaller.BaseProfile(profile))
        : installer.IsInstalled(profile);

    private async void ContinueProfile(GameProfile profile)
    {
        if (IsBusy || !IsProfileInstalled(profile))
            return;
        RefreshLibrary(profile.Id, reveal: true);
        RememberProfile(profile);
        await RunProfileAsync(profile);
    }

    private Task RunProfileAsync(GameProfile profile) =>
        !IsBusy && SupportsLaunch(profile) && IsProfileInstalled(profile)
            ? LaunchLocalGameAsync(profile) : Task.CompletedTask;

    private async void InstallSelectedProfile(GameProfile profile)
    {
        if (IsBusy)
            return;
        if (profile.Pack is PackReference source)
        {
            await InstallSavedArchiveAsync(profile, source);
            return;
        }
        if (SupportsLaunch(profile) && !IsProfileInstalled(profile))
            await InstallProfileAsync(profile);
    }

    private async Task<GameProfile> PrepareAppearanceAsync(GameProfile profile, CancellationToken token)
    {
        SetLaunchStatus("Готовим скин и плащ для Minecraft…");
        var catalog = new GameCatalog(GameDownloads) { DownloadCache = library.DownloadCache };
        string gameFolder = library.GameFolder(profile);
        LauncherSettings launchSettings = profile.Overrides?.Apply(settings) ?? settings;
        bool vanilla = profile.Loader == ModLoader.Vanilla;
        var candidate = vanilla ? profile with { Loader = ModLoader.Fabric, LoaderVersion = null } : profile;
        if (vanilla && !IsProfileInstalled(candidate))
        {
            var progress = new Progress<VanillaInstaller.ProgressUpdate>(update =>
            {
                if (!token.IsCancellationRequested && IsBusy)
                    ShowProfileProgress(candidate, update);
            });
            await Task.Run(() => modLoaderInstaller.InstallAsync(candidate, launchSettings, progress, QueueGameLog, token), token);
        }
        await Task.Run(() => InGameAppearance.EnsureModAsync(candidate, gameFolder, catalog, token), token);
        token.ThrowIfCancellationRequested();
        if (!vanilla)
            return profile;
        var updated = library.Update(profile, current => current with { Loader = candidate.Loader, LoaderVersion = null });
        LoadLibrary(LibraryPage.SelectedProfile?.Id ?? updated.Id);
        return updated;
    }

    private (string Message, bool Success)? ShowAppearanceSetup(Window owner)
    {
        if (IsBusy)
            return ("Закройте Minecraft или дождитесь окончания установки, чтобы подключить внешность.", false);
        GameProfile[] available = profiles.Where(profile => profile.Pack is null && IsProfileInstalled(profile))
            .OrderBy(profile => profile.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        var dialog = new AppearanceSetupWindow(available, LibraryPage.SelectedProfile, launching: false,
            async (profile, token) =>
            {
                profileFileWork = true;
                UpdateLaunchPanel();
                try
                {
                    return await PrepareAppearanceAsync(profile, token);
                }
                finally
                {
                    profileFileWork = false;
                    UpdateLaunchPanel();
                }
            }) { Owner = owner };
        if (dialog.ShowDialog() != true)
            return null;
        RememberAppearanceOffer();
        const string ready = "Внешность подключена. Скин и плащ применятся при следующем запуске.";
        SetLaunchStatus(ready);
        return (ready, true);
    }

    private void RememberAppearanceOffer()
    {
        if (settings.AppearanceOfferSeen)
            return;
        settings = settings with { AppearanceOfferSeen = true };
        try
        {
            settingsStore.Save(settings);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            WriteJournal($"Не удалось сохранить выбор внешности. {error.Message}");
        }
    }

    private async Task LaunchLocalGameAsync(GameProfile profile, QuickPlayTarget? target = null)
    {
        using var request = new CancellationTokenSource();
        activeLaunch = request;
        string player = LocalNickname;
        string gameFolder = library.GameFolder(profile);
        LauncherSettings launchSettings = profile.Overrides?.Apply(settings) ?? settings;
        UpdateLaunchPanel();
        SetLaunchStatus(string.Format(LauncherLanguage.Text("Подготавливаем Minecraft {0} для {1}…"), profile.MinecraftVersion, player));
        WriteJournal($"Локальный запуск «{profile.Name}» под ником {player}.");

        string outcome = "Minecraft закрыт.";
        bool failed = false;
        bool needsJava = false;
        LaunchDiagnosis? diagnostic = null;
        int observedStartupStage = 0;
        int displayedStartupStage = 0;
        WindowState? stateBeforeGame = null;
        try
        {
            PlayerAppearance appearance = new();
            try
            {
                var store = new CharacterStore(Path.Combine(settingsStore.DataDirectory, "character"));
                appearance = await Task.Run(() => store.Load(player), request.Token);
                if (InGameAppearance.HasTextures(appearance))
                {
                    ProfileFileEntry? installed = profile.Loader == ModLoader.Vanilla ? null :
                        await Task.Run(() => InGameAppearance.FindMod(profile, gameFolder, request.Token), request.Token);
                    if (installed is null && !settings.AppearanceOfferSeen)
                    {
                        RememberAppearanceOffer();
                        var setup = new AppearanceSetupWindow([profile], profile, launching: true,
                            async (selected, token) =>
                            {
                                using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, request.Token);
                                return await PrepareAppearanceAsync(selected, linked.Token);
                            }) { Owner = this };
                        if (setup.ShowDialog() == true && setup.ConnectedProfile is GameProfile updated)
                            profile = updated;
                        else
                            appearance = new();
                    }
                    else if (installed is not { Disabled: false })
                        appearance = new();
                }
            }
            catch (Exception error) when (AppearanceSetupWindow.IsSetupError(error))
            {
                WriteJournal($"Не удалось применить внешность. {error.Message}");
                appearance = new();
            }
            SetLaunchStatus("Проверяем моды перед запуском…");
            string[] warnings = await Task.Run(() => ModInspection.CheckForLaunch(new ProfileFiles(gameFolder), profile, request.Token), request.Token);
            request.Token.ThrowIfCancellationRequested();
            if (warnings.Length != 0 && !LauncherDialog.Confirm(this, "Проверка модов",
                    string.Join("\n", warnings.Take(8)) + (warnings.Length > 8 ? $"\n+{warnings.Length - 8}" : ""),
                    "Продолжить запуск"))
            {
                failed = true;
                diagnostic = new("Запуск остановлен после проверки модов.", LaunchRepair.Mods);
                outcome = diagnostic.Message;
            }
            else
            {
                using LocalGame game = await Task.Run(() => localGame.StartAsync(profile, gameFolder, player, launchSettings, line =>
                {
                    QueueGameLog(line);
                    if (line.StartsWith("Скачиваем Java ", StringComparison.Ordinal) ||
                        line.StartsWith("Проверяем и распаковываем Java ", StringComparison.Ordinal))
                        Dispatcher.BeginInvoke(() => { if (activeLaunch == request && gameProcess is null) SetLaunchStatus(line); });
                    int stage = DetectStartupStage(line);
                    if (stage > Volatile.Read(ref observedStartupStage))
                    {
                        int previous;
                        do { previous = Volatile.Read(ref observedStartupStage); }
                        while (stage > previous && Interlocked.CompareExchange(ref observedStartupStage, stage, previous) != previous);
                        if (stage > previous)
                            Dispatcher.BeginInvoke(() => RenderStartupStage(stage));
                    }
                    if (diagnostic is null && DescribeCrash(line) is LaunchDiagnosis explanation)
                        Interlocked.CompareExchange(ref diagnostic, explanation, null);
                }, request.Token, target, appearance));
                gameProcess = game.Process;
                runningProfileId = profile.Id;
                sessionClock = Stopwatch.StartNew();
                playtimeTimer.Start();
                UpdatePlayHistory(profile, current => current with { LastPlayed = DateTimeOffset.UtcNow, LastSessionSeconds = 0 });
                UpdateLaunchPanel();
                RenderStartupStage(Math.Max(1, Volatile.Read(ref observedStartupStage)));
                if (launchSettings.MinimizeOnLaunch && WindowState != WindowState.Minimized)
                {
                    stateBeforeGame = WindowState;
                    WindowState = WindowState.Minimized;
                }

                await game.Process.WaitForExitAsync();
                int exitCode = game.Process.ExitCode;
                failed = exitCode != 0;
                if (failed)
                    outcome = diagnostic?.Message ?? string.Format(LauncherLanguage.Text(
                        "Minecraft завершился с кодом {0}. Подробности в журнале."), exitCode);
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            outcome = "Подготовка запуска отменена.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or
                                       InvalidOperationException or JsonException or KeyNotFoundException or
                                       FormatException or ArgumentException or Win32Exception or HttpRequestException)
        {
            failed = true;
            outcome = error.Message;
            needsJava = error is GameJavaException;
        }
        finally
        {
            DrainGameLog();
            TimeSpan? elapsed = sessionClock?.Elapsed;
            playtimeTimer.Stop();
            sessionClock = null;
            if (elapsed is TimeSpan session)
                UpdatePlayHistory(profile, current => current.RecordSession(session));
            activeLaunch = null;
            gameProcess = null;
            runningProfileId = null;
            UpdateLaunchPanel();
        }
        WriteJournal(outcome);
        if (closeAfterGame)
        {
            Close();
            return;
        }
        if (failed)
            ShowFailure(profile, outcome, needsJava, diagnostic?.Repair ?? LaunchRepair.None);
        else
            SetLaunchStatus(outcome);
        if (launchSettings.RestoreAfterGame && stateBeforeGame is WindowState previous && WindowState == WindowState.Minimized)
            WindowState = previous;
        if (failed && !needsJava && launchSettings.ShowJournalOnCrash && IsVisible && diagnostic?.Message != "Запуск остановлен после проверки модов.")
        {
            if (WindowState == WindowState.Minimized)
                WindowState = WindowState.Normal;
            ShowJournal();
        }

        void RenderStartupStage(int stage)
        {
            if (activeLaunch != request || stage <= displayedStartupStage)
                return;
            displayedStartupStage = stage;
            SetLaunchStatus(stage switch
            {
                2 => "Загружаем моды и библиотеки…",
                3 => "Загружаем текстуры и звуки…",
                4 => $"{LauncherLanguage.Text("Игра готова")} · {player}",
                _ => $"{LauncherLanguage.Text("Запускаем Minecraft")} · {player}"
            });
        }
    }

    private static int DetectStartupStage(string line)
    {
        if (line.Contains("Minecraft resource reload: FINISHED", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Game startup took", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Preparing spawn area", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Joined the game", StringComparison.OrdinalIgnoreCase) ||
            (line.Contains("Created:", StringComparison.Ordinal) &&
             line.Contains("textures/atlas/gui.png-atlas", StringComparison.Ordinal)))
            return 4;
        if (line.Contains("Reloading ResourceManager", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Sound engine started", StringComparison.OrdinalIgnoreCase))
            return 3;
        if (line.Contains("ModLauncher", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Fabric Loader", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("FMLLoader", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Loading mods", StringComparison.OrdinalIgnoreCase))
            return 2;
        return 0;
    }

    private void UpdatePlayHistory(GameProfile profile, Func<GameProfile, GameProfile> apply)
    {
        try
        {
            library.Update(profile, apply);
            LoadLibrary(LibraryPage.SelectedProfile?.Id);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            WriteJournal($"Не удалось записать время игры. {error.Message}");
        }
    }

    private async void RepairInstall(GameProfile profile)
    {
        if (!IsBusy && IsProfileInstalled(profile))
            await InstallProfileAsync(profile, repair: true);
    }

    private async Task<bool> InstallProfileAsync(GameProfile profile, bool repair = false, CancellationToken queueToken = default)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(queueToken, windowLifetime.Token);
        activeInstall = request;
        UpdateLaunchPanel();
        CancelInstallButton.IsEnabled = true;
        InstallProgress.IsIndeterminate = true;
        InstallProgress.Value = 0;
        SetLaunchStatus("Подключаемся к Mojang…");
        WriteJournal($"Начата установка «{profile.Name}» ({profile.Summary}).");

        string? failure = null;
        string? detail = null;
        bool needsJava = false;
        var progress = new Progress<VanillaInstaller.ProgressUpdate>(update =>
        {
            if (activeInstall != request || request.IsCancellationRequested)
                return;
            ShowProfileProgress(profile, update);
        });

        try
        {
            var launchSettings = profile.Overrides?.Apply(settings) ?? settings;
            await Task.Run(async () =>
            {
                bool hasLoader = profile.Loader != ModLoader.Vanilla;
                var baseProfile = hasLoader ? ModLoaderInstaller.BaseProfile(profile) : profile;
                if (!hasLoader || repair || !installer.IsInstalled(baseProfile))
                    await installer.InstallAsync(baseProfile, progress, request.Token);
                if (hasLoader)
                    await modLoaderInstaller.InstallAsync(profile, launchSettings, progress, QueueGameLog, request.Token);
            });
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            failure = "Установка отменена. Проверенные файлы сохранены.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or HttpRequestException or
                                       InvalidDataException or JsonException or KeyNotFoundException or
                                       InvalidOperationException or FormatException or ArgumentException or OperationCanceledException or Win32Exception)
        {
            failure = "Не удалось установить игру.";
            detail = error.Message;
            needsJava = error is GameJavaException;
        }
        finally
        {
            activeInstall = null;
            RefreshLibrary(profile.Id);
            UpdateLaunchPanel();
        }

        if (failure is not null)
        {
            WriteJournal(detail is null ? failure : $"{failure} {detail}");
            string message = detail is null ? LauncherLanguage.Text(failure)
                : $"{LauncherLanguage.Text(failure)} {LauncherLanguage.Text(detail)}";
            if (detail is not null)
                ShowFailure(profile, message, needsJava);
            else
                SetLaunchStatus(message, warning: true);
            return false;
        }
        else
        {
            WriteJournal($"Файлы {profile.Summary} установлены.");
            SetLaunchStatus("Установка завершена. Можно запускать Minecraft.");
            return true;
        }
    }

    private void CancelInstall(object sender, RoutedEventArgs e)
    {
        if (activeInstall is not null)
            activeInstall.Cancel();
        else if (activeProfileUpdate is not null)
            activeProfileUpdate.Cancel();
        else if (gameProcess is null)
            activeLaunch?.Cancel();
        CancelInstallButton.IsEnabled = false;
        SetLaunchStatus("Останавливаем загрузку…");
    }

    private void SetLaunchStatus(string message, bool warning = false)
    {
        manualCurseFile = null;
        diagnosisProfile = null;
        launchRepair = LaunchRepair.None;
        DiagnosisButton.Visibility = Visibility.Collapsed;
        DiagnosisJournalButton.Visibility = Visibility.Collapsed;
        Status.Text = LauncherLanguage.Text(message);
        StatusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, warning ? "Warning" : "Mint");
        (UIElementAutomationPeer.FromElement(Status) ?? UIElementAutomationPeer.CreatePeerForElement(Status))
            ?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void ShowFailure(GameProfile profile, string message, bool needsJava, LaunchRepair repair = LaunchRepair.None)
    {
        SetLaunchStatus(message, warning: true);
        diagnosisProfile = profile;
        launchRepair = needsJava ? LaunchRepair.Java : repair;
        DiagnosisButton.Content = LauncherLanguage.Text(launchRepair switch
        {
            LaunchRepair.Java => "Настройки Java",
            LaunchRepair.Memory => "Настройки памяти",
            LaunchRepair.Mods => "Проверить моды",
            _ => "Журнал"
        });
        DiagnosisButton.Visibility = Visibility.Visible;
        DiagnosisJournalButton.Visibility = launchRepair == LaunchRepair.None ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void OpenDiagnosis(object sender, RoutedEventArgs e)
    {
        if (manualCurseFile is PackFile file)
        {
            var picker = new OpenFileDialog { Title = $"Укажите файл «{file.Title}»", FileName = file.Title, CheckFileExists = true };
            if (picker.ShowDialog(this) != true)
                return;
            try
            {
                await PackArchive.SupplyManualFileAsync(library.DownloadCache, file, picker.FileName, windowLifetime.Token);
                SetLaunchStatus("Файл проверен. Повторите установку, чтобы продолжить.");
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or OperationCanceledException)
            {
                SetLaunchStatus(error.Message, warning: true);
                manualCurseFile = file;
                DiagnosisButton.Visibility = Visibility.Visible;
            }
        }
        else if (diagnosisProfile is GameProfile profile && launchRepair != LaunchRepair.None)
        {
            if (launchRepair == LaunchRepair.Java && profile.Overrides?.Java is null)
                ShowSettings(java: true);
            else
                EditProfile(profile, focusGroup: false, focus: launchRepair);
        }
        else
            ShowJournal();
    }

    private void OpenGameJournal(object sender, RoutedEventArgs e) => ShowJournal();

    private enum LaunchRepair { None, Java, Memory, Mods }

    private sealed record LaunchDiagnosis(string Message, LaunchRepair Repair);

    private static LaunchDiagnosis? DescribeCrash(string line)
    {
        if (line.Contains("OutOfMemoryError", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Could not reserve enough space", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("paging file is too small", StringComparison.OrdinalIgnoreCase))
            return new("Minecraft не удалось выделить память. Проверьте лимит памяти в настройках запуска.", LaunchRepair.Memory);
        if (line.Contains("UnsupportedClassVersionError", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Unrecognized VM option", StringComparison.OrdinalIgnoreCase))
            return new("Java не подходит для запуска Minecraft. Проверьте версию Java и загрузчик сборки.", LaunchRepair.Java);
        if (line.Contains("ModResolutionException", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Incompatible mods found", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Missing or unsupported mandatory dependencies", StringComparison.OrdinalIgnoreCase))
            return new("Обнаружена несовместимость модов или отсутствует зависимость. Названия указаны в журнале.", LaunchRepair.Mods);
        if (line.Contains("GLFW error", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Failed to create window", StringComparison.OrdinalIgnoreCase))
            return new("Minecraft не смог открыть игровое окно. Подробности графической ошибки указаны в журнале.", LaunchRepair.None);
        return null;
    }

    protected override void OnClosed(EventArgs e)
    {
        meteorTimer.Stop();
        playtimeTimer.Stop();
        SaveJournalSnapshot();
        activeInstall?.Cancel();
        activeLaunch?.Cancel();
        windowLifetime.Cancel();
        // Not disposed: linked sources and downloads may still be unwinding,
        // and disposing the parent token source under them throws ObjectDisposedException.
        base.OnClosed(e);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (gameProcess is not null && sessionClock is not null)
        {
            closeAfterGame = true;
            e.Cancel = true;
            Hide();
        }
        base.OnClosing(e);
    }

    private void SaveJournalSnapshot()
    {
        try
        {
            Directory.CreateDirectory(LogsFolder);
            File.WriteAllLines(Path.Combine(LogsFolder, "launcher.log"), journal);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            WriteJournal($"Не удалось сохранить журнал. {error.Message}");
        }
    }

    private void WriteJournal(string message)
    {
        string timestamp = settings.UseSystemFormats
            ? DateTime.Now.ToString("T", CultureInfo.CurrentCulture)
            : DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        journal.Add($"[{timestamp}] {message}");
        if (journal.Count > 2500)
            journal.RemoveRange(0, 100);
    }

    private void QueueGameLog(string line)
    {
        if (Interlocked.Increment(ref queuedLogLines) > 2500)
        {
            Interlocked.Decrement(ref queuedLogLines);
            return;
        }

        pendingGameLog.Enqueue(line);
        ScheduleLogDrain();
    }

    private void ScheduleLogDrain()
    {
        if (Interlocked.Exchange(ref logDispatchScheduled, 1) == 0)
            Dispatcher.BeginInvoke(() => DrainGameLog(200), DispatcherPriority.Background);
    }

    private void DrainGameLog(int maxLines = 2500)
    {
        for (int i = 0; i < maxLines && pendingGameLog.TryDequeue(out string? line); i++)
        {
            Interlocked.Decrement(ref queuedLogLines);
            WriteJournal("[Minecraft] " + line);
        }

        Interlocked.Exchange(ref logDispatchScheduled, 0);
        if (!pendingGameLog.IsEmpty)
            ScheduleLogDrain();
    }

    private void ShowJournal() => ShowJournal(this);

    private void ShowJournal(Window owner)
    {
        new JournalWindow(string.Join(Environment.NewLine, journal)) { Owner = owner }.ShowDialog();
    }

    private void MinimizeWindow(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        if (FoldersLabel is null)
            return;

        Visibility labels = ActualWidth >= 800 ? Visibility.Visible : Visibility.Collapsed;
        FoldersLabel.Visibility = HelpLabel.Visibility = RefreshLabel.Visibility = labels;
    }

    private void ToggleMaximized(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized)
            SystemCommands.RestoreWindow(this);
        else
            SystemCommands.MaximizeWindow(this);
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        UpdateMeteorSchedule();
        if (MaximizeGlyph is null)
            return;

        bool maximized = WindowState == WindowState.Maximized;
        var title = maximized ? "Восстановить" : "Развернуть";
        MaximizeGlyph.Text = maximized ? "\uE923" : "\uE922";
        MaximizeButton.ToolTip = title;
        AutomationProperties.SetName(MaximizeButton, title);
    }

    private void CloseWindow(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(this);
}
