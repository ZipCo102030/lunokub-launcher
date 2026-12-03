using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Lunokub;

internal enum ModLoader
{
    Vanilla,
    Fabric,
    Forge,
    NeoForge,
    Quilt,
    OptiFabric
}

internal enum PackProvider
{
    Modrinth,
    CurseForge,
    ATLauncher,
    Ftb,
    FtbLegacy,
    Technic
}

internal sealed record PackReference(PackProvider Provider, string ProjectId, string ReleaseId, string ReleaseName)
{
    [JsonIgnore]
    public string ArchiveName => Provider == PackProvider.Modrinth ? "modpack.mrpack" : "modpack.zip";
}

internal sealed record GameProfile(Guid Id, string Name, string MinecraftVersion, ModLoader Loader, PackReference? Pack = null)
{
    public string Group { get; init; } = "";
    public string? LoaderVersion { get; init; }
    public string? IconUrl { get; init; }
    public bool HasGameContent { get; init; }
    public int? RecommendedMemoryMiB { get; init; }
    public bool IsPinned { get; init; }
    public PackReference? InstalledPack { get; init; }
    public Guid? BackupOwnerId { get; init; }
    public string? UpdateBackupName { get; init; }
    [JsonIgnore]
    public bool HasBackup { get; init; }
    public string Notes { get; init; } = "";
    public ServerBookmark[] Servers { get; init; } = [];
    public ProfilePreferences? Overrides { get; init; }
    public DateTimeOffset? LastPlayed { get; init; }
    public long PlaySeconds { get; init; }
    public long LastSessionSeconds { get; init; }

    public GameProfile RecordSession(TimeSpan elapsed)
    {
        long seconds = Math.Clamp((long)elapsed.TotalSeconds, 0L, (long)TimeSpan.MaxValue.TotalSeconds);
        return this with
        {
            LastSessionSeconds = seconds,
            PlaySeconds = Math.Min(Math.Max(0, PlaySeconds), long.MaxValue - seconds) + seconds
        };
    }

    [JsonIgnore]
    public string Summary => $"Minecraft {MinecraftVersion} · {Loader}" +
        (LoaderVersion is null ? "" : $" {LoaderVersion}") +
        ((Pack ?? InstalledPack) is PackReference source ? $" · {source.Provider}" : "");

    [JsonIgnore]
    public string LaunchLabel => $"{Name} · {MinecraftVersion} · {Loader}";

    [JsonIgnore]
    public string LoaderMark => Pack?.Provider switch
    {
        PackProvider.Modrinth => "M",
        PackProvider.CurseForge => "C",
        _ => Loader switch { ModLoader.Vanilla => "V", ModLoader.NeoForge => "N", ModLoader.Quilt => "Q",
            ModLoader.OptiFabric => "O", _ => "F" }
    };

    public static bool IsValidName(string? name) =>
        name is { Length: > 0 and <= 64 } && !string.IsNullOrWhiteSpace(name) && !name.Any(char.IsControl);

    public static bool IsValidVersion(string? version) =>
        version is not null && Regex.IsMatch(version, @"\A[A-Za-z0-9][A-Za-z0-9._+\-]{0,47}\z", RegexOptions.CultureInvariant);
}

