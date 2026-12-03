using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;

namespace Lunokub;

internal sealed record MinecraftVersionEntry(string Id, string Kind, DateTimeOffset Released, bool Forge, bool Fabric)
{
    private static readonly HashSet<string> OriginalOptiFabricVersions = new(StringComparer.Ordinal)
    {
        "1.20.4", "1.20.2", "1.20.1", "1.20", "1.19.4", "1.19.3", "1.19.2", "1.19.1", "1.19",
        "1.18.2", "1.18.1", "1.18", "1.17.1", "1.17", "1.16.5", "1.16.4", "1.16.3", "1.16.2",
        "1.16.1", "1.15.2", "1.14.4", "1.14.3", "1.14.2", "1.14"
    };

    public bool OptiFabric => Fabric && OriginalOptiFabricVersions.Contains(Id);
    public string Category => Kind switch
    {
        "release" => "Релиз", "snapshot" => "Снапшот", "old_beta" => "Бета", "old_alpha" => "Альфа", _ => "Архив"
    };
    public string ReleaseDate => Released.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);

    public string Compatibility => string.Join(" · ", Options.Select(option => option.ToString()));

    public IEnumerable<ModLoader> Options
    {
        get
        {
            yield return ModLoader.Vanilla;
            if (Kind == "release" && ModLoaderInstaller.SupportsVersion(Id)) yield return ModLoader.NeoForge;
            if (Forge) yield return ModLoader.Forge;
            if (Fabric) yield return ModLoader.Fabric;
            if (OptiFabric) yield return ModLoader.OptiFabric;
        }
    }
}

internal sealed record LoaderRelease(string? Version, bool? Stable = null)
{
    public string Label => Version is null ? "Автовыбор" : Stable == true ? $"{Version}  ·  стабильная" : Version;
}

internal sealed record CatalogPack(PackProvider Provider, string Id, string Title, string Description,
    string? IconUrl = null, string? ProjectUrl = null, string[]? MinecraftVersions = null, string[]? Themes = null,
    long Downloads = 0, DateTimeOffset Updated = default, PackFile[]? KnownReleases = null)
{
    public Uri? Icon => CatalogArtwork.SafeUri(IconUrl);
}

internal sealed record CatalogOption(string Id, string Label);
internal enum PackSort { Popular, Updated, Newest, Relevance }
internal sealed record PackSearch(string Query = "", string? Minecraft = null, string? Category = null, PackSort Sort = PackSort.Popular);
internal sealed record PackPage(CatalogPack[] Packs, int? NextOffset);

internal sealed record PackFile(string Id, string Title, string Minecraft, ModLoader Loader,
    string? DownloadUrl, long Size, string? Hash, string Algorithm, string? LoaderVersion = null)
{
    public string Display => $"{Title} · {Minecraft} · {Loader}";
    public bool CanDownload => DownloadUrl is not null && Hash is not null;
    [System.Text.Json.Serialization.JsonInclude]
    internal int CurseProjectId { get; init; }
}

internal sealed partial class GameCatalog(HttpClient http)
{
    internal string? DownloadCache { get; init; }
    internal PackInstallProgress? TransferProgress { get; set; }
    internal Func<CurseManualFileException, CancellationToken, Task<bool>>? RequestCurseFileAsync { get; init; }
    internal Func<System.Threading.Channels.ChannelReader<CurseManualFileException>, CancellationToken, Task<bool>>? RequestCurseFilesAsync { get; init; }
    private readonly SemaphoreSlim manualCurseGate = new(1, 1);

    internal Task DownloadPackFileAsync(PackProvider provider, PackFile file, string destination,
        IProgress<int> progress, CancellationToken token) =>
        PackArchive.DownloadWithCacheAsync(http, provider, file, destination, DownloadCache, progress, token, TransferProgress);
    private const string FabricMeta = "https://meta.fabricmc.net/v2/versions/game";
    private const string ForgeMeta = "https://maven.minecraftforge.net/net/minecraftforge/forge/maven-metadata.xml";
    private const string Modrinth = "https://api.modrinth.com/v2";
    private const string CurseForge = "https://api.curseforge.com/v1";

    public static MinecraftVersionEntry[] OfflineVersions()
    {
        using Stream source = typeof(GameCatalog).Assembly
            .GetManifestResourceStream("Lunokub.Assets.catalog-versions.json")!;
        return JsonSerializer.Deserialize<MinecraftVersionEntry[]>(source)!
            .Where(version => GameProfile.IsValidVersion(version.Id)).ToArray();
    }

