using System;
using System.Collections.Generic;
using System.Globalization;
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
internal sealed record MissingDependency(string Id, string RequiredBy, string Path);
internal sealed record DuplicateMod(string Id, string[] Files);
internal sealed record ModCheckResult(string[] Warnings, MissingDependency[] Missing, DuplicateMod[] Duplicates);

internal static class ModInspection
{
    private const int ManifestLimit = 256 * 1024;
    private static readonly Regex TomlValue = new(
        """^\s*(modId|version|mandatory|type|side)\s*=\s*(?:"([^"]*)"|'([^']*)'|(true|false))\s*(?:#.*)?$""",
        RegexOptions.CultureInvariant);
    private static readonly Regex VersionCut = new(@"-(?=\d)", RegexOptions.CultureInvariant);
    private static readonly HashSet<string> SystemIds = new(StringComparer.OrdinalIgnoreCase)
        { "minecraft", "java", "fabricloader", "quilt_loader", "forge", "neoforge", "fml" };

    internal static JarMetadata? Read(string path, ModLoader? prefer = null, bool includeEmbedded = true)
    {
        using var jar = ZipFile.OpenRead(path);
        int remaining = includeEmbedded ? 24 * 1024 * 1024 : 0;
        return ReadJar(jar, 0, ref remaining, prefer);
    }

    internal static ModCheckResult Analyze(ProfileFiles files, GameProfile profile, CancellationToken token)
        => CheckCore(files, profile, token, includeUncertain: true);

    internal static string[] Check(ProfileFiles files, GameProfile profile, CancellationToken token)
        => CheckCore(files, profile, token, includeUncertain: true).Warnings;

    internal static string[] CheckForLaunch(ProfileFiles files, GameProfile profile, CancellationToken token)
        => CheckCore(files, profile, token, includeUncertain: false).Warnings;

