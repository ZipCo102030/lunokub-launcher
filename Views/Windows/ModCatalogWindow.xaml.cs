using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace Lunokub;

public partial class ModCatalogWindow : Window
{
    private sealed record SortOption(PackSort Value, string SourceLabel)
    {
        public string Label => LauncherLanguage.Text(SourceLabel);
    }
    private static readonly HttpClient Downloads = new(new HttpClientHandler { AllowAutoRedirect = false });
    private readonly GameProfile profile;
    private readonly ProfileFiles files;
    private readonly GameCatalog catalog;
    private readonly ProfileFileKind kind;
    private readonly string? curseKey = CatalogCredential.Read();
    private readonly ObservableCollection<CatalogMod> projects = [];
    private readonly HashSet<string> shownProjects = new(StringComparer.Ordinal);
    private readonly HashSet<(PackProvider Provider, string Project, string Release)> applied = [];
    private InstalledMods installedMods = InstalledMods.Empty;
    private CancellationTokenSource? active;
    private CancellationTokenSource? activeVersions;
    private bool installing;
    private int? nextOffset;
    private string currentQuery = "";
    private PackProvider Provider => ProviderPicker.SelectedItem is PackProvider provider ? provider : PackProvider.Modrinth;
    internal event Action? FilesInstalled;

    internal ModCatalogWindow(GameProfile profile, ProfileFiles files, string cache, ProfileFileKind kind = ProfileFileKind.Mods)
        : this(profile, files, cache, kind, Downloads)
    {
    }

