using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Lunokub;

internal sealed class GameJavaException(string message, Exception? inner = null) : InvalidOperationException(message, inner);

internal sealed class LocalGameRunner(string cache)
{
    internal JavaProvisioner? RuntimeInstaller { get; init; }

    public async Task<LocalGame> StartAsync(GameProfile profile, string gameFolder, string nickname,
        LauncherSettings settings, Action<string> onOutput, CancellationToken token, QuickPlayTarget? target = null,
        PlayerAppearance? appearance = null)
    {
        if ((!VanillaInstaller.Supports(profile) && !ModLoaderInstaller.Supports(profile)) || !LauncherSettings.IsPlayerName(nickname))
            throw new InvalidDataException("Для локального запуска нужен установленный профиль и допустимый ник.");

        string version = profile.MinecraftVersion;
        string controlFolder = Path.Combine(gameFolder, ".lunokub");
        FileStream runLock = ProfileBackup.LockGame(gameFolder);
        FileStream? loaderLock = null;
        string? argumentFile = null;

        try
        {
            using JsonDocument metadata = await ReadInstalledVersionAsync(version, token);
            JsonElement versionInfo = metadata.RootElement;
            string executable = await SelectJavaAsync(versionInfo, settings, version, token, RuntimeInstaller, onOutput);
            ModLoaderInstaller.Installation? selectedLoader = null;
            if (profile.Loader != ModLoader.Vanilla)
            {
                loaderLock = ModLoaderInstaller.LockFiles(cache, profile, installing: false);
                selectedLoader = ModLoaderInstaller.FindInstallation(cache, profile)
                    ?? throw new InvalidDataException($"Установите {profile.Loader} для этого профиля.");
                if (appearance is not null)
                    InGameAppearance.Sync(gameFolder, nickname, appearance);
            }
            using var loaderMetadata = selectedLoader is null ? null : await ReadLoaderAsync(selectedLoader, version, token);
            JsonElement? loaderInfo = loaderMetadata?.RootElement;
            string loaderDirectory = selectedLoader?.Folder ?? cache;

            var classpath = new List<string>();
            var loaderLibraries = loaderInfo is JsonElement loader
                ? VanillaInstaller.WindowsLibraries(loader).ToArray() : [];
            var identities = loaderLibraries.Select(library => LibraryIdentity(library.Artifact.GetProperty("path").GetString() ?? ""))
                .ToHashSet(StringComparer.Ordinal);
            string natives = Path.Combine(controlFolder, "natives", version);
            Directory.CreateDirectory(natives);
            foreach (var (artifact, native) in loaderLibraries)
            {
                string path = VerifiedFile(loaderDirectory, "libraries/" + artifact.GetProperty("path").GetString());
                classpath.Add(path);
                if (native)
                    await ExtractLibrariesAsync(path, natives, token);
            }
            foreach (var (artifact, native) in VanillaInstaller.WindowsLibraries(versionInfo))
            {
                string relative = artifact.GetProperty("path").GetString() ?? "";
                if (identities.Contains(LibraryIdentity(relative)))
                    continue;
                string path = CacheFile("libraries/" + relative);
                classpath.Add(path);
                if (native)
                    await ExtractLibrariesAsync(path, natives, token);
            }
            classpath.Add(CacheFile($"versions/{version}/{version}.jar"));

            string index = versionInfo.GetProperty("assetIndex").GetProperty("id").GetString() ?? "";
            CacheFile($"assets/indexes/{index}.json");
            var values = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["natives_directory"] = natives,
                ["launcher_name"] = "Lunokub",
                ["launcher_version"] = "0.1",
                ["classpath"] = string.Join(Path.PathSeparator, classpath),
                ["classpath_separator"] = Path.PathSeparator.ToString(),
                ["library_directory"] = Path.Combine(loaderDirectory, "libraries"),
                ["auth_player_name"] = nickname,
                ["auth_uuid"] = OfflineId(nickname),
                ["auth_access_token"] = "0",
                ["auth_session"] = "0",
                ["clientid"] = "0",
                ["auth_xuid"] = "0",
                ["user_type"] = "legacy",
                ["version_name"] = selectedLoader?.Id ?? version,
                ["version_type"] = "release",
                ["game_directory"] = gameFolder,
                ["assets_root"] = Path.Combine(cache, "assets"),
                ["assets_index_name"] = index,
                ["resolution_width"] = settings.GameWidth.ToString(CultureInfo.InvariantCulture),
                ["resolution_height"] = settings.GameHeight.ToString(CultureInfo.InvariantCulture)
            };
            var features = new Dictionary<string, bool>
            {
                ["has_custom_resolution"] = !settings.Fullscreen,
                ["has_quick_plays_support"] = target is not null,
                ["is_quick_play_singleplayer"] = target?.Kind == QuickPlayKind.World,
                ["is_quick_play_multiplayer"] = target?.Kind == QuickPlayKind.Server
            };
            if (target is not null)
            {
                // Minecraft resolves the Quick Play log path relative to the selected game folder.
                values["quickPlayPath"] = ".lunokub/quick-play.json";
                values[target.Kind == QuickPlayKind.World ? "quickPlaySingleplayer" : "quickPlayMultiplayer"] = target.Value;
            }
            var start = new ProcessStartInfo(ConsoleJava(executable))
            {
                WorkingDirectory = gameFolder, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };

            start.ArgumentList.Add($"-Xmx{settings.MaxMemoryMiB}M");
            JsonElement arguments = versionInfo.GetProperty("arguments");
            AppendArguments(start, arguments.GetProperty("jvm"), values, features);
            if (loaderInfo is JsonElement loaderJvm && loaderJvm.GetProperty("arguments").TryGetProperty("jvm", out var extraJvm))
            {
                int first = start.ArgumentList.Count;
                AppendArguments(start, extraJvm, values, features);
                for (int i = first; i < start.ArgumentList.Count; i++)
                {
                    if (start.ArgumentList[i].StartsWith("-DignoreList=", StringComparison.Ordinal))
                        start.ArgumentList[i] += $",{version}.jar";
                }
            }
            if (versionInfo.TryGetProperty("logging", out var logging) && logging.TryGetProperty("client", out var log))
            {
                var loggingValues = new Dictionary<string, string>
                {
                    ["path"] = CacheFile("assets/log_configs/" + log.GetProperty("file").GetProperty("id").GetString())
                };
                start.ArgumentList.Add(Expand(log.GetProperty("argument").GetString() ?? "", loggingValues));
            }
            start.ArgumentList.Add((loaderInfo ?? versionInfo).GetProperty("mainClass").GetString()
                ?? throw new InvalidDataException("В метаданных нет класса запуска."));
            AppendArguments(start, arguments.GetProperty("game"), values, features);
            if (loaderInfo is JsonElement loaderGame && loaderGame.GetProperty("arguments").TryGetProperty("game", out var extraGame))
                AppendArguments(start, extraGame, values, features);
            if (settings.Fullscreen)
                start.ArgumentList.Add("--fullscreen");

            if (start.ArgumentList.Sum(argument => argument.Length + 3) > 28000)
            {
                argumentFile = Path.Combine(controlFolder, "java-arguments.txt");
                await File.WriteAllLinesAsync(argumentFile, start.ArgumentList.Select(QuoteJavaArgument), token);
                start.ArgumentList.Clear();
                start.ArgumentList.Add("@" + argumentFile);
            }

            token.ThrowIfCancellationRequested();
            var process = new Process { StartInfo = start };
            process.OutputDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) onOutput(e.Data); };
            process.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) onOutput(e.Data); };
            try
            {
                if (!process.Start())
                    throw new GameJavaException(LauncherLanguage.Text("Не удалось запустить Java."));
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                return new LocalGame(process, runLock, loaderLock, argumentFile);
            }
            catch
            {
                process.Dispose();
                throw;
            }
        }
        catch (Win32Exception error)
        {
            LocalGame.DeleteArgumentFile(argumentFile);
            loaderLock?.Dispose();
            runLock.Dispose();
            throw new GameJavaException(LauncherLanguage.Text("Windows не смогла запустить Java. Проверьте путь в настройках."), error);
        }
        catch
        {
            LocalGame.DeleteArgumentFile(argumentFile);
            loaderLock?.Dispose();
            runLock.Dispose();
            throw;
        }
    }

    private static string QuoteJavaArgument(string argument) =>
        "\"" + argument.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n") + "\"";

    internal static async Task<string> SelectJavaAsync(JsonElement versionInfo, LauncherSettings settings,
        string version, CancellationToken token, JavaProvisioner? provisioner = null, Action<string>? status = null)
    {
        JsonElement javaInfo = versionInfo.GetProperty("javaVersion");
        string component = javaInfo.GetProperty("component").GetString() ?? "";
        VanillaInstaller.ResolveCachePath(".", component);
        int major = javaInfo.GetProperty("majorVersion").GetInt32();
        string? executable = settings.AutomaticJava ? await JavaRuntime.FindForGameAsync(component, major, token) : settings.JavaPath;
        if (string.IsNullOrEmpty(executable) && settings.AutomaticJava && provisioner is not null)
            executable = await provisioner.EnsureAsync(major, status ?? (_ => { }), token);
        if (string.IsNullOrEmpty(executable))
            throw new GameJavaException(string.Format(LauncherLanguage.Text(
                "Для Minecraft {0} нужна Java {1} x64. Выберите её в настройках Java."), version, major));
        if (!settings.AutomaticJava)
        {
            var check = await JavaRuntime.CheckAsync(executable, token);
            if (!check.Success || check.Major != major || !check.Is64Bit)
                throw new GameJavaException(string.Format(LauncherLanguage.Text(
                    "Выбранная Java не подходит. Нужна Java {0} x64. {1}"), major, check.Message));
        }
        return executable;
    }

    private static async Task<JsonDocument> ReadLoaderAsync(ModLoaderInstaller.Installation loader, string minecraft, CancellationToken token)
    {
        byte[] bytes = await File.ReadAllBytesAsync(ModLoaderInstaller.VersionJson(loader.Folder, loader.Id), token);
        if (!Convert.ToHexString(SHA1.HashData(bytes)).Equals(loader.Hash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Метаданные загрузчика повреждены. Нажмите «Проверить файлы».");
        var metadata = JsonDocument.Parse(bytes);
        try
        {
            ModLoaderInstaller.ValidateVersion(metadata.RootElement, loader.Id, minecraft);
            return metadata;
        }
        catch
        {
            metadata.Dispose();
            throw;
        }
    }

    private static string LibraryIdentity(string path)
    {
        var parts = path.Split('/');
        if (parts.Length < 4)
            return path;
        string stem = $"{parts[^3]}-{parts[^2]}";
        string file = parts[^1];
        string classifierAndExtension = file.StartsWith(stem, StringComparison.Ordinal) ? file[stem.Length..] : file;
        return string.Join('/', parts[..^2]) + ":" + classifierAndExtension;
    }

    private async Task<JsonDocument> ReadInstalledVersionAsync(string version, CancellationToken token)
    {
        string marker = CacheFile($"vanilla-{version}-win-x64.ready");
        byte[] bytes = await File.ReadAllBytesAsync(CacheFile($"versions/{version}/{version}.json"), token);
        string expected = (await File.ReadAllTextAsync(marker, token)).Trim();
        if (!Convert.ToHexString(SHA1.HashData(bytes)).Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Метаданные игры повреждены. Нажмите «Проверить файлы».");
        var metadata = JsonDocument.Parse(bytes);
        if (metadata.RootElement.GetProperty("id").GetString() == version)
            return metadata;
        metadata.Dispose();
        throw new InvalidDataException("Метаданные относятся к другой версии Minecraft.");
    }

    private string CacheFile(string relativePath) => VerifiedFile(cache, relativePath);

    private static string VerifiedFile(string root, string relativePath)
    {
        string path = VanillaInstaller.ResolveCachePath(root, relativePath);
        if (!File.Exists(path))
            throw new FileNotFoundException($"Не найден файл {Path.GetFileName(path)}. Нажмите «Проверить файлы».", path);
        return path;
    }

    private static async Task ExtractLibrariesAsync(string jar, string destination, CancellationToken token)
    {
        using ZipArchive archive = ZipFile.OpenRead(jar);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (!entry.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || entry.Length is <= 0 or > 100 * 1024 * 1024)
                continue;

            string path = VanillaInstaller.ResolveCachePath(destination, entry.Name);
            string temp = path + ".tmp";
            try
            {
                await using (Stream input = entry.Open())
                await using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
                    await input.CopyToAsync(output, token);
                File.Move(temp, path, overwrite: true);
            }
            finally
            {
                File.Delete(temp);
            }
        }
    }

    private static void AppendArguments(ProcessStartInfo start, JsonElement arguments,
        IReadOnlyDictionary<string, string> values, IReadOnlyDictionary<string, bool> features)
    {
        foreach (JsonElement argument in arguments.EnumerateArray())
        {
            if (argument.ValueKind == JsonValueKind.String)
            {
                start.ArgumentList.Add(Expand(argument.GetString()!, values));
                continue;
            }
            if (!VanillaInstaller.AllowsWindowsX64(argument, features))
                continue;
            var value = argument.GetProperty("value");
            if (value.ValueKind == JsonValueKind.String)
                start.ArgumentList.Add(Expand(value.GetString()!, values));
            else
                foreach (var item in value.EnumerateArray())
                    start.ArgumentList.Add(Expand(item.GetString()!, values));
        }
    }

    private static string Expand(string text, IReadOnlyDictionary<string, string> values) =>
        Regex.Replace(text, @"\$\{([a-zA-Z0-9_]+)\}", match =>
            values.TryGetValue(match.Groups[1].Value, out var value) ? value :
                throw new InvalidDataException($"Не поддерживается параметр запуска {match.Groups[1].Value}."));

    internal static string ConsoleJava(string path)
    {
        string console = Path.Combine(Path.GetDirectoryName(path)!, "java.exe");
        return File.Exists(console) ? console : path;
    }

    private static string OfflineId(string nickname)
    {
        byte[] bytes = MD5.HashData(Encoding.UTF8.GetBytes("OfflinePlayer:" + nickname));
        bytes[6] = (byte)((bytes[6] & 15) | 48);
        bytes[8] = (byte)((bytes[8] & 63) | 128);
        return Convert.ToHexStringLower(bytes);
    }
}

internal sealed class LocalGame(Process process, FileStream runLock, FileStream? loaderLock, string? argumentFile) : IDisposable
{
    public Process Process { get; } = process;

    public void Dispose()
    {
        Process.Dispose();
        DeleteArgumentFile(argumentFile);
        loaderLock?.Dispose();
        runLock.Dispose();
    }

    internal static void DeleteArgumentFile(string? path)
    {
        if (path is null)
            return;
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