    private static ModCheckResult CheckCore(ProfileFiles files, GameProfile profile, CancellationToken token, bool includeUncertain)
    {
        ModLoader loader = profile.Loader;
        var metadata = new List<(ProfileFileEntry File, JarMetadata Jar)>();
        var warnings = new List<string>();
        var missing = new List<MissingDependency>();
        foreach (var file in files.List(ProfileFileKind.Mods).Where(file => !file.Disabled))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (Read(file.Path, loader) is JarMetadata jar)
                    metadata.Add((file, jar));
            }
            catch (JsonException)
            {
                warnings.Add(Format("Не удалось прочитать метаданные мода {0}.", file.Name));
            }
            catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                warnings.Add(Format("Не удалось прочитать мод {0}.", file.Name));
            }
        }

        if (loader == ModLoader.Vanilla && metadata.Count > 0)
            warnings.Add(LauncherLanguage.Text("В профиле есть моды, но загрузчик модов не выбран."));
        var compatible = metadata.Where(item => Accepts(profile, item.Jar.Loader)).ToArray();
        foreach (var (file, jar) in metadata.Where(item => loader != ModLoader.Vanilla && !Accepts(profile, item.Jar.Loader)))
            warnings.Add(Format("{0}: требуется {1}, выбран {2}.", file.Name, jar.Loader, loader));

        var topLevel = compatible.SelectMany(item => item.Jar.Mods.Where(mod => !mod.ServerOnly)
            .Select(mod => (item.File, Mod: mod))).ToArray();
        var duplicates = topLevel.GroupBy(item => item.Mod.Id, StringComparer.OrdinalIgnoreCase).Where(group => group.Count() > 1)
            .Select(group => new DuplicateMod(group.Key, group.Select(item => item.File.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()))
            .ToArray();
        foreach (var duplicate in duplicates)
            warnings.Add(Format("Повторяется ID {0}: {1}.", duplicate.Id, string.Join(", ", duplicate.Files)));
        foreach (var (file, mod) in topLevel)
            if (mod.MinecraftVersions is { Length: > 0 } versions && versions.All(IsExactVersion) &&
                !versions.Any(version => version.TrimStart('=') == profile.MinecraftVersion))
                warnings.Add(Format("{0}: требуется Minecraft {1}, выбран {2}.", file.Name, string.Join(" / ", versions), profile.MinecraftVersion));

        var available = compatible.SelectMany(item => item.Jar.Mods.Concat(item.Jar.Embedded))
            .Where(mod => !mod.ServerOnly).SelectMany(mod => mod.Provides.Append(mod.Id))
            .Concat(SystemIds).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool incomplete = compatible.Any(item => item.Jar.UnresolvedEmbedded);
        if (!incomplete || includeUncertain)
            foreach (var (file, mod) in topLevel)
                foreach (string dependency in mod.Required.Where(id => !available.Contains(id)))
                {
                    missing.Add(new MissingDependency(dependency, file.Name, file.Path));
                    warnings.Add(Format(incomplete ? "{0}: зависимость {1} не найдена в прочитанных файлах."
                        : "{0}: не установлена обязательная зависимость {1}.", file.Name, dependency));
                }
        return new ModCheckResult(warnings.Distinct().ToArray(),
            missing.DistinctBy(item => item.Id, StringComparer.OrdinalIgnoreCase).ToArray(), duplicates);
    }

    internal static bool Accepts(GameProfile profile, ModLoader metadata) => profile.Loader == metadata ||
        (metadata == ModLoader.Fabric && profile.Loader is ModLoader.Quilt or ModLoader.OptiFabric) ||
        (profile.Loader == ModLoader.NeoForge && profile.MinecraftVersion == "1.20.1" && metadata == ModLoader.Forge);

    private static string Format(string text, params object[] values) => string.Format(LauncherLanguage.Text(text), values);

    internal static string NormalizeModKey(string value)
    {
        string key = value.Trim();
        if (key.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase))
            key = key[..^".disabled".Length];
        if (key.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
            key = key[..^".jar".Length];
        key = key.ToLowerInvariant();
        if (VersionCut.Match(key) is { Success: true, Index: > 0 } match)
            key = key[..match.Index];
        var normalized = new System.Text.StringBuilder(key.Length);
        foreach (char character in key)
            normalized.Append(char.IsAsciiLetterOrDigit(character) ? character : '-');
        return normalized.ToString().Trim('-');
    }

    /// <summary>
    /// Compares mod, loader and Minecraft versions. Numeric parts are compared first;
    /// build metadata after «+» is ignored. Classic pre-release markers (alpha, beta, rc,
    /// pre, snapshot…) sort before the stable release, while packaging suffixes such as
    /// «-mc26.3», «-forge-47.2.0» or «-all» stay neutral or compare by their build numbers.
    /// </summary>
    internal static int CompareVersions(string left, string right)
    {
        ParsedVersion first = ParseVersion(left);
        ParsedVersion second = ParseVersion(right);
        if (first.Core.Length == 0 || second.Core.Length == 0)
            return string.Compare(left, right, StringComparison.OrdinalIgnoreCase);
        int core = CompareNumbers(first.Core, second.Core);
        if (core != 0)
            return core;
        if (first.PreRank is int leftRank && second.PreRank is int rightRank)
        {
            int rank = leftRank.CompareTo(rightRank);
            if (rank != 0)
                return rank;
            int pre = CompareNumbers(first.PreNumbers, second.PreNumbers);
            if (pre != 0)
                return pre;
            return 0;
        }
        if (first.PreRank is not null)
            return -1;
        if (second.PreRank is not null)
            return 1;
        return CompareNumbers(first.SuffixNumbers, second.SuffixNumbers);
    }

    private sealed record ParsedVersion(long[] Core, int? PreRank, long[] PreNumbers, long[] SuffixNumbers);

    private static readonly Regex MinecraftPrefix = new(
        @"^(?:mc|minecraft)[._-]?\d+(?:[._]\d+)*[._-](?=\d)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex LoaderSuffix = new(
        @"[._-](?:fabric|forge|neoforge|quilt|paper|spigot|bukkit|architectury)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly (string Key, int Rank)[] PreReleaseKeys =
    [
        ("alpha", 0), ("dev", 0), ("nightly", 0), ("snapshot", 1), ("canary", 1), ("ea", 1),
        ("beta", 2), ("milestone", 2), ("pre", 3), ("preview", 3), ("rc", 4)
    ];

    private static ParsedVersion ParseVersion(string value)
    {
        string text = value.Trim();
        int plus = text.IndexOf('+');
        if (plus >= 0)
            text = text[..plus];
        text = text.TrimStart('=').Trim();
        if (text.Length > 1 && text[0] is 'v' or 'V' && char.IsAsciiDigit(text[1]))
            text = text[1..];
        // Formats such as «mc26.3-0.26.4-fabric» describe the same file as «0.26.4».
        // Only the explicit Minecraft prefix and a trailing loader name are removed;
        // anything else stays as is and is compared numerically.
        string stripped = MinecraftPrefix.Replace(text, "");
        if (stripped.Any(char.IsAsciiDigit))
            text = stripped;
        stripped = LoaderSuffix.Replace(text, "");
        if (stripped.Any(char.IsAsciiDigit))
            text = stripped;
        int dash = text.IndexOf('-');
        string coreText = dash >= 0 ? text[..dash] : text;
        string suffix = dash >= 0 ? text[(dash + 1)..] : "";
        long[] core = Numbers(coreText);
        if (suffix.Length == 0)
            return new(core, null, [], []);
        string[] tokens = Regex.Split(suffix, @"[^A-Za-z0-9]+").Where(token => token.Length > 0).ToArray();
        for (int i = 0; i < tokens.Length; i++)
        {
            string token = tokens[i].ToLowerInvariant();
            foreach (var (key, rank) in PreReleaseKeys)
            {
                if (token != key && !(token.StartsWith(key, StringComparison.Ordinal) &&
                    token[key.Length..].All(char.IsAsciiDigit)))
                    continue;
                var numbers = new List<long>();
                numbers.AddRange(Numbers(token[key.Length..]));
                for (int next = i + 1; next < tokens.Length && tokens[next].All(char.IsAsciiDigit); next++)
                    numbers.AddRange(Numbers(tokens[next]));
                return new(core, rank, numbers.ToArray(), []);
            }
        }
        return new(core, null, [], Numbers(suffix));
    }

    private static long[] Numbers(string value)
    {
        var numbers = new List<long>();
        foreach (Match match in Regex.Matches(value, @"\d+"))
            if (long.TryParse(match.Value, NumberStyles.None, CultureInfo.InvariantCulture, out long number))
                numbers.Add(number);
        return numbers.ToArray();
    }

    private static int CompareNumbers(long[] first, long[] second)
    {
        for (int i = 0; i < Math.Max(first.Length, second.Length); i++)
        {
            long a = i < first.Length ? first[i] : 0;
            long b = i < second.Length ? second[i] : 0;
            if (a != b)
                return a.CompareTo(b);
        }
        return 0;
    }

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
            using var json = ReadJsonManifest(quiltOnly ? quilt! : fabric!);
            JsonElement root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new JsonException("Mod metadata must be a JSON object.");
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
        {
            // NeoForge/Forge «all» jars (e.g. Kotlin for Forge) may contain only
            // META-INF/jarjar metadata, with the real mod metadata inside the nested jars.
            var (jarjarMods, jarjarIncomplete) = ReadForgeEmbedded(jar, depth, ref remaining, prefer);
            return jarjarMods.Length == 0 && !jarjarIncomplete
                ? null
                : new(prefer is ModLoader.NeoForge or ModLoader.Forge ? prefer.Value : ModLoader.Forge,
                    [], jarjarMods, jarjarIncomplete);
        }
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

    private static JsonDocument ReadJsonManifest(ZipArchiveEntry entry)
    {
        using var input = OpenManifest(entry);
        var buffer = new byte[(int)entry.Length];
        input.ReadExactly(buffer);
        ReadOnlyMemory<byte> json = buffer;
        if (json.Span.StartsWith("\uFEFF"u8))
            json = json[3..];
        try
        {
            return JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            // Fabric accepts literal line breaks in quoted strings. Escape them in memory only.
            using var normalized = new MemoryStream();
            bool inString = false;
            bool escaped = false;
            foreach (byte value in json.Span)
            {
                if (inString && !escaped && value is (byte)'\n' or (byte)'\r' or (byte)'\t')
                {
                    normalized.WriteByte((byte)'\\');
                    normalized.WriteByte(value switch { (byte)'\n' => (byte)'n', (byte)'\r' => (byte)'r', _ => (byte)'t' });
                    continue;
                }
                normalized.WriteByte(value);
                if (escaped)
                    escaped = false;
                else if (inString && value == (byte)'\\')
                    escaped = true;
                else if (value == (byte)'"')
                    inString = !inString;
            }
            if (normalized.Length == json.Length)
                throw;
            return JsonDocument.Parse(normalized.ToArray());
        }
    }

    private static IEnumerable<JsonElement> Array(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray() : [];

    private static string String(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? "" : "";
}
