using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Lunokub;

internal sealed record PackInstallJob(Guid Id, string Name, string Group, string Root, CatalogPack Pack, PackFile Release)
{
    internal Task<GameProfile> InstallAsync(ProfileLibrary library, GameCatalog catalog, PackInstallProgress transfer, CancellationToken token)
    {
        var source = new PackReference(Pack.Provider, Pack.Id, Release.Id, Release.Title);
        var progress = new Progress<int>();
        if (Pack.Provider == PackProvider.Ftb)
            return library.CreateAsync(Name, Release.Minecraft, Release.Loader, null, null, token, Group,
                Release.Loader == ModLoader.Vanilla ? null : Release.LoaderVersion, Pack.IconUrl,
                (folder, cancel) => catalog.DownloadFtbPackAsync(Pack, Release, folder, progress, cancel),
                installedSource: source, profileId: Id, recommendedMemory: () => catalog.RecommendedMemoryMiB);
        if (Pack.Provider == PackProvider.FtbLegacy)
            return library.CreateAsync(Name, Release.Minecraft, Release.Loader, null, null, token, Group, iconUrl: Pack.IconUrl,
                writeGame: (folder, cancel) => catalog.DownloadLegacyPackAsync(Release, folder, progress, cancel), profileId: Id);

        string? key = CatalogCredential.Read();
        return library.CreateAsync(Name, Release.Minecraft, Release.Loader, source, (path, cancel) =>
        {
            transfer.Begin("Скачиваем архив сборки…", download: true, size: Release.Size);
            return catalog.DownloadPackFileAsync(Pack.Provider, Release, path, progress, cancel);
        }, token, Group, iconUrl: Pack.IconUrl, installArchive: Pack.Provider is PackProvider.Modrinth or PackProvider.CurseForge
            ? (archive, folder, cancel) => catalog.InstallCatalogArchiveAsync(Pack.Provider, archive, folder, key, progress, cancel)
            : null, profileId: Id);
    }
}

public partial class MainWindow
{
    private readonly List<PackInstallJob> packQueue = [];
    private CancellationTokenSource? activePackQueue;
    private string? packQueueMessage;
    private string QueueFile => Path.Combine(settingsStore.DataDirectory, "pack-install-queue.json");

    private void LoadPackQueue()
    {
        try
        {
            if (File.Exists(QueueFile))
                packQueue.AddRange(JsonSerializer.Deserialize<PackInstallJob[]>(File.ReadAllText(QueueFile)) ?? []);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            packQueueMessage = "Не удалось прочитать очередь сборок.";
        }
        RenderPackQueue();
    }

