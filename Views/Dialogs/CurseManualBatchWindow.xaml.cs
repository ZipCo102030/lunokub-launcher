using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Lunokub;

public partial class CurseManualBatchWindow : Window
{
    private sealed record Row(CurseManualFileException Request, TextBlock Status, Button Browse, Button Pick)
    {
        internal bool Ready;
    }

    private readonly string cache;
    private string downloads;
    private readonly List<Row> entries = [];
    private readonly Dictionary<(string Path, string? Hash), (long Created, long Written)> rejected = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool checking;
    private bool completed;
    private bool allRequestsReceived = true;

    internal CurseManualBatchWindow(CurseManualFileException[] requests, string cache, string? downloadsFolder = null)
    {
        this.cache = cache;
        downloads = downloadsFolder ?? CurseManualDownloadWindow.FindDownloadsFolder();
        InitializeComponent();
        foreach (var request in requests)
            AddRequest(request);
        UpdateStatus();
        timer.Tick += async (_, _) => await CheckAsync();
        Loaded += async (_, _) => { timer.Start(); await CheckAsync(); };
    }

    private void AddRequest(CurseManualFileException request)
    {
        var line = new DockPanel { Margin = new Thickness(0, 0, 8, 8) };
        var pick = new Button { Content = LauncherLanguage.Text("Указать файл…") };
        var browse = new Button
        {
            Content = LauncherLanguage.Text("Скачать ↗"), IsEnabled = request.Page is not null,
            ToolTip = request.Page?.AbsoluteUri, Margin = new Thickness(0, 0, 8, 0)
        };
        foreach (var button in new[] { pick, browse })
        {
            button.Style = (Style)FindResource("Button");
            DockPanel.SetDock(button, Dock.Right);
            line.Children.Add(button);
        }
        var text = new StackPanel();
        text.Children.Add(new TextBlock { Text = request.File.Title, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = request.File.Title });
        var status = new TextBlock { Text = LauncherLanguage.Text("Ждём файл"), FontSize = 12 };
        status.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        text.Children.Add(status);
        line.Children.Add(text);
        Rows.Children.Add(line);
        var row = new Row(request, status, browse, pick);
        entries.Add(row);
        pick.Click += async (_, _) => await ChooseFileAsync(row);
        browse.Click += (_, _) => OpenPage(request.Page);
    }

    internal static async Task<bool> RequestAsync(Window owner, ChannelReader<CurseManualFileException> requests, string cache, CancellationToken token)
    {
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dialog = await owner.Dispatcher.InvokeAsync(() =>
        {
            token.ThrowIfCancellationRequested();
            if (!owner.IsVisible)
                return null;
            var window = new CurseManualBatchWindow([], cache) { Owner = owner, allRequestsReceived = false };
            window.Closed += (_, _) => result.TrySetResult(window.completed);
            window.Show();
            _ = window.ReadRequestsAsync(requests);
            return window;
        }, DispatcherPriority.Normal, token);
        if (dialog is null)
            return false;
        using var registration = token.Register(() => owner.Dispatcher.BeginInvoke(() =>
        {
            if (dialog.IsVisible)
                dialog.Close();
        }));
        return await result.Task;
    }

    private async Task ReadRequestsAsync(ChannelReader<CurseManualFileException> reader)
    {
        var token = lifetime.Token;
        try
        {
            await foreach (var request in reader.ReadAllAsync(token))
            {
                AddRequest(request);
                UpdateStatus();
            }
            allRequestsReceived = true;
            UpdateStatus();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task CheckAsync()
    {
        if (checking)
            return;
        checking = true;
        var token = lifetime.Token;
        string folder = downloads;
        var pending = entries.Where(row => !row.Ready).ToArray();
        try
        {
            var found = await Task.Run(async () =>
            {
                var accepted = new List<Row>();
                foreach (string path in Directory.EnumerateFiles(folder, "*", new EnumerationOptions
                    { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Directory | FileAttributes.ReparsePoint }))
                {
                    token.ThrowIfCancellationRequested();
                    if (Path.GetExtension(path).ToLowerInvariant() is ".crdownload" or ".part" or ".download" or ".opdownload" or ".tmp")
                        continue;
                    try
                    {
                        var info = new FileInfo(path);
                        var stamp = (info.CreationTimeUtc.Ticks, info.LastWriteTimeUtc.Ticks);
                        foreach (var row in pending.Where(row => row.Request.File.Size == info.Length && !accepted.Contains(row)))
                        {
                            var key = (path, row.Request.File.Hash);
                            if (rejected.TryGetValue(key, out var previous) && previous == stamp)
                                continue;
                            try
                            {
                                await PackArchive.SupplyManualFileAsync(cache, row.Request.File, path, token);
                                accepted.Add(row);
                            }
                            catch (InvalidDataException) { rejected[key] = stamp; }
                        }
                    }
                    catch (UnauthorizedAccessException) { }
                    catch (IOException error) when ((error.HResult & 0xFFFF) is 2 or 3 or 32 or 33) { }
                }
                return accepted;
            }, token);
            if (IsVisible)
            {
                foreach (var row in found)
                    MarkReady(row);
                UpdateStatus();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (IsVisible)
                StatusText.Text = LauncherLanguage.Text("Папка недоступна. Выберите папку загрузок браузера.");
        }
        finally { checking = false; }
    }

    private async Task ChooseFileAsync(Row row)
    {
        if (checking)
            return;
        checking = true;
        var token = lifetime.Token;
        try
        {
            var picker = new OpenFileDialog { FileName = row.Request.File.Title, InitialDirectory = downloads, CheckFileExists = true };
            if (picker.ShowDialog(this) != true || !IsVisible || row.Ready)
                return;
            await PackArchive.SupplyManualFileAsync(cache, row.Request.File, picker.FileName, token);
            if (IsVisible)
            {
                MarkReady(row);
                UpdateStatus();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            if (IsVisible)
                row.Status.Text = error.Message;
        }
        finally { checking = false; }
    }

    private void ChooseFolder(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = LauncherLanguage.Text("Папка загрузок браузера"), InitialDirectory = downloads };
        if (picker.ShowDialog(this) == true && IsVisible)
        {
            downloads = picker.FolderName;
            UpdateStatus();
        }
    }

    private void OpenPage(Uri? page)
    {
        if (page is null)
            return;
        try
        {
            using var browser = Process.Start(new ProcessStartInfo(page.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            StatusText.Text = LauncherLanguage.Text("Не удалось открыть браузер. Можно указать уже скачанный файл.");
        }
    }

    private static void MarkReady(Row row)
    {
        row.Ready = true;
        row.Browse.IsEnabled = row.Pick.IsEnabled = false;
        row.Status.Text = LauncherLanguage.Text("Файл проверен");
        row.Status.SetResourceReference(TextBlock.ForegroundProperty, "Mint");
    }

    private void UpdateStatus()
    {
        int ready = entries.Count(row => row.Ready);
        string transfer = allRequestsReceived ? "" : $" · {LauncherLanguage.Text("остальные файлы скачиваются")}";
        StatusText.Text = string.Format(LauncherLanguage.Text("Проверено {0} из {1}"), ready, entries.Count) + $"{transfer} · {downloads}";
        if (allRequestsReceived && ready == entries.Count && IsVisible)
        {
            completed = true;
            Close();
        }
    }

    private void Pause(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosed(EventArgs e)
    {
        timer.Stop();
        lifetime.Cancel();
        lifetime.Dispose();
        base.OnClosed(e);
    }
}
