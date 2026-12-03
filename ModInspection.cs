using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;

namespace Lunokub;

internal sealed record JarMod(string Id, string Version, string[] Required, string[] Provides, bool ServerOnly = false,
    string[]? MinecraftVersions = null);
internal sealed record JarMetadata(ModLoader Loader, JarMod[] Mods, JarMod[] Embedded, bool UnresolvedEmbedded = false);

internal static class ModInspection
{
    private const int ManifestLimit = 256 * 1024;
    private static readonly Regex TomlValue = new(
        """^\s*(modId|version|mandatory|type|side)\s*=\s*(?:"([^"]*)"|'([^']*)'|(true|false))\s*(?:#.*)?$""",
        RegexOptions.CultureInvariant);
    private static readonly HashSet<string> SystemIds = new(StringComparer.OrdinalIgnoreCase)
        { "minecraft", "java", "fabricloader", "quilt_loader", "forge", "neoforge", "fml" };

    internal static JarMetadata? Read(string path, ModLoader? prefer = null, bool includeEmbedded = true)
    {
        using var jar = ZipFile.OpenRead(path);
        int remaining = includeEmbedded ? 24 * 1024 * 1024 : 0;
        return ReadJar(jar, 0, ref remaining, prefer);
    }

    internal static string[] Check(ProfileFiles files, GameProfile profile, CancellationToken token)
        => CheckCore(files, profile, token, includeUncertain: true);

    internal static string[] CheckForLaunch(ProfileFiles files, GameProfile profile, CancellationToken token)
        => CheckCore(files, profile, token, includeUncertain: false);

