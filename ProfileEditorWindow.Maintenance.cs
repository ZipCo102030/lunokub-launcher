using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace Lunokub;

public partial class ProfileEditorWindow
{
    private void ShowSelectedMod(ProfileFileEntry? item)
    {
        if (SelectedModInfo is null)
            return;
        SelectedModInfo.Visibility = Visibility.Collapsed;
        if (item is null)
            return;
        try
        {
            if (ModInspection.Read(item.Path, profile.Loader, includeEmbedded: false) is not JarMetadata metadata)
                return;
            string values = string.Join(", ", metadata.Mods.Select(mod => mod.Version is "" or "${file.jarVersion}"
                ? mod.Id : $"{mod.Id} {mod.Version}"));
            SelectedModInfo.Text = values.Length == 0 ? metadata.Loader.ToString() : $"{metadata.Loader} · {values}";
            SelectedModInfo.Visibility = Visibility.Visible;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException) { }
    }

    private async void CheckMods(object sender, RoutedEventArgs e)
    {
        await RunMaintenanceAsync("Проверяем моды…", async () =>
        {
            string[] warnings = await Task.Run(() => ModInspection.Check(files, profile, CancellationToken.None));
            if (warnings.Length == 0)
                SetFeedback("Проверка не нашла явных проблем.", false);
            else
                ShowMaintenanceReport("Проверка модов", warnings);
        }, requiresWrite: false);
    }

    private async void UpdateMod(object sender, RoutedEventArgs e)
    {
        if (ContentList.SelectedItem is not ProfileFileEntry item)
            return;
        await RunMaintenanceAsync("Проверяем обновление мода…", async () =>
        {
            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };
            string cache = library.DownloadCache;
            var catalog = new GameCatalog(http)
            {
                DownloadCache = cache,
                RequestCurseFileAsync = (request, token) => CurseManualDownloadWindow.RequestAsync(this, request, cache, token)
            };
            string? key = CatalogCredential.Read();
            var update = await catalog.FindModUpdateAsync(profile, item.Path, library.GameFolder(profile), key, CancellationToken.None);
            if (update is null)
            {
                SetFeedback("Совместимых обновлений мода нет.", false);
                return;
            }
            string prompt = string.Format(LauncherLanguage.Text(
                "{0} • {1} → {2} • {3} • Minecraft {4} / {5}. Текущая версия будет сохранена для отката."),
                item.Name, update.Current, update.Version, update.Provider, profile.MinecraftVersion, profile.Loader);
            if (MessageBox.Show(this, prompt, LauncherLanguage.Text("Обновить мод…"),
                    MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            {
                SetFeedback("Операция отменена.", false);
                return;
            }
            SetFeedback("Скачиваем новую версию мода…", false);
            await files.ReplaceModAsync(item, update, catalog, key, CancellationToken.None);
            SetFeedback("Мод обновлён. Предыдущая версия сохранена.", false);
        });
    }

    private async void RestoreMod(object sender, RoutedEventArgs e)
    {
        if (ContentList.SelectedItem is not ProfileFileEntry item || !canModifyFiles || importing ||
            MessageBox.Show(this, LauncherLanguage.Text("Заменить текущий файл сохранённой версией мода?"),
                LauncherLanguage.Text("Вернуть версию мода"), MessageBoxButton.YesNo, MessageBoxImage.Question,
                MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        await RunMaintenanceAsync("Восстанавливаем версию мода…", async () =>
        {
            await files.RestoreModAsync(item, CancellationToken.None);
            SetFeedback("Предыдущая версия мода восстановлена.", false);
        });
    }

    private void ShowModHistory(object sender, RoutedEventArgs e)
    {
        try
        {
            var changes = library.ReadModChanges(profile);
            if (changes is null)
            {
                SetFeedback("У этой версии сборки нет истории обновления.", false);
                return;
            }
            if (changes.Length == 0)
            {
                SetFeedback("При обновлении список модов не изменился.", false);
                return;
            }
            ShowMaintenanceReport("История изменений", changes.Select(change =>
            {
                string text = change.Kind switch
                {
                    "added" => $"{LauncherLanguage.Text("Добавлен")} · {change.After}",
                    "removed" => $"{LauncherLanguage.Text("Удалён")} · {change.Before}",
                    "retained" => $"{LauncherLanguage.Text("Сохранён")} · {change.After}",
                    _ => $"{LauncherLanguage.Text("Обновлён")} · {change.Before} → {change.After}"
                };
                return change.UserAdded ? $"{text} · {LauncherLanguage.Text("Добавлен тобой")}" : text;
            }).ToArray());
        }
        catch (Exception error) when (IsFileError(error) || error is JsonException)
        {
            SetFeedback(error.Message, true);
        }
    }

    private async void SaveWorldBackup(object sender, RoutedEventArgs e)
    {
        if (WorldList.SelectedItem is not ProfileFileEntry world)
            return;
        await RunMaintenanceAsync("Сохраняем копию мира…", async () =>
        {
            await Task.Run(() => worldBackups.SaveAsync(world, CancellationToken.None));
            RefreshWorlds();
            WorldBackupPicker.SelectedIndex = 0;
            SetFeedback("Копия мира сохранена.", false);
        });
    }

    private async void RestoreWorldBackup(object sender, RoutedEventArgs e)
    {
        if (WorldBackupPicker.SelectedItem is not WorldBackup backup)
            return;
        await RunMaintenanceAsync("Восстанавливаем копию мира…", async () =>
        {
            string name = await Task.Run(() => worldBackups.RestoreAsync(backup, CancellationToken.None));
            RefreshWorlds();
            WorldList.SelectedItem = WorldList.Items.OfType<ProfileFileEntry>().FirstOrDefault(world => world.Name == name);
            SetFeedback(string.Format(LauncherLanguage.Text("Мир восстановлен отдельно: {0}"), name), false);
        });
    }

    private async Task RunMaintenanceAsync(string status, Func<Task> work, bool requiresWrite = true)
    {
        if (importing || (requiresWrite && !canModifyFiles))
            return;
        importing = true;
        string? selected = (ContentList.SelectedItem as ProfileFileEntry)?.Path;
        UpdateFileAction();
        UpdateWorldActions();
        SetFeedback(status, false);
        try { await work(); }
        catch (OperationCanceledException) { SetFeedback("Операция отменена.", false); }
        catch (Exception error) when (IsFileError(error) || error is InvalidOperationException or HttpRequestException or JsonException)
        {
            SetFeedback(error.Message, true);
        }
        finally
        {
            importing = false;
            if (ContentPage.Visibility == Visibility.Visible)
                ReloadContent(selected);
            UpdateWorldActions();
        }
    }

    private void ShowMaintenanceReport(string title, string[] lines)
    {
        var report = new Window
        {
            Title = LauncherLanguage.Text(title), Owner = this, Width = 690, Height = 410, MinWidth = 390, MinHeight = 220,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false
        };
        report.SetResourceReference(BackgroundProperty, "Background");
        report.SetResourceReference(ForegroundProperty, "Ink");
        report.Content = new TextBox
        {
            Text = string.Join(Environment.NewLine, lines), Margin = new Thickness(18), IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        report.ShowDialog();
    }
}