    public async Task<MinecraftVersionEntry[]> RefreshVersionsAsync(CancellationToken token)
    {
        var vanilla = GetJsonAsync(VanillaInstaller.ManifestUrl, null, token);
        var fabric = GetJsonAsync(FabricMeta, null, token);
        var forge = GetForgeArtifactsAsync(token);
        await Task.WhenAll(vanilla, fabric, forge);
        using var manifest = vanilla.Result;
        using var fabricDocument = fabric.Result;
        var fabricIds = fabricDocument.RootElement.EnumerateArray().Select(entry => Text(entry, "version")).ToHashSet(StringComparer.Ordinal);
        var forgeIds = forge.Result.Select(artifact => artifact.Split('-', 2)[0]).ToHashSet(StringComparer.Ordinal);
        return manifest.RootElement.GetProperty("versions").EnumerateArray()
            .Where(entry => GameProfile.IsValidVersion(Text(entry, "id")))
            .Select(entry =>
            {
                string id = Text(entry, "id");
                return new MinecraftVersionEntry(id, Text(entry, "type"),
                    entry.GetProperty("releaseTime").GetDateTimeOffset(), forgeIds.Contains(id), fabricIds.Contains(id));
            }).ToArray();
    }

    public async Task<LoaderRelease[]> LoaderReleasesAsync(string minecraft, ModLoader loader, CancellationToken token)
    {
        if (!GameProfile.IsValidVersion(minecraft))
            throw new ArgumentException("Недопустимая версия Minecraft.");

        if (loader == ModLoader.NeoForge)
            return await ModLoaderInstaller.ListVersionsAsync(http, minecraft, token);

        if (loader == ModLoader.Forge)
        {
            string prefix = minecraft + "-";
            var artifacts = await GetForgeArtifactsAsync(token);
            return artifacts.Where(artifact => artifact.StartsWith(prefix, StringComparison.Ordinal))
                .Select(artifact => artifact[prefix.Length..])
                .Where(GameProfile.IsValidVersion).Distinct(StringComparer.Ordinal)
                .OrderByDescending(version => Version.TryParse(version.Split('-', 2)[0], out var number) ? number : null)
                .ThenByDescending(version => version, StringComparer.Ordinal)
                .Select(version => new LoaderRelease(version)).ToArray();
        }

        if (loader is ModLoader.Fabric or ModLoader.OptiFabric)
        {
            using var document = await GetJsonAsync(
                $"https://meta.fabricmc.net/v2/versions/loader/{Uri.EscapeDataString(minecraft)}", null, token);
            return document.RootElement.EnumerateArray().Select(entry => entry.GetProperty("loader"))
                .Select(entry => new LoaderRelease(Text(entry, "version"), entry.GetProperty("stable").GetBoolean()))
                .Where(entry => GameProfile.IsValidVersion(entry.Version)).DistinctBy(entry => entry.Version)
                .OrderByDescending(entry => entry.Stable).ToArray();
        }

        return [];
    }

    private const int PackPageSize = 30;

    public async Task<PackPage> SearchPageAsync(PackProvider provider, PackSearch search, string? key, int offset, CancellationToken token)
    {
        if (provider is not (PackProvider.Modrinth or PackProvider.CurseForge))
            return await BrowseExtendedAsync(provider, search, offset, token);

        const int curseForgeLimit = 10000;
        if (provider == PackProvider.CurseForge && offset >= curseForgeLimit)
            return new PackPage([], null);

        string encoded = Uri.EscapeDataString(search.Query);
        int size = provider == PackProvider.CurseForge ? Math.Min(PackPageSize, curseForgeLimit - offset) : PackPageSize;
        string url;
        if (provider == PackProvider.Modrinth)
        {
            var facets = new List<string[]> { new[] { "project_type:modpack" } };
            if (!string.IsNullOrEmpty(search.Minecraft))
                facets.Add(new[] { $"versions:{search.Minecraft}" });
            if (!string.IsNullOrEmpty(search.Category))
                facets.Add(new[] { $"categories:{search.Category}" });
            string index = search.Sort switch
            {
                PackSort.Updated => "updated", PackSort.Newest => "newest", PackSort.Relevance => "relevance", _ => "downloads"
            };
            url = $"{Modrinth}/search?limit={size}&offset={offset}&facets={Uri.EscapeDataString(JsonSerializer.Serialize(facets))}&index={index}&query={encoded}";
        }
        else
        {
            int sortField = search.Sort switch { PackSort.Updated => 3, PackSort.Newest => 11, PackSort.Relevance => 1, _ => 2 };
            url = $"{CurseForge}/mods/search?gameId=432&classId=4471&pageSize={size}&index={offset}&sortField={sortField}&sortOrder=desc&searchFilter={encoded}";
            if (!string.IsNullOrEmpty(search.Minecraft))
                url += $"&gameVersion={Uri.EscapeDataString(search.Minecraft)}";
            if (!string.IsNullOrEmpty(search.Category))
                url += $"&categoryId={Uri.EscapeDataString(search.Category)}";
        }
        using var response = await ForProvider(provider, url, key, token);
        var root = response.RootElement;
        var packs = provider == PackProvider.Modrinth
            ? response.RootElement.GetProperty("hits").EnumerateArray()
                .Select(hit => new CatalogPack(provider, Text(hit, "project_id"), Text(hit, "title"), Text(hit, "description"),
                    OptionalText(hit, "icon_url"), $"https://modrinth.com/modpack/{Uri.EscapeDataString(Text(hit, "slug"))}"))
                .ToArray()
            : response.RootElement.GetProperty("data").EnumerateArray()
                .Select(hit => new CatalogPack(provider, NumberId(hit), Text(hit, "name"), Text(hit, "summary"),
                    NestedText(hit, "logo", "thumbnailUrl") ?? NestedText(hit, "logo", "url"), NestedText(hit, "links", "websiteUrl")))
                .ToArray();
        long total = provider == PackProvider.Modrinth ? Number(root, "total_hits")
            : root.TryGetProperty("pagination", out var pagination) ? Math.Min(curseForgeLimit, Number(pagination, "totalCount")) : 0;
        int next = offset + packs.Length;
        return new PackPage(packs, packs.Length > 0 && next < total ? next : null);
    }

