using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Lunokub;

internal sealed record ModOrigin(bool Local, int CurseProject, string? Release);
internal sealed record ModUpdate(string Provider, string Current, string Version, string OriginalHash, CatalogModFile File);
internal sealed record CatalogDependency(PackProvider Provider, string Project, string? Version);
internal sealed record ModChange(string Kind, string? Before, string? After, bool UserAdded);

internal static class ModInventory
{
    internal static async Task<string> HashAsync(string path, CancellationToken token, bool sha1 = false)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        return Convert.ToHexString(sha1 ? await SHA1.HashDataAsync(stream, token) : await SHA256.HashDataAsync(stream, token)).ToLowerInvariant();
    }

    private static string OriginPath(string game, string hash) => Path.Combine(game, ".lunokub", "mod-origins", hash + ".json");

    internal static ModOrigin? ReadOrigin(string game, string hash)
    {
        string path = OriginPath(game, hash);
        try { return File.Exists(path) ? JsonSerializer.Deserialize<ModOrigin>(File.ReadAllText(path)) : null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    internal static async Task MarkAsync(string game, string file, ModOrigin origin, CancellationToken token)
    {
        string path = OriginPath(game, await HashAsync(file, token));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(origin), token);
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    internal static void RemoveOrigin(string game, string hash)
    {
        try { File.Delete(OriginPath(game, hash)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    internal static async Task<ModChange[]> CompareAsync(string previous, string current, CancellationToken token)
    {
        var old = await Entries(previous);
        var next = await Entries(current);
        var result = new List<ModChange>();
        foreach (var oldMod in old)
        {
            int match = next.FindIndex(entry => entry.Hash == oldMod.Hash);
            if (match < 0 && oldMod.Id is not null)
                match = next.FindIndex(entry => entry.Id == oldMod.Id);
            if (match < 0)
                match = next.FindIndex(entry => entry.Name.Equals(oldMod.Name, StringComparison.OrdinalIgnoreCase));
            if (match < 0)
                result.Add(new("removed", oldMod.Label, null, oldMod.Local));
            else
            {
                var newMod = next[match];
                next.RemoveAt(match);
                if (oldMod.Hash != newMod.Hash)
                    result.Add(new("updated", oldMod.Label, newMod.Label, oldMod.Local));
                else if (oldMod.Local)
                    result.Add(new("retained", oldMod.Label, newMod.Label, true));
            }
        }
        result.AddRange(next.Select(entry => new ModChange("added", null, entry.Label, entry.Local)));
        return result.ToArray();

        async Task<List<InventoryEntry>> Entries(string game)
        {
            var entries = new List<InventoryEntry>();
            foreach (var file in new ProfileFiles(game).List(ProfileFileKind.Mods))
            {
                token.ThrowIfCancellationRequested();
                string hash = await HashAsync(file.Path, token);
                JarMod[] mods;
                try { mods = ModInspection.Read(file.Path, includeEmbedded: false)?.Mods ?? []; }
                catch (Exception error) when (error is IOException or InvalidDataException or JsonException) { mods = []; }
                string? id = mods.Length == 0 ? null : string.Join("+", mods.Select(mod => mod.Id).Order(StringComparer.Ordinal));
                string versions = string.Join(", ", mods.Select(mod => mod.Version)
                    .Where(version => version.Length > 0 && !version.StartsWith('$')).Distinct());
                string caption = versions.Length == 0 ? file.Name : $"{file.Name} · {versions}";
                entries.Add(new(file.Name, caption, hash, id, ReadOrigin(game, hash)?.Local == true));
            }
            return entries;
        }
    }

    private sealed record InventoryEntry(string Name, string Label, string Hash, string? Id, bool Local);
}

internal sealed partial class GameCatalog
{
    internal async Task<ModUpdate?> FindModUpdateAsync(GameProfile profile, string path, string game, string? key, CancellationToken token)
    {
        if (profile.Loader == ModLoader.Vanilla)
            throw new InvalidOperationException("Сначала выберите загрузчик модов в разделе «Версия».");
        string original = await ModInventory.HashAsync(path, token);
        if (ModInventory.ReadOrigin(game, original) is { CurseProject: > 0, Release: string release } origin && key is not null)
            return await FindCurseUpdateAsync(profile, origin.CurseProject, release, original, key, token);

        string hash = await ModInventory.HashAsync(path, token, sha1: true);
        try
        {
            using var old = await GetJsonAsync($"{Modrinth}/version_file/{hash}?algorithm=sha1", null, token);
            var current = old.RootElement;
            string project = Text(current, "project_id");
            if (!ValidModId(project))
                throw new InvalidDataException("Modrinth вернул другой файл.");
            using var versions = await GetJsonAsync(ModrinthVersionsUrl(project, profile.MinecraftVersion, ModrinthLoader(profile)), null, token);
            var newer = versions.RootElement.EnumerateArray().Where(version =>
                    Text(version, "project_id") == project &&
                    Text(version, "version_type") == "release" &&
                    string.CompareOrdinal(Text(version, "date_published"), Text(current, "date_published")) > 0 &&
                    Children(version, "game_versions").Any(value => value.GetString() == profile.MinecraftVersion) &&
                    Children(version, "loaders").Any(value => value.GetString() == ModrinthLoader(profile)))
                .OrderByDescending(version => Text(version, "date_published"), StringComparer.Ordinal).FirstOrDefault();
            if (newer.ValueKind == JsonValueKind.Undefined)
                return null;
            var file = Children(newer, "files").Where(item => Text(item, "filename").EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(item => Flag(item, "primary")).FirstOrDefault();
            string name = Text(file, "filename");
            var chosen = new PackFile(Text(newer, "id"), name, profile.MinecraftVersion, profile.Loader,
                OptionalText(file, "url"), Number(file, "size"), NestedText(file, "hashes", "sha512"), "SHA512");
            if (!ValidSegment(name) || !chosen.CanDownload)
                throw new InvalidDataException("Modrinth не предоставил файл выбранной версии.");
            return new("Modrinth", Text(current, "version_number"), Text(newer, "version_number"), original, new(name, chosen));
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound)
        {
            if (key is not null)
            {
                uint fingerprint = await CurseFingerprintAsync(path, token);
                string payload = JsonSerializer.Serialize(new { fingerprints = new[] { fingerprint } });
                using var result = await DownloadFailures.RetryAsync(() =>
                    FetchJsonAsync($"{CurseForge}/fingerprints/432", key, token, payload), token);
                if (result.RootElement.TryGetProperty("data", out var matches))
                {
                    foreach (var hit in Children(matches, "exactMatches"))
                    {
                        if (!hit.TryGetProperty("file", out var match) || Number(match, "fileLength") != new FileInfo(path).Length ||
                            !Children(match, "hashes").Any(item => Number(item, "algo") == 1 &&
                                hash.Equals(Text(item, "value"), StringComparison.OrdinalIgnoreCase)))
                            continue;
                        int owner = checked((int)Number(match, "modId"));
                        if (owner > 0)
                            return await FindCurseUpdateAsync(profile, owner, NumberId(match), original, key, token);
                    }
                }
            }
            throw new InvalidOperationException("Источник этого JAR не определён. Установите нужную версию через каталог.", error);
        }
    }

    /// <summary>
    /// Finds the catalog project that provides a mod id missing from a profile. The exact Modrinth
    /// dependency metadata of the requesting jar is preferred; a search by id is used as a fallback.
    /// </summary>
    internal async Task<CatalogDependency?> FindMissingDependencyAsync(GameProfile profile, string path, string game,
        string modId, string? key, CancellationToken token)
    {
        string wanted = CompactKey(modId);
        if (wanted.Length == 0 || profile.Loader == ModLoader.Vanilla)
            return null;
        string original = await ModInventory.HashAsync(path, token);
        if (ModInventory.ReadOrigin(game, original) is { CurseProject: > 0, Release: string release } origin && key is not null)
        {
            var curse = await FindCurseDependencyAsync(origin.CurseProject, release, wanted, key, token);
            if (curse is not null)
                return curse;
        }

        string hash = await ModInventory.HashAsync(path, token, sha1: true);
        try
        {
            using var old = await GetJsonAsync($"{Modrinth}/version_file/{hash}?algorithm=sha1", null, token);
            foreach (var dependency in Children(old.RootElement, "dependencies")
                         .Where(item => Text(item, "dependency_type") == "required"))
            {
                string project = OptionalText(dependency, "project_id") ?? "";
                if (!ValidModId(project))
                    continue;
                using var info = await GetJsonAsync($"{Modrinth}/project/{project}", null, token);
                if (CompactKey(Text(info.RootElement, "slug")) != wanted &&
                    CompactKey(Text(info.RootElement, "title")) != wanted)
                    continue;
                string version = OptionalText(dependency, "version_id") ?? "";
                return new CatalogDependency(PackProvider.Modrinth, project, ValidModId(version) ? version : null);
            }
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound) { }

        if (await LookupDependencyProjectAsync(modId, wanted, token) is { } lookup)
            return lookup;
        // Fabric API modules such as fabric-api-base are shipped inside the fabric-api project.
        if (modId.StartsWith("fabric-", StringComparison.OrdinalIgnoreCase) &&
            await LookupDependencyProjectAsync("fabric-api", CompactKey("fabric-api"), token) is { } fabric)
            return fabric;
        return await SearchDependencyAsync(profile, modId, wanted, key, token);
    }

    private async Task<CatalogDependency?> LookupDependencyProjectAsync(string modId, string wanted, CancellationToken token)
    {
        try
        {
            using var info = await GetJsonAsync($"{Modrinth}/project/{Uri.EscapeDataString(modId)}", null, token);
            if (CompactKey(Text(info.RootElement, "slug")) != wanted &&
                CompactKey(Text(info.RootElement, "title")) != wanted)
                return null;
            string project = Text(info.RootElement, "id");
            return ValidModId(project) ? new CatalogDependency(PackProvider.Modrinth, project, null) : null;
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private async Task<CatalogDependency?> FindCurseDependencyAsync(int project, string release, string wanted,
        string key, CancellationToken token)
    {
        try
        {
            using var old = await ForProvider(PackProvider.CurseForge, $"{CurseForge}/mods/{project}/files/{release}", key, token);
            var content = old.RootElement.GetProperty("data");
            foreach (var required in Children(content, "dependencies").Where(item => Number(item, "relationType") == 3))
            {
                int id = checked((int)Number(required, "modId"));
                if (id <= 0)
                    continue;
                using var info = await ForProvider(PackProvider.CurseForge, $"{CurseForge}/mods/{id}", key, token);
                var data = info.RootElement.GetProperty("data");
                if (CompactKey(Text(data, "slug")) == wanted || CompactKey(Text(data, "name")) == wanted)
                    return new CatalogDependency(PackProvider.CurseForge, id.ToString(CultureInfo.InvariantCulture), null);
            }
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or KeyNotFoundException) { }
        return null;
    }

    private async Task<CatalogDependency?> SearchDependencyAsync(GameProfile profile, string modId, string wanted,
        string? key, CancellationToken token)
    {
        foreach (string query in new[] { modId, wanted }.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var page = await SearchContentAsync(PackProvider.Modrinth, ProfileFileKind.Mods, profile, query, null, 0, token);
                var match = FindDependencyMatch(page.Projects, wanted);
                if (match is not null)
                    return new CatalogDependency(PackProvider.Modrinth, match.Id, null);
            }
            catch (HttpRequestException) { }
        }

        if (key is null)
            return null;
        foreach (string query in new[] { modId, wanted }.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var page = await SearchContentAsync(PackProvider.CurseForge, ProfileFileKind.Mods, profile, query, key, 0, token);
                var match = FindDependencyMatch(page.Projects, wanted);
                if (match is not null)
                    return new CatalogDependency(PackProvider.CurseForge, match.Id, null);
            }
            catch (HttpRequestException) { }
        }
        return null;
    }

    private static CatalogMod? FindDependencyMatch(CatalogMod[] projects, string wanted) =>
        projects.FirstOrDefault(item => CompactKey(item.Slug) == wanted || CompactKey(item.Title) == wanted);

    private static string CompactKey(string value) =>
        string.Concat(value.ToLowerInvariant().Where(char.IsAsciiLetterOrDigit));

    private async Task<ModUpdate?> FindCurseUpdateAsync(GameProfile profile, int owner, string release, string original, string key, CancellationToken token)
    {
        string project = owner.ToString(CultureInfo.InvariantCulture);
        if (!ValidId(release))
            throw new InvalidDataException("Некорректный идентификатор файла CurseForge.");
        using var old = await ForProvider(PackProvider.CurseForge, $"{CurseForge}/mods/{project}/files/{release}", key, token);
        JsonElement current = old.RootElement.GetProperty("data");
        string date = Text(current, "fileDate");
        using var available = await ForProvider(PackProvider.CurseForge,
            $"{CurseForge}/mods/{project}/files?gameVersion={Uri.EscapeDataString(profile.MinecraftVersion)}&pageSize=50" +
            CurseLoaderFilter(ProfileFileKind.Mods, profile), key, token);
        var choice = Children(available.RootElement, "data").Where(item => !Flag(item, "isServerPack") &&
                Text(item, "fileName").EndsWith(".jar", StringComparison.OrdinalIgnoreCase) && Number(item, "releaseType") == 1 &&
                string.CompareOrdinal(Text(item, "fileDate"), date) > 0)
            .OrderByDescending(item => Text(item, "fileDate"), StringComparer.Ordinal).FirstOrDefault();
        if (choice.ValueKind == JsonValueKind.Undefined)
            return null;
        int id = checked((int)Number(choice, "id"));
        var (_, file) = await ResolveCurseDependencyAsync(new(null, null, owner, id), key, token, choice);
        return new("CurseForge", Text(current, "displayName"), Text(choice, "displayName"), original,
            new CatalogModFile(file.Title, file) { Provider = PackProvider.CurseForge });
    }

    internal static async Task<uint> CurseFingerprintAsync(string path, CancellationToken token)
    {
        // CurseForge hashes the file bytes with ASCII whitespace removed and a MurmurHash2 seed of one.
        const uint mix = 0x5bd1e995;
        using var stream = File.OpenRead(path);
        var buffer = new byte[65536];
        uint length = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, token)) != 0)
            for (int i = 0; i < read; i++)
                if (!Whitespace(buffer[i]))
                    length++;
        stream.Position = 0;
        uint hash = length ^ 1;
        uint word = 0;
        int shift = 0;
        while ((read = await stream.ReadAsync(buffer, token)) != 0)
        {
            for (int i = 0; i < read; i++)
            {
                if (Whitespace(buffer[i]))
                    continue;
                word |= (uint)buffer[i] << shift;
                shift += 8;
                if (shift != 32)
                    continue;
                word = unchecked(word * mix);
                word ^= word >> 24;
                hash = unchecked(hash * mix) ^ unchecked(word * mix);
                word = 0;
                shift = 0;
            }
        }
        if (shift != 0)
            hash = unchecked((hash ^ word) * mix);
        hash ^= hash >> 13;
        hash = unchecked(hash * mix);
        return hash ^ (hash >> 15);

        static bool Whitespace(byte value) => value is 9 or 10 or 13 or 32;
    }
}