    internal ModCatalogWindow(GameProfile profile, ProfileFiles files, string cache, ProfileFileKind kind, HttpClient http)
    {
        this.profile = profile;
        this.files = files;
        this.kind = kind;
        catalog = new GameCatalog(http)
        {
            DownloadCache = cache,
            RequestCurseFileAsync = (file, token) => RequestManualFileAsync(file, cache, token)
        };
        InitializeComponent();
        Heading.Text = kind switch { ProfileFileKind.Mods => "Моды", ProfileFileKind.Resources => "Ресурспаки", _ => "Шейдеры" };
        InstallButton.Content = LauncherLanguage.Text("Установить");
        ProfileInfo.Text = $"{profile.Name} · {profile.Summary}";
        ProviderPicker.ItemsSource = new[] { PackProvider.Modrinth, PackProvider.CurseForge };
        ProviderPicker.SelectedIndex = 0;
        SortPicker.ItemsSource = new SortOption[] { new(PackSort.Relevance, "По совпадению"),
            new(PackSort.Popular, "Популярные"), new(PackSort.Updated, "Обновлённые"), new(PackSort.Newest, "Новые") };
        SortPicker.SelectedIndex = 0;
        Results.ItemsSource = projects;
        Results.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(ResultsScrolled));
        _ = ReloadInstalledAsync();
    }

    private async Task ReloadInstalledAsync()
    {
        if (kind != ProfileFileKind.Mods)
        {
            installedMods = InstalledMods.Empty;
            return;
        }
        try
        {
            InstalledMods loaded = await Task.Run(() => InstalledMods.From(files, profile.Loader));
            installedMods = loaded;
            UpdateAction();
        }
        catch (Exception error) when (IsOperationError(error))
        {
            // The catalog stays usable with the previous snapshot.
        }
    }

    private Task<bool> RequestManualFileAsync(CurseManualFileException file, string cache, CancellationToken token)
    {
        catalog.TransferProgress?.SetStage($"Ожидаем файл CurseForge · {file.File.Title}");
        return CurseManualDownloadWindow.RequestAsync(this, file, cache, token);
    }

    private async void OpenCatalog(object sender, RoutedEventArgs e) => await SearchAsync();
    private async void Search(object sender, RoutedEventArgs e) => await SearchAsync();
    private async void ProviderChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded)
            await SearchAsync();
    }

    private async void More(object sender, RoutedEventArgs e)
    {
        if (active is null && nextOffset is int next)
            await SearchAsync(next);
    }

    private async void ResultsScrolled(object sender, ScrollChangedEventArgs e)
    {
        if (e.OriginalSource is ScrollViewer scroll && e.VerticalChange > 0 &&
            scroll.ScrollableHeight - scroll.VerticalOffset <= 90 && active is null && nextOffset is int next)
            await SearchAsync(next);
    }

    private async void SearchOnEnter(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await SearchAsync();
        }
    }

    private async Task SearchAsync(int offset = 0)
    {
        if (installing)
            return;
        active?.Cancel();
        if (offset == 0)
        {
            TransferPanel.Visibility = Visibility.Collapsed;
            currentQuery = Query.Text.Trim();
            nextOffset = null;
            projects.Clear();
            shownProjects.Clear();
        }
        using var request = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        active = request;
        InstallButton.IsEnabled = false;
        MoreButton.IsEnabled = false;
        Feedback.Text = LauncherLanguage.Text("Ищем совместимые файлы…");
        try
        {
            PackSort sort = (SortPicker.SelectedItem as SortOption)?.Value ?? PackSort.Relevance;
            var matches = await catalog.SearchContentAsync(Provider, kind, profile, currentQuery, curseKey, offset, request.Token, sort);
            if (active == request && !request.IsCancellationRequested)
            {
                foreach (var project in matches.Projects)
                    if (shownProjects.Add(project.Id))
                        projects.Add(project);
                nextOffset = matches.NextOffset;
                Feedback.Text = LauncherLanguage.Text(projects.Count == 0 ? "Совместимые файлы не найдены." : "Выберите проект и версию файла.");
            }
        }
        catch (OperationCanceledException)
        {
            if (active == request)
                Feedback.Text = LauncherLanguage.Text("Поиск отменён или не ответил вовремя.");
        }
        catch (Exception error) when (IsOperationError(error))
        {
            if (active == request)
                Feedback.Text = $"Не удалось загрузить список. {error.Message}";
        }
        finally
        {
            if (active == request)
            {
                active = null;
                UpdateAction();
            }
        }
    }

    private async void Install(object sender, RoutedEventArgs e)
    {
        if (active is not null || activeVersions is not null || Results.SelectedItem is not CatalogMod mod ||
            ReleasePicker.SelectedItem is not ContentRelease release)
            return;
        using var request = new CancellationTokenSource();
        active = request;
        installing = true;
        var provider = Provider;
        var transfer = new PackInstallProgress();
        transfer.Begin("Проверяем совместимость и зависимости…");
        catalog.TransferProgress = transfer;
        Results.IsEnabled = Query.IsEnabled = SearchButton.IsEnabled = ProviderPicker.IsEnabled =
            SortPicker.IsEnabled = ReleasePicker.IsEnabled = false;
        InstallButton.IsEnabled = MoreButton.IsEnabled = false;
        CancelButton.Content = LauncherLanguage.Text("Отменить");
        TransferPanel.Visibility = Visibility.Visible;
        RenderTransfer(transfer);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        timer.Tick += (_, _) => RenderTransfer(transfer);
        timer.Start();
        try
        {
            var install = await Task.Run(async () =>
            {
                InstalledMods? installed = kind == ProfileFileKind.Mods
                    ? InstalledMods.From(files, profile.Loader, includeEmbedded: true) : null;
                var required = await catalog.ResolveContentAsync(provider, kind, profile, mod.Id, release.Id, curseKey,
                    request.Token, installed);
                int count = await files.InstallCatalogFilesAsync(kind, catalog, required, curseKey, request.Token, installed,
                    profile.Loader);
                return (Count: count, Refreshed: kind == ProfileFileKind.Mods
                    ? InstalledMods.From(files, profile.Loader) : InstalledMods.Empty);
            }, request.Token);
            int added = install.Count;
            installedMods = install.Refreshed;
            TransferBar.IsIndeterminate = false;
            TransferBar.Value = 100;
            TransferDetail.Text = "";
            Feedback.Text = added == 0 ? LauncherLanguage.Text("Выбранные файлы уже установлены.")
                : string.Format(LauncherLanguage.Text("Установлено · {0} · файлов добавлено: {1}"), mod.Title, added);
            if (kind != ProfileFileKind.Mods)
                applied.Add((provider, mod.Id, release.Id));
            FilesInstalled?.Invoke();
        }
        catch (OperationCanceledException)
        {
            Feedback.Text = LauncherLanguage.Text("Установка отменена. Скачанные файлы сохранены.");
            TransferPanel.Visibility = Visibility.Collapsed;
        }
        catch (Exception error) when (IsOperationError(error))
        {
            Feedback.Text = LauncherLanguage.Text(error.Message);
            TransferPanel.Visibility = Visibility.Collapsed;
        }
        finally
        {
            timer.Stop();
            catalog.TransferProgress = null;
            installing = false;
            active = null;
            Results.IsEnabled = Query.IsEnabled = SearchButton.IsEnabled = ProviderPicker.IsEnabled = SortPicker.IsEnabled = ReleasePicker.IsEnabled = true;
            CancelButton.Content = LauncherLanguage.Text("Закрыть");
            UpdateAction();
        }
    }

    private void RenderTransfer(PackInstallProgress transfer)
    {
        var state = transfer.Read();
        if (Feedback.Text != state.Stage)
            Feedback.Text = state.Stage;
        TransferBar.IsIndeterminate = state.Percent is null;
        TransferBar.Value = state.Percent ?? 0;
        TransferDetail.Text = state.Detail;
    }

    private async void SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        activeVersions?.Cancel();
        activeVersions = null;
        ReleasePicker.ItemsSource = null;
        ProjectTitle.Text = "";
        ProjectDescription.Text = "";
        if (Results.SelectedItem is not CatalogMod project)
        {
            UpdateAction();
            return;
        }
        ProjectTitle.Text = project.Title;
        ProjectDescription.Text = project.Description;
        using var request = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        activeVersions = request;
        UpdateAction();
        try
        {
            var releases = await catalog.ContentReleasesAsync(Provider, kind, profile, project.Id, curseKey, request.Token);
            if (activeVersions != request || request.IsCancellationRequested)
                return;
            ReleasePicker.ItemsSource = releases;
            ReleasePicker.SelectedIndex = releases.Length == 0 ? -1 : 0;
            if (releases.Length == 0)
                Feedback.Text = "У проекта нет подходящих файлов.";
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (IsOperationError(error))
        {
            if (activeVersions == request)
                Feedback.Text = error.Message;
        }
        finally
        {
            if (activeVersions == request)
            {
                activeVersions = null;
                UpdateAction();
            }
        }
    }

    private void ReleaseChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!installing)
            TransferPanel.Visibility = Visibility.Collapsed;
        UpdateAction();
    }
    private void UpdateAction()
    {
        if (InstallButton is null || MoreButton is null)
            return;
        var project = Results.SelectedItem as CatalogMod;
        var release = ReleasePicker.SelectedItem as ContentRelease;
        bool selected = project is not null && release is not null;
        bool installedOnDisk = kind == ProfileFileKind.Mods && project is not null &&
            installedMods.HasProject(project.Slug, project.Title);
        string? installedVersion = installedOnDisk && project is not null
            ? installedMods.ProjectVersion(project.Slug, project.Title) : null;
        bool enabled = active is null && activeVersions is null && selected;
        string label;
        if (!selected || !installedOnDisk)
            label = "Установить";
        else if (installedVersion is { Length: > 0 } && ModInspection.CompareVersions(installedVersion, release!.Title) < 0)
            label = "Обновить";
        else if (installedVersion is { Length: > 0 } && ModInspection.CompareVersions(installedVersion, release!.Title) == 0)
        {
            label = "Установлен";
            enabled = false;
        }
        else
            label = "Переустановить";
        if (!installedOnDisk && selected && kind != ProfileFileKind.Mods &&
            applied.Contains((Provider, project!.Id, release!.Id)))
        {
            label = "Установлен";
            enabled = false;
        }
        InstallButton.Content = LauncherLanguage.Text(label);
        InstallButton.IsEnabled = enabled;
        MoreButton.IsEnabled = active is null && nextOffset is not null;
    }

    private void Cancel(object sender, RoutedEventArgs e)
    {
        if (installing)
            active?.Cancel();
        else
            Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        active?.Cancel();
        activeVersions?.Cancel();
        e.Cancel = installing;
        base.OnClosing(e);
    }

    private static bool IsOperationError(Exception error) => error is IOException or InvalidOperationException or InvalidDataException or
        UnauthorizedAccessException or HttpRequestException or JsonException or System.Collections.Generic.KeyNotFoundException or ArgumentException;
}
