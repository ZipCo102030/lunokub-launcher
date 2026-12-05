using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Lunokub;

internal enum ProfileFileKind { Mods, Resources, Shaders, Worlds, Screenshots, Logs }

internal sealed record ProfileFileEntry(string Name, string Path, string Detail, bool Disabled = false);

internal sealed record TrashEntry(string Folder, string Name, ProfileFileKind Kind, DateTimeOffset Deleted, bool HasBackup)
{
    public string Label => $"{Name} · {LauncherLanguage.Text(Kind switch
    {
        ProfileFileKind.Resources => "Ресурспаки",
        ProfileFileKind.Shaders => "Шейдеры",
        _ => "Моды"
    })} · {Deleted.LocalDateTime:dd.MM.yyyy HH:mm}";
}

internal sealed record TrashRecord(string Name, ProfileFileKind Kind, DateTimeOffset Deleted);

internal sealed class ProfileFiles(string gameFolder)
{
    private static readonly EnumerationOptions SafeTopLevel = new()
    {
        AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true
    };

    public string Folder(ProfileFileKind kind) => Path.Combine(gameFolder, kind switch
    {
        ProfileFileKind.Mods => "mods",
        ProfileFileKind.Resources => "resourcepacks",
        ProfileFileKind.Shaders => "shaderpacks",
        ProfileFileKind.Worlds => "saves",
        ProfileFileKind.Screenshots => "screenshots",
        _ => "logs"
    });

    public ProfileFileEntry[] List(ProfileFileKind kind)
    {
        string folder = Folder(kind);
        if (kind == ProfileFileKind.Worlds)
        {
            if (!Directory.Exists(folder))
                return [];
            return Directory.EnumerateDirectories(folder, "*", SafeTopLevel)
                .Where(path => File.Exists(Path.Combine(path, "level.dat")))
                .Select(path => new ProfileFileEntry(Path.GetFileName(path), path,
                    Directory.GetLastWriteTime(path).ToString("dd.MM.yyyy HH:mm")))
                .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        }

        IEnumerable<string> paths = Files(folder);
        if (kind == ProfileFileKind.Logs)
            paths = paths.Concat(Files(Path.Combine(gameFolder, "crash-reports")));
        var files = paths.Where(path => Matches(kind, path)).Select(path =>
        {
            bool disabled = path.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase);
            string name = Path.GetFileName(path);
            var file = new FileInfo(path);
            string detail = kind is ProfileFileKind.Mods or ProfileFileKind.Resources or ProfileFileKind.Shaders
                ? (disabled ? "Отключён" : "Доступен игре") : file.LastWriteTime.ToString("dd.MM.yyyy HH:mm");
            return new ProfileFileEntry(disabled ? name[..^".disabled".Length] : name, path, detail, disabled);
        });
        return kind is ProfileFileKind.Screenshots or ProfileFileKind.Logs
            ? files.OrderByDescending(item => File.GetLastWriteTimeUtc(item.Path)).ToArray()
            : files.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    public async Task ImportAsync(ProfileFileKind kind, string source, CancellationToken token)
    {
        if (kind is not (ProfileFileKind.Mods or ProfileFileKind.Resources or ProfileFileKind.Shaders) ||
            source.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase) || !Matches(kind, source))
            throw new InvalidDataException("Файл не подходит для выбранного раздела.");

        using var access = ProfileBackup.LockGame(gameFolder);
        string folder = Folder(kind);
        Directory.CreateDirectory(folder);
        string destination = Path.Combine(folder, Path.GetFileName(source));
        if (File.Exists(destination) || File.Exists(destination + ".disabled"))
            throw new IOException("Файл с таким именем уже есть в профиле.");

