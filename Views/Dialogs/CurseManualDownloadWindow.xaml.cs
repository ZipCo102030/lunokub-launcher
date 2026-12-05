using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Lunokub;

public partial class CurseManualDownloadWindow : Window
{
    private sealed class DownloadLocation
    {
        internal string? Folder;
    }

    private static readonly ConditionalWeakTable<Window, DownloadLocation> OwnerDownloadLocations = new();
    private readonly CurseManualFileException request;
    private readonly string cache;
    private string downloads;
    private readonly CancellationTokenSource lifetime = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Dictionary<string, (long Created, long Written)> rejectedFiles = new(StringComparer.OrdinalIgnoreCase);
    private bool checking;

    internal CurseManualDownloadWindow(CurseManualFileException request, string cache, string? downloadsFolder = null)
    {
        this.request = request;
        this.cache = cache;
        downloads = downloadsFolder ?? FindDownloadsFolder();
        InitializeComponent();
        FileName.Text = request.File.Title;
        UpdateLocation();
        OpenButton.Visibility = request.Page is null ? Visibility.Collapsed : Visibility.Visible;
        timer.Tick += async (_, _) => await CheckDownloadsAsync();
        Loaded += async (_, _) =>
        {
            await CheckDownloadsAsync();
            if (!IsVisible)
                return;
            if (request.Page is not null)
                OpenBrowser();
            else
                Feedback.Text = LauncherLanguage.Text("Ссылка на страницу файла недоступна. Укажите файл, если он уже скачан.");
            timer.Start();
        };
    }

    internal static async Task<bool> RequestAsync(Window owner, CurseManualFileException request, string cache, CancellationToken token)
    {
        return await owner.Dispatcher.InvokeAsync(() =>
        {
            token.ThrowIfCancellationRequested();
            if (!owner.IsVisible)
                return false;
            var location = OwnerDownloadLocations.GetOrCreateValue(owner);
            var dialog = new CurseManualDownloadWindow(request, cache, location.Folder) { Owner = owner };
            using var registration = token.Register(() => owner.Dispatcher.BeginInvoke(() =>
            {
                if (dialog.IsVisible)
                    dialog.Close();
            }));
            bool accepted = dialog.ShowDialog() == true;
            location.Folder = dialog.downloads;
            return accepted;
        }, DispatcherPriority.Normal, token);
    }

    private void OpenPage(object sender, RoutedEventArgs e) => OpenBrowser();

    private void OpenBrowser()
    {
        if (request.Page is not Uri page)
            return;
        try
        {
            using var browser = Process.Start(new ProcessStartInfo(page.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception)
        {
            Feedback.Text = LauncherLanguage.Text("Не удалось открыть браузер. Можно указать уже скачанный файл.");
        }
    }

    private async Task CheckDownloadsAsync()
    {
        if (checking)
            return;
        checking = true;
        var token = lifetime.Token;
        string folder = downloads;
        try
        {
            bool stored = await Task.Run(async () =>
            {
                var options = new EnumerationOptions
                {
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Directory
                };
                foreach (string path in Directory.EnumerateFiles(folder, "*", options))
                {
                    token.ThrowIfCancellationRequested();
                    if (Path.GetExtension(path).ToLowerInvariant() is ".crdownload" or ".part" or ".download" or ".opdownload" or ".tmp")
                        continue;
                    try
                    {
                        var info = new FileInfo(path);
                        if (!info.Exists || info.Length != request.File.Size)
                            continue;
                        var stamp = (info.CreationTimeUtc.Ticks, info.LastWriteTimeUtc.Ticks);
                        if (rejectedFiles.TryGetValue(path, out var previous) && previous == stamp)
                            continue;
                        try
                        {
                            await PackArchive.SupplyManualFileAsync(cache, request.File, path, token);
                        }
                        catch (InvalidDataException)
                        {
                            rejectedFiles[path] = stamp;
                            continue;
                        }
                        return true;
                    }
                    catch (UnauthorizedAccessException) { }
                    catch (IOException error) when ((error.HResult & 0xFFFF) is 2 or 3 or 32 or 33) { }
                }
                return false;
            }, token);
            if (stored && IsVisible)
                DialogResult = true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (IsVisible)
                Feedback.Text = LauncherLanguage.Text("Папка недоступна. Выберите папку загрузок браузера.");
        }
        finally
        {
            checking = false;
        }
    }

    private void UpdateLocation()
    {
        DownloadsLocation.Text = string.Format(LauncherLanguage.Text("Ищем в {0}"), downloads);
        DownloadsLocation.ToolTip = downloads;
    }

    private async void ChooseDownloadsFolder(object sender, RoutedEventArgs e)
    {
        if (checking)
            return;
        checking = true;
        timer.Stop();
        bool changed = false;
        try
        {
            var picker = new OpenFolderDialog { Title = LauncherLanguage.Text("Папка загрузок браузера"), InitialDirectory = downloads };
            if (picker.ShowDialog(this) != true)
                return;
            downloads = picker.FolderName;
            UpdateLocation();
            Feedback.Text = LauncherLanguage.Text("Ищем скачанный файл…");
            changed = true;
        }
        finally
        {
            checking = false;
            if (IsVisible)
                timer.Start();
        }
        if (changed && IsVisible)
            await CheckDownloadsAsync();
    }

    private async void ChooseFile(object sender, RoutedEventArgs e)
    {
        if (checking)
            return;
        checking = true;
        var token = lifetime.Token;
        try
        {
            var picker = new OpenFileDialog { Title = string.Format(LauncherLanguage.Text("Укажите файл «{0}»"), request.File.Title), CheckFileExists = true,
                FileName = request.File.Title, InitialDirectory = downloads };
            if (picker.ShowDialog(this) != true)
                return;
            await PackArchive.SupplyManualFileAsync(cache, request.File, picker.FileName, token);
            if (IsVisible)
                DialogResult = true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            if (IsVisible)
                Feedback.Text = LauncherLanguage.Text(error.Message);
        }
        finally
        {
            checking = false;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        timer.Stop();
        lifetime.Cancel();
        lifetime.Dispose();
        base.OnClosed(e);
    }

    internal static string FindDownloadsFolder()
    {
        var id = new Guid("374DE290-123F-4565-9164-39C4925E467B");
        int result = SHGetKnownFolderPath(ref id, 0x4000, IntPtr.Zero, out IntPtr path);
        try
        {
            return result == 0 && Marshal.PtrToStringUni(path) is string folder ? folder :
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        }
        finally
        {
            Marshal.FreeCoTaskMem(path);
        }
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(ref Guid id, uint flags, IntPtr token, out IntPtr path);
}
