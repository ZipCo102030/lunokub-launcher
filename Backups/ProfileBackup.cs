using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;

namespace Lunokub;

internal static class ProfileBackup
{
    private static readonly EnumerationOptions SafeTree = new()
    {
        RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint
    };

    public static string TrashMarker(string gameFolder) => Path.Combine(gameFolder, ".lunokub", "trashed");

    public static FileStream LockGame(string gameFolder, bool allowTrashed = false)
    {
        string state = Path.Combine(gameFolder, ".lunokub");
        Directory.CreateDirectory(state);
        FileStream access;
        try
        {
            access = new FileStream(Path.Combine(state, "game.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException error)
        {
            throw new IOException("Этот профиль уже запущен или его папка заблокирована.", error);
        }
        if (allowTrashed || !File.Exists(TrashMarker(gameFolder)))
            return access;
        access.Dispose();
        throw new IOException("Сборка находится в корзине Lunokub.");
    }

    public static Task ExportAsync(string source, string destination, CancellationToken token) =>
        ExportArchiveAsync(source, destination, "", token);

    internal static Task ExportWorldAsync(string source, string destination, CancellationToken token) =>
        ExportArchiveAsync(source, destination, "world/", token);

    private static async Task ExportArchiveAsync(string source, string destination, string prefix, CancellationToken token)
    {
        if (IsInside(source, destination))
            throw new IOException("Сохраните ZIP за пределами папки этой сборки.");

        string temporary = destination + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                using var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
                foreach (var (path, relative) in Entries(source, includeProfile: true))
                {
                    token.ThrowIfCancellationRequested();
                    var item = archive.CreateEntry(prefix + relative.Replace('\\', '/'), CompressionLevel.Fastest);
                    await using Stream entry = item.Open();
                    await CopyAsync(path, entry, token);
                }
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public static async Task CopyContentsAsync(string source, string destination, CancellationToken token)
    {
        foreach (var (path, relative) in Entries(source, includeProfile: false))
        {
            token.ThrowIfCancellationRequested();
            string target = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true);
            await CopyAsync(path, output, token);
        }
    }

    public static async Task CopyPlayerDataAsync(string source, string destination, CancellationToken token)
    {
        string saves = Path.Combine(source, "saves");
        if (Directory.Exists(saves) && (File.GetAttributes(saves) & FileAttributes.ReparsePoint) == 0)
        {
            foreach (string world in Directory.EnumerateDirectories(saves, "*", new EnumerationOptions
                     { AttributesToSkip = FileAttributes.ReparsePoint }))
            {
                token.ThrowIfCancellationRequested();
                string name = Path.GetFileName(world);
                string target = Path.Combine(destination, "saves", name);
                int suffix = 1;
                while (Directory.Exists(target) || File.Exists(target))
                    target = Path.Combine(destination, "saves", $"{name} (мир игрока {suffix++})");
                await CopyContentsAsync(world, target, token);
            }
        }
        string screenshots = Path.Combine(source, "screenshots");
        if (Directory.Exists(screenshots) && (File.GetAttributes(screenshots) & FileAttributes.ReparsePoint) == 0)
        {
            string target = Path.Combine(destination, "screenshots");
            if (Directory.Exists(target))
                target = Path.Combine(target, "из предыдущей версии " + Guid.NewGuid().ToString("N")[..8]);
            await CopyContentsAsync(screenshots, target, token);
        }
        foreach (string name in new[] { "options.txt", "servers.dat" })
        {
            string original = Path.Combine(source, name);
            if (!File.Exists(original) || (File.GetAttributes(original) & FileAttributes.ReparsePoint) != 0)
                continue;
            await using var output = new FileStream(Path.Combine(destination, name), FileMode.Create, FileAccess.Write, FileShare.None);
            await CopyAsync(original, output, token);
        }
    }

    private static async Task CopyAsync(string path, Stream output, CancellationToken token)
    {
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
        await input.CopyToAsync(output, token);
    }

    private static IEnumerable<(string Path, string Relative)> Entries(string source, bool includeProfile)
    {
        string runtime = Path.Combine("game", ".lunokub");
        string appearance = Path.Combine("game", InGameAppearance.ModDirectory, InGameAppearance.TextureDirectory);
        string gameAppearance = Path.Combine(InGameAppearance.ModDirectory, InGameAppearance.TextureDirectory);
        foreach (string path in Directory.EnumerateFiles(source, "*", SafeTree))
        {
            string relative = Path.GetRelativePath(source, path);
            string name = Path.GetFileName(path);
            if (IsInside(runtime, relative) || IsInside(appearance, relative) || IsInside(gameAppearance, relative) ||
                name.Equals("session.lock", StringComparison.OrdinalIgnoreCase) ||
                relative.Equals(".profile.lock", StringComparison.OrdinalIgnoreCase) ||
                (relative.StartsWith("profile.json.", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) ||
                (!includeProfile && relative.Equals("profile.json", StringComparison.OrdinalIgnoreCase)))
                continue;
            yield return (path, relative);
        }
    }

    private static bool IsInside(string directory, string path)
    {
        string relative = Path.GetRelativePath(directory, path);
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }
}
