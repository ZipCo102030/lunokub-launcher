using System;
using System.Collections.Concurrent;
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

internal sealed class TechnicAccessException(string message, Exception? inner = null) : InvalidOperationException(message, inner);

internal sealed partial class GameCatalog
{
    private const string FtbApi = "https://api.feed-the-beast.com/v1/modpacks/public/modpack";
    private const string LegacyBase = "https://dist.creeper.host/FTB2";
    private static readonly ConcurrentDictionary<PackProvider, (DateTimeOffset Expires, CatalogPack[] Packs)> ExtendedCache = new();

    public static void ClearPackCache() => ExtendedCache.Clear();

    internal static bool HasTechnicConfiguration =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("LUNOKUB_TECHNIC_BUILD"));

    private async Task<PackPage> BrowseExtendedAsync(PackProvider provider, PackSearch search, int offset, CancellationToken token)
    {
        CatalogPack[] results;
        int? ftbNext = null;
        if (provider == PackProvider.Ftb)
        {
            var ftb = await BrowseFtbAsync(search, offset, token);
            results = ftb.Packs;
            ftbNext = ftb.NextOffset;
        }
        else if (provider == PackProvider.Technic)
            results = await BrowseTechnicAsync(search.Query, token);
        else
        {
            if (!ExtendedCache.TryGetValue(provider, out var cached) || cached.Expires <= DateTimeOffset.UtcNow)
            {
                var packages = provider switch
                {
                    PackProvider.ATLauncher => await BrowseAtLauncherAsync(token),
                    PackProvider.FtbLegacy => await BrowseLegacyAsync(token),
                    _ => []
                };
                cached = (DateTimeOffset.UtcNow.AddMinutes(10), packages);
                token.ThrowIfCancellationRequested();
                ExtendedCache[provider] = cached;
            }
            results = cached.Packs;
        }

        IEnumerable<CatalogPack> matches = results;
        if (provider is PackProvider.ATLauncher or PackProvider.FtbLegacy)
            matches = matches.Where(pack => pack.Title.Contains(search.Query, StringComparison.CurrentCultureIgnoreCase) ||
                pack.Description.Contains(search.Query, StringComparison.CurrentCultureIgnoreCase));
        if (!string.IsNullOrEmpty(search.Minecraft))
            matches = matches.Where(pack => pack.MinecraftVersions?.Contains(search.Minecraft) == true);
        if (!string.IsNullOrEmpty(search.Category))
            matches = matches.Where(pack => pack.Themes?.Contains(search.Category, StringComparer.OrdinalIgnoreCase) == true);
        matches = search.Sort switch
        {
            PackSort.Updated => matches.OrderByDescending(pack => pack.Updated),
            PackSort.Newest when provider != PackProvider.Ftb => matches.OrderByDescending(pack => pack.Updated),
            PackSort.Popular when provider == PackProvider.Ftb && search.Query.Length != 0 => matches.OrderByDescending(pack => pack.Downloads),
            _ => matches
        };
        if (provider == PackProvider.Ftb)
            return new PackPage(matches.ToArray(), ftbNext);
        var window = matches.Skip(offset).Take(PackPageSize + 1).ToArray();
        return new PackPage(window.Take(PackPageSize).ToArray(), window.Length > PackPageSize ? offset + PackPageSize : null);
    }

    private async Task<CatalogPack[]> BrowseAtLauncherAsync(CancellationToken token)
    {
        using var document = await GetJsonAsync("https://api.atlauncher.com/v1/packs/full/public", null, token);
        return document.RootElement.GetProperty("data").EnumerateArray().Select(pack =>
        {
            string id = Text(pack, "safeName");
            var releases = Children(pack, "versions")
                .Select(version => ExternalRelease(Text(version, "version"), Text(version, "minecraft")))
                .OfType<PackFile>().ToArray();
            return new CatalogPack(PackProvider.ATLauncher, id, Text(pack, "name"), Text(pack, "description"),
                OptionalText(pack, "image") ?? $"https://cdn.atlauncher.com/packs/{Uri.EscapeDataString(id)}/logo.png",
                OptionalText(pack, "websiteURL") is { Length: > 0 } page ? page : $"https://atlauncher.com/pack/{Uri.EscapeDataString(id)}",
                releases.Select(file => file.Minecraft).Distinct().ToArray(),
                Updated: UnixDate(Children(pack, "versions").FirstOrDefault(), "published"), KnownReleases: releases);
        }).Where(pack => pack.Id.Length > 0 && pack.Title.Length > 0).ToArray();
    }

    private async Task<PackPage> BrowseFtbAsync(PackSearch search, int offset, CancellationToken token)
    {
        const int size = 25;
        int limit = offset + size;
        string route = search.Query.Length == 0 ? search.Sort switch
        {
            PackSort.Newest => $"new/{limit}",
            PackSort.Updated => $"updated/{limit}",
            _ => $"popular/installs/{limit}"
        } : $"search/{limit}?term={Uri.EscapeDataString(search.Query)}";
        if (search.Query.Length == 0 && !string.IsNullOrEmpty(search.Minecraft) && search.Sort is PackSort.Popular or PackSort.Relevance)
            route = $"popular/installs/{Uri.EscapeDataString(search.Minecraft)}/{limit}";
        using var document = await GetJsonAsync($"{FtbApi}/{route}", null, token);
        int[] ids = Children(document.RootElement, "packs").Where(id => id.TryGetInt32(out int number) && number > 0)
            .Select(id => id.GetInt32()).Distinct().Skip(offset).Take(size).ToArray();
        var matches = new ConcurrentDictionary<int, CatalogPack>();
        await Parallel.ForEachAsync(ids, new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = 5 },
            async (id, cancellation) =>
            {
                try
                {
                    using var detail = await GetJsonAsync($"{FtbApi}/{id}", null, cancellation);
                    var pack = detail.RootElement;
                    if (Text(pack, "name").Length == 0)
                        return;
                    string? icon = Children(pack, "art").Where(art => Text(art, "type") == "square")
                        .Select(art => OptionalText(art, "url")).FirstOrDefault();
                    var releases = ReadFtbReleases(pack);
                    matches[id] = new CatalogPack(PackProvider.Ftb, id.ToString(CultureInfo.InvariantCulture), Text(pack, "name"),
                        Text(pack, "description"), icon, $"https://www.feed-the-beast.com/modpacks/{id}",
                        releases.Select(version => version.Minecraft).Distinct().ToArray(),
                        Children(pack, "tags").Select(tag => Text(tag, "name")).ToArray(), Number(pack, "installs"),
                        UnixDate(pack, "updated"), releases);
                }
                catch (HttpRequestException)
                {
                    // A missing pack must not hide the rest of the catalog.
                }
            });
        if (ids.Length > 0 && matches.Count == 0)
            throw new HttpRequestException("FTB не вернул сведения о сборках.");
        return new PackPage(ids.Where(matches.ContainsKey).Select(id => matches[id]).ToArray(),
            ids.Length == size ? offset + size : null);
    }

    private async Task<PackFile[]> FtbReleasesAsync(string id, string? minecraft, CancellationToken token)
    {
        if (!ValidId(id))
            throw new InvalidDataException("Некорректный идентификатор сборки FTB.");
        using var pack = await GetJsonAsync($"{FtbApi}/{id}", null, token);
        return ReadFtbReleases(pack.RootElement).Where(file => string.IsNullOrEmpty(minecraft) || file.Minecraft == minecraft).ToArray();
    }

    private static PackFile[] ReadFtbReleases(JsonElement pack) =>
        Children(pack, "versions").Where(version => !Flag(version, "private"))
            .OrderByDescending(version => UnixDate(version, "updated"))
            .ThenByDescending(version => Number(version, "id")).Select(version =>
            {
                var targets = Children(version, "targets").ToArray();
                string minecraft = Text(targets.FirstOrDefault(target => Text(target, "name") == "minecraft"), "version");
                var loaderTarget = targets.FirstOrDefault(target => Text(target, "type") == "modloader");
                var loader = ParseLoader([Text(loaderTarget, "name")]);
                string id = Number(version, "id").ToString(CultureInfo.InvariantCulture);
                string revision = Text(loaderTarget, "version");
                return ExternalRelease(Text(version, "name"), minecraft, loader) is PackFile release && ValidId(id)
                    ? release with { Id = id, LoaderVersion = GameProfile.IsValidVersion(revision) ? revision : null }
                    : null;
            }).OfType<PackFile>().ToArray();

    private async Task<CatalogPack[]> BrowseLegacyAsync(CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{LegacyBase}/static/modpacks.xml");
        request.Headers.UserAgent.ParseAdd("Lunokub/0.1.1");
        using var response = await http.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            Async = true, DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = 2_000_000
        });
        var document = await XDocument.LoadAsync(reader, LoadOptions.None, token);
        return document.Descendants("modpack").Select(pack =>
        {
            string At(string key) => (string?)pack.Attribute(key) ?? "";
            string id = At("dir");
            string version = At("mcVersion");
            string? icon = At("logo") is { Length: > 0 } logo ? $"{LegacyBase}/static/{Uri.EscapeDataString(logo)}" : null;
            string page = int.TryParse(At("curseProjectId"), out int projectId) && projectId > 0
                ? $"https://www.curseforge.com/projects/{projectId}" : "https://www.feed-the-beast.com/modpacks";
            var releases = new[] { At("version") }.Concat(At("oldVersions").Split(';', StringSplitOptions.RemoveEmptyEntries))
                .Distinct().Select(title =>
                {
                    if (ExternalRelease(title, version, ModLoader.Forge) is not PackFile release)
                        return null;
                    string archive = At("url");
                    return ValidSegment(id) && ValidSegment(archive) && GameProfile.IsValidVersion(title) &&
                        archive.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                        ? release with { DownloadUrl = $"{LegacyBase}/modpacks/{Uri.EscapeDataString(id)}/{Uri.EscapeDataString(title.Replace('.', '_'))}/{Uri.EscapeDataString(archive)}" }
                        : release;
                }).OfType<PackFile>().ToArray();
            string description = At("description").Replace("<br>", "\n", StringComparison.OrdinalIgnoreCase);
            return new CatalogPack(PackProvider.FtbLegacy, id, At("name"), description, icon, page,
                [version], KnownReleases: releases);
        }).Where(pack => pack.Title.Length > 0 && pack.Id.Length > 0).ToArray();
    }

    private async Task<CatalogPack[]> BrowseTechnicAsync(string query, CancellationToken token)
    {
        string? build = Environment.GetEnvironmentVariable("LUNOKUB_TECHNIC_BUILD");
        if (string.IsNullOrWhiteSpace(build))
            throw new TechnicAccessException("Доступ к API Technic для Lunokub пока не настроен.");

        string route = query.Length == 0 ? "trending" : "search";
        string url = $"https://api.technicpack.net/{route}?build={Uri.EscapeDataString(build)}&q={Uri.EscapeDataString(query)}";
        string? client = Environment.GetEnvironmentVariable("LUNOKUB_TECHNIC_CLIENT_ID");
        if (!string.IsNullOrWhiteSpace(client))
            url += "&cid=" + Uri.EscapeDataString(client);
        try
        {
            using var document = await GetJsonAsync(url, null, token);
            return Children(document.RootElement, "modpacks").Select(pack =>
            {
                string slug = Text(pack, "slug") is { Length: > 0 } id ? id : Text(pack, "name");
                string logo = Text(pack, "logo");
                return new CatalogPack(PackProvider.Technic, slug, Text(pack, "displayName"), Text(pack, "description"),
                    logo.Length == 0 ? NestedText(pack, "logo", "url") : logo,
                    $"https://www.technicpack.net/modpack/{Uri.EscapeDataString(slug)}");
            }).Where(pack => pack.Id.Length > 0 && pack.Title.Length > 0).ToArray();
        }
        catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new TechnicAccessException("Technic отклонил запрос каталога от Lunokub.", error);
        }
    }

    private static PackFile? ExternalRelease(string title, string minecraft, ModLoader loader = ModLoader.Vanilla) =>
        title.Length > 0 && GameProfile.IsValidVersion(minecraft) ? new PackFile(title, title, minecraft, loader, null, 0, null, "") : null;

    private static IEnumerable<JsonElement> Children(JsonElement root, string property) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().ToArray() : [];

    private static long Number(JsonElement root, string property) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt64(out long number) ? number : 0;

    private static DateTimeOffset UnixDate(JsonElement root, string property) =>
        DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(Number(root, property), 0, 253402300799L));
}
