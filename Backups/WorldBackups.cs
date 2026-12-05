using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Lunokub;

internal sealed record WorldBackup(string Name, string Path, DateTime Created)
{
    public string Label => $"{Name} · {Created:g}";
}

internal sealed class WorldBackups(string gameFolder)
{
    private string Saves => Path.Combine(gameFolder, "saves");
    private string Backups => Path.Combine(gameFolder, ".lunokub", "world-backups");

    internal WorldBackup[] List()
    {
        if (!Directory.Exists(Backups))
            return [];
        CheckDirectory(Backups);
        return Directory.EnumerateFiles(Backups, "*.zip", new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint })
            .Select(path => new WorldBackup(Path.GetFileNameWithoutExtension(path).Split("--", 3).Last(), path, File.GetLastWriteTime(path)))
            .OrderByDescending(item => item.Created).ToArray();
    }

    internal async Task SaveAsync(ProfileFileEntry world, CancellationToken token)
    {
        using var access = ProfileBackup.LockGame(gameFolder);
        CheckDirectory(Saves);
        if (!string.Equals(Path.GetDirectoryName(world.Path), Saves, StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(Path.Combine(world.Path, "level.dat")))
            throw new InvalidDataException("Выбранный мир недоступен.");
        CheckDirectory(world.Path);
        Directory.CreateDirectory(Backups);
        CheckDirectory(Backups);
        string destination = Path.Combine(Backups, $"{DateTime.UtcNow:yyyyMMdd-HHmmssfff}--{Guid.NewGuid():N}--{SafeName(world.Name)}.zip");
        await ProfileBackup.ExportWorldAsync(world.Path, destination, token);
    }

    internal async Task<string> RestoreAsync(WorldBackup backup, CancellationToken token)
    {
        using var access = ProfileBackup.LockGame(gameFolder);
        CheckDirectory(Backups);
        if (!string.Equals(Path.GetDirectoryName(backup.Path), Backups, StringComparison.OrdinalIgnoreCase) ||
            (File.GetAttributes(backup.Path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Копия мира недоступна.");
        Directory.CreateDirectory(Saves);
        CheckDirectory(Saves);
        string staging = Path.Combine(Backups, $".restore-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        try
        {
            using var archive = ZipFile.OpenRead(backup.Path);
            if (archive.GetEntry("world/level.dat") is null)
                throw new InvalidDataException("В копии нет файла level.dat.");
            await GameCatalog.ExtractPackFolderAsync(archive, "world", staging, 64L * 1024 * 1024 * 1024, token);
            string prefix = SafeName(backup.Name) + " (restore)";
            string restored = prefix;
            for (int suffix = 2; Directory.Exists(Path.Combine(Saves, restored)) || File.Exists(Path.Combine(Saves, restored)); suffix++)
                restored = $"{prefix} {suffix}";
            token.ThrowIfCancellationRequested();
            Directory.Move(staging, Path.Combine(Saves, restored));
            return restored;
        }
        finally
        {
            if (Directory.Exists(staging))
                Directory.Delete(staging, recursive: true);
        }
    }

    private static void CheckDirectory(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Символические ссылки в папках миров не поддерживаются.");
    }

    private static string SafeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        string result = new string(name.Select(c => invalid.Contains(c) ? '_' : c).Take(64).ToArray()).Trim(' ', '.');
        return result.Length == 0 ? "World" : result;
    }
}