    private void SavePackQueue()
    {
        Directory.CreateDirectory(settingsStore.DataDirectory);
        string temporary = QueueFile + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(packQueue));
        File.Move(temporary, QueueFile, overwrite: true);
    }

    private async Task EnqueuePackAsync(PackInstallJob job)
    {
        bool start = packQueue.Count == 0;
        packQueue.Add(job);
        try { SavePackQueue(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            packQueue.Remove(job);
            LauncherDialog.Inform(this, "Очередь сборок", "Не удалось сохранить очередь сборок.");
            return;
        }
        RenderPackQueue();
        if (start)
            await RunPackQueueAsync();
    }

    private async void TogglePackQueue(object sender, RoutedEventArgs e)
    {
        if (activePackQueue is { } running)
        {
            running.Cancel();
            PackQueueButton.IsEnabled = false;
        }
        else
            await RunPackQueueAsync();
    }

    private void RemoveQueuedPack(object sender, RoutedEventArgs e)
    {
        if (activePackQueue is not null || packQueue.FirstOrDefault() is not PackInstallJob job ||
            !LauncherDialog.Confirm(this, "Очередь сборок",
                string.Format(LauncherLanguage.Text("Убрать «{0}» из очереди?"), job.Name), "Убрать из очереди"))
            return;
        if (activePackQueue is not null || packQueue.FirstOrDefault()?.Id != job.Id)
            return;
        packQueue.RemoveAt(0);
        try { SavePackQueue(); packQueueMessage = null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            packQueue.Insert(0, job);
            packQueueMessage = "Не удалось сохранить очередь сборок.";
        }
        RenderPackQueue();
    }

    private async Task RunPackQueueAsync()
    {
        if (activePackQueue is not null || packQueue.Count == 0)
            return;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(windowLifetime.Token);
        activePackQueue = request;
        packQueueMessage = null;
        var transfer = new PackInstallProgress();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        timer.Tick += (_, _) => RenderPackQueue(transfer);
        timer.Start();
        RenderPackQueue(transfer);
        try
        {
            while (packQueue.FirstOrDefault() is PackInstallJob job)
            {
                request.Token.ThrowIfCancellationRequested();
                var target = new ProfileLibrary(job.Root);
                string cache = target.DownloadCache;
                var catalog = new GameCatalog(GameDownloads)
                {
                    DownloadCache = cache,
                    TransferProgress = transfer,
                    RequestCurseFilesAsync = (files, token) => CurseManualBatchWindow.RequestAsync(this, files, cache, token)
                };
                transfer.Begin("Готовим установку…");
                var profile = await Task.Run(async () => target.Load(out _).FirstOrDefault(existing => existing.Id == job.Id)
                    ?? await job.InstallAsync(target, catalog, transfer, request.Token), request.Token);
                bool visibleProfile = string.Equals(target.RootPath, library.RootPath, StringComparison.OrdinalIgnoreCase);
                if (visibleProfile && IsLoaded)
                {
                    LoadLibrary(profile.Id, reveal: true);
                    if (SupportsLaunch(profile) && !IsProfileInstalled(profile))
                    {
                        if (IsBusy)
                        {
                            packQueueMessage = "Файлы сборки готовы. Продолжите очередь, когда лаунчер освободится.";
                            return;
                        }
                        transfer.Begin("Подготавливаем Minecraft и загрузчик…");
                        if (!await InstallProfileAsync(profile, queueToken: request.Token))
                        {
                            packQueueMessage = "Подготовка Minecraft прервана. Можно продолжить.";
                            return;
                        }
                    }
                }
                request.Token.ThrowIfCancellationRequested();
                packQueue.RemoveAt(0);
                try { SavePackQueue(); }
                catch { packQueue.Insert(0, job); throw; }
                if (!IsLoaded)
                    return;
                WriteJournal($"Установлена сборка «{profile.Name}».");
            }
        }
        catch (OperationCanceledException error) when (request.IsCancellationRequested || error is CurseManualDownloadCancelledException)
        {
            packQueueMessage = "Пауза · скачанные файлы сохранены";
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or HttpRequestException or
                                      InvalidDataException or InvalidOperationException or JsonException or KeyNotFoundException or OperationCanceledException)
        {
            packQueueMessage = error is HttpRequestException or PackFileDownloadException or OperationCanceledException
                ? DownloadFailures.Describe(error) : error.Message;
            WriteJournal(packQueueMessage);
        }
        finally
        {
            timer.Stop();
            activePackQueue = null;
            RenderPackQueue();
        }
    }

    private void RenderPackQueue(PackInstallProgress? progress = null)
    {
        bool running = activePackQueue is not null;
        PackQueueBar.Visibility = packQueue.Count != 0 || packQueueMessage is not null ? Visibility.Visible : Visibility.Collapsed;
        PackQueueButton.Visibility = packQueue.Count != 0 ? Visibility.Visible : Visibility.Collapsed;
        PackQueueListButton.Visibility = PackQueueButton.Visibility;
        RemovePackQueueButton.Visibility = !running && packQueue.Count != 0 ? Visibility.Visible : Visibility.Collapsed;
        PackQueueButton.IsEnabled = activePackQueue?.IsCancellationRequested != true;
        PackQueueButton.Content = LauncherLanguage.Text(running ? "Пауза" : "Продолжить");
        PackQueueProgress.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        if (packQueue.FirstOrDefault() is not PackInstallJob job)
        {
            PackQueueText.Text = packQueueMessage is not null ? LauncherLanguage.Text(packQueueMessage) : "";
            return;
        }
        var state = progress?.Read();
        PackQueueProgress.IsIndeterminate = state?.Percent is null;
        PackQueueProgress.Value = state?.Percent ?? 0;
        string stage = state?.Stage ?? LauncherLanguage.Text(packQueueMessage ?? "Ожидает продолжения");
        PackQueueText.Text = $"{LauncherLanguage.Text("Загрузки")} · {packQueue.Count}   {job.Name} · {stage}";
        if (!string.IsNullOrEmpty(state?.Detail))
            PackQueueText.Text += $" · {state.Value.Detail}";
    }

    private void OpenPackQueueList(object sender, RoutedEventArgs e)
    {
        var menu = CreateToolbarMenu((Button)sender);
        for (int index = 0; index < packQueue.Count; index++)
        {
            string state = index != 0 ? "В очереди" : activePackQueue is not null ? "В работе" : "Ожидает продолжения";
            menu.Items.Add(new MenuItem
            {
                Header = $"{packQueue[index].Name} · {LauncherLanguage.Text(state)}", IsEnabled = false
            });
        }
        menu.IsOpen = menu.HasItems;
    }
}
