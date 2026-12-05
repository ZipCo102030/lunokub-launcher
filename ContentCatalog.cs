using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Lunokub;

internal sealed record ContentPage(CatalogMod[] Projects, int? NextOffset);
internal sealed record ContentRelease(string Id, string Title)
{
    public override string ToString() => Title;
}

internal sealed partial class GameCatalog
{
    internal async Task<ContentPage> SearchContentAsync(PackProvider provider, ProfileFileKind kind, GameProfile profile,
        string query, string? key, int offset, CancellationToken token, PackSort sort = PackSort.Relevance)
    {
        const int limit = 30;
        if (offset >= 9900)
            return new ContentPage([], null);
        string url;
        if (provider == PackProvider.Modrinth)
        {
            string type = kind switch { ProfileFileKind.Mods => "mod", ProfileFileKind.Resources => "resourcepack", _ => "shader" };
            var filters = new List<string[]> { new[] { $"project_type:{type}" }, new[] { $"versions:{profile.MinecraftVersion}" } };
            if (kind == ProfileFileKind.Mods)
            {
                filters.Add([$"categories:{ModrinthLoader(profile)}"]);
                filters.Add(["client_side:required", "client_side:optional"]);
            }
            string index = sort switch
            {
                PackSort.Updated => "updated", PackSort.Newest => "newest",
                PackSort.Relevance when query.Length > 0 => "relevance", _ => "downloads"
            };
            url = $"{Modrinth}/search?query={Uri.EscapeDataString(query)}&facets={Uri.EscapeDataString(JsonSerializer.Serialize(filters))}" +
                $"&offset={offset}&limit={limit}&index={index}";
        }
        else
        {
            int classId = kind switch { ProfileFileKind.Mods => 6, ProfileFileKind.Resources => 12, _ => 6552 };
            int sortField = sort switch { PackSort.Updated => 3, PackSort.Newest => 11, PackSort.Relevance when query.Length > 0 => 1, _ => 2 };
            url = $"{CurseForge}/mods/search?gameId=432&classId={classId}&gameVersion={Uri.EscapeDataString(profile.MinecraftVersion)}" +
                $"&searchFilter={Uri.EscapeDataString(query)}&index={offset}&pageSize={limit}&sortField={sortField}&sortOrder=desc" + CurseLoaderFilter(kind, profile);
        }
        using var response = await ForProvider(provider, url, key, token);
        var root = response.RootElement;
        var projects = provider == PackProvider.Modrinth
            ? Children(root, "hits").Select(hit => new CatalogMod(Text(hit, "project_id"), Text(hit, "title"),
                Text(hit, "description"), OptionalText(hit, "icon_url"), Text(hit, "slug")))
            : Children(root, "data").Select(hit => new CatalogMod(NumberId(hit), Text(hit, "name"), Text(hit, "summary"),
                NestedText(hit, "logo", "thumbnailUrl"), Text(hit, "slug")));
        int next = offset + limit;
        long total = provider == PackProvider.Modrinth ? Number(root, "total_hits") :
            root.TryGetProperty("pagination", out var pages) ? Number(pages, "totalCount") : 0;
        return new ContentPage(projects.Where(item => item.Title.Length > 0).ToArray(), next < total ? next : null);
    }

