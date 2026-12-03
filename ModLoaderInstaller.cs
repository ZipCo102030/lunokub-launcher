using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;

namespace Lunokub;

internal sealed partial class ModLoaderInstaller(string cache, HttpClient http)
{
    internal JavaProvisioner? RuntimeInstaller { get; init; }
    private const string Maven = "https://maven.neoforged.net/releases/net/neoforged/neoforge";
    private const string Marker = "ready.json";
    private const int MaxInstallerBytes = 32 * 1024 * 1024;
    internal sealed record Installation(string Folder, string Id, string Hash);
    private sealed record InstalledVersion(string Id, string Hash);

    public static GameProfile BaseProfile(GameProfile profile) =>
        profile with { Loader = ModLoader.Vanilla, LoaderVersion = null };

    public static bool Supports(GameProfile profile) => VanillaInstaller.Supports(BaseProfile(profile)) &&
        profile.Loader switch
        {
            ModLoader.NeoForge => SupportsVersion(profile.MinecraftVersion) &&
                (profile.LoaderVersion is null || MatchesMinecraft(profile.LoaderVersion, profile.MinecraftVersion)),
            ModLoader.Forge or ModLoader.Fabric => profile.LoaderVersion is null || ValidRevision(profile.LoaderVersion),
            _ => false
        };

    private static bool ValidRevision(string revision) =>
        revision.Length <= 40 && Version.TryParse(revision, out var version) && version.ToString() == revision;

    private static string IdPrefix(GameProfile profile) => profile.Loader switch
    {
        ModLoader.Fabric => "fabric-loader-",
        ModLoader.Forge => profile.MinecraftVersion + "-forge-",
        _ => "neoforge-"
    };

    private static string IdSuffix(GameProfile profile) => profile.Loader == ModLoader.Fabric ? "-" + profile.MinecraftVersion : "";

    private static string? ReadRevision(GameProfile profile, string id)
    {
        string prefix = IdPrefix(profile), suffix = IdSuffix(profile);
        if (!id.StartsWith(prefix, StringComparison.Ordinal) || !id.EndsWith(suffix, StringComparison.Ordinal) ||
            id.Length <= prefix.Length + suffix.Length)
            return null;
        string revision = id.Substring(prefix.Length, id.Length - prefix.Length - suffix.Length);
        return (profile.Loader == ModLoader.NeoForge ? MatchesMinecraft(revision, profile.MinecraftVersion) : ValidRevision(revision))
            ? revision : null;
    }

    public static bool SupportsVersion(string minecraft) =>
        Version.TryParse(minecraft, out var version) && version.ToString() == minecraft && version >= new Version(1, 21);