        string temporary = destination + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var input = File.OpenRead(source))
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
                await input.CopyToAsync(output, token);
            if (kind == ProfileFileKind.Mods)
                await ModInventory.MarkAsync(gameFolder, temporary, new(true, 0, null), token);
            token.ThrowIfCancellationRequested();
            File.Move(temporary, destination);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    internal Task<int> InstallModsAsync(GameCatalog catalog, CatalogModFile[] mods, CancellationToken token,
        InstalledMods? installed = null, ModLoader loader = ModLoader.Vanilla) =>
        InstallCatalogFilesAsync(ProfileFileKind.Mods, catalog, mods, null, token, installed, loader);

    internal async Task<int> InstallCatalogFilesAsync(ProfileFileKind kind, GameCatalog catalog, CatalogModFile[] mods,
        string? curseKey, CancellationToken token, InstalledMods? installed = null, ModLoader loader = ModLoader.Vanilla)
    {
        using var access = ProfileBackup.LockGame(gameFolder);
        string directory = Folder(kind);
        Directory.CreateDirectory(directory);
        var candidates = new List<(CatalogModFile Mod, string Work, string Target)>();
        var added = new List<string>();
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var transfer = catalog.TransferProgress;
        transfer?.Begin("Проверяем файлы профиля…");
        try
        {
            foreach (var mod in mods)
            {
                token.ThrowIfCancellationRequested();
                if (Path.GetFileName(mod.Name) != mod.Name || !Matches(kind, mod.Name) ||
                    !reserved.Add(mod.Name) || (mod.Provider == PackProvider.Modrinth && !mod.File.CanDownload))
                    throw new InvalidDataException("В каталоге указан некорректный файл.");
                string target = Path.Combine(directory, mod.Name);
                if (File.Exists(target) && await PackArchive.MatchesFileAsync(target, mod.File, token))
                    continue;
                if (File.Exists(target) || File.Exists(target + ".disabled"))
                    throw new IOException($"«{mod.Name}» уже есть в сборке. Проверьте установленный файл в списке модов.");
                string work = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
                candidates.Add((mod, work, target));
            }
            if (candidates.Count == 0)
                return 0;
            transfer?.Begin("Скачиваем файлы…", download: true, size: candidates.Sum(file => file.Mod.File.Size));
            for (int i = 0; i < candidates.Count; i++)
            {
                var (mod, work, _) = candidates[i];
                transfer?.SetStage($"Файл {i + 1} из {candidates.Count} · {mod.Name}");
                await catalog.DownloadContentFileAsync(mod, work, curseKey, token);
            }
            token.ThrowIfCancellationRequested();
            transfer?.SetStage("Добавляем файлы в профиль…");
            foreach (var (mod, work, target) in candidates)
            {
                if (mod.Dependency && kind == ProfileFileKind.Mods && installed is not null &&
                    IsRedundantModFile(work, installed, loader))
                {
                    File.Delete(work);
                    continue;
                }
                if (kind == ProfileFileKind.Mods)
                    await ModInventory.MarkAsync(gameFolder, work, new(true, mod.File.CurseProjectId, mod.File.Id), token);
                File.Move(work, target);
                added.Add(target);
            }
            if (kind == ProfileFileKind.Mods && installed is not null && added.Count > 0)
            {
                var keep = candidates.Select(candidate => candidate.Target)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (string target in added)
                {
                    token.ThrowIfCancellationRequested();
                    string[] ids = ModIdsOf(target, loader);
                    if (ids.Length == 0)
                        continue;
                    foreach (var previous in installed.ReplaceableFiles(ids, Path.GetFileName(target)))
                    {
                        if (keep.Contains(previous.Path) || !File.Exists(previous.Path))
                            continue;
                        await TrashModFileAsync(previous.Path, token);
                    }
                }
            }
            return added.Count;
        }
        catch
        {
            foreach (string target in added)
                File.Delete(target);
            throw;
        }
        finally
        {
            foreach (var (_, work, _) in candidates)
                File.Delete(work);
        }
    }

    public void Toggle(ProfileFileKind kind, ProfileFileEntry item)
    {
        if (kind is not (ProfileFileKind.Mods or ProfileFileKind.Resources or ProfileFileKind.Shaders) ||
            !string.Equals(Path.GetDirectoryName(item.Path), Folder(kind), StringComparison.OrdinalIgnoreCase) ||
            !Matches(kind, item.Path))
            throw new InvalidDataException("Файл не принадлежит выбранному разделу.");
        using var access = ProfileBackup.LockGame(gameFolder);
        string destination = item.Disabled ? item.Path[..^".disabled".Length] : item.Path + ".disabled";
        File.Move(item.Path, destination);
    }

    internal async Task DeleteAsync(ProfileFileKind kind, ProfileFileEntry item, CancellationToken token)
    {
        if (kind is not (ProfileFileKind.Mods or ProfileFileKind.Resources or ProfileFileKind.Shaders) ||
            !string.Equals(Path.GetDirectoryName(item.Path), Folder(kind), StringComparison.OrdinalIgnoreCase) ||
            !Matches(kind, item.Path) || (File.GetAttributes(item.Path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Файл не принадлежит выбранному разделу.");
        using var access = ProfileBackup.LockGame(gameFolder);
        if (kind == ProfileFileKind.Mods)
        {
            try { ModInventory.RemoveOrigin(gameFolder, await ModInventory.HashAsync(item.Path, token)); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        token.ThrowIfCancellationRequested();
        MoveToTrash(kind, item.Path);
    }

    private static bool IsRedundantModFile(string path, InstalledMods installed, ModLoader loader)
    {
        try
        {
            if (ModInspection.Read(path, loader, includeEmbedded: false) is not JarMetadata metadata || metadata.Mods.Length == 0)
                return false;
            var mods = metadata.Mods.Where(mod => !mod.ServerOnly).ToArray();
            return mods.Length > 0 && mods.All(mod => IsSatisfied(installed, mod));
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    private static bool IsSatisfied(InstalledMods installed, JarMod mod)
    {
        if (!installed.TryGetVersion(mod.Id, out string known))
            return installed.Contains(mod.Id);
        if (known.Length == 0 || mod.Version.Length == 0 || mod.Version.StartsWith('$'))
            return true;
        return ModInspection.CompareVersions(known, mod.Version) >= 0;
    }

    private static string[] ModIdsOf(string path, ModLoader loader)
    {
        try
        {
            return ModInspection.Read(path, loader, includeEmbedded: false)?.Mods
                .Where(mod => !mod.ServerOnly && mod.Id.Length > 0).Select(mod => mod.Id).ToArray() ?? [];
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    private async Task TrashModFileAsync(string path, CancellationToken token)
    {
        try { ModInventory.RemoveOrigin(gameFolder, await ModInventory.HashAsync(path, token)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        token.ThrowIfCancellationRequested();
        MoveToTrash(ProfileFileKind.Mods, path);
    }

    private string TrashRoot => Path.Combine(gameFolder, ".lunokub", "trash");

    internal void MoveToTrash(ProfileFileKind kind, string path)
    {
        string name = Path.GetFileName(path);
        string backupName = name.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase)
            ? name[..^".disabled".Length] : name;
        string folder = Path.Combine(TrashRoot, Guid.NewGuid().ToString("N"));
        string payload = Path.Combine(folder, "payload");
        Directory.CreateDirectory(folder);
        try
        {
            File.Move(path, payload);
            if (kind == ProfileFileKind.Mods)
            {
                string backup = ModBackupPath(backupName);
                if (File.Exists(backup))
                    File.Move(backup, Path.Combine(folder, "backup.jar"));
            }
            File.WriteAllText(Path.Combine(folder, "entry.json"),
                JsonSerializer.Serialize(new TrashRecord(name, kind, DateTimeOffset.UtcNow)));
        }
        catch
        {
            try
            {
                if (File.Exists(payload) && !File.Exists(path))
                    File.Move(payload, path);
                Directory.Delete(folder, true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    internal TrashEntry[] ListTrash()
    {
        if (!Directory.Exists(TrashRoot))
            return [];
        var result = new List<TrashEntry>();
        foreach (string folder in Directory.EnumerateDirectories(TrashRoot))
        {
            try
            {
                string metadata = Path.Combine(folder, "entry.json");
                if (!File.Exists(metadata))
                    continue;
                if (JsonSerializer.Deserialize<TrashRecord>(File.ReadAllText(metadata)) is not TrashRecord record ||
                    record.Name.Length == 0)
                    continue;
                if (!File.Exists(Path.Combine(folder, "payload")))
                    continue;
                result.Add(new TrashEntry(folder, record.Name, record.Kind, record.Deleted,
                    File.Exists(Path.Combine(folder, "backup.jar"))));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        }
        return result.OrderByDescending(entry => entry.Deleted).ToArray();
    }

    internal async Task<string> RestoreTrashAsync(TrashEntry entry, CancellationToken token)
    {
        using var access = ProfileBackup.LockGame(gameFolder);
        string metadata = Path.Combine(entry.Folder, "entry.json");
        if (JsonSerializer.Deserialize<TrashRecord>(await File.ReadAllTextAsync(metadata, token)) is not TrashRecord record)
            throw new InvalidDataException("Запись корзины повреждена.");
        string folder = Folder(record.Kind);
        string plain = record.Name.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase)
            ? record.Name[..^".disabled".Length] : record.Name;
        string enabledPath = Path.Combine(folder, plain);
        if (File.Exists(enabledPath) || File.Exists(enabledPath + ".disabled"))
            throw new IOException($"«{record.Name}» уже есть в сборке.");
        string target = Path.Combine(folder, record.Name);
        token.ThrowIfCancellationRequested();
        File.Move(Path.Combine(entry.Folder, "payload"), target);
        string backup = Path.Combine(entry.Folder, "backup.jar");
        if (record.Kind == ProfileFileKind.Mods && File.Exists(backup))
        {
            string destination = ModBackupPath(plain);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Move(backup, destination, overwrite: true);
        }
        Directory.Delete(entry.Folder, true);
        return record.Name;
    }

    internal void PurgeTrash(TrashEntry entry)
    {
        using var access = ProfileBackup.LockGame(gameFolder);
        Directory.Delete(entry.Folder, true);
    }

    internal void ClearTrash()
    {
        if (!Directory.Exists(TrashRoot))
            return;
        using var access = ProfileBackup.LockGame(gameFolder);
        foreach (string folder in Directory.EnumerateDirectories(TrashRoot))
        {
            try { Directory.Delete(folder, true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    internal bool HasModBackup(ProfileFileEntry item) => File.Exists(ModBackupPath(item));

    internal async Task ReplaceModAsync(ProfileFileEntry item, ModUpdate update, GameCatalog catalog, string? key, CancellationToken token)
    {
        using var access = ProfileBackup.LockGame(gameFolder);
        ValidateMod(item);
        if (await ModInventory.HashAsync(item.Path, token) != update.OriginalHash)
            throw new InvalidDataException("Мод изменился после проверки. Проверьте обновления снова.");
        string backup = ModBackupPath(item);
        Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
        string temporary = item.Path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await catalog.DownloadContentFileAsync(update.File, temporary, key, token);
            bool locallyAdded = ModInventory.ReadOrigin(gameFolder, update.OriginalHash)?.Local == true;
            await ModInventory.MarkAsync(gameFolder, temporary,
                new(locallyAdded, update.File.File.CurseProjectId, update.File.File.Id), token);
            if (await ModInventory.HashAsync(item.Path, token) != update.OriginalHash)
                throw new InvalidDataException("Мод изменился после проверки. Проверьте обновления снова.");
            token.ThrowIfCancellationRequested();
            File.Replace(temporary, item.Path, backup);
        }
        finally { File.Delete(temporary); }
    }

    internal async Task RestoreModAsync(ProfileFileEntry item, CancellationToken token)
    {
        using var access = ProfileBackup.LockGame(gameFolder);
        ValidateMod(item);
        string backup = ModBackupPath(item);
        if ((File.GetAttributes(backup) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Копия мода недоступна.");
        string temporary = item.Path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var input = new FileStream(backup, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true))
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                await input.CopyToAsync(output, token);
            token.ThrowIfCancellationRequested();
            File.Replace(temporary, item.Path, null);
            File.Delete(backup);
        }
        finally { File.Delete(temporary); }
    }

    private void ValidateMod(ProfileFileEntry item)
    {
        if (!string.Equals(Path.GetDirectoryName(item.Path), Folder(ProfileFileKind.Mods), StringComparison.OrdinalIgnoreCase) ||
            !Matches(ProfileFileKind.Mods, item.Path) || (File.GetAttributes(item.Path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Файл не принадлежит выбранному разделу.");
    }

    private string ModBackupPath(ProfileFileEntry item) => ModBackupPath(item.Name);

    private string ModBackupPath(string name) => Path.Combine(gameFolder, ".lunokub", "mod-backups",
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(name.ToUpperInvariant()))) + ".jar");

    public static async Task<string> ReadLogAsync(string path)
    {
        const int limit = 180_000;
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase))
        {
            using var compressed = new GZipStream(file, CompressionMode.Decompress);
            using var reader = new StreamReader(compressed, Encoding.UTF8);
            var buffer = new char[limit + 1];
            int length = await reader.ReadBlockAsync(buffer);
            return new string(buffer, 0, Math.Min(length, limit)) +
                (length > limit ? "\n\nПоказано начало сжатого журнала." : "");
        }

        bool clipped = file.Length > limit;
        if (clipped)
            file.Position = file.Length - limit;
        using var tail = new StreamReader(file, Encoding.UTF8);
        var characters = new char[limit];
        int read = await tail.ReadBlockAsync(characters);
        return (clipped ? "Показан конец журнала.\n\n" : "") + new string(characters, 0, read);
    }

    private static IEnumerable<string> Files(string folder) =>
        Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "*", SafeTopLevel) : [];

    private static bool Matches(ProfileFileKind kind, string path)
    {
        if (path.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase))
            path = path[..^".disabled".Length];
        string ext = Path.GetExtension(path).ToLowerInvariant();
        return kind switch
        {
            ProfileFileKind.Mods => ext == ".jar",
            ProfileFileKind.Resources or ProfileFileKind.Shaders => ext == ".zip",
            ProfileFileKind.Screenshots => ext is ".png" or ".jpg" or ".jpeg",
            ProfileFileKind.Logs => ext is ".log" or ".gz" or ".txt",
            _ => false
        };
    }
}
