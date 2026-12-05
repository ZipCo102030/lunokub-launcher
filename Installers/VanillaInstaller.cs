using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Lunokub;

internal sealed class VanillaInstaller(string gameCache, HttpClient http)
{
    internal const string ManifestUrl = "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json";
    private const string AssetHost = "https://resources.download.minecraft.net";
    private static readonly HashSet<string> OfficialHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "piston-meta.mojang.com", "piston-data.mojang.com", "libraries.minecraft.net",
        "resources.download.minecraft.net"
    };

    internal readonly record struct ProgressUpdate(string Stage, int Completed = 0, int Total = 0);

    private sealed record Download(Uri Url, string Path, string Hash, long? Size);

    public static bool Supports(GameProfile profile) =>
        profile.Pack is null && profile.Loader == ModLoader.Vanilla &&
        Version.TryParse(profile.MinecraftVersion, out var version) && version >= new Version(1, 20, 1) &&
        version.ToString() == profile.MinecraftVersion && RuntimeInformation.OSArchitecture == Architecture.X64;

    public bool IsInstalled(GameProfile profile) => Supports(profile) && File.Exists(Marker(profile.MinecraftVersion)) &&
        File.Exists(Path.Combine(gameCache, "versions", profile.MinecraftVersion, $"{profile.MinecraftVersion}.jar"));

    public async Task InstallAsync(GameProfile profile, IProgress<ProgressUpdate> progress, CancellationToken cancellation)
    {
        if (!Supports(profile))
            throw new InvalidDataException("Поддерживаются релизы Minecraft от 1.20.1 на Windows x64.");
        string versionId = profile.MinecraftVersion;
        string marker = Marker(versionId);
        Directory.CreateDirectory(gameCache);
        using var installationLock = new FileStream(
            Path.Combine(gameCache, "vanilla-install.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);

        File.Delete(marker);
        progress.Report(new("Получаем список файлов Mojang…"));

        using var manifest = await ReadManifestAsync(cancellation);
        var entry = manifest.RootElement.GetProperty("versions").EnumerateArray()
            .FirstOrDefault(version => version.GetProperty("id").GetString() == versionId);
        if (entry.ValueKind == JsonValueKind.Undefined || entry.GetProperty("type").GetString() != "release")
            throw new InvalidDataException($"В списке Mojang нет релиза {versionId}.");

        string versionDirectory = $"versions/{versionId}";
        var versionFile = Describe(entry, $"{versionDirectory}/{versionId}.json");
        await EnsureFileAsync(versionFile, cancellation);
        using var version = await ReadJsonAsync(versionFile.Path, cancellation);
        JsonElement metadata = version.RootElement;
        if (metadata.GetProperty("id").GetString() != versionId)
            throw new InvalidDataException("Скачанные метаданные относятся к другой версии Minecraft.");

        JsonElement assetIndex = metadata.GetProperty("assetIndex");
        string assetIndexId = assetIndex.GetProperty("id").GetString() ?? "";
        var indexFile = Describe(assetIndex, $"assets/indexes/{SafeSegment(assetIndexId)}.json");
        await EnsureFileAsync(indexFile, cancellation);
        using var index = await ReadJsonAsync(indexFile.Path, cancellation);

        var files = new List<Download>
        {
            Describe(metadata.GetProperty("downloads").GetProperty("client"), $"{versionDirectory}/{versionId}.jar")
        };
        files.AddRange(GetLibraries(metadata));
        if (metadata.TryGetProperty("logging", out var logging) && logging.TryGetProperty("client", out var clientLogging))
        {
            JsonElement logFile = clientLogging.GetProperty("file");
            string id = SafeSegment(logFile.GetProperty("id").GetString());
            files.Add(Describe(logFile, $"assets/log_configs/{id}"));
        }

        var assets = index.RootElement.GetProperty("objects").EnumerateObject()
            .Select(asset => asset.Value)
            .DistinctBy(asset => asset.GetProperty("hash").GetString(), StringComparer.OrdinalIgnoreCase);
        foreach (var asset in assets)
        {
            string hash = ReadHash(asset, "hash");
            string key = $"{hash[..2]}/{hash}";
            files.Add(new Download(OfficialUri($"{AssetHost}/{key}"), CachePath($"assets/objects/{key}"),
                hash, ReadSize(asset)));
        }

        var downloads = files.GroupBy(file => file.Path, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.All(file => file.Hash == group.First().Hash)
                ? group.First()
                : throw new InvalidDataException("В метаданных конфликтуют файлы с одинаковым путём."))
            .ToArray();

        int completed = 0;
        progress.Report(new("Загрузка и проверка файлов", completed, downloads.Length));
        await Parallel.ForEachAsync(downloads,
            new ParallelOptions { MaxDegreeOfParallelism = 12, CancellationToken = cancellation },
            async (file, token) =>
            {
                await EnsureFileAsync(file, token);
                int count = Interlocked.Increment(ref completed);
                if (count % 20 == 0 || count == downloads.Length)
                    progress.Report(new("Загрузка и проверка файлов", count, downloads.Length));
            });

        cancellation.ThrowIfCancellationRequested();
        string pendingMarker = marker + ".download";
        try
        {
            await File.WriteAllTextAsync(pendingMarker, versionFile.Hash, cancellation);
            cancellation.ThrowIfCancellationRequested();
            File.Move(pendingMarker, marker);
        }
        finally
        {
            File.Delete(pendingMarker);
        }
    }

    private string Marker(string versionId) => Path.Combine(gameCache, $"vanilla-{versionId}-win-x64.ready");

    private async Task<JsonDocument> ReadManifestAsync(CancellationToken cancellation)
    {
        using var response = await http.GetAsync(OfficialUri(ManifestUrl), cancellation);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellation);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellation);
    }

    private IEnumerable<Download> GetLibraries(JsonElement metadata)
    {
        foreach (var (artifact, _) in WindowsLibraries(metadata))
        {
            string path = artifact.GetProperty("path").GetString() ?? "";
            yield return Describe(artifact, $"libraries/{path}");
        }
    }

    internal static IEnumerable<(JsonElement Artifact, bool Native)> WindowsLibraries(JsonElement metadata)
    {
        foreach (var library in metadata.GetProperty("libraries").EnumerateArray())
        {
            if (!AllowsWindowsX64(library) || !library.TryGetProperty("downloads", out var downloads) ||
                !downloads.TryGetProperty("artifact", out var artifact))
                continue;
            string? name = library.GetProperty("name").GetString();
            if (name?.EndsWith(":natives-windows-arm64", StringComparison.Ordinal) == true ||
                name?.EndsWith(":natives-windows-x86", StringComparison.Ordinal) == true)
                continue;
            yield return (artifact, name?.EndsWith(":natives-windows", StringComparison.Ordinal) == true);
        }
    }

    internal static bool AllowsWindowsX64(JsonElement entry, IReadOnlyDictionary<string, bool>? enabledFeatures = null)
    {
        if (!entry.TryGetProperty("rules", out var rules))
            return true;

        bool allowed = false;
        foreach (var rule in rules.EnumerateArray())
        {
            if (rule.TryGetProperty("features", out var features) &&
                features.EnumerateObject().Any(feature =>
                    (enabledFeatures?.TryGetValue(feature.Name, out bool enabled) == true && enabled) != feature.Value.GetBoolean()))
                continue;

            if (rule.TryGetProperty("os", out var os))
            {
                if (os.TryGetProperty("name", out var name) && name.GetString() != "windows")
                    continue;
                if (os.TryGetProperty("arch", out var arch) && arch.GetString() is not ("x86_64" or "amd64" or "x64"))
                    continue;
                if (os.TryGetProperty("version", out var version) &&
                    !System.Text.RegularExpressions.Regex.IsMatch(Environment.OSVersion.Version.ToString(),
                        version.GetString() ?? "", System.Text.RegularExpressions.RegexOptions.CultureInvariant,
                        TimeSpan.FromMilliseconds(150)))
                    continue;
            }
            allowed = rule.GetProperty("action").GetString() == "allow";
        }
        return allowed;
    }

    private Download Describe(JsonElement item, string relativePath) =>
        new(OfficialUri(item.GetProperty("url").GetString()), CachePath(relativePath), ReadHash(item, "sha1"),
            item.TryGetProperty("size", out _) ? ReadSize(item) : null);

    private static long ReadSize(JsonElement item)
    {
        long length = item.GetProperty("size").GetInt64();
        return length >= 0 ? length : throw new InvalidDataException("У файла Mojang указан некорректный размер.");
    }

    private static string ReadHash(JsonElement item, string key)
    {
        string? value = item.GetProperty(key).GetString();
        if (value is not { Length: 40 } || !value.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("В метаданных Mojang указана некорректная контрольная сумма.");
        return value.ToLowerInvariant();
    }

    private static Uri OfficialUri(string? address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps ||
            !url.IsDefaultPort || url.UserInfo.Length != 0 || !OfficialHosts.Contains(url.Host))
            throw new InvalidDataException("Метаданные указывают на неподдерживаемый источник загрузки.");
        return url;
    }

    private string CachePath(string relativePath) => ResolveCachePath(gameCache, relativePath);

    internal static string ResolveCachePath(string root, string relativePath)
    {
        string[] segments = relativePath.Split('/');
        for (int i = 0; i < segments.Length; i++)
            SafeSegment(segments[i]);
        return Path.Combine(root, Path.Combine(segments));
    }

    private static string SafeSegment(string? value)
    {
        if (string.IsNullOrEmpty(value) || value is "." or ".." || value.EndsWith('.') ||
            !value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-' or '+'))
            throw new InvalidDataException("В метаданных Mojang указан некорректный путь к файлу.");
        return value;
    }

    private static async Task<JsonDocument> ReadJsonAsync(string path, CancellationToken cancellation)
    {
        await using var stream = File.OpenRead(path);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellation);
    }

    private async Task EnsureFileAsync(Download download, CancellationToken cancellation)
    {
        if (await MatchesAsync(download.Path, download, cancellation))
            return;

        Directory.CreateDirectory(Path.GetDirectoryName(download.Path)!);
        string partial = download.Path + ".download";
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            CancellationToken request = timeout.Token;
            using var response = await http.GetAsync(download.Url, HttpCompletionOption.ResponseHeadersRead, request);
            response.EnsureSuccessStatusCode();
            if (download.Size is long expected && response.Content.Headers.ContentLength is long actual && actual != expected)
                throw new InvalidDataException($"Неверный размер файла {Path.GetFileName(download.Path)}.");

            await using (var input = await response.Content.ReadAsStreamAsync(request))
            await using (var output = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                var buffer = new byte[65536];
                long remaining = download.Size ?? 5 * 1024 * 1024;
                int read;
                while ((read = await input.ReadAsync(buffer, request)) != 0)
                {
                    remaining -= read;
                    if (remaining < 0)
                        throw new InvalidDataException($"Превышен допустимый размер файла {Path.GetFileName(download.Path)}.");
                    await output.WriteAsync(buffer.AsMemory(0, read), request);
                }
            }

            if (!await MatchesAsync(partial, download, request))
                throw new InvalidDataException($"Не совпала контрольная сумма файла {Path.GetFileName(download.Path)}.");

            File.Move(partial, download.Path, overwrite: true);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new IOException($"Истекло время загрузки файла {Path.GetFileName(download.Path)}.");
        }
        finally
        {
            File.Delete(partial);
        }
    }

    private static async Task<bool> MatchesAsync(string path, Download download, CancellationToken cancellation)
    {
        if (!File.Exists(path))
            return false;

        await using var stream = File.OpenRead(path);
        if (download.Size is long length && stream.Length != length)
            return false;

        byte[] hash = await SHA1.HashDataAsync(stream, cancellation);
        return string.Equals(Convert.ToHexString(hash), download.Hash, StringComparison.OrdinalIgnoreCase);
    }
}
