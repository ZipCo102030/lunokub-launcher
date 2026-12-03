using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Lunokub;

internal sealed record FtbLocalImport(string Folder, string Name, string Minecraft, ModLoader Loader, string? LoaderVersion)
{
    internal static readonly string[] GameFolders =
    [
        "mods", "config", "defaultconfigs", "saves", "resourcepacks", "shaderpacks", "kubejs", "scripts",
        "patchouli_books", "journeymap", "XaeroWaypoints", "XaeroWorldMap", "screenshots"
    ];
    internal static readonly string[] GameFiles = ["options.txt", "servers.dat", "optionsof.txt", "optionsshaders.txt"];

    public static FtbLocalImport Read(string folder)
    {
        folder = Path.GetFullPath(folder);
        CheckLocal(folder);
        string metadata = Path.Combine(folder, "instance.json");
        if (!File.Exists(metadata) || new FileInfo(metadata).Length > 4 * 1024 * 1024)
            throw new InvalidDataException("Выберите папку экземпляра FTB App, в которой есть instance.json.");
        CheckLocal(metadata);
        using var stream = File.OpenRead(metadata);
        using var document = JsonDocument.Parse(stream);
        var root = document.RootElement;
        string minecraft = ReadString(root, "mcVersion");
        if (!GameProfile.IsValidVersion(minecraft))
            throw new InvalidDataException("В экземпляре FTB App не указана версия Minecraft.");

        string id = ReadString(root, "modLoader");
        var match = Regex.Match(id, @"(?:^|-)(neoforge|forge|fabric(?:-loader)?|quilt(?:-loader)?)-(.+)$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        if (id.Length > 0 && !match.Success)
            throw new InvalidDataException("Не удалось распознать загрузчик экземпляра FTB App.");
        var loader = match.Success ? GameCatalog.ParseLoader([match.Groups[1].Value]) : ModLoader.Vanilla;
        string? loaderVersion = match.Success ? match.Groups[2].Value : null;
        if (!GameProfile.IsValidVersion(loaderVersion))
            loaderVersion = null;
        string name = ReadString(root, "name");
        return new FtbLocalImport(folder, name.Length == 0 ? Path.GetFileName(folder) : name, minecraft, loader, loaderVersion);
    }

    public async Task CopyAsync(string destination, CancellationToken token)
    {
        CheckLocal(Folder);
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (string directory in GameFolders)
        {
            string source = Path.Combine(Folder, directory);
            if (!Directory.Exists(source) || (File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
                continue;
            foreach (string file in Directory.EnumerateFiles(source, "*", options))
            {
                if (!Path.GetFileName(file).Equals("session.lock", StringComparison.OrdinalIgnoreCase))
                    await CopyFileAsync(file, destination, token);
            }
        }
        foreach (string file in GameFiles.Select(name => Path.Combine(Folder, name)).Where(File.Exists))
        {
            if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0)
                await CopyFileAsync(file, destination, token);
        }
    }

    private async Task CopyFileAsync(string source, string destination, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string target = Path.Combine(destination, Path.GetRelativePath(Folder, source));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
        await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true);
        await input.CopyToAsync(output, token);
    }

    private static void CheckLocal(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Выберите исходную папку FTB App без перенаправления Windows.");
    }

    private static string ReadString(JsonElement root, string key) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? "" : "";
}