internal sealed class ProfileLibrary(string root)
{
    internal string RootPath => Path.GetFullPath(root);
    internal string DownloadCache => Path.Combine(root, ".downloads");
    private const string ProfileFile = "profile.json";
    private const string GameDirectory = "game";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter<ModLoader>(allowIntegerValues: false) }
    };

    public GameProfile[] Load(out string? warning)
    {
        warning = null;
        string[] directories;
        try
        {
            directories = Directory.GetDirectories(root);
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            warning = "Не удалось открыть папку сборок. Проверьте путь в общих настройках.";
            return [];
        }

        var profiles = new List<GameProfile>();
        int skipped = 0;
        foreach (string directory in directories)
        {
            if (!Guid.TryParseExact(Path.GetFileName(directory), "N", out Guid id))
                continue;
            if (File.Exists(ProfileBackup.TrashMarker(Path.Combine(directory, GameDirectory))))
                continue;

            try
            {
                string path = Path.Combine(directory, ProfileFile);
                var profile = JsonSerializer.Deserialize<GameProfile>(File.ReadAllText(path), JsonOptions);
                if (profile is not null && profile.Id == id && GameProfile.IsValidName(profile.Name) &&
                    GameProfile.IsValidVersion(profile.MinecraftVersion) && Enum.IsDefined(profile.Loader) &&
                    (profile.Pack is null || Enum.IsDefined(profile.Pack.Provider)))
                {
                    profiles.Add(profile with { HasBackup = LatestBackup(profile.Id) is not null ||
                        PreviousVersionBackup(profile) is not null });
                    continue;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                // A broken profile must not prevent the rest of the library from loading.
            }
            skipped++;
        }

        if (skipped > 0)
            warning = $"Не удалось прочитать профили в {skipped} папках.";
        return profiles.OrderBy(profile => profile.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(profile => profile.Id).ToArray();
    }

    public async Task<GameProfile> CreateAsync(string name, string version, ModLoader loader,
        PackReference? pack, Func<string, CancellationToken, Task>? writePack, CancellationToken cancellation,
        string group = "", string? loaderVersion = null, string? iconUrl = null,
        Func<string, CancellationToken, Task>? writeGame = null,
        Func<string, string, CancellationToken, Task>? installArchive = null, PackReference? installedSource = null,
        Guid? profileId = null, Func<int?>? recommendedMemory = null)
    {
        if (!GameProfile.IsValidName(name) || !GameProfile.IsValidVersion(version) || !Enum.IsDefined(loader))
            throw new ArgumentException("Укажите допустимое имя, версию Minecraft и загрузчик.");
        if ((pack is null) != (writePack is null))
            throw new ArgumentException("Для сборки нужен файл архива.");
        if (group.Length > 48 || group.Any(char.IsControl) ||
            (loaderVersion is not null && (pack is not null || loader == ModLoader.Vanilla || !GameProfile.IsValidVersion(loaderVersion))))
            throw new ArgumentException("Укажите допустимую группу и версию загрузчика.");

        var profile = new GameProfile(profileId ?? Guid.NewGuid(), name, version, loader, pack)
        {
            Group = group, LoaderVersion = loaderVersion, IconUrl = CatalogArtwork.SafeUri(iconUrl)?.AbsoluteUri,
            HasGameContent = writeGame is not null, InstalledPack = installedSource
        };
        string target = ProfileFolder(profile);
        string resolvedRoot = Path.GetFullPath(root);
        string stageName = $".new-{Guid.NewGuid():N}";
        string staging = Path.Combine(resolvedRoot, stageName);
        Directory.CreateDirectory(staging);
        try
        {
            Directory.CreateDirectory(Path.Combine(staging, GameDirectory));
            if (writeGame is not null)
                await writeGame(Path.Combine(staging, GameDirectory), cancellation);
            if (pack is not null && writePack is not null)
            {
                string archivePath = Path.Combine(staging, pack.ArchiveName);
                await writePack(archivePath, cancellation);
                PackGame game = PackArchive.Read(archivePath);
                if (pack.Provider != game.Provider)
                    throw new InvalidDataException("Формат архива не совпал с выбранным каталогом.");
                profile = profile with { MinecraftVersion = game.Minecraft, Loader = game.Loader };
                if (installArchive is not null)
                {
                    await installArchive(archivePath, Path.Combine(staging, GameDirectory), cancellation);
                    profile = profile with { Pack = null, InstalledPack = pack, HasGameContent = true, LoaderVersion = game.LoaderVersion };
                    File.Delete(archivePath);
                }
            }
            profile = profile with { RecommendedMemoryMiB = recommendedMemory?.Invoke() };
            await File.WriteAllTextAsync(Path.Combine(staging, ProfileFile), JsonSerializer.Serialize(profile, JsonOptions), cancellation);
            cancellation.ThrowIfCancellationRequested();
            Directory.Move(staging, target);
        }
        catch
        {
            try
            {
                if (Path.GetRelativePath(resolvedRoot, staging) == stageName &&
                    (File.GetAttributes(staging) & FileAttributes.ReparsePoint) == 0)
                    Directory.Delete(staging, recursive: true);
            }
            catch (Exception cleanupError) when (cleanupError is IOException or UnauthorizedAccessException)
            {
                // Incomplete staging directories are ignored when the library loads.
            }
            throw;
        }
        return profile;
    }

    public string GameFolder(GameProfile profile) => Path.Combine(ProfileFolder(profile), GameDirectory);

    public string FilesFolder(GameProfile profile) => profile.Pack is null ? GameFolder(profile) : ProfileFolder(profile);

    public GameProfile Update(GameProfile existing, Func<GameProfile, GameProfile> apply)
    {
        string folder = ProfileFolder(existing);
        string path = Path.Combine(folder, ProfileFile);
        using var editLock = new FileStream(Path.Combine(folder, ".profile.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        if (File.Exists(ProfileBackup.TrashMarker(GameFolder(existing))))
            throw new IOException("Сборка находится в корзине Lunokub.");
        var latest = JsonSerializer.Deserialize<GameProfile>(File.ReadAllText(path), JsonOptions);
        if (latest is null || latest.Id != existing.Id)
            throw new InvalidDataException("Профиль был перемещён или повреждён.");

        GameProfile updated = apply(latest);
        if (updated.Id != latest.Id || updated.Pack != latest.Pack || updated.InstalledPack != latest.InstalledPack || !GameProfile.IsValidName(updated.Name) ||
            !GameProfile.IsValidVersion(updated.MinecraftVersion) || !Enum.IsDefined(updated.Loader) ||
            (latest.Pack is not null && (updated.Loader != latest.Loader || updated.MinecraftVersion != latest.MinecraftVersion)))
            throw new InvalidDataException("Изменения профиля недопустимы.");

        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(updated, JsonOptions));
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
        return updated;
    }

    public string GetProfileFolder(GameProfile profile) => ProfileFolder(profile);

    public void Recycle(GameProfile profile)
    {
        string folder = Path.GetFullPath(ProfileFolder(profile));
        CheckOrdinaryDirectory(root);
        CheckOrdinaryDirectory(folder);
        string game = GameFolder(profile);
        CheckOrdinaryDirectory(game);

        using var editLock = new FileStream(Path.Combine(folder, ".profile.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        using var gameLock = ProfileBackup.LockGame(game);
        using var marker = new FileStream(ProfileBackup.TrashMarker(game), FileMode.CreateNew);
    }

    public Guid? RestoreLatest()
    {
        if (!Directory.Exists(root))
            return null;

        CheckOrdinaryDirectory(root);
        string? folder = Directory.EnumerateDirectories(root)
            .Where(path => Guid.TryParseExact(Path.GetFileName(path), "N", out _))
            .Where(path => File.Exists(ProfileBackup.TrashMarker(Path.Combine(path, GameDirectory))))
            .OrderByDescending(path => File.GetLastWriteTimeUtc(ProfileBackup.TrashMarker(Path.Combine(path, GameDirectory))))
            .FirstOrDefault();
        if (folder is null)
            return null;

        CheckOrdinaryDirectory(folder);
        string game = Path.Combine(folder, GameDirectory);
        CheckOrdinaryDirectory(game);
        using var editLock = new FileStream(Path.Combine(folder, ".profile.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        using var gameLock = ProfileBackup.LockGame(game, allowTrashed: true);
        string marker = ProfileBackup.TrashMarker(game);
        if (!File.Exists(marker))
            return null;
        File.Delete(marker);
        return Guid.ParseExact(Path.GetFileName(folder), "N");
    }

    private static void CheckOrdinaryDirectory(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Перенос папок, открытых через ссылку Windows, недоступен.");
    }

    public async Task ExportAsync(GameProfile profile, string destination, CancellationToken token)
    {
        using var access = ProfileBackup.LockGame(GameFolder(profile));
        await ProfileBackup.ExportAsync(ProfileFolder(profile), destination, token);
    }

    public async Task<GameProfile> DuplicateAsync(GameProfile source, CancellationToken cancellation)
    {
        using var access = ProfileBackup.LockGame(GameFolder(source));
        const string suffix = " — копия";
        var copy = SeparateCopy(source, suffix);
        return await WriteCopyAsync(copy, (staging, token) => ProfileBackup.CopyContentsAsync(ProfileFolder(source), staging, token),
            cancellation);
    }

    private static GameProfile SeparateCopy(GameProfile source, string suffix) => source with
    {
        Id = Guid.NewGuid(),
        Name = source.Name[..Math.Min(source.Name.Length, 64 - suffix.Length)].TrimEnd() + suffix,
        LastPlayed = null, PlaySeconds = 0, LastSessionSeconds = 0, HasBackup = false, BackupOwnerId = null, UpdateBackupName = null
    };

    private string BackupFolder(Guid profileId) => Path.Combine(root, ".backups", profileId.ToString("N"));

    private string? LatestBackup(Guid profileId)
    {
        var folder = BackupFolder(profileId);
        try
        {
            return Directory.EnumerateFiles(folder, "*.zip")
                .OrderByDescending(Path.GetFileName, StringComparer.Ordinal).FirstOrDefault();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public async Task<GameProfile> RestoreBackupAsync(GameProfile source, CancellationToken token)
    {
        Guid owner = source.Id;
        string? path = LatestBackup(owner);
        if (path is null && source.BackupOwnerId is Guid previous)
        {
            owner = previous;
            path = PreviousVersionBackup(source);
        }
        return await RestoreSnapshotAsync(path, owner, token);
    }

    internal async Task<GameProfile> RollbackAsync(GameProfile source, CancellationToken token)
    {
        if (source.BackupOwnerId is not Guid previous)
            throw new InvalidDataException("Для этой сборки нет предыдущей версии.");
        token.ThrowIfCancellationRequested();
        GameProfile? existing = Load(out _).FirstOrDefault(profile => profile.Id == previous);
        return existing ?? await RestoreSnapshotAsync(PreviousVersionBackup(source), previous, token);
    }

    private string? PreviousVersionBackup(GameProfile source)
    {
        if (source.BackupOwnerId is not Guid owner)
            return null;
        if (source.UpdateBackupName is not string name)
            return LatestBackup(owner);
        if (name != Path.GetFileName(name) || !name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            return null;
        string path = Path.Combine(BackupFolder(owner), name);
        return File.Exists(path) ? path : null;
    }

    private async Task<GameProfile> RestoreSnapshotAsync(string? path, Guid owner, CancellationToken token)
    {
        if (path is null)
            throw new FileNotFoundException("Резервная копия не найдена.");
        using var archive = ZipFile.OpenRead(path);
        var profileEntry = archive.GetEntry(ProfileFile);
        if (profileEntry is null || profileEntry.Length > 1024 * 1024)
            throw new InvalidDataException("В резервной копии отсутствуют настройки профиля.");
        await using var metadata = profileEntry.Open();
        var settings = await JsonSerializer.DeserializeAsync<GameProfile>(metadata, JsonOptions, token);
        if (settings is null || settings.Id != owner || settings.Pack is not null || !GameProfile.IsValidName(settings.Name) ||
            !GameProfile.IsValidVersion(settings.MinecraftVersion))
            throw new InvalidDataException("Резервная копия не соответствует профилю.");
        return await WriteCopyAsync(SeparateCopy(settings, " — восстановлено"), async (staging, cancellation) =>
        {
            await GameCatalog.ExtractPackFolderAsync(archive, GameDirectory, Path.Combine(staging, GameDirectory),
                64L * 1024 * 1024 * 1024, cancellation);
        }, token);
    }

    public async Task<GameProfile> UpdatePackAsync(GameProfile source, PackReference release,
        Func<string, CancellationToken, Task> download, Func<string, string, CancellationToken, Task> install, CancellationToken token)
    {
        return await UpdatePackFilesAsync(source, release, async (staging, cancellation) =>
        {
            string package = Path.Combine(staging, release.ArchiveName);
            await download(package, cancellation);
            PackGame metadata = PackArchive.Read(package);
            if (metadata.Provider != release.Provider)
                throw new InvalidDataException("Формат обновления не соответствует сборке.");
            await install(package, Path.Combine(staging, GameDirectory), cancellation);
            File.Delete(package);
            return metadata;
        }, token);
    }

    internal Task<GameProfile> UpdateFtbPackAsync(GameProfile source, PackReference release, PackFile version,
        Func<string, CancellationToken, Task> download, CancellationToken token) =>
        UpdatePackFilesAsync(source, release, async (staging, cancellation) =>
        {
            await download(Path.Combine(staging, GameDirectory), cancellation);
            return new PackGame(PackProvider.Ftb, source.Name, version.Minecraft, version.Loader, version.Id, version.LoaderVersion);
        }, token);

    private async Task<GameProfile> UpdatePackFilesAsync(GameProfile source, PackReference release,
        Func<string, CancellationToken, Task<PackGame>> install, CancellationToken token)
    {
        if (source.InstalledPack is not PackReference current || current.Provider != release.Provider ||
            current.ProjectId != release.ProjectId || current.ReleaseId == release.ReleaseId)
            throw new InvalidDataException("Обновление не соответствует сборке.");
        string game = GameFolder(source);
        using var access = ProfileBackup.LockGame(game);
        string backups = BackupFolder(source.Id);
        Directory.CreateDirectory(backups);
        string snapshot = Path.Combine(backups, $"{DateTime.UtcNow:yyyyMMdd-HHmmssfff}-{Guid.NewGuid():N}.zip");
        await ProfileBackup.ExportAsync(ProfileFolder(source), snapshot, token);

        var copy = SeparateCopy(source, " — обновление") with
        {
            InstalledPack = release, BackupOwnerId = source.Id, UpdateBackupName = Path.GetFileName(snapshot)
        };
        return await WriteCopyAsync(copy, async (staging, cancellation) =>
        {
            PackGame metadata = await install(staging, cancellation);
            string destination = Path.Combine(staging, GameDirectory);
            await ProfileBackup.CopyPlayerDataAsync(game, destination, cancellation);
            var history = await ModInventory.CompareAsync(game, destination, cancellation);
            await File.WriteAllTextAsync(Path.Combine(staging, "mod-changes.json"), JsonSerializer.Serialize(history, JsonOptions), cancellation);
            return copy with { MinecraftVersion = metadata.Minecraft, Loader = metadata.Loader, LoaderVersion = metadata.LoaderVersion };
        }, token);
    }

    internal ModChange[]? ReadModChanges(GameProfile profile)
    {
        string path = Path.Combine(ProfileFolder(profile), "mod-changes.json");
        return File.Exists(path) ? JsonSerializer.Deserialize<ModChange[]>(File.ReadAllText(path), JsonOptions) ?? [] : null;
    }

    private Task<GameProfile> WriteCopyAsync(GameProfile copy, Func<string, CancellationToken, Task> write, CancellationToken token) =>
        WriteCopyAsync(copy, async (staging, cancellation) => { await write(staging, cancellation); return copy; }, token);

    private async Task<GameProfile> WriteCopyAsync(GameProfile copy, Func<string, CancellationToken, Task<GameProfile>> write,
        CancellationToken cancellation)
    {
        string resolvedRoot = Path.GetFullPath(root);
        string stageName = $".copy-{copy.Id:N}";
        string staging = Path.Combine(resolvedRoot, stageName);
        Directory.CreateDirectory(Path.Combine(staging, GameDirectory));
        try
        {
            copy = await write(staging, cancellation);
            await File.WriteAllTextAsync(Path.Combine(staging, ProfileFile), JsonSerializer.Serialize(copy, JsonOptions), cancellation);
            cancellation.ThrowIfCancellationRequested();
            Directory.Move(staging, ProfileFolder(copy));
            return copy;
        }
        catch
        {
            try
            {
                if (Path.GetRelativePath(resolvedRoot, staging) == stageName &&
                    (File.GetAttributes(staging) & FileAttributes.ReparsePoint) == 0)
                    Directory.Delete(staging, recursive: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Incomplete staging directories are ignored by the library.
            }
            throw;
        }
    }

    private string ProfileFolder(GameProfile profile) => Path.Combine(root, profile.Id.ToString("N"));
}
