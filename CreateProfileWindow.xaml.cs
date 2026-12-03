using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using System.Xml;
using Microsoft.Win32;

namespace Lunokub;

public partial class CreateProfileWindow : Window
{
    private enum Source { Vanilla, Modrinth, CurseForge, Local, ATLauncher, Ftb, FtbLegacy, FtbImport, Technic }
    private sealed record LoaderOption(ModLoader Loader)
    {
        public string Label => Loader == ModLoader.Vanilla ? "Без загрузчика" : Loader.ToString();
    }

    private readonly ProfileLibrary library;
    private readonly GameCatalog catalog;
    private readonly HttpClient http;
    private MinecraftVersionEntry[] versions = [];
    private Source source;
    private string suggestedName = "";
    private string? importPath;
    private PackGame? imported;
    private FtbLocalImport? ftbImport;
    private PackFile? pendingPackFile;
    private bool resumeCreation;
    private readonly string? curseForgeKey = CatalogCredential.Read();
    private readonly Dictionary<PackProvider, CatalogOption[]> themesByProvider = [];
    private bool updatingPackFilters;
    private sealed record SortOption(PackSort Sort, string SourceLabel)
    {
        public string Label => LauncherLanguage.Text(SourceLabel);
    }
    private CancellationTokenSource? activeQuery;
    private CancellationTokenSource? packListing;
    private readonly ObservableCollection<CatalogPack> packResults = [];
    private readonly HashSet<string> shownPackIds = new(StringComparer.Ordinal);
    private int? nextPackOffset;
    private PackSearch? activePackSearch;
    private bool loadingPacks;
    private CancellationTokenSource? activeLoaderQuery;
    private CancellationTokenSource? categoryQuery;
    private CancellationTokenSource? creation;
    private readonly Dictionary<(string, ModLoader), LoaderRelease[]> loaderCache = [];
    private readonly Dictionary<(string, ModLoader), string?> loaderSelections = [];
    private LoaderRelease[] loaderReleases = [];
    private (string, ModLoader)? loaderContext;
    private bool updatingLoaders;
    private bool updatingVersions;

    internal GameProfile? CreatedProfile { get; private set; }
    internal PackInstallJob? QueuedJob { get; private set; }
    internal bool QueueDownloads { get; init; }

