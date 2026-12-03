using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Lunokub;

internal sealed partial class ModLoaderInstaller
{
    private async Task InstallWithJavaAsync(GameProfile profile, LauncherSettings settings, string stage, string revision,
        string id, IProgress<VanillaInstaller.ProgressUpdate> progress, Action<string> log, CancellationToken token)
    {
        string minecraft = profile.MinecraftVersion;
        string baseJson = VersionJson(cache, minecraft);
        string java;
        using (var metadata = JsonDocument.Parse(await File.ReadAllBytesAsync(baseJson, token)))
            java = await LocalGameRunner.SelectJavaAsync(metadata.RootElement, settings, minecraft, token,
                RuntimeInstaller, stage => progress.Report(new(stage)));

        progress.Report(new($"Скачиваем установщик {profile.Loader} {revision}…"));
        string jar = Path.Combine(stage, "installer.jar");
        string combined = minecraft + "-" + revision;
        string url = profile.Loader == ModLoader.Forge
            ? $"https://maven.minecraftforge.net/net/minecraftforge/forge/{combined}/forge-{combined}-installer.jar"
            : $"{Maven}/{revision}/neoforge-{revision}-installer.jar";
        await DownloadVerifiedAsync(url, jar, token);
        ValidateInstaller(jar, minecraft, id);

        string stagedBase = VersionJson(stage, minecraft);
        Directory.CreateDirectory(Path.GetDirectoryName(stagedBase)!);
        File.Copy(baseJson, stagedBase);
        File.Copy(Path.ChangeExtension(baseJson, ".jar"), Path.ChangeExtension(stagedBase, ".jar"));
        string launcherProfiles = Path.Combine(stage, "launcher_profiles.json");
        await File.WriteAllTextAsync(launcherProfiles, "{\"profiles\":{}}", token);
        progress.Report(new($"Устанавливаем {profile.Loader} {revision}…"));
        await RunInstallerAsync(java, stage, jar, profile.Loader, log, token);
        File.Delete(jar);
        File.Delete(launcherProfiles);
        File.Delete(Path.ChangeExtension(stagedBase, ".jar"));
        File.Delete(stagedBase);
    }

    private async Task InstallFabricAsync(string stage, string minecraft, string revision, string id,
        IProgress<VanillaInstaller.ProgressUpdate> progress, CancellationToken token)
    {
        const string repository = "https://maven.fabricmc.net/";
        string url = $"https://meta.fabricmc.net/v2/versions/loader/{minecraft}/{revision}/profile/json";
        using var response = await http.GetAsync(url, token);
        response.EnsureSuccessStatusCode();
        byte[] raw = await response.Content.ReadAsByteArrayAsync(token);
        using (var metadata = JsonDocument.Parse(raw))
            ValidateVersion(metadata.RootElement, id, minecraft);
        var profile = JsonNode.Parse(raw)!.AsObject();
        var libraries = profile["libraries"]!.AsArray();
        if (libraries.Count is < 1 or > 100)
            throw new InvalidDataException("Некорректный список библиотек Fabric.");
        int completed = 0;
        progress.Report(new("Скачиваем библиотеки Fabric", 0, libraries.Count));
        foreach (var library in libraries.OfType<JsonObject>())
        {
            string[] name = (library["name"]?.GetValue<string>() ?? "").Split(':');
            if (name.Length != 3 || library["url"]?.GetValue<string>() != repository)
                throw new InvalidDataException("Некорректная библиотека Fabric.");
            string relative = $"{name[0].Replace('.', '/')}/{name[1]}/{name[2]}/{name[1]}-{name[2]}.jar";
            string target = VanillaInstaller.ResolveCachePath(stage, "libraries/" + relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await DownloadVerifiedAsync(repository + relative, target, token, library["sha1"]?.GetValue<string>());
            library["downloads"] = new JsonObject { ["artifact"] = new JsonObject { ["path"] = relative } };
            progress.Report(new("Скачиваем библиотеки Fabric", ++completed, libraries.Count));
        }
        if (completed != libraries.Count)
            throw new InvalidDataException("Некорректные сведения о библиотеках Fabric.");
        string path = VersionJson(stage, id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, profile.ToJsonString(), token);
    }
}