    public async Task<CatalogOption[]> PackCategoriesAsync(PackProvider provider, string? key, CancellationToken token)
    {
        if (provider == PackProvider.Modrinth)
        {
            using var document = await GetJsonAsync($"{Modrinth}/tag/category", null, token);
            return document.RootElement.EnumerateArray().Where(category => Text(category, "project_type") == "modpack")
                .Select(category => new CatalogOption(Text(category, "name"), Text(category, "name"))).ToArray();
        }
        if (provider == PackProvider.CurseForge)
        {
            using var document = await ForProvider(provider, $"{CurseForge}/categories?gameId=432&classId=4471", key, token);
            return document.RootElement.GetProperty("data").EnumerateArray()
                .Where(category => !category.TryGetProperty("isClass", out var flag) || flag.ValueKind != JsonValueKind.True)
                .Select(category => new CatalogOption(NumberId(category), Text(category, "name"))).ToArray();
        }
        return [];
    }

    public async Task<PackFile[]> ReleasesAsync(CatalogPack pack, string? key, CancellationToken token, string? minecraft = null)
    {
        if (pack.Provider == PackProvider.Ftb && pack.KnownReleases is null)
            return await FtbReleasesAsync(pack.Id, minecraft, token);
        if (pack.Provider is not (PackProvider.Modrinth or PackProvider.CurseForge))
            return (pack.KnownReleases ?? []).Where(file => string.IsNullOrEmpty(minecraft) || file.Minecraft == minecraft).ToArray();
        string id = Uri.EscapeDataString(pack.Id);
        string url = pack.Provider == PackProvider.Modrinth
            ? $"{Modrinth}/project/{id}/version"
            : $"{CurseForge}/mods/{id}/files?pageSize=50";
        if (!string.IsNullOrEmpty(minecraft))
            url += pack.Provider == PackProvider.Modrinth
                ? "?game_versions=" + Uri.EscapeDataString(JsonSerializer.Serialize(new[] { minecraft }))
                : "&gameVersion=" + Uri.EscapeDataString(minecraft);
        using var response = await ForProvider(pack.Provider, url, key, token);
        var releases = pack.Provider == PackProvider.Modrinth
            ? response.RootElement.EnumerateArray().Select(file => ParseModrinth(file, minecraft))
            : response.RootElement.GetProperty("data").EnumerateArray().Select(file => ParseCurseForge(file, minecraft));
        return releases.OfType<PackFile>().ToArray();
    }

    internal static ModLoader ParseLoader(IEnumerable<string> names)
    {
        string[] labels = names.ToArray();
        foreach (ModLoader loader in new[] { ModLoader.NeoForge, ModLoader.Forge, ModLoader.Fabric, ModLoader.Quilt })
        {
            string prefix = loader.ToString();
            if (labels.Any(label => label.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
                label.StartsWith(prefix + "-", StringComparison.OrdinalIgnoreCase)))
                return loader;
        }
        return ModLoader.Vanilla;
    }

