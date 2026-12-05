using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Lunokub;

internal static class InGameAppearance
{
    private const string ModrinthProject = "idMHQ4n2";
    private const string SourceName = "Lunokub local appearance";
    internal const string ModDirectory = "CustomSkinLoader";
    internal const string TextureDirectory = "LunokubLocal";

    internal static bool HasTextures(PlayerAppearance appearance) => appearance.Skin is not null || appearance.Cape is not null;

    internal static ProfileFileEntry? FindMod(GameProfile profile, string gameFolder, CancellationToken token)
    {
        var files = new ProfileFiles(gameFolder);
        ProfileFileEntry? disabled = null;
        foreach (var file in files.List(ProfileFileKind.Mods))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var metadata = ModInspection.Read(file.Path, profile.Loader, includeEmbedded: false);
                if (metadata is null || !ModInspection.Accepts(profile, metadata.Loader) ||
                    !metadata.Mods.Any(mod => mod.Id is "customskinloader" or "customskinloader-bootstrap" or "customskinloader_bootstrap"))
                    continue;
                if (!file.Disabled)
                    return file;
                disabled ??= file;
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
            {
                // Mod diagnostics report unreadable JARs separately.
            }
        }
        return disabled;
    }

    internal static async Task EnsureModAsync(GameProfile profile, string gameFolder, GameCatalog catalog, CancellationToken token)
    {
        var existing = FindMod(profile, gameFolder, token);
        if (existing is not null)
        {
            if (existing.Disabled)
                new ProfileFiles(gameFolder).Toggle(ProfileFileKind.Mods, existing);
            return;
        }
        var files = new ProfileFiles(gameFolder);
        var installed = InstalledMods.From(files, profile.Loader, includeEmbedded: true);
        var downloads = await catalog.ResolveModsAsync(profile, ModrinthProject, token, installed);
        await files.InstallModsAsync(catalog, downloads, token, installed, profile.Loader);
    }

    // Called with the game's profile lock held.
    internal static void Sync(string gameFolder, string nickname, PlayerAppearance appearance)
    {
        if (!LauncherSettings.IsPlayerName(nickname))
            throw new ArgumentException("Недопустимый ник игрока.", nameof(nickname));
        string mod = Path.Combine(gameFolder, ModDirectory);
        string textures = Path.Combine(mod, TextureDirectory);
        bool hasTextures = HasTextures(appearance);
        if (!hasTextures && !Directory.Exists(textures))
            return;

        CheckLocal(mod);
        CheckLocal(textures);
        Directory.CreateDirectory(textures);
        string skin = Path.Combine(textures, nickname + ".skin.png");
        string cape = Path.Combine(textures, nickname + ".cape.png");
        foreach (string file in Directory.EnumerateFiles(textures, "*.png"))
        {
            string name = Path.GetFileName(file);
            if (!name.EndsWith(".skin.png", StringComparison.OrdinalIgnoreCase) &&
                !name.EndsWith(".cape.png", StringComparison.OrdinalIgnoreCase))
                continue;
            if ((appearance.Skin is not null && file.Equals(skin, StringComparison.OrdinalIgnoreCase)) ||
                (appearance.Cape is not null && file.Equals(cape, StringComparison.OrdinalIgnoreCase)))
                continue;
            File.Delete(file);
        }
        if (!hasTextures)
            return;

        string configPath = Path.Combine(mod, "CustomSkinLoader.json");
        CheckLocal(configPath);
        if (File.Exists(configPath) && new FileInfo(configPath).Length > 1024 * 1024)
            throw new InvalidDataException("Файл настроек CustomSkinLoader слишком большой.");
        var config = File.Exists(configPath)
            ? JsonNode.Parse(File.ReadAllText(configPath)) as JsonObject ?? throw new InvalidDataException("Некорректные настройки CustomSkinLoader.")
            : new JsonObject { ["loadlist"] = new JsonArray(new JsonObject { ["name"] = "GameProfile", ["type"] = "GameProfile" }) };
        var sources = config["loadlist"] as JsonArray ?? new JsonArray();
        if (!ReferenceEquals(config["loadlist"], sources))
            config["loadlist"] = sources;
        for (int i = sources.Count - 1; i >= 0; i--)
            if (sources[i] is JsonObject entry && entry["name"] is JsonValue name &&
                name.TryGetValue<string>(out string? label) && label == SourceName)
                sources.RemoveAt(i);
        sources.Insert(0, new JsonObject
        {
            ["name"] = SourceName,
            ["type"] = "Legacy",
            ["checkPNG"] = false,
            ["model"] = appearance.Slim && appearance.Skin is not null &&
                CharacterStore.Decode(appearance.Skin, TextureKind.Skin).PixelHeight == 64 ? "slim" : "default",
            ["skin"] = $"{TextureDirectory}/{{USERNAME}}.skin.png",
            ["cape"] = $"{TextureDirectory}/{{USERNAME}}.cape.png"
        });
        if (appearance.Cape is not null)
            config["enableCape"] = true;
        if (appearance.Skin is not null)
            Write(skin, appearance.Skin);
        if (appearance.Cape is not null)
            Write(cape, appearance.Cape);
        Write(configPath, JsonSerializer.SerializeToUtf8Bytes(config));
    }

    private static void CheckLocal(string path)
    {
        if ((Directory.Exists(path) || File.Exists(path)) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Путь к файлам внешности находится за пределами папки игры.");
    }

    private static void Write(string path, byte[] contents)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, contents);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