    public static Installation? FindInstallation(string cache, GameProfile profile)
    {
        if (!Supports(profile))
            return null;

        string folder = InstallationFolder(cache, profile);
        try
        {
            string marker = Path.Combine(folder, Marker);
            if (!File.Exists(marker) || new FileInfo(marker).Length > 2048)
                return null;
            var installed = JsonSerializer.Deserialize<InstalledVersion>(File.ReadAllText(marker));
            if (installed?.Id is not string id || ReadRevision(profile, id) is not string revision ||
                (profile.LoaderVersion is string selected && revision != selected) ||
                !ValidSha1(installed.Hash) || !File.Exists(VersionJson(folder, id)))
                return null;
            return new Installation(folder, id, installed.Hash);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public static FileStream LockFiles(string cache, GameProfile profile, bool installing)
    {
        string folder = InstallationFolder(cache, profile);
        Directory.CreateDirectory(Path.GetDirectoryName(folder)!);
        string path = folder + ".lock";
        try
        {
            if (installing)
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        }
        catch (IOException error)
        {
            throw new IOException($"Файлы {profile.Loader} заняты. Закройте игру или дождитесь окончания установки.", error);
        }
    }

    public async Task InstallAsync(GameProfile profile, LauncherSettings settings,
        IProgress<VanillaInstaller.ProgressUpdate> progress, Action<string> log, CancellationToken token)
    {
        if (!Supports(profile))
            throw new InvalidDataException($"Загрузчик {profile.Loader} не поддерживается для этой версии Minecraft.");

        using var access = LockFiles(cache, profile, installing: true);
        string folder = InstallationFolder(cache, profile);
        var existing = FindInstallation(cache, profile);
        progress.Report(new(string.Format(LauncherLanguage.Text("Подбираем {0}…"), profile.Loader)));
        string? revision = profile.LoaderVersion ?? (existing is not null ? ReadRevision(profile, existing.Id) : null);
        if (revision is null)
        {
            var releases = await new GameCatalog(http).LoaderReleasesAsync(profile.MinecraftVersion, profile.Loader, token);
            revision = releases.FirstOrDefault(release => release.Version is string value &&
                (profile.Loader == ModLoader.NeoForge ? release.Stable == true : ValidRevision(value) && release.Stable != false))?.Version;
        }
        if (revision is null)
            throw new InvalidDataException($"Не найдена стабильная версия {profile.Loader} для Minecraft {profile.MinecraftVersion}.");
        string id = IdPrefix(profile) + revision + IdSuffix(profile);

        string parent = Path.GetDirectoryName(folder)!;
        string suffix = Guid.NewGuid().ToString("N")[..10];
        string stage = Path.Combine(parent, ".new-" + suffix);
        string backup = Path.Combine(parent, ".old-" + suffix);
        Directory.CreateDirectory(stage);
        try
        {
            string minecraft = profile.MinecraftVersion;
            if (profile.Loader == ModLoader.Fabric)
                await InstallFabricAsync(stage, minecraft, revision, id, progress, token);
            else
                await InstallWithJavaAsync(profile, settings, stage, revision, id, progress, log, token);

            string childJson = VersionJson(stage, id);
            byte[] bytes = await File.ReadAllBytesAsync(childJson, token);
            using (var child = JsonDocument.Parse(bytes))
            {
                ValidateVersion(child.RootElement, id, minecraft);
                foreach (var (artifact, _) in VanillaInstaller.WindowsLibraries(child.RootElement))
                {
                    string path = artifact.GetProperty("path").GetString() ?? "";
                    var target = VanillaInstaller.ResolveCachePath(stage, "libraries/" + path);
                    if (!File.Exists(target))
                        throw new InvalidDataException($"Установщик {profile.Loader} не подготовил библиотеку {Path.GetFileName(target)}.");
                }
            }

            await File.WriteAllTextAsync(Path.Combine(stage, Marker),
                JsonSerializer.Serialize(new InstalledVersion(id, Convert.ToHexString(SHA1.HashData(bytes)))), token);
            token.ThrowIfCancellationRequested();

            if (Directory.Exists(folder))
                Directory.Move(folder, backup);
            try
            {
                Directory.Move(stage, folder);
            }
            catch
            {
                if (Directory.Exists(backup))
                    Directory.Move(backup, folder);
                throw;
            }
            TryClean(parent, backup);
        }
        finally
        {
            TryClean(parent, stage);
        }
    }

    internal static async Task<LoaderRelease[]> ListVersionsAsync(HttpClient client, string minecraft, CancellationToken token)
    {
        using var response = await client.GetAsync($"{Maven}/maven-metadata.xml", HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            Async = true, DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = 2_000_000
        });
        var document = await XDocument.LoadAsync(reader, LoadOptions.None, token);
        return document.Descendants("version").Select(element => element.Value.Trim())
            .Where(version => MatchesMinecraft(version, minecraft))
            .Distinct(StringComparer.Ordinal)
            .OrderByDescending(version => version, Comparer<string>.Create(CompareVersions))
            .Select(version => new LoaderRelease(version, !version.EndsWith("-beta", StringComparison.Ordinal)))
            .ToArray();
    }

    internal static bool MatchesMinecraft(string revision, string minecraft)
    {
        if (!SupportsVersion(minecraft) || revision.Length is < 4 or > 40)
            return false;
        string release = StablePart(revision);
        if (release.Any(character => !char.IsAsciiDigit(character) && character != '.'))
            return false;
        var parts = release.Split('.');
        if (parts.Length is < 3 or > 4 || parts.Any(part => !int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out _)))
            return false;

        string[] game = minecraft.Split('.');
        if (game[0] == "1")
            return parts.Length == 3 && parts[0] == game[1] && parts[1] == (game.Length > 2 ? game[2] : "0");

        return parts.Length == 4 && parts[0] == game[0] && parts[1] == game[1] &&
            parts[2] == (game.Length > 2 ? game[2] : "0");
    }

    private static int CompareVersions(string left, string right)
    {
        bool stableLeft = left == StablePart(left), stableRight = right == StablePart(right);
        int stability = stableLeft.CompareTo(stableRight);
        if (stability != 0)
            return stability;
        return Version.Parse(StablePart(left)).CompareTo(Version.Parse(StablePart(right)));
    }