    private static PackFile? ParseModrinth(JsonElement version, string? preferredMinecraft)
    {
        string? minecraft = version.GetProperty("game_versions").EnumerateArray()
            .Select(item => item.GetString()).Where(GameProfile.IsValidVersion)
            .OrderByDescending(item => item == preferredMinecraft).FirstOrDefault();
        if (minecraft is null)
            return null;

        JsonElement file = version.GetProperty("files").EnumerateArray()
            .Where(item => Text(item, "filename").EndsWith(".mrpack", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(item => item.TryGetProperty("primary", out var primary) && primary.ValueKind == JsonValueKind.True)
            .FirstOrDefault();
        if (file.ValueKind == JsonValueKind.Undefined)
            return null;

        JsonElement hashes = file.GetProperty("hashes");
        return new PackFile(Text(version, "id"), Text(version, "version_number"), minecraft,
            ParseLoader(version.GetProperty("loaders").EnumerateArray().Select(item => item.GetString() ?? "")),
            OptionalText(file, "url"), file.GetProperty("size").GetInt64(), OptionalText(hashes, "sha512"), "SHA512");
    }

    private static PackFile? ParseCurseForge(JsonElement file, string? preferredMinecraft)
    {
        if ((file.TryGetProperty("isServerPack", out var server) && server.ValueKind == JsonValueKind.True) ||
            !Text(file, "fileName").EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            return null;
        string[] labels = file.GetProperty("gameVersions").EnumerateArray().Select(item => item.GetString() ?? "").ToArray();
        string? minecraft = labels.Where(label => Version.TryParse(label, out _))
            .OrderByDescending(label => label == preferredMinecraft).FirstOrDefault();
        if (minecraft is null)
            return null;
        var hashes = file.GetProperty("hashes").EnumerateArray().ToArray();
        JsonElement hash = hashes.FirstOrDefault(item => item.GetProperty("algo").GetInt32() == 1);
        string algorithm = "SHA1";
        if (hash.ValueKind == JsonValueKind.Undefined)
        {
            hash = hashes.FirstOrDefault(item => item.GetProperty("algo").GetInt32() == 2);
            algorithm = "MD5";
        }
        return new PackFile(NumberId(file), Text(file, "displayName"), minecraft, ParseLoader(labels),
            OptionalText(file, "downloadUrl"), file.GetProperty("fileLength").GetInt64(),
            hash.ValueKind == JsonValueKind.Undefined ? null : OptionalText(hash, "value"), algorithm);
    }

    private async Task<string[]> GetForgeArtifactsAsync(CancellationToken token)
    {
        using var response = await http.GetAsync(ForgeMeta, token);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            Async = true, DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = 4_000_000
        });
        var document = await XDocument.LoadAsync(reader, LoadOptions.None, token);
        return document.Descendants("version").Select(element => element.Value.Trim()).ToArray();
    }

    private Task<JsonDocument> ForProvider(PackProvider provider, string url, string? key, CancellationToken token)
    {
        if (provider != PackProvider.CurseForge)
            return GetJsonAsync(url, null, token);

        if (string.IsNullOrWhiteSpace(key) || key.Any(char.IsControl) || key.Length > 256)
            throw new InvalidOperationException("Доступ к CurseForge пока не настроен в этой сборке Lunokub.");
        return GetJsonAsync(url, key, token);
    }

    private Task<JsonDocument> GetJsonAsync(string url, string? apiKey, CancellationToken token) =>
        DownloadFailures.RetryAsync(() => FetchJsonAsync(url, apiKey, token), token);

    private async Task<JsonDocument> FetchJsonAsync(string url, string? apiKey, CancellationToken token, string? json = null)
    {
        using var request = new HttpRequestMessage(json is null ? HttpMethod.Get : HttpMethod.Post, url);
        if (json is not null)
            request.Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
        request.Headers.UserAgent.ParseAdd("Lunokub/0.1 (Windows Minecraft launcher prototype)");
        if (apiKey is not null)
        {
            if (request.RequestUri?.Host != "api.curseforge.com")
                throw new InvalidOperationException("Некорректный адрес CurseForge.");
            request.Headers.Add("x-api-key", apiKey);
        }

        using var response = await http.SendAsync(request, token);
        if (apiKey is not null && response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new InvalidOperationException("CurseForge отклонил доступ. Сообщите об этом разработчику Lunokub.");

        if (!response.IsSuccessStatusCode)
            throw DownloadHttpException.From(response);
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        return await JsonDocument.ParseAsync(stream, cancellationToken: token);
    }

    private static string NumberId(JsonElement entry) => entry.GetProperty("id").GetInt64().ToString(CultureInfo.InvariantCulture);
    private static string Text(JsonElement entry, string key) => OptionalText(entry, key) ?? "";
    private static string? OptionalText(JsonElement entry, string key) =>
        entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static string? NestedText(JsonElement entry, string property, string key) =>
        entry.TryGetProperty(property, out var value) ? OptionalText(value, key) : null;
}
