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
            var result = await Task.Run(() => ModInspection.Analyze(files, profile, CancellationToken.None));
            if (result.Warnings.Length == 0)
            {
                SetFeedback("Проверка не нашла явных проблем.", false);
                return;
            }
            var actions = ShowModCheckReport(result);
            if (!actions.Download && !actions.RemoveDuplicates)
            {
                SetFeedback(string.Format(LauncherLanguage.Text("Найдено предупреждений: {0}."), result.Warnings.Length),
                    result.Missing.Length > 0);
                return;
            }
            if (actions.Download)
                await DownloadMissingDependenciesAsync(result.Missing);
            if (actions.RemoveDuplicates)
                await RemoveDuplicateModsCoreAsync();
            var after = await Task.Run(() => ModInspection.Analyze(files, profile, CancellationToken.None));
            if (after.Warnings.Length == 0)
                SetFeedback("Все зависимости установлены, проблем не осталось.", false);
            else
                ShowMaintenanceReport("Проверка модов", after.Warnings);
        }, requiresWrite: false);
    }

    private (bool Download, bool RemoveDuplicates) ShowModCheckReport(ModCheckResult result)
    {
        bool offered = result.Missing.Length > 0 && canModifyFiles && profile.Loader != ModLoader.Vanilla;
        bool canRemoveDuplicates = result.Duplicates.Length > 0 && canModifyFiles;
        var window = new Window
        {
            Title = LauncherLanguage.Text("Проверка модов"), Owner = this, Width = 700, Height = 470,
            MinWidth = 440, MinHeight = 260, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false
        };
        window.SetResourceReference(BackgroundProperty, "Background");
        window.SetResourceReference(ForegroundProperty, "Ink");
        var box = new TextBox
        {
            Text = string.Join(Environment.NewLine, result.Warnings), Margin = new Thickness(18, 18, 18, 10),
            IsReadOnly = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        box.SetResourceReference(BackgroundProperty, "Surface");
        box.SetResourceReference(ForegroundProperty, "Ink");
        box.SetResourceReference(BorderBrushProperty, "Line");
        var bottom = new StackPanel { Margin = new Thickness(18, 0, 18, 18) };
        if (result.Missing.Length > 0)
        {
            var hint = new TextBlock
            {
                Text = offered
                    ? string.Format(LauncherLanguage.Text("Не хватает зависимостей: {0}. Скачать их автоматически?"),
                        string.Join(", ", result.Missing.Select(item => item.Id)))
                    : string.Format(LauncherLanguage.Text("Не хватает зависимостей: {0}. Установите их через каталог."),
                        string.Join(", ", result.Missing.Select(item => item.Id))),
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10)
            };
            hint.SetResourceReference(ForegroundProperty, "Muted");
            bottom.Children.Add(hint);
        }
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        bool download = false;
        bool removeDuplicates = false;
        if (canRemoveDuplicates)
        {
            var clean = new Button
            {
                Content = LauncherLanguage.Text("Убрать дубли"), Margin = new Thickness(0, 0, 8, 0),
                Padding = new Thickness(14, 6, 14, 6)
            };
            clean.Click += (_, _) => { removeDuplicates = true; window.Close(); };
            buttons.Children.Add(clean);
        }
        if (offered)
        {
            var downloadButton = new Button
            {
                Content = LauncherLanguage.Text("Скачать зависимости"), Margin = new Thickness(0, 0, 8, 0),
                Padding = new Thickness(14, 6, 14, 6), IsDefault = true
            };
            downloadButton.Click += (_, _) => { download = true; window.Close(); };
            buttons.Children.Add(downloadButton);
        }
        var close = new Button
        {
            Content = LauncherLanguage.Text("Закрыть"), Padding = new Thickness(14, 6, 14, 6), IsCancel = true,
            IsDefault = !offered
        };
        close.Click += (_, _) => window.Close();
        buttons.Children.Add(close);
        if (TryFindResource("Button") is Style buttonStyle)
            foreach (Button button in buttons.Children)
                button.Style = buttonStyle;
        bottom.Children.Add(buttons);
        var root = new DockPanel();
        DockPanel.SetDock(bottom, Dock.Bottom);
        root.Children.Add(bottom);
        root.Children.Add(box);
        window.Content = root;
        window.ShowDialog();
        return (download, removeDuplicates);
    }

    private async Task DownloadMissingDependenciesAsync(MissingDependency[] missing)
    {
        if (!canModifyFiles || profile.Loader == ModLoader.Vanilla || missing.Length == 0)
            return;
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };
        string cache = library.DownloadCache;
        var catalog = new GameCatalog(http)
        {
            DownloadCache = cache,
            RequestCurseFileAsync = (request, token) => CurseManualDownloadWindow.RequestAsync(this, request, cache, token)
        };
        string? key = CatalogCredential.Read();
        string game = library.GameFolder(profile);
        var installed = await Task.Run(() => InstalledMods.From(files, profile.Loader, includeEmbedded: true));
        var failures = new List<string>();
        int added = 0;
        foreach (var dependency in missing)
        {
            if (installed.Contains(dependency.Id))
                continue;
            SetFeedback(string.Format(LauncherLanguage.Text("Ищем зависимость {0}…"), dependency.Id), false);
            try
            {
                var found = await catalog.FindMissingDependencyAsync(profile, dependency.Path, game, dependency.Id,
                    key, CancellationToken.None);
                if (found is null)
                {
                    failures.Add(string.Format(LauncherLanguage.Text("{0}: не найдено в каталоге."), dependency.Id));
                    continue;
                }
                CatalogModFile[] downloads;
                if (found.Provider == PackProvider.Modrinth)
                {
                    downloads = await catalog.ResolveModrinthAsync(profile, found.Project, found.Version,
                        ProfileFileKind.Mods, CancellationToken.None, installed);
                }
                else
                {
                    var releases = await catalog.ContentReleasesAsync(PackProvider.CurseForge, ProfileFileKind.Mods,
                        profile, found.Project, key, CancellationToken.None);
                    if (releases.Length == 0)
                    {
                        failures.Add(string.Format(LauncherLanguage.Text("{0}: нет совместимой версии."), dependency.Id));
                        continue;
                    }
                    downloads = await catalog.ResolveContentAsync(PackProvider.CurseForge, ProfileFileKind.Mods,
                        profile, found.Project, releases[0].Id, key, CancellationToken.None, installed);
                }
                if (downloads.Length == 0)
                {
                    failures.Add(string.Format(LauncherLanguage.Text("{0}: нет совместимой версии."), dependency.Id));
                    continue;
                }
                added += await files.InstallCatalogFilesAsync(ProfileFileKind.Mods, catalog, downloads, key,
                    CancellationToken.None, installed, profile.Loader);
                installed = await Task.Run(() => InstalledMods.From(files, profile.Loader, includeEmbedded: true));
                if (!installed.Contains(dependency.Id))
                    failures.Add(string.Format(LauncherLanguage.Text("{0}: файл скачан, но мод не обнаружен."), dependency.Id));
            }
            catch (Exception error) when (IsModOperationError(error))
            {
                failures.Add($"{dependency.Id}: {error.Message}");
            }
        }
        var unresolved = missing.Where(item => !installed.Contains(item.Id)).ToArray();
        SetFeedback(unresolved.Length == 0 && added == 0
            ? "Зависимости уже установлены."
            : added == 0
                ? "Не удалось скачать зависимости."
                : unresolved.Length > 0
                    ? string.Format(LauncherLanguage.Text("Установлено файлов зависимостей: {0}. Не хватает: {1}."),
                        added, string.Join(", ", unresolved.Select(item => item.Id)))
                    : string.Format(LauncherLanguage.Text("Установлено файлов зависимостей: {0}."), added),
            unresolved.Length > 0 || failures.Count > 0);
        if (failures.Count > 0)
            ShowMaintenanceReport("Зависимости", failures.ToArray());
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
            if (!LauncherDialog.Confirm(this, "Обновить мод…", prompt, "Установить обновление"))
            {
                SetFeedback("Операция отменена.", false);
                return;
            }
            SetFeedback("Скачиваем новую версию мода…", false);
            await files.ReplaceModAsync(item, update, catalog, key, CancellationToken.None);
            SetFeedback("Мод обновлён. Предыдущая версия сохранена.", false);
        });
    }

    private async void UpdateAllMods(object sender, RoutedEventArgs e)
    {
        if (!canModifyFiles || importing || profile.Loader == ModLoader.Vanilla)
            return;
        await RunMaintenanceAsync("Ищем обновления модов…", async () =>
        {
            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };
            string cache = library.DownloadCache;
            var catalog = new GameCatalog(http)
            {
                DownloadCache = cache,
                RequestCurseFileAsync = (request, token) => CurseManualDownloadWindow.RequestAsync(this, request, cache, token)
            };
            string? key = CatalogCredential.Read();
            var targets = files.List(ProfileFileKind.Mods).Where(file => !file.Disabled).ToArray();
            var updates = new List<(ProfileFileEntry File, ModUpdate Update)>();
            var problems = new List<string>();
            for (int i = 0; i < targets.Length; i++)
            {
                SetFeedback(string.Format(LauncherLanguage.Text("Проверяем обновления · {0} из {1}"), i + 1, targets.Length), false);
                try
                {
                    var update = await catalog.FindModUpdateAsync(profile, targets[i].Path,
                        library.GameFolder(profile), key, CancellationToken.None);
                    if (update is not null)
                        updates.Add((targets[i], update));
                }
                catch (Exception error) when (IsModOperationError(error))
                {
                    problems.Add($"{targets[i].Name}: {error.Message}");
                }
            }
            if (updates.Count == 0)
            {
                SetFeedback(problems.Count == 0
                    ? "Обновлений модов нет."
                    : string.Format(LauncherLanguage.Text("Обновлений нет. Не удалось проверить файлов: {0}."), problems.Count), false);
                return;
            }
            string prompt = string.Format(LauncherLanguage.Text(
                "Будет обновлено модов: {0}. Текущие версии сохранятся для отката."), updates.Count);
            if (!LauncherDialog.Confirm(this, "Обновить все моды", prompt, "Обновить всё"))
            {
                SetFeedback("Операция отменена.", false);
                return;
            }
            var done = new List<string>();
            var failed = new List<string>(problems);
            for (int i = 0; i < updates.Count; i++)
            {
                SetFeedback(string.Format(LauncherLanguage.Text("Обновляем · {0} из {1}"), i + 1, updates.Count), false);
                var (file, update) = updates[i];
                try
                {
                    await files.ReplaceModAsync(file, update, catalog, key, CancellationToken.None);
                    done.Add(string.Format(LauncherLanguage.Text("{0}: {1} → {2}"), file.Name, update.Current, update.Version));
                }
                catch (Exception error) when (IsModOperationError(error))
                {
                    failed.Add($"{file.Name}: {error.Message}");
                }
            }
            SetFeedback(string.Format(LauncherLanguage.Text("Обновлено модов: {0}."), done.Count), false);
            var report = new List<string>(done);
            if (failed.Count > 0)
            {
                report.Add("");
                report.AddRange(failed.Select(text => "! " + text));
            }
            if (report.Count > 0)
                ShowMaintenanceReport("Обновление модов", report.ToArray());
        });
    }

    private async void RemoveDuplicateMods(object sender, RoutedEventArgs e)
    {
        if (!canModifyFiles || importing)
            return;
        await RunMaintenanceAsync("Ищем дубли модов…", RemoveDuplicateModsCoreAsync);
    }

    private async Task RemoveDuplicateModsCoreAsync()
    {
        var groups = await Task.Run(FindDuplicateGroups);
        if (groups.Count == 0)
        {
            SetFeedback("Дубли модов не найдены.", false);
            return;
        }
        var lines = groups.Select(group => string.Format(
            LauncherLanguage.Text("{0}: оставить {1}, убрать {2}"),
            group.Id, group.Keep.Name, string.Join(", ", group.Remove.Select(file => file.Name)))).ToArray();
        string message = string.Format(
            LauncherLanguage.Text("Найдено дублей: {0}. Старые копии будут перемещены в корзину."), groups.Count) +
            "\n\n" + string.Join("\n", lines.Take(10)) + (lines.Length > 10 ? "\n…" : "");
        if (!LauncherDialog.Confirm(this, "Дубли модов", message, "Убрать дубли"))
        {
            SetFeedback("Операция отменена.", false);
            return;
        }
        int removed = 0;
        using var access = ProfileBackup.LockGame(library.GameFolder(profile));
        foreach (var group in groups)
            foreach (var file in group.Remove)
            {
                try
                {
                    try { ModInventory.RemoveOrigin(library.GameFolder(profile), await ModInventory.HashAsync(file.Path, CancellationToken.None)); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                    files.MoveToTrash(ProfileFileKind.Mods, file.Path);
                    removed++;
                }
                catch (Exception error) when (IsFileError(error)) { }
            }
        SetFeedback(string.Format(LauncherLanguage.Text("Убрано дублей: {0}."), removed), false);
    }

    private List<(string Id, ProfileFileEntry Keep, List<ProfileFileEntry> Remove)> FindDuplicateGroups()
    {
        var byId = new Dictionary<string, List<(ProfileFileEntry File, string Version)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files.List(ProfileFileKind.Mods))
        {
            try
            {
                var metadata = ModInspection.Read(file.Path, profile.Loader, includeEmbedded: false);
                if (metadata is null)
                    continue;
                var mods = metadata.Mods.Where(mod => !mod.ServerOnly).ToArray();
                if (mods.Length != 1 || mods[0].Id.Length == 0)
                    continue;
                string id = mods[0].Id;
                if (!byId.TryGetValue(id, out var list))
                    byId[id] = list = [];
                list.Add((file, mods[0].Version));
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException) { }
        }
        var groups = new List<(string Id, ProfileFileEntry Keep, List<ProfileFileEntry> Remove)>();
        foreach (var (id, list) in byId)
        {
            if (list.Count < 2)
                continue;
            list.Sort((left, right) =>
            {
                int versions = ModInspection.CompareVersions(left.Version, right.Version);
                if (versions != 0)
                    return -versions;
                if (left.File.Disabled != right.File.Disabled)
                    return left.File.Disabled ? 1 : -1;
                return File.GetLastWriteTimeUtc(right.File.Path).CompareTo(File.GetLastWriteTimeUtc(left.File.Path));
            });
            groups.Add((id, list[0].File, list.Skip(1).Select(item => item.File).ToList()));
        }
        return groups;
    }

    private void ShowTrash(object sender, RoutedEventArgs e)
    {
        if (importing)
            return;
        var entries = files.ListTrash();
        if (entries.Length == 0)
        {
            SetFeedback("Корзина пуста.", false);
            return;
        }
        var window = new Window
        {
            Title = LauncherLanguage.Text("Корзина"), Owner = this, Width = 660, Height = 430,
            MinWidth = 440, MinHeight = 280, WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false
        };
        window.SetResourceReference(BackgroundProperty, "Background");
        window.SetResourceReference(ForegroundProperty, "Ink");
        var list = new ListBox
        {
            Margin = new Thickness(18, 18, 18, 8), DisplayMemberPath = nameof(TrashEntry.Label), ItemsSource = entries
        };
        list.SetResourceReference(BackgroundProperty, "Surface");
        list.SetResourceReference(ForegroundProperty, "Ink");
        list.SetResourceReference(BorderBrushProperty, "Line");
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(18, 0, 18, 18)
        };
        var restore = new Button { Content = LauncherLanguage.Text("Восстановить"), Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(14, 6, 14, 6) };
        var purge = new Button { Content = LauncherLanguage.Text("Удалить навсегда"), Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(14, 6, 14, 6) };
        var clear = new Button { Content = LauncherLanguage.Text("Очистить корзину"), Padding = new Thickness(14, 6, 14, 6) };
        if (TryFindResource("Button") is Style buttonStyle)
            restore.Style = purge.Style = clear.Style = buttonStyle;
        buttons.Children.Add(restore);
        buttons.Children.Add(purge);
        buttons.Children.Add(clear);
        var root = new DockPanel();
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(buttons);
        root.Children.Add(list);
        window.Content = root;
        string? restored = null;
        restore.Click += async (_, _) =>
        {
            if (list.SelectedItem is not TrashEntry entry)
                return;
            try
            {
                restored = await files.RestoreTrashAsync(entry, CancellationToken.None);
                window.Close();
            }
            catch (Exception error) when (IsFileError(error) || error is JsonException or InvalidDataException)
            {
                LauncherDialog.Inform(this, "Корзина", error.Message);
            }
        };
        purge.Click += (_, _) =>
        {
            if (list.SelectedItem is not TrashEntry entry ||
                !LauncherDialog.Confirm(this, "Удалить навсегда",
                    string.Format(LauncherLanguage.Text("Удалить «{0}» без возможности восстановления?"), entry.Name), "Удалить"))
                return;
            try
            {
                files.PurgeTrash(entry);
                ReloadContent();
                window.Close();
            }
            catch (Exception error) when (IsFileError(error))
            {
                LauncherDialog.Inform(this, "Корзина", error.Message);
            }
        };
        clear.Click += (_, _) =>
        {
            if (!LauncherDialog.Confirm(this, "Очистить корзину",
                    LauncherLanguage.Text("Удалить все файлы из корзины без возможности восстановления?"), "Очистить"))
                return;
            try
            {
                files.ClearTrash();
                ReloadContent();
                window.Close();
            }
            catch (Exception error) when (IsFileError(error))
            {
                LauncherDialog.Inform(this, "Корзина", error.Message);
            }
        };
        window.ShowDialog();
        ReloadContent();
        if (restored is not null)
            SetFeedback(string.Format(LauncherLanguage.Text("Файл «{0}» восстановлен."), restored), false);
    }

    private static bool IsModOperationError(Exception error) =>
        error is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or
            HttpRequestException or JsonException or KeyNotFoundException or ArgumentException or OperationCanceledException;

    private async void RestoreMod(object sender, RoutedEventArgs e)
    {
        if (ContentList.SelectedItem is not ProfileFileEntry item || !canModifyFiles || importing ||
            !LauncherDialog.Confirm(this, "Вернуть версию мода", "Заменить текущий файл сохранённой версией мода?", "Восстановить"))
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
        catch (Exception error) when (IsFileError(error) || error is InvalidOperationException or HttpRequestException or JsonException or KeyNotFoundException)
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
        var box = new TextBox
        {
            Text = string.Join(Environment.NewLine, lines), Margin = new Thickness(18), IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        box.SetResourceReference(BackgroundProperty, "Surface");
        box.SetResourceReference(ForegroundProperty, "Ink");
        box.SetResourceReference(BorderBrushProperty, "Line");
        report.Content = box;
        report.ShowDialog();
    }
}