    private static string StablePart(string version) =>
        version.EndsWith("-beta", StringComparison.Ordinal) ? version[..^5] : version;

    internal static string VersionJson(string folder, string id) =>
        VanillaInstaller.ResolveCachePath(folder, $"versions/{id}/{id}.json");

    internal static void ValidateVersion(JsonElement version, string id, string minecraft)
    {
        if (version.GetProperty("id").GetString() != id || version.GetProperty("inheritsFrom").GetString() != minecraft)
            throw new InvalidDataException("Загрузчик рассчитан на другую версию Minecraft.");
    }

    private static string InstallationFolder(string cache, GameProfile profile) =>
        VanillaInstaller.ResolveCachePath(cache, $"{(profile.Loader == ModLoader.NeoForge ? "nf" : profile.Loader.ToString().ToLowerInvariant())}/{profile.MinecraftVersion}/{profile.LoaderVersion ?? "auto"}");

    private async Task DownloadVerifiedAsync(string url, string destination, CancellationToken token, string? expectedHash = null)
    {
        string sha1 = expectedHash ?? (await http.GetStringAsync(url + ".sha1", token)).Trim();
        if (!ValidSha1(sha1))
            throw new InvalidDataException("Сервер загрузчика вернул некорректную контрольную сумму.");

        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        await using var file = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        byte[] buffer = new byte[65536];
        long length = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, token)) > 0)
        {
            length += read;
            if (length > MaxInstallerBytes)
                throw new InvalidDataException("Слишком большой файл загрузчика.");
            hash.AppendData(buffer, 0, read);
            await file.WriteAsync(buffer.AsMemory(0, read), token);
        }
        if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(sha1, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Контрольная сумма файла загрузчика не совпала.");
    }

    private static bool ValidSha1(string? hash) => hash is { Length: 40 } && hash.All(char.IsAsciiHexDigit);

    private static void ValidateInstaller(string jar, string minecraft, string id)
    {
        using var zip = ZipFile.OpenRead(jar);
        var entry = zip.GetEntry("version.json");
        if (entry is null || entry.Length is <= 0 or > 2 * 1024 * 1024)
            throw new InvalidDataException("В установщике загрузчика отсутствуют метаданные.");
        using var stream = entry.Open();
        using var version = JsonDocument.Parse(stream);
        ValidateVersion(version.RootElement, id, minecraft);
    }

    private static async Task RunInstallerAsync(string java, string stage, string jar, ModLoader loader, Action<string> log, CancellationToken token)
    {
        var start = new ProcessStartInfo(LocalGameRunner.ConsoleJava(java))
        {
            WorkingDirectory = stage, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        string clientArgument = loader == ModLoader.Forge ? "--installClient" : "--install-client";
        foreach (string argument in new[] { "-Djava.awt.headless=true", "-Dfile.encoding=UTF-8", "-jar", jar, clientArgument, stage })
            start.ArgumentList.Add(argument);
        start.Environment.Remove("JDK_JAVA_OPTIONS");
        start.Environment.Remove("JAVA_TOOL_OPTIONS");
        start.Environment.Remove("_JAVA_OPTIONS");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(15));
        using var process = new Process { StartInfo = start };
        process.OutputDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) log($"[{loader}] {e.Data}"); };
        process.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) log($"[{loader}] {e.Data}"); };
        try
        {
            if (!process.Start())
                throw new IOException($"Не удалось открыть установщик {loader}.");
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
            token.ThrowIfCancellationRequested();
            throw new IOException($"Установка {loader} заняла слишком много времени.");
        }
        catch (Win32Exception error)
        {
            throw new IOException($"Windows не смогла запустить установщик {loader}.", error);
        }
        if (process.ExitCode != 0)
            throw new IOException($"Установщик {loader} завершился с кодом {process.ExitCode}. Проверьте журнал запуска.");
    }

    private static void TryClean(string parent, string folder)
    {
        try
        {
            string relative = Path.GetRelativePath(Path.GetFullPath(parent), Path.GetFullPath(folder));
            if (relative == Path.GetFileName(folder) && (relative.StartsWith(".new-", StringComparison.Ordinal) ||
                relative.StartsWith(".old-", StringComparison.Ordinal)) && Directory.Exists(folder) &&
                (File.GetAttributes(folder) & FileAttributes.ReparsePoint) == 0)
                Directory.Delete(folder, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Staging folders are never used as installed loaders.
        }
    }
}