    internal CreateProfileWindow(ProfileLibrary library, HttpClient http, MinecraftVersionEntry[]? refreshedVersions = null)
    {
        this.library = library;
        this.http = http;
        catalog = new GameCatalog(http)
        {
            DownloadCache = library.DownloadCache,
            RequestCurseFileAsync = (file, token) => CurseManualDownloadWindow.RequestAsync(this, file, library.DownloadCache, token),
            RequestCurseFilesAsync = (files, token) => CurseManualBatchWindow.RequestAsync(this, files, library.DownloadCache, token)
        };
        InitializeComponent();
        Packs.ItemsSource = packResults;
        Packs.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(PackScrollChanged));
        ProfileGroup.ItemsSource = library.Load(out _).Select(profile => profile.Group)
            .Where(group => !string.IsNullOrWhiteSpace(group)).Distinct(StringComparer.CurrentCultureIgnoreCase)
            .Order(StringComparer.CurrentCultureIgnoreCase).ToArray();
        versions = refreshedVersions ?? GameCatalog.OfflineVersions();
        FilterVersions();
        VersionStatus.Text = refreshedVersions is null
            ? "Локальный список. Его можно обновить из Mojang, Forge и Fabric."
            : "Загружен обновлённый список версий.";
    }

    private PackProvider? CurrentProvider => source switch
    {
        Source.Modrinth => PackProvider.Modrinth, Source.CurseForge => PackProvider.CurseForge,
        Source.ATLauncher => PackProvider.ATLauncher, Source.Ftb => PackProvider.Ftb,
        Source.FtbLegacy => PackProvider.FtbLegacy, Source.Technic => PackProvider.Technic, _ => null
    };

    private static string ProviderTitle(PackProvider provider) => provider switch
    {
        PackProvider.Ftb => "FTB", PackProvider.FtbLegacy => "FTB Legacy", _ => provider.ToString()
    };

    private async void ChangeSource(object sender, RoutedEventArgs e)
    {
        var next = (Source)int.Parse((string)((RadioButton)sender).Tag, CultureInfo.InvariantCulture);
        if (source == next)
            return;

        activeQuery?.Cancel();
        activeQuery = null;
        packListing?.Cancel();
        packListing = null;
        activePackSearch = null;
        nextPackOffset = null;
        loadingPacks = false;
        categoryQuery?.Cancel();
        categoryQuery = null;
        activeLoaderQuery?.Cancel();
        StoreLoaderSelection();
        loaderContext = null;
        RefreshButton.IsEnabled = true;
        source = next;
        ResetPackRetry();
        var provider = CurrentProvider;
        VersionStatus.Visibility = VanillaPage.Visibility = source == Source.Vanilla ? Visibility.Visible : Visibility.Collapsed;
        CatalogPage.Visibility = provider is not null ? Visibility.Visible : Visibility.Collapsed;
        ImportPage.Visibility = source == Source.Local ? Visibility.Visible : Visibility.Collapsed;
        FtbImportPage.Visibility = source == Source.FtbImport ? Visibility.Visible : Visibility.Collapsed;
        LauncherAppearance.Enter(Panels, 115);

        if (source == Source.Vanilla)
            _ = UpdateLoaderVersionsAsync();
        else
            Suggest(source switch { Source.Local => imported?.Name ?? "", Source.FtbImport => ftbImport?.Name ?? "", _ => "" });

        ShowError(null);
        UpdateAction();
        if (provider is PackProvider service)
        {
            TechnicUnavailable.Visibility = Visibility.Collapsed;
            CatalogFilters.Visibility = CatalogResults.Visibility = Visibility.Visible;
            CatalogHeading.Text = ProviderTitle(service);
            PackSearch.Clear();
            InitializePackFilters(service);
            await Task.WhenAll(SearchAsync(), LoadProviderThemesAsync(service));
        }
    }

    private void InitializePackFilters(PackProvider provider)
    {
        updatingPackFilters = true;
        try
        {
            PackMinecraft.ItemsSource = new[] { new CatalogOption("", LauncherLanguage.Text("Все версии")) }
                .Concat(versions.Where(version => version.Kind == "release").Select(version => new CatalogOption(version.Id, version.Id))).ToArray();
            PackMinecraft.SelectedIndex = 0;
            PackMinecraft.IsEnabled = provider != PackProvider.Technic;
            PackSortPicker.ItemsSource = provider switch
            {
                PackProvider.Technic => new[] { new SortOption(PackSort.Relevance, "По каталогу") },
                PackProvider.ATLauncher or PackProvider.FtbLegacy => new[] { new SortOption(PackSort.Relevance, "По каталогу"),
                    new SortOption(PackSort.Updated, "Обновлённые") },
                _ => new[] { new SortOption(PackSort.Popular, "Популярные"), new SortOption(PackSort.Updated, "Обновлённые"),
                    new SortOption(PackSort.Newest, "Новые"),
                    new SortOption(PackSort.Relevance, provider == PackProvider.CurseForge ? "По каталогу" : "По релевантности") }
            };
            PackSortPicker.SelectedIndex = 0;
            PackSortPicker.IsEnabled = PackSortPicker.Items.Count > 1;
            PackCategory.ItemsSource = new[] { new CatalogOption("", LauncherLanguage.Text("Все темы")) }
                .Concat(themesByProvider.GetValueOrDefault(provider) ?? []).ToArray();
            PackCategory.SelectedIndex = 0;
            PackCategory.IsEnabled = PackCategory.Items.Count > 1;
        }
        finally
        {
            updatingPackFilters = false;
        }
    }

    private async void RefreshVersions(object sender, RoutedEventArgs e)
    {
        RefreshButton.IsEnabled = false;
        VersionStatus.Text = "Обновляем список…";
        await RunQueryAsync(async token =>
        {
            var updated = await catalog.RefreshVersionsAsync(token);
            token.ThrowIfCancellationRequested();
            versions = updated;
            FilterVersions();
            VersionStatus.Text = "Список обновлён.";
        }, message => VersionStatus.Text = $"{message} Доступен локальный список.");
        RefreshButton.IsEnabled = true;
    }

    private void FilterChanged(object sender, RoutedEventArgs e)
    {
        if (Versions is not null)
            FilterVersions();
    }

    private void FilterVersions()
    {
        string? selected = (Versions.SelectedItem as MinecraftVersionEntry)?.Id;
        string query = VersionSearch.Text.Trim();
        bool forge = FilterForge.IsChecked == true;
        bool fabric = FilterFabric.IsChecked == true;
        bool opti = FilterOptiFabric.IsChecked == true;
        var matches = versions.Where(entry =>
            (entry.Kind switch
            {
                "release" => Releases.IsChecked == true,
                "snapshot" => Snapshots.IsChecked == true,
                "old_beta" => Betas.IsChecked == true,
                "old_alpha" => Alphas.IsChecked == true,
                _ => Archives.IsChecked == true
            }) &&
            entry.Id.Contains(query, StringComparison.OrdinalIgnoreCase) &&
            ((!forge && !fabric && !opti) || (forge && entry.Forge) || (fabric && entry.Fabric) || (opti && entry.OptiFabric)))
            .OrderByDescending(entry => entry.Id.Equals(query, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        updatingVersions = true;
        try
        {
            Versions.ItemsSource = matches;
            Versions.SelectedItem = matches.FirstOrDefault(entry => entry.Id.Equals(query, StringComparison.OrdinalIgnoreCase))
                ?? matches.FirstOrDefault(entry => entry.Id == selected) ?? matches.FirstOrDefault();
        }
        finally
        {
            updatingVersions = false;
        }
        if (Versions.SelectedItem is MinecraftVersionEntry match)
            Versions.ScrollIntoView(match);
        ShowError(null);
        UpdateMinecraftSelection();
    }

    private void VersionSelected(object sender, SelectionChangedEventArgs e)
    {
        if (!updatingVersions && LoaderPicker is not null)
            UpdateMinecraftSelection();
    }

    private void UpdateMinecraftSelection()
    {
        var entry = Versions.SelectedItem as MinecraftVersionEntry;
        var previous = (LoaderPicker.SelectedItem as LoaderOption)?.Loader;
        var options = entry?.Options.Select(loader => new LoaderOption(loader)).ToArray() ?? [];
        updatingLoaders = true;
        LoaderPicker.ItemsSource = options;
        LoaderPicker.SelectedItem = options.FirstOrDefault(option => option.Loader == previous) ?? options.FirstOrDefault();
        updatingLoaders = false;
        _ = UpdateLoaderVersionsAsync();
        UpdateAction();
    }

    private void LoaderSelected(object sender, SelectionChangedEventArgs e)
    {
        if (updatingLoaders)
            return;

        _ = UpdateLoaderVersionsAsync();
        UpdateAction();
    }

    private async void RefreshLoader(object sender, RoutedEventArgs e) => await UpdateLoaderVersionsAsync(refresh: true);

    private void FilterLoaderVersions(object sender, TextChangedEventArgs e) => ApplyLoaderFilter();

    private void ApplyLoaderFilter(string? preferred = null)
    {
        if (LoaderVersions is null || LoaderSearch is null)
            return;

        preferred ??= (LoaderVersions.SelectedItem as LoaderRelease)?.Version;
        var query = LoaderSearch.Text.Trim();
        var available = loaderReleases.Where(release => release.Version == preferred ||
            release.Version?.Contains(query, StringComparison.OrdinalIgnoreCase) == true);
        var choices = new[] { new LoaderRelease(null) }.Concat(available).ToArray();
        LoaderVersions.ItemsSource = choices;
        LoaderVersions.SelectedItem = choices.FirstOrDefault(choice => choice.Version == preferred) ?? choices[0];
    }

    private void StoreLoaderSelection()
    {
        if (loaderContext is { } current && loaderReleases.Length > 0 && LoaderVersions.SelectedItem is LoaderRelease selected)
            loaderSelections[current] = selected.Version;
    }

    private async Task UpdateLoaderVersionsAsync(bool refresh = false)
    {
        if (LoaderHint is null || source != Source.Vanilla)
            return;

        var entry = Versions.SelectedItem as MinecraftVersionEntry;
        var option = LoaderPicker.SelectedItem as LoaderOption;
        var context = entry is null || option is null ? ((string, ModLoader)?)null : (entry.Id, option.Loader);
        if (context == loaderContext && context is not null && !refresh)
            return;

        bool sameSelection = context == loaderContext;
        StoreLoaderSelection();
        loaderContext = context;
        activeLoaderQuery?.Cancel();
        activeLoaderQuery = null;
        loaderReleases = [];
        if (!sameSelection)
            LoaderSearch.Clear();
        ApplyLoaderFilter();

        bool showVersions = option is not null && option.Loader != ModLoader.Vanilla;
        LoaderOverview.Visibility = showVersions ? Visibility.Collapsed : Visibility.Visible;
        LoaderSearchPanel.Visibility = LoaderVersions.Visibility = showVersions ? Visibility.Visible : Visibility.Collapsed;
        LoaderStatus.Text = "";
        LoaderHeading.Text = showVersions
            ? option!.Loader == ModLoader.OptiFabric ? "Версии Fabric для OptiFabric" : $"Версии {option.Loader}"
            : "Установка";
        if (context is not { } target || entry is null || option is null)
        {
            LoaderHint.Text = "Версий Minecraft с такими фильтрами нет.";
            return;
        }
        loaderSelections.TryGetValue(target, out string? preferred);

        Suggest(option.Loader == ModLoader.Vanilla ? $"Vanilla {entry.Id}" : $"{option.Loader} {entry.Id}");
        if (!showVersions)
        {
            LoaderHint.Text = entry.Kind == "release" && Version.TryParse(entry.Id, out var version) && version >= new Version(1, 21)
                ? $"Minecraft {entry.Id} без модлоадера. После добавления его можно установить из библиотеки."
                : $"Minecraft {entry.Id} без модлоадера. Эта версия пока доступна только для сохранения профиля.";
            return;
        }

        if (!refresh && loaderCache.TryGetValue(target, out var cached))
        {
            ShowLoaderReleases(cached, preferred);
            return;
        }

        using var request = new CancellationTokenSource();
        activeLoaderQuery = request;
        LoaderStatus.Text = "Загружаем версии загрузчика…";
        RefreshLoaderButton.IsEnabled = false;
        try
        {
            var releases = await catalog.LoaderReleasesAsync(target.Item1, target.Item2, request.Token);
            request.Token.ThrowIfCancellationRequested();
            loaderCache[target] = releases;
            ShowLoaderReleases(releases, preferred);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
        }
        catch (Exception error) when (IsOperationError(error))
        {
            if (activeLoaderQuery != request)
                return;
            if (loaderCache.TryGetValue(target, out var previous))
                ShowLoaderReleases(previous, preferred);
            LoaderStatus.Text = "Не удалось обновить версии загрузчика.";
        }
        finally
        {
            if (activeLoaderQuery == request)
            {
                activeLoaderQuery = null;
                RefreshLoaderButton.IsEnabled = true;
            }
        }
    }

    private void ShowLoaderReleases(LoaderRelease[] releases, string? preferred)
    {
        loaderReleases = releases;
        ApplyLoaderFilter(preferred);
        RefreshLoaderButton.IsEnabled = true;
        LoaderStatus.Text = releases.Length == 0 ? "Подходящих версий загрузчика нет."
            : loaderContext?.Item2 is ModLoader.NeoForge or ModLoader.Forge or ModLoader.Fabric ? "Загрузчик установится при первом запуске профиля."
            : "Версия сохранится в профиле. Установка загрузчика пока недоступна.";
    }

    private async void SearchPacks(object sender, RoutedEventArgs e) => await SearchAsync();

    private async void PackFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!updatingPackFilters && CurrentProvider is not null)
            await SearchAsync();
    }

    private async void SearchOnEnter(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await SearchAsync();
    }

    private PackSearch CurrentSearch() => new(PackSearch.Text.Trim(),
        (PackMinecraft.SelectedItem as CatalogOption)?.Id, (PackCategory.SelectedItem as CatalogOption)?.Id,
        (PackSortPicker.SelectedItem as SortOption)?.Sort ?? PackSort.Popular);

    private async Task SearchAsync()
    {
        if (CurrentProvider is not PackProvider provider)
            return;

        activeQuery?.Cancel();
        packListing?.Cancel();
        packListing = null;
        loadingPacks = false;
        nextPackOffset = null;
        activePackSearch = CurrentSearch();
        packResults.Clear();
        shownPackIds.Clear();
        PackReleases.ItemsSource = null;
        PackTitle.Text = LauncherLanguage.Text("Версия сборки");
        PackDescription.Text = "";
        PackLink.Visibility = Visibility.Visible;
        PackStatus.Text = LauncherLanguage.Text("Выберите сборку из списка.");
        ShowError(null);
        UpdateAction();
        if (provider == PackProvider.Technic && !GameCatalog.HasTechnicConfiguration)
        {
            ShowTechnicUnavailable("Доступ к API Technic для Lunokub пока не настроен.");
            return;
        }
        await LoadPackPageAsync(provider, activePackSearch, 0);
    }

    private async void PackScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.OriginalSource is ScrollViewer scroll && e.VerticalChange > 0 &&
            scroll.ScrollableHeight - scroll.VerticalOffset <= 105 && LoadMorePacksButton.IsEnabled)
            await LoadNextPackPageAsync();
    }

    private async void LoadMorePacks(object sender, RoutedEventArgs e) => await LoadNextPackPageAsync();

    private async Task LoadNextPackPageAsync()
    {
        if (!loadingPacks && nextPackOffset is int offset && activePackSearch is PackSearch search && CurrentProvider is PackProvider provider)
            await LoadPackPageAsync(provider, search, offset);
    }

    private async Task LoadPackPageAsync(PackProvider provider, PackSearch search, int offset)
    {
        using var request = new CancellationTokenSource();
        packListing = request;
        loadingPacks = true;
        LoadMorePacksButton.IsEnabled = false;
        PackListMessage.Text = LauncherLanguage.Text(offset == 0 ? "Загружаем каталог…" : "Загружаем ещё сборки…");
        try
        {
            string? key = provider == PackProvider.CurseForge ? curseForgeKey : null;
            var results = await catalog.SearchPageAsync(provider, search, key, offset, request.Token);
            request.Token.ThrowIfCancellationRequested();
            foreach (var pack in results.Packs)
            {
                if (shownPackIds.Add(pack.Id))
                    packResults.Add(pack);
            }
            nextPackOffset = results.NextOffset;
            PackListMessage.Text = packResults.Count == 0
                ? LauncherLanguage.Text(nextPackOffset is null ? "Сборок с такими фильтрами нет." : "На этой странице нет подходящих сборок.")
                : string.Format(LauncherLanguage.Text(nextPackOffset is null ? "Сборок в списке · {0} · Конец списка" : "Сборок в списке · {0}"), packResults.Count);
            if (provider == PackProvider.Ftb && string.IsNullOrEmpty(search.Category))
                await LoadPackCategoriesAsync(provider, key, packResults.ToArray(), request.Token);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
        }
        catch (TechnicAccessException error)
        {
            if (packListing == request)
                ShowTechnicUnavailable(error.Message);
        }
        catch (Exception error) when (IsOperationError(error))
        {
            if (packListing == request)
            {
                nextPackOffset = offset;
                PackListMessage.Text = LauncherLanguage.Text(error is InvalidOperationException ? error.Message : "Не удалось загрузить каталог.");
            }
        }
        finally
        {
            if (packListing == request)
            {
                packListing = null;
                loadingPacks = false;
                LoadMorePacksButton.Visibility = nextPackOffset is not null ? Visibility.Visible : Visibility.Collapsed;
                LoadMorePacksButton.IsEnabled = nextPackOffset is not null;
                LoadMorePacksButton.Content = LauncherLanguage.Text(nextPackOffset == 0 ? "Повторить" : "Загрузить ещё");
            }
        }
    }

    private void ShowTechnicUnavailable(string message)
    {
        nextPackOffset = null;
        LoadMorePacksButton.Visibility = Visibility.Collapsed;
        LoadMorePacksButton.IsEnabled = false;
        CatalogFilters.Visibility = CatalogResults.Visibility = Visibility.Collapsed;
        TechnicUnavailableReason.Text = message;
        TechnicUnavailable.Visibility = Visibility.Visible;
    }

    private async Task LoadProviderThemesAsync(PackProvider provider)
    {
        if (provider is not (PackProvider.Modrinth or PackProvider.CurseForge))
            return;

        using var request = new CancellationTokenSource();
        categoryQuery = request;
        try
        {
            await LoadPackCategoriesAsync(provider, provider == PackProvider.CurseForge ? curseForgeKey : null, [], request.Token);
        }
        finally
        {
            if (categoryQuery == request)
                categoryQuery = null;
        }
    }

    private async Task LoadPackCategoriesAsync(PackProvider provider, string? key, CatalogPack[] results, CancellationToken token)
    {
        CatalogOption[] categories;
        try
        {
            categories = provider == PackProvider.Ftb
                ? results.SelectMany(pack => pack.Themes ?? []).Where(theme => !string.IsNullOrEmpty(theme))
                    .Distinct(StringComparer.OrdinalIgnoreCase).Select(theme => new CatalogOption(theme, theme)).ToArray()
                : themesByProvider.TryGetValue(provider, out var saved) ? saved : await catalog.PackCategoriesAsync(provider, key, token);
        }
        catch (Exception error) when (IsOperationError(error))
        {
            return;
        }

        if (token.IsCancellationRequested || categories.Length == 0)
            return;
        themesByProvider[provider] = categories;
        var selected = (PackCategory.SelectedItem as CatalogOption)?.Id;
        updatingPackFilters = true;
        try
        {
            var items = new[] { new CatalogOption("", LauncherLanguage.Text("Все темы")) }
                .Concat(categories.Select(category => category with { Label = ThemeLabel(category.Label) })
                    .OrderBy(category => category.Label, StringComparer.CurrentCultureIgnoreCase)).ToArray();
            PackCategory.ItemsSource = items;
            PackCategory.SelectedItem = items.FirstOrDefault(category => category.Id == selected) ?? items[0];
            PackCategory.IsEnabled = true;
        }
        finally
        {
            updatingPackFilters = false;
        }
    }

    private static string ThemeLabel(string name) => LauncherLanguage.Text(name.ToLowerInvariant() switch
    {
        "adventure" => "Приключения", "combat" => "Сражения", "magic" => "Магия", "quests" => "Квесты",
        "technology" or "tech" => "Технологии", "challenging" or "expert" => "Сложные", "lightweight" => "Лёгкие",
        "multiplayer" => "Мультиплеер", "optimization" => "Оптимизация", "kitchen-sink" => "Разное", _ => name
    });

    private async void PackSelected(object sender, SelectionChangedEventArgs e)
    {
        if (Packs.SelectedItem is not CatalogPack pack)
            return;

        string? key = pack.Provider == PackProvider.CurseForge ? curseForgeKey : null;
        PackTitle.Text = pack.Title;
        PackDescription.Text = pack.Description;
        PackReleases.ItemsSource = null;
        PackStatus.Text = LauncherLanguage.Text("Загружаем версии сборки…");
        Suggest(pack.Title);
        UpdateAction();
        string? minecraft = CurrentSearch().Minecraft;
        await RunQueryAsync(async token =>
        {
            var releases = await catalog.ReleasesAsync(pack, key, token, minecraft);
            token.ThrowIfCancellationRequested();
            PackReleases.ItemsSource = releases;
            if (releases.Length == 0)
                PackStatus.Text = LauncherLanguage.Text(pack.Provider is PackProvider.Modrinth or PackProvider.CurseForge
                    ? "Подходящих файлов для клиента нет."
                    : "За установкой этой сборки можно перейти в официальный каталог.");
            else
                PackReleases.SelectedItem = releases.FirstOrDefault(file => file.CanDownload) ?? releases[0];
        }, message => PackStatus.Text = LauncherLanguage.Text(message));
    }

    private void PackReleaseSelected(object sender, SelectionChangedEventArgs e)
    {
        ResetPackRetry();
        if (PackReleases.SelectedItem is PackFile file && Packs.SelectedItem is CatalogPack pack)
        {
            PackStatus.Text = LauncherLanguage.Text(pack.Provider == PackProvider.Ftb || (pack.Provider == PackProvider.FtbLegacy && file.DownloadUrl is not null)
                ? "Файлы этой версии можно скачать. Для запуска понадобится поддержка её модлоадера."
                : file.CanDownload
                ? "Файлы и настройки сборки будут установлены в отдельный профиль."
                : pack.Provider is PackProvider.Modrinth or PackProvider.CurseForge
                    ? "Для этого файла нет проверяемой загрузки. Выберите другую версию или добавьте архив вручную."
                    : "Эту версию можно открыть в официальном каталоге.");
        }
        UpdateAction();
    }

    private void OpenPackPage(object sender, RoutedEventArgs e)
    {
        var selected = Packs.SelectedItem as CatalogPack;
        string? fallback = CurrentProvider switch
        {
            PackProvider.Modrinth => "https://modrinth.com/modpacks",
            PackProvider.CurseForge => "https://www.curseforge.com/minecraft/search?class=modpacks",
            PackProvider.ATLauncher => "https://atlauncher.com/packs",
            PackProvider.Ftb or PackProvider.FtbLegacy => "https://www.feed-the-beast.com/modpacks",
            PackProvider.Technic => "https://www.technicpack.net/modpacks",
            _ => null
        };
        if ((LauncherRelease.Https(selected?.ProjectUrl) ?? LauncherRelease.Https(fallback)) is not Uri uri)
            return;
        try
        {
            using var browser = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Win32Exception error)
        {
            ShowError($"Не удалось открыть каталог. {error.Message}");
        }
    }

    private void ChooseFtbFolder(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = "Папка экземпляра FTB App" };
        if (ftbImport is not null)
            picker.InitialDirectory = ftbImport.Folder;
        else
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string? existing = new[] { Path.Combine(local, ".ftba", "instances"), Path.Combine(home, ".ftba", "instances") }
                .FirstOrDefault(Directory.Exists);
            if (existing is not null)
                picker.InitialDirectory = existing;
        }
        if (picker.ShowDialog(this) != true)
            return;

        ShowError(null);
        try
        {
            ftbImport = FtbLocalImport.Read(picker.FolderName);
            FtbImportPath.Text = ftbImport.Folder;
            FtbImportInfo.Text = $"{ftbImport.Name} · Minecraft {ftbImport.Minecraft} · {ftbImport.Loader}";
            Suggest(ftbImport.Name);
        }
        catch (Exception error) when (IsOperationError(error))
        {
            ftbImport = null;
            FtbImportPath.Clear();
            FtbImportInfo.Text = "";
            ShowError(error is InvalidDataException ? error.Message : "Не удалось прочитать папку экземпляра FTB App.");
        }
        UpdateAction();
    }

    private void ChooseArchive(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog
        {
            Filter = "Архивы сборок (*.mrpack;*.zip)|*.mrpack;*.zip",
            Title = "Выберите архив сборки", CheckFileExists = true
        };
        if (picker.ShowDialog(this) != true)
            return;
        ShowError(null);
        try
        {
            var archive = PackArchive.Read(picker.FileName);
            importPath = picker.FileName;
            imported = archive;
            ArchivePath.Text = picker.FileName;
            Suggest(archive.Name);
            ArchiveInfo.Text = $"{archive.Name} · Minecraft {archive.Minecraft} · {archive.Loader}. " +
                               "Моды и настройки будут установлены в папку нового профиля.";
        }
        catch (Exception error) when (IsOperationError(error))
        {
            imported = null;
            importPath = null;
            ArchivePath.Clear();
            ArchiveInfo.Text = "";
            ShowError(error is InvalidDataException ? error.Message : "Не удалось прочитать манифест выбранного архива.");
        }
        UpdateAction();
    }

    private async void Create(object sender, RoutedEventArgs e)
    {
        if (creation is not null)
            return;
        string name = ProfileName.Text.Trim();
        string group = ProfileGroup.Text.Trim();
        if (!GameProfile.IsValidName(name))
        {
            ShowError("Введите имя профиля (до 64 символов).");
            ProfileName.Focus();
            return;
        }
        if (group.Length > 48 || group.Any(char.IsControl))
        {
            ShowError("Имя группы должно содержать не более 48 символов.");
            ProfileGroup.Focus();
            return;
        }

        if (QueueDownloads && CatalogPage.IsVisible && Packs.SelectedItem is CatalogPack selectedPack &&
            PackReleases.SelectedItem is PackFile selectedFile &&
            (selectedFile.CanDownload || selectedPack.Provider is PackProvider.Ftb or PackProvider.FtbLegacy))
        {
            QueuedJob = new PackInstallJob(Guid.NewGuid(), name, group, library.RootPath, selectedPack, selectedFile);
            DialogResult = true;
            return;
        }

        PackReference? reference = null;
        PackReference? installedSource = null;
        Func<string, CancellationToken, Task>? writePack = null;
        string version;
        ModLoader loader;
        string? loaderVersion = null;
        string? iconUrl = null;
        Func<string, CancellationToken, Task>? writeGame = null;
        Func<string, string, CancellationToken, Task>? installArchive = null;
        var transfer = new PackInstallProgress();
        var progress = new Progress<int>();

        if (source == Source.Vanilla && Versions.SelectedItem is MinecraftVersionEntry entry && LoaderPicker.SelectedItem is LoaderOption selected)
        {
            version = entry.Id;
            loader = selected.Loader;
            loaderVersion = (LoaderVersions.SelectedItem as LoaderRelease)?.Version;
        }
        else if (source == Source.Local && imported is PackGame archive && importPath is string path)
        {
            version = archive.Minecraft;
            loader = archive.Loader;
            reference = new PackReference(archive.Provider, "", "", archive.Release);
            writePack = (destination, token) =>
            {
                transfer.Begin("Копируем архив сборки…");
                return PackArchive.CopyAsync(path, destination, token);
            };
            string? key = curseForgeKey;
            installArchive = (archivePath, gamePath, token) =>
                catalog.InstallCatalogArchiveAsync(archive.Provider, archivePath, gamePath, key, progress, token);
        }
        else if (source == Source.FtbImport && ftbImport is FtbLocalImport sourceFolder)
        {
            version = sourceFolder.Minecraft;
            loader = sourceFolder.Loader;
            loaderVersion = sourceFolder.LoaderVersion;
            writeGame = (destination, token) =>
            {
                transfer.Begin("Копируем файлы экземпляра FTB App…");
                return sourceFolder.CopyAsync(destination, token);
            };
        }
        else if (CatalogPage.IsVisible && Packs.SelectedItem is CatalogPack { Provider: PackProvider.Ftb } ftbPack &&
                 PackReleases.SelectedItem is PackFile ftbVersion)
        {
            version = ftbVersion.Minecraft;
            loader = ftbVersion.Loader;
            loaderVersion = loader == ModLoader.Vanilla ? null : ftbVersion.LoaderVersion;
            iconUrl = ftbPack.IconUrl;
            installedSource = new PackReference(PackProvider.Ftb, ftbPack.Id, ftbVersion.Id, ftbVersion.Title);
            writeGame = (destination, token) => catalog.DownloadFtbPackAsync(ftbPack, ftbVersion, destination, progress, token);
        }
        else if (CatalogPage.IsVisible && Packs.SelectedItem is CatalogPack { Provider: PackProvider.FtbLegacy } legacyPack &&
                 PackReleases.SelectedItem is PackFile { DownloadUrl: not null } legacyVersion)
        {
            version = legacyVersion.Minecraft;
            loader = legacyVersion.Loader;
            iconUrl = legacyPack.IconUrl;
            writeGame = (destination, token) => catalog.DownloadLegacyPackAsync(legacyVersion, destination, progress, token);
        }
        else if (CatalogPage.IsVisible && Packs.SelectedItem is CatalogPack pack && PackReleases.SelectedItem is PackFile file && file.CanDownload)
        {
            version = file.Minecraft;
            loader = file.Loader;
            reference = new PackReference(pack.Provider, pack.Id, file.Id, file.Title);
            iconUrl = pack.IconUrl;
            if (pack.Provider is PackProvider.Modrinth or PackProvider.CurseForge)
            {
                string? key = curseForgeKey;
                installArchive = (archivePath, gamePath, token) =>
                    catalog.InstallCatalogArchiveAsync(pack.Provider, archivePath, gamePath, key, progress, token);
            }
            writePack = (destination, token) =>
            {
                transfer.Begin("Скачиваем архив сборки…", download: true, size: file.Size);
                return catalog.DownloadPackFileAsync(pack.Provider, file, destination, progress, token);
            };
        }
        else
        {
            return;
        }

        using var request = new CancellationTokenSource();
        creation = request;
        catalog.TransferProgress = transfer;
        Sources.IsEnabled = Panels.IsEnabled = ProfileName.IsEnabled = ProfileGroup.IsEnabled = false;
        CreateButton.IsEnabled = false;
        bool showProgress = reference is not null || writeGame is not null;
        InstallStatusPanel.Visibility = showProgress ? Visibility.Visible : Visibility.Collapsed;
        ArchiveProgress.Value = 0;
        var statusTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        statusTimer.Tick += (_, _) => RenderInstallProgress(transfer);
        if (showProgress)
        {
            RenderInstallProgress(transfer);
            statusTimer.Start();
        }
        ShowError(null);
        try
        {
            CreatedProfile = await Task.Run(() => library.CreateAsync(name, version, loader, reference, writePack, request.Token,
                group, loaderVersion, iconUrl, writeGame, installArchive, installedSource,
                recommendedMemory: () => catalog.RecommendedMemoryMiB));
        }
        catch (OperationCanceledException error) when (request.IsCancellationRequested || error is CurseManualDownloadCancelledException)
        {
            resumeCreation = CatalogPage.IsVisible || source == Source.Local;
            ShowError("Установка отменена. Скачанные файлы сохранены.");
        }
        catch (CurseManualFileException error)
        {
            resumeCreation = true;
            pendingPackFile = error.File;
            ManualPackFile.Visibility = Visibility.Visible;
            ShowError($"{error.Message} {LauncherLanguage.Text("Укажите файл, чтобы продолжить установку.")}");
        }
        catch (Exception error) when (IsOperationError(error))
        {
            resumeCreation = (CatalogPage.IsVisible || source == Source.Local) &&
                error is HttpRequestException or IOException or OperationCanceledException;
            ShowError(error switch
            {
                InvalidDataException => error.Message,
                PackFileDownloadException or HttpRequestException or OperationCanceledException => DownloadFailures.Describe(error),
                InvalidOperationException => error.Message,
                IOException io when (io.HResult & 0xFFFF) is 39 or 112 => "Для установки не хватает места. Освободите место и продолжите установку.",
                IOException or UnauthorizedAccessException => "Не удалось сохранить профиль. Проверьте папку сборок и свободное место.",
                _ => "Не удалось прочитать данные сборки."
            });
        }
        finally
        {
            statusTimer.Stop();
            catalog.TransferProgress = null;
            creation = null;
            Sources.IsEnabled = Panels.IsEnabled = ProfileName.IsEnabled = ProfileGroup.IsEnabled = true;
            InstallStatusPanel.Visibility = Visibility.Collapsed;
            UpdateAction();
        }
        if (CreatedProfile is not null)
            DialogResult = true;
    }

    private void RenderInstallProgress(PackInstallProgress progress)
    {
        var state = progress.Read();
        if (InstallStage.Text != state.Stage)
            InstallStage.Text = state.Stage;
        InstallTransfer.Text = state.Detail;
        ArchiveProgress.IsIndeterminate = state.Percent is null;
        ArchiveProgress.Value = state.Percent ?? 0;
    }

    private void ResetPackRetry()
    {
        pendingPackFile = null;
        resumeCreation = false;
        if (ManualPackFile is not null)
            ManualPackFile.Visibility = Visibility.Collapsed;
    }

    private async void SupplyPackFile(object sender, RoutedEventArgs e)
    {
        if (pendingPackFile is not PackFile file)
            return;
        var picker = new OpenFileDialog { Title = $"Укажите файл «{file.Title}»", FileName = file.Title, CheckFileExists = true };
        if (picker.ShowDialog(this) != true)
            return;
        try
        {
            await PackArchive.SupplyManualFileAsync(library.DownloadCache, file, picker.FileName, CancellationToken.None);
            if (pendingPackFile != file)
                return;
            pendingPackFile = null;
            ManualPackFile.Visibility = Visibility.Collapsed;
            ShowError(null);
            UpdateAction();
        }
        catch (Exception error) when (IsOperationError(error))
        {
            if (pendingPackFile == file)
                ShowError(error.Message);
        }
    }

    private async Task RunQueryAsync(Func<CancellationToken, Task> action, Action<string> onError)
    {
        activeQuery?.Cancel();
        using var request = new CancellationTokenSource();
        activeQuery = request;
        try
        {
            await action(request.Token);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
        }
        catch (Exception error) when (IsOperationError(error))
        {
            if (activeQuery == request)
                onError(error is InvalidOperationException ? error.Message : "Сервис недоступен. Попробуйте ещё раз.");
        }
        finally
        {
            if (activeQuery == request)
                activeQuery = null;
        }
    }

    private void UpdateAction()
    {
        if (CreateButton is null)
            return;
        CreateButton.Content = LauncherLanguage.Text(source switch
        {
            Source.Vanilla => "Добавить экземпляр",
            Source.Local => "Установить из архива",
            Source.FtbImport => "Импортировать",
            Source.Ftb or Source.FtbLegacy => "Скачать файлы сборки",
            _ => "Установить сборку"
        });
        if (resumeCreation)
            CreateButton.Content = LauncherLanguage.Text("Продолжить установку");
        CreateButton.IsEnabled = creation is null && pendingPackFile is null && (source switch
        {
            Source.Vanilla => Versions.SelectedItem is MinecraftVersionEntry && LoaderPicker.SelectedItem is LoaderOption,
            Source.Local => imported is not null,
            Source.FtbImport => ftbImport is not null,
            Source.Ftb => PackReleases.SelectedItem is PackFile,
            Source.FtbLegacy => PackReleases.SelectedItem is PackFile { DownloadUrl: not null },
            _ => PackReleases.SelectedItem is PackFile { CanDownload: true }
        });
        if (CurrentProvider is PackProvider.ATLauncher or PackProvider.Technic)
            CreateButton.Visibility = Visibility.Collapsed;
        else
            CreateButton.Visibility = Visibility.Visible;
    }

    private void Suggest(string name)
    {
        bool useSuggestion = string.IsNullOrWhiteSpace(ProfileName.Text) || ProfileName.Text == suggestedName;
        suggestedName = name.Length <= 64 ? name : name[..64];
        if (useSuggestion)
            ProfileName.Text = suggestedName;
    }

    private void ShowError(string? message)
    {
        ErrorText.Text = message is null ? "" : LauncherLanguage.Text(message);
        ErrorText.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
        if (message is not null)
        {
            (UIElementAutomationPeer.FromElement(ErrorText) ?? UIElementAutomationPeer.CreatePeerForElement(ErrorText))
                ?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (creation is not null)
        {
            creation.Cancel();
            ShowError("Останавливаем загрузку…");
            e.Cancel = true;
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        activeQuery?.Cancel();
        activeQuery = null;
        packListing?.Cancel();
        packListing = null;
        activeLoaderQuery?.Cancel();
        activeLoaderQuery = null;
        categoryQuery?.Cancel();
        categoryQuery = null;

        base.OnClosed(e);
    }

    private static bool IsOperationError(Exception error) =>
        error is IOException or UnauthorizedAccessException or HttpRequestException or OperationCanceledException or
            InvalidDataException or JsonException or XmlException or KeyNotFoundException or InvalidOperationException or
            FormatException or ArgumentException or NotSupportedException;
}