    internal async Task<ContentRelease[]> ContentReleasesAsync(PackProvider provider, ProfileFileKind kind, GameProfile profile,
        string project, string? key, CancellationToken token)
    {
        if (!ValidModId(project))
            throw new InvalidDataException("Некорректный идентификатор проекта.");
        using var document = await ForProvider(provider, provider == PackProvider.Modrinth
            ? ModrinthVersionsUrl(project, profile.MinecraftVersion, kind == ProfileFileKind.Mods ? ModrinthLoader(profile) : null)
            : $"{CurseForge}/mods/{project}/files?gameVersion={Uri.EscapeDataString(profile.MinecraftVersion)}&pageSize=50" +
                CurseLoaderFilter(kind, profile), key, token);
        string extension = kind == ProfileFileKind.Mods ? ".jar" : ".zip";
        if (provider == PackProvider.Modrinth)
            return document.RootElement.EnumerateArray().Where(version =>
                Children(version, "files").Any(file => Text(file, "filename").EndsWith(extension, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(version => Text(version, "version_type") == "release")
                .ThenByDescending(version => Text(version, "date_published"), StringComparer.Ordinal)
                .Select(version => new ContentRelease(Text(version, "id"), Text(version, "version_number"))).ToArray();
        return Children(document.RootElement, "data").Where(file => !Flag(file, "isServerPack") &&
                Text(file, "fileName").EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(file => Number(file, "releaseType") == 1)
            .ThenByDescending(file => Text(file, "fileDate"), StringComparer.Ordinal)
            .Select(file => new ContentRelease(NumberId(file), Text(file, "displayName"))).ToArray();
    }

    internal async Task<CatalogModFile[]> ResolveContentAsync(PackProvider provider, ProfileFileKind kind, GameProfile profile,
        string project, string version, string? key, CancellationToken token, InstalledMods? installed = null)
    {
        if (provider == PackProvider.Modrinth)
            return await ResolveModrinthAsync(profile, project, version, kind, token, installed);
        if (!ValidId(project) || !ValidId(version))
            throw new InvalidDataException("Некорректный идентификатор файла CurseForge.");

        var selected = new Dictionary<string, string>(StringComparer.Ordinal);
        var files = new List<CatalogModFile>();
        await Visit(project, version);
        return files.ToArray();

        async Task Visit(string mod, string? id, bool dependency = false)
        {
            if (selected.ContainsKey(mod))
                return;
            if (selected.Count >= 48 || !ValidId(mod))
                throw new InvalidDataException("Некорректные зависимости CurseForge.");
            if (id is null)
            {
                string? release = (await ContentReleasesAsync(provider, kind, profile, mod, key, token)).FirstOrDefault()?.Id;
                if (release is null)
                {
                    if (dependency && installed is not null && await InstalledProjectAsync(mod))
                        return;
                    throw new InvalidDataException($"Для зависимости CurseForge {mod} нет совместимой версии.");
                }
                id = release;
            }
            selected.Add(mod, id);
            var location = new PackDependency(null, null, int.Parse(mod, CultureInfo.InvariantCulture), int.Parse(id, CultureInfo.InvariantCulture));
            using var metadata = await ForProvider(provider, $"{CurseForge}/mods/{mod}/files/{id}", key, token);
            var content = metadata.RootElement.GetProperty("data");
            if (!Children(content, "gameVersions").Any(item => item.GetString() == profile.MinecraftVersion))
                throw new InvalidDataException("Этот файл не поддерживает выбранную версию Minecraft.");
            var (_, file) = await ResolveCurseDependencyAsync(location, key, token, content);
            if (dependency && installed is not null &&
                (installed.Contains(ModInspection.NormalizeModKey(file.Title)) || await InstalledProjectAsync(mod)))
                return;
            files.Add(new CatalogModFile(file.Title, file) { Provider = provider, Dependency = dependency });
            if (kind == ProfileFileKind.Mods)
                foreach (var required in Children(content, "dependencies").Where(item => Number(item, "relationType") == 3))
                    await Visit(Number(required, "modId").ToString(CultureInfo.InvariantCulture), null, dependency: true);
        }

        async Task<bool> InstalledProjectAsync(string mod)
        {
            if (installed is null || installed.IsEmpty)
                return false;
            try
            {
                using var info = await ForProvider(provider, $"{CurseForge}/mods/{mod}", key, token);
                var data = info.RootElement.GetProperty("data");
                return installed.Contains(ModInspection.NormalizeModKey(Text(data, "slug"))) ||
                    installed.Contains(ModInspection.NormalizeModKey(Text(data, "name")));
            }
            catch (Exception error) when (error is HttpRequestException or JsonException or KeyNotFoundException)
            {
                return false;
            }
        }
    }

    internal Task DownloadContentFileAsync(CatalogModFile item, string target, string? key, CancellationToken token) =>
        item.Provider == PackProvider.CurseForge ? DownloadCurseDependencyAsync(item.File, target, key, token) :
        DownloadPackFileAsync(PackProvider.Modrinth, item.File, target, IgnoreProgress.Instance, token);

    private static string CurseLoaderFilter(ProfileFileKind kind, GameProfile profile)
    {
        if (kind != ProfileFileKind.Mods)
            return "";
        int loader = profile.Loader switch
        {
            ModLoader.Forge => 1, ModLoader.Fabric or ModLoader.OptiFabric => 4, ModLoader.Quilt => 5, ModLoader.NeoForge => 6, _ => 0
        };
        return loader == 0 ? "" : $"&modLoaderType={loader}";
    }
}