    private static string[] CheckCore(ProfileFiles files, GameProfile profile, CancellationToken token, bool includeUncertain)
    {
        ModLoader loader = profile.Loader;
        var metadata = new List<(string Name, JarMetadata Jar)>();
        var warnings = new List<string>();
        foreach (var file in files.List(ProfileFileKind.Mods).Where(file => !file.Disabled))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (Read(file.Path, loader) is JarMetadata jar)
                    metadata.Add((file.Name, jar));
            }
            catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or JsonException)
            {
                warnings.Add(Format("Не удалось прочитать мод {0}.", file.Name));
            }
        }

        if (loader == ModLoader.Vanilla && metadata.Count > 0)
            warnings.Add(LauncherLanguage.Text("В профиле есть моды, но загрузчик модов не выбран."));
        var compatible = metadata.Where(item => Accepts(profile, item.Jar.Loader)).ToArray();
        foreach (var (name, jar) in metadata.Where(item => loader != ModLoader.Vanilla && !Accepts(profile, item.Jar.Loader)))
            warnings.Add(Format("{0}: требуется {1}, выбран {2}.", name, jar.Loader, loader));

        var topLevel = compatible.SelectMany(item => item.Jar.Mods.Where(mod => !mod.ServerOnly)
            .Select(mod => (item.Name, Mod: mod))).ToArray();
        foreach (var group in topLevel.GroupBy(item => item.Mod.Id, StringComparer.OrdinalIgnoreCase).Where(group => group.Count() > 1))
            warnings.Add(Format("Повторяется ID {0}: {1}.", group.Key, string.Join(", ", group.Select(item => item.Name))));
        foreach (var (name, mod) in topLevel)
            if (mod.MinecraftVersions is { Length: > 0 } versions && versions.All(IsExactVersion) &&
                !versions.Any(version => version.TrimStart('=') == profile.MinecraftVersion))
                warnings.Add(Format("{0}: требуется Minecraft {1}, выбран {2}.", name, string.Join(" / ", versions), profile.MinecraftVersion));

        var available = compatible.SelectMany(item => item.Jar.Mods.Concat(item.Jar.Embedded))
            .Where(mod => !mod.ServerOnly).SelectMany(mod => mod.Provides.Append(mod.Id))
            .Concat(SystemIds).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool incomplete = compatible.Any(item => item.Jar.UnresolvedEmbedded);
        if (!incomplete || includeUncertain)
            foreach (var (name, mod) in topLevel)
                foreach (string missing in mod.Required.Where(id => !available.Contains(id)))
                    warnings.Add(Format(incomplete ? "{0}: зависимость {1} не найдена в прочитанных файлах."
                        : "{0}: не установлена обязательная зависимость {1}.", name, missing));
        return warnings.Distinct().ToArray();
    }

    internal static bool Accepts(GameProfile profile, ModLoader metadata) => profile.Loader == metadata ||
        (metadata == ModLoader.Fabric && profile.Loader is ModLoader.Quilt or ModLoader.OptiFabric) ||
        (profile.Loader == ModLoader.NeoForge && profile.MinecraftVersion == "1.20.1" && metadata == ModLoader.Forge);

    private static string Format(string text, params object[] values) => string.Format(LauncherLanguage.Text(text), values);

    private static bool IsExactVersion(string value)
    {
        string version = value.TrimStart('=');
        return (value == version || value == "=" + version) &&
            version.Split('.') is { Length: >= 2 and <= 3 } segments &&
            segments.All(segment => segment.Length > 0 && segment.All(char.IsAsciiDigit));
    }

    private static JarMetadata? ReadJar(ZipArchive jar, int depth, ref int remaining, ModLoader? prefer)
    {
        var quilt = jar.GetEntry("quilt.mod.json");
        var fabric = jar.GetEntry("fabric.mod.json");
        var neo = jar.GetEntry("META-INF/neoforge.mods.toml");
        var toml = neo ?? jar.GetEntry("META-INF/mods.toml");
        if ((quilt is not null || fabric is not null) && (toml is null || prefer is not (ModLoader.NeoForge or ModLoader.Forge)))
        {
            bool quiltOnly = quilt is not null && (fabric is null || prefer == ModLoader.Quilt);
            using var input = OpenManifest(quiltOnly ? quilt! : fabric!);
            using var json = JsonDocument.Parse(input);
            JsonElement root = json.RootElement;
            JsonElement mod = quiltOnly && root.TryGetProperty("quilt_loader", out var loader) ? loader : root;
            string id = String(mod, "id");
            if (id.Length == 0)
                return null;
            string[] required = !mod.TryGetProperty("depends", out var depends) ? [] :
                depends.ValueKind == JsonValueKind.Object ? depends.EnumerateObject().Select(item => item.Name).ToArray() :
                depends.ValueKind == JsonValueKind.Array ? depends.EnumerateArray()
                    .Where(item => item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("optional", out var optional) ||
                        optional.ValueKind != JsonValueKind.True)
                    .Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() ?? "" : String(item, "id"))
                    .Where(value => value.Length > 0).ToArray() : [];
            string[] provides = Array(mod, "provides").Select(item => item.ValueKind == JsonValueKind.String
                ? item.GetString() ?? "" : String(item, "id")).Where(value => value.Length > 0).ToArray();
            string[] minecraft = depends.ValueKind == JsonValueKind.Object && depends.TryGetProperty("minecraft", out var value)
                ? value.ValueKind == JsonValueKind.String ? [value.GetString() ?? ""] :
                  value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().Select(v =>
                      v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "").ToArray() : []
                : [];
            var (embedded, unresolved) = ReadEmbedded(jar, Array(mod, "jars")
                .Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() ?? "" : String(item, "file")),
                depth, ref remaining, prefer);
            return new(quiltOnly ? ModLoader.Quilt : ModLoader.Fabric,
                [new(id, String(mod, "version"), required, provides, String(root, "environment") == "server", minecraft)],
                embedded, unresolved);
        }

        if (toml is null)
            return null;
        using var reader = new StreamReader(OpenManifest(toml));
        var rows = new List<(string Section, Dictionary<string, string> Fields)>();
        while (reader.ReadLine() is string line)
        {
            string trimmed = line.Trim();
            if (trimmed.StartsWith('['))
            {
                int closing = trimmed.IndexOf(']');
                string section = closing > 1 && trimmed.StartsWith("[[", StringComparison.Ordinal) ? trimmed[2..closing] : "";
                rows.Add((section, new(StringComparer.Ordinal)));
            }
            else if (rows.Count > 0 && TomlValue.Match(trimmed) is { Success: true } match)
                rows[^1].Fields[match.Groups[1].Value] = match.Groups.Cast<Group>().Skip(2).First(group => group.Success).Value;
        }
        bool isNeo = neo is not null || rows.Any(row => row.Section.StartsWith("dependencies.", StringComparison.Ordinal) &&
            row.Fields.GetValueOrDefault("modId") == "neoforge");
        var mods = rows.Where(row => row.Section == "mods" && row.Fields.ContainsKey("modId")).Select(row =>
        {
            string id = row.Fields["modId"];
            string[] required = rows.Where(item => item.Section == $"dependencies.{id}" &&
                    !string.Equals(item.Fields.GetValueOrDefault("side"), "SERVER", StringComparison.OrdinalIgnoreCase) &&
                    (item.Fields.GetValueOrDefault("type", isNeo ? "required" : "") == "required" ||
                        item.Fields.GetValueOrDefault("mandatory") == "true") &&
                    item.Fields.ContainsKey("modId"))
                .Select(item => item.Fields["modId"]).ToArray();
            return new JarMod(id, row.Fields.GetValueOrDefault("version", ""), required, []);
        }).ToArray();
        var (nestedMods, incomplete) = ReadForgeEmbedded(jar, depth, ref remaining, prefer);
        return new(isNeo ? ModLoader.NeoForge : ModLoader.Forge, mods, nestedMods, incomplete);
    }

    private static (JarMod[] Mods, bool Incomplete) ReadForgeEmbedded(ZipArchive jar, int depth, ref int remaining, ModLoader? prefer)
    {
        if (jar.GetEntry("META-INF/jarjar/metadata.json") is not ZipArchiveEntry manifest)
            return ([], false);
        using var stream = OpenManifest(manifest);
        using var json = JsonDocument.Parse(stream);
        return ReadEmbedded(jar, Array(json.RootElement, "jars").Select(item => String(item, "path")), depth, ref remaining, prefer);
    }

    private static (JarMod[] Mods, bool Incomplete) ReadEmbedded(ZipArchive jar, IEnumerable<string> names,
        int depth, ref int remaining, ModLoader? prefer)
    {
        var mods = new List<JarMod>();
        bool incomplete = false;
        foreach (string name in names)
        {
            if (depth >= 3 || jar.GetEntry(name) is not ZipArchiveEntry entry || entry.Length > remaining)
            {
                incomplete = true;
                continue;
            }
            remaining -= (int)entry.Length;
            using var buffer = new MemoryStream();
            using (var stream = entry.Open())
                stream.CopyTo(buffer);
            buffer.Position = 0;
            using var nested = new ZipArchive(buffer, ZipArchiveMode.Read);
            if (ReadJar(nested, depth + 1, ref remaining, prefer) is JarMetadata metadata)
            {
                mods.AddRange(metadata.Mods);
                mods.AddRange(metadata.Embedded);
                incomplete |= metadata.UnresolvedEmbedded;
            }
        }
        return (mods.ToArray(), incomplete);
    }

    private static Stream OpenManifest(ZipArchiveEntry entry) => entry.Length <= ManifestLimit
        ? entry.Open() : throw new InvalidDataException("Слишком большой манифест мода.");

    private static IEnumerable<JsonElement> Array(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray() : [];

    private static string String(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? "" : "";
}
