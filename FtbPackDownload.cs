using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Lunokub;

internal sealed partial class GameCatalog
{
    private sealed record FtbDownload(string RelativePath, PackFile File);
    internal int? RecommendedMemoryMiB { get; private set; }

    public async Task DownloadFtbPackAsync(CatalogPack pack, PackFile version, string destination,
        IProgress<int> progress, CancellationToken token)
    {
        if (pack.Provider != PackProvider.Ftb || !ValidId(pack.Id) || !ValidId(version.Id))
            throw new InvalidDataException("Некорректный идентификатор сборки FTB.");
        TransferProgress?.Begin("Читаем список файлов FTB…");
        using var manifest = await GetJsonAsync($"{FtbApi}/{pack.Id}/{version.Id}", null, token);
        var root = manifest.RootElement;
        if (Number(root, "id").ToString(CultureInfo.InvariantCulture) != version.Id ||
            Number(root, "parent").ToString(CultureInfo.InvariantCulture) != pack.Id ||
            !Children(root, "targets").Any(target => Text(target, "name") == "minecraft" && Text(target, "version") == version.Minecraft) ||
            (version.LoaderVersion is string revision && !Children(root, "targets").Any(target =>
                Text(target, "type") == "modloader" && Text(target, "version") == revision &&
                ParseLoader([Text(target, "name")]) == version.Loader)))
            throw new InvalidDataException("Манифест FTB не совпал с выбранной сборкой.");

        RecommendedMemoryMiB = root.TryGetProperty("specs", out var specs) && specs.ValueKind == JsonValueKind.Object &&
            specs.TryGetProperty("recommended", out var memory) && memory.ValueKind == JsonValueKind.Number &&
            memory.TryGetInt32(out int mib) && mib is >= 512 and <= 131072 ? mib : null;
        var downloads = ReadFtbDownloads(root);
        TransferProgress?.Begin("Скачиваем моды и файлы FTB…", download: true, size: downloads.Sum(entry => entry.File.Size));
        int completed = 0;
        int reported = 0;
        progress.Report(0);
        await Parallel.ForEachAsync(downloads,
            new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = 8 },
            async (file, cancellation) =>
            {
                string path = SafePackPath(destination, file.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await DownloadPackFileAsync(PackProvider.Ftb, file.File, path, IgnoreProgress.Instance, cancellation);
                int percent = Interlocked.Increment(ref completed) * 100 / downloads.Count;
                int previous = Volatile.Read(ref reported);
                if (percent > previous && Interlocked.CompareExchange(ref reported, percent, previous) == previous)
                    progress.Report(percent);
            });
        progress.Report(100);
        TransferProgress?.Begin("Сохраняем профиль…");
    }

    private static List<FtbDownload> ReadFtbDownloads(JsonElement manifest)
    {
        var downloads = new List<FtbDownload>();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var file in Children(manifest, "files"))
        {
            if (Flag(file, "serveronly") || Flag(file, "optional"))
                continue;

            string[] directory = Text(file, "path").Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (directory.FirstOrDefault() == ".")
                directory = directory[1..];
            string name = Text(file, "name");
            if (!ValidSegment(name) || directory.Any(segment => !ValidSegment(segment)))
                throw new InvalidDataException("В манифесте FTB указан недопустимый путь.");
            string path = string.Join('/', directory.Append(name));
            if (!paths.Add(path))
                throw new InvalidDataException("В манифесте FTB несколько файлов с одним путём.");
            if (!file.TryGetProperty("size", out var sizeField) || sizeField.ValueKind != JsonValueKind.Number ||
                !sizeField.TryGetInt64(out long size) || size is < 0 or > 536_870_912)
                throw new InvalidDataException("В манифесте FTB указан некорректный размер файла.");
            total += size;
            if (total > 5L * 1024 * 1024 * 1024 || downloads.Count >= 30_000)
                throw new InvalidDataException("Размер сборки FTB превышает лимит загрузки.");

            string address = PackArchive.CheckedUrl(PackProvider.Ftb, Text(file, "url")).AbsoluteUri;
            string? sha256 = NestedText(file, "hashes", "sha256");
            string algorithm = string.IsNullOrEmpty(sha256) ? "SHA1" : "SHA256";
            string hash = string.IsNullOrEmpty(sha256) ? Text(file, "sha1") : sha256;
            if (hash.Length != (algorithm == "SHA256" ? 64 : 40) || !hash.All(char.IsAsciiHexDigit))
                throw new InvalidDataException("В манифесте FTB отсутствует проверяемая контрольная сумма.");

            downloads.Add(new FtbDownload(path, new PackFile("", name, "", ModLoader.Vanilla, address, size, hash, algorithm)));
        }
        if (downloads.Count == 0)
            throw new InvalidDataException("В манифесте FTB нет файлов для клиента.");
        return downloads;
    }

    private static bool ValidId(string value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int id) && id > 0;

    private static bool ValidSegment(string value)
    {
        if (value.Length == 0 || value.EndsWith('.') || value.EndsWith(' ') ||
            value.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || value.Equals(".lunokub", StringComparison.OrdinalIgnoreCase))
            return false;
        string stem = value.Split('.', 2)[0].ToUpperInvariant();
        return stem is not ("CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") &&
            !(stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
                (char.IsAsciiDigit(stem[3]) || "¹²³".Contains(stem[3])));
    }

    private static bool Flag(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private sealed class IgnoreProgress : IProgress<int>
    {
        public static readonly IgnoreProgress Instance = new();
        public void Report(int value) { }
    }
}
