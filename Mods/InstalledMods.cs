using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Lunokub;

/// <summary>
/// Snapshot of the enabled mods inside a profile: normalized keys (jar names, mod ids, provides),
/// their versions and the files that provide them. Used to skip already installed dependencies,
/// detect catalog projects that are already present and replace older files during an update.
/// </summary>
internal sealed class InstalledMods
{
    internal sealed record Entry(ProfileFileEntry File, string[] ModIds, string[] Provides, string Version,
        string[] EmbeddedIds);

    internal static InstalledMods Empty { get; } = new([]);

    private readonly Dictionary<string, List<Entry>> index = new(StringComparer.OrdinalIgnoreCase);
    private readonly Entry[] entries;

    private InstalledMods(Entry[] entries)
    {
        this.entries = entries;
        foreach (var entry in entries)
            foreach (string key in Keys(entry))
                if (key.Length > 0)
                {
                    if (!index.TryGetValue(key, out var list))
                        index[key] = list = [];
                    list.Add(entry);
                }
    }

    internal static InstalledMods From(ProfileFiles files, ModLoader loader, bool includeEmbedded = false)
    {
        var list = new List<Entry>();
        foreach (var file in files.List(ProfileFileKind.Mods))
        {
            if (file.Disabled)
                continue;
            try
            {
                var metadata = ModInspection.Read(file.Path, loader, includeEmbedded);
                var mods = metadata?.Mods.Where(mod => !mod.ServerOnly).ToArray() ?? [];
                var embedded = metadata?.Embedded.Where(mod => !mod.ServerOnly).ToArray() ?? [];
                string[] ids = mods.Select(mod => mod.Id).Where(id => id.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                string[] embeddedIds = embedded.Select(mod => mod.Id).Where(id => id.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                string[] provides = mods.Concat(embedded).SelectMany(mod => mod.Provides)
                    .Where(id => id.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                string version = mods.Select(mod => mod.Version)
                    .FirstOrDefault(value => value.Length > 0 && !value.StartsWith('$')) ?? "";
                list.Add(new Entry(file, ids, provides, version, embeddedIds));
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
            {
                list.Add(new Entry(file, [], [], "", []));
            }
        }
        return list.Count == 0 ? Empty : new InstalledMods(list.ToArray());
    }

    private static IEnumerable<string> Keys(Entry entry)
    {
        yield return ModInspection.NormalizeModKey(entry.File.Name);
        foreach (string id in entry.ModIds)
            yield return ModInspection.NormalizeModKey(id);
        foreach (string id in entry.EmbeddedIds)
            yield return ModInspection.NormalizeModKey(id);
        foreach (string id in entry.Provides)
            yield return ModInspection.NormalizeModKey(id);
    }

    internal bool IsEmpty => entries.Length == 0;

    internal int Count => entries.Length;

    internal bool Contains(string value)
    {
        string key = ModInspection.NormalizeModKey(value);
        return key.Length > 0 && index.ContainsKey(key);
    }

    internal string? VersionFor(string value)
    {
        string key = ModInspection.NormalizeModKey(value);
        if (key.Length == 0 || !index.TryGetValue(key, out var list))
            return null;
        return Newest(list.Select(entry => entry.Version));
    }

    internal bool TryGetVersion(string value, out string version)
    {
        version = VersionFor(value) ?? "";
        return version.Length > 0;
    }

    internal string? ProjectVersion(params string[] values)
    {
        string? best = null;
        foreach (string value in values)
        {
            string? version = VersionFor(value);
            if (version is not null && (best is null || ModInspection.CompareVersions(version, best) > 0))
                best = version;
        }
        return best;
    }

    internal bool HasProject(params string[] values) => values.Any(value => Contains(value));

    /// <summary>
    /// Files that provide the same mods as a freshly downloaded jar and therefore should be
    /// replaced by it. A file that also provides ids missing from the new jar is kept.
    /// </summary>
    internal ProfileFileEntry[] ReplaceableFiles(IReadOnlyCollection<string> modIds, string fileName)
    {
        var ids = modIds.Select(ModInspection.NormalizeModKey)
            .Where(id => id.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (ids.Count == 0)
            return [];
        string fileKey = ModInspection.NormalizeModKey(fileName);
        var result = new List<ProfileFileEntry>();
        foreach (var entry in entries)
        {
            bool keyMatch = fileKey.Length > 0 &&
                string.Equals(ModInspection.NormalizeModKey(entry.File.Name), fileKey, StringComparison.OrdinalIgnoreCase);
            bool idMatch = entry.ModIds.Any(id => ids.Contains(ModInspection.NormalizeModKey(id)));
            if (!keyMatch && !idMatch)
                continue;
            if (entry.ModIds.Length > 0 && !entry.ModIds.All(id => ids.Contains(ModInspection.NormalizeModKey(id))))
                continue;
            result.Add(entry.File);
        }
        return result.ToArray();
    }

    private static string? Newest(IEnumerable<string> values)
    {
        string? best = null;
        foreach (string value in values)
            if (value.Length > 0 && (best is null || ModInspection.CompareVersions(value, best) > 0))
                best = value;
        return best;
    }
}
