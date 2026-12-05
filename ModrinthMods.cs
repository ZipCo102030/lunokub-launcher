using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Lunokub;

internal sealed record CatalogMod(string Id, string Title, string Description, string? IconUrl = null, string Slug = "")
{
    public Uri? Icon => CatalogArtwork.SafeUri(IconUrl);
}
internal sealed record CatalogModFile(string Name, PackFile File)
{
    internal PackProvider Provider { get; init; } = PackProvider.Modrinth;
    internal bool Dependency { get; init; }
}

internal sealed partial class GameCatalog
{
    private static string ModrinthLoader(GameProfile profile) => profile.Loader switch
    {
        ModLoader.Fabric => "fabric", ModLoader.Forge => "forge", ModLoader.NeoForge => "neoforge",
        ModLoader.Quilt => "quilt", ModLoader.OptiFabric => "fabric",
        _ => throw new InvalidOperationException("Сначала выберите загрузчик модов в разделе «Версия».")
    };

    internal async Task<CatalogMod[]> SearchModsAsync(GameProfile profile, string query, CancellationToken token)
    {
        string loader = ModrinthLoader(profile);
        string filters = JsonSerializer.Serialize(new[] { new[] { "project_type:mod" }, new[] { $"versions:{profile.MinecraftVersion}" },
            new[] { $"categories:{loader}" }, new[] { "client_side:required", "client_side:optional" } });
        string url = $"{Modrinth}/search?query={Uri.EscapeDataString(query)}&facets={Uri.EscapeDataString(filters)}&limit=30";
        using var result = await GetJsonAsync(url, null, token);
        return Children(result.RootElement, "hits").Select(hit => new CatalogMod(Text(hit, "project_id"), Text(hit, "title"),
            Text(hit, "description"), OptionalText(hit, "icon_url"), Text(hit, "slug")))
            .Where(mod => mod.Title.Length != 0 && ValidModId(mod.Id)).ToArray();
    }

    internal Task<CatalogModFile[]> ResolveModsAsync(GameProfile profile, string project, CancellationToken token,
        InstalledMods? installed = null) =>
        ResolveModrinthAsync(profile, project, null, ProfileFileKind.Mods, token, installed);

    internal async Task<CatalogModFile[]> ResolveModrinthAsync(GameProfile profile, string project, string? selectedVersion,
        ProfileFileKind kind, CancellationToken token, InstalledMods? installed = null)
    {
        string? loader = kind == ProfileFileKind.Mods ? ModrinthLoader(profile) : null;
        string game = profile.MinecraftVersion;
        var files = new List<CatalogModFile>();
        var resolved = new Dictionary<string, string>(StringComparer.Ordinal);
        var projected = new HashSet<string>(StringComparer.Ordinal);
        string extension = kind == ProfileFileKind.Mods ? ".jar" : ".zip";

        async Task Visit(string? projectId, string? versionId, bool dependency = false)
        {
            if (versionId is null && projectId is not null && projected.Contains(projectId))
                return;
            if (resolved.Count >= 48 || (projectId is not null && !ValidModId(projectId)) ||
                (versionId is not null && !ValidModId(versionId)) || (projectId is null && versionId is null))
                throw new InvalidDataException("У мода некорректный список зависимостей.");
            string url = versionId is not null ? $"{Modrinth}/version/{versionId}" : ModrinthVersionsUrl(projectId!, game, loader);
            using var metadata = await GetJsonAsync(url, null, token);
            JsonElement version = versionId is not null ? metadata.RootElement :
                metadata.RootElement.EnumerateArray().OrderByDescending(entry => Text(entry, "version_type") == "release")
                    .ThenByDescending(entry => Text(entry, "date_published"), StringComparer.Ordinal).FirstOrDefault();
            bool compatible = version.ValueKind != JsonValueKind.Undefined &&
                Children(version, "game_versions").Any(value => value.GetString() == game) &&
                (loader is null || Children(version, "loaders").Any(value => value.GetString() == loader));
            string id = version.ValueKind == JsonValueKind.Object ? Text(version, "id") : "";
            string owner = version.ValueKind == JsonValueKind.Object ? Text(version, "project_id") : projectId ?? "";
            if (!compatible)
            {
                if (dependency && installed is not null && await InstalledProjectAsync(owner))
                {
                    projected.Add(owner);
                    return;
                }
                throw new InvalidDataException("У мода или его зависимости нет версии для этого Minecraft и загрузчика.");
            }
            if (!ValidModId(owner) || !ValidModId(id) || (versionId is not null && versionId != id) ||
                (projectId is not null && owner != projectId))
                throw new InvalidDataException("Modrinth вернул другой файл.");
            var file = Children(version, "files").Where(item => Text(item, "filename").EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(item => Flag(item, "primary")).FirstOrDefault();
            string name = Text(file, "filename");
            if (dependency && installed is not null && name.Length > 0)
            {
                string key = ModInspection.NormalizeModKey(name);
                if (key.Length > 0 && installed.Contains(key))
                {
                    string required = Text(version, "version_number");
                    if (versionId is null || required.Length == 0 || !installed.TryGetVersion(key, out string known) ||
                        known.Length == 0 || ModInspection.CompareVersions(known, required) >= 0)
                    {
                        projected.Add(owner);
                        return;
                    }
                }
            }
            if (resolved.TryGetValue(owner, out string? previous))
            {
                if (previous != id)
                    throw new InvalidDataException("Зависимости требуют разные версии одного мода.");
                return;
            }
            resolved.Add(owner, id);
            projected.Add(owner);
            if (!ValidSegment(name) || file.ValueKind == JsonValueKind.Undefined)
                throw new InvalidDataException("Modrinth не предоставил файл выбранной версии.");
            files.Add(new CatalogModFile(name, new PackFile(id, name, game, profile.Loader, OptionalText(file, "url"),
                Number(file, "size"), NestedText(file, "hashes", "sha512"), "SHA512")) { Dependency = dependency });
            foreach (var requirement in Children(version, "dependencies").Where(item => kind == ProfileFileKind.Mods && Text(item, "dependency_type") == "required"))
                await Visit(OptionalText(requirement, "project_id"), OptionalText(requirement, "version_id"), dependency: true);
        }

        async Task<bool> InstalledProjectAsync(string id)
        {
            if (!ValidModId(id) || installed is null || installed.IsEmpty)
                return false;
            try
            {
                using var info = await GetJsonAsync($"{Modrinth}/project/{id}", null, token);
                return installed.Contains(ModInspection.NormalizeModKey(Text(info.RootElement, "slug"))) ||
                    installed.Contains(ModInspection.NormalizeModKey(Text(info.RootElement, "title")));
            }
            catch (HttpRequestException)
            {
                return false;
            }
        }

        await Visit(project, selectedVersion);
        return files.ToArray();
    }

    private static bool ValidModId(string id) => id.Length is >= 1 and <= 24 && id.All(char.IsAsciiLetterOrDigit);

    private static string ModrinthVersionsUrl(string id, string game, string? loader) =>
        $"{Modrinth}/project/{id}/version?game_versions={Uri.EscapeDataString(JsonSerializer.Serialize(new[] { game }))}" +
        (loader is null ? "" : $"&loaders={Uri.EscapeDataString(JsonSerializer.Serialize(new[] { loader }))}");
}
