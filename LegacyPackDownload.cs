using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Lunokub;

internal sealed partial class GameCatalog
{
    public async Task DownloadLegacyPackAsync(PackFile version, string destination, IProgress<int> progress, CancellationToken token)
    {
        const long archiveLimit = 2L * 1024 * 1024 * 1024;
        var uri = PackArchive.CheckedUrl(PackProvider.FtbLegacy, version.DownloadUrl);
        string temporary = Path.Combine(destination, ".legacy-" + Guid.NewGuid().ToString("N") + ".zip");
        try
        {
            long downloaded = 0;
            using (var response = await PackArchive.OpenDownloadAsync(http, PackProvider.FtbLegacy, uri, token))
            {
                long? length = response.Content.Headers.ContentLength;
                if (length is <= 0 or > archiveLimit)
                    throw new InvalidDataException("Архив FTB Legacy пуст или больше 2 ГиБ.");
                TransferProgress?.Begin("Скачиваем архив FTB Legacy…", download: true, size: length);
                await using var input = await response.Content.ReadAsStreamAsync(token);
                await using var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true);
                byte[] buffer = new byte[65536];
                int lastPercent = -1;
                int read;
                while ((read = await input.ReadAsync(buffer, token)) != 0)
                {
                    downloaded += read;
                    if (downloaded > archiveLimit)
                        throw new InvalidDataException("Архив FTB Legacy больше 2 ГиБ.");
                    await output.WriteAsync(buffer.AsMemory(0, read), token);
                    TransferProgress?.AddBytes(read, fromNetwork: true);
                    if (length is long expected)
                    {
                        int percent = (int)Math.Min(90, downloaded * 90 / expected);
                        if (percent > lastPercent)
                        {
                            lastPercent = percent;
                            progress.Report(percent);
                        }
                    }
                }
                if (length is long size && size != downloaded)
                    throw new InvalidDataException("Архив FTB Legacy скачался не полностью.");
            }

            TransferProgress?.Begin("Распаковываем сборку FTB Legacy…");
            await ExtractLegacyGameAsync(temporary, destination, token);
            progress.Report(100);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static async Task ExtractLegacyGameAsync(string archive, string destination, CancellationToken token)
    {
        using var zip = ZipFile.OpenRead(archive);
        if (zip.Entries.Count > 30_000)
            throw new InvalidDataException("В архиве FTB Legacy слишком много файлов.");
        long total = 0;
        int copied = 0;
        var buffer = new byte[65536];
        foreach (ZipArchiveEntry entry in zip.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (entry.Name.Length == 0 || (entry.ExternalAttributes >> 16 & 0xF000) == 0xA000)
                continue;
            string[] parts = entry.FullName.Replace('\\', '/').Split('/');
            if (parts[0] is "minecraft" or ".minecraft")
                parts = parts[1..];
            if (parts.Length == 0 || parts.Any(part => !ValidSegment(part)))
                throw new InvalidDataException("Архив FTB Legacy содержит недопустимый путь.");
            if (parts.Length == 1 ? !FtbLocalImport.GameFiles.Contains(parts[0], StringComparer.OrdinalIgnoreCase)
                : !FtbLocalImport.GameFolders.Contains(parts[0], StringComparer.OrdinalIgnoreCase))
                continue;
            if (entry.Length is < 0 or > 536_870_912 || (total += entry.Length) > 5L * 1024 * 1024 * 1024)
                throw new InvalidDataException("Размер распакованных файлов FTB Legacy превышает лимит.");

            string target = VanillaInstaller.ResolveCachePath(destination, string.Join('/', parts));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await using var input = entry.Open();
            await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true);
            long written = 0;
            int read;
            while ((read = await input.ReadAsync(buffer, token)) != 0)
            {
                written += read;
                if (written > entry.Length)
                    throw new InvalidDataException("Размер файла FTB Legacy не совпал с описанием архива.");
                await output.WriteAsync(buffer.AsMemory(0, read), token);
            }
            if (written != entry.Length)
                throw new InvalidDataException("Архив FTB Legacy содержит повреждённый файл.");
            copied++;
        }
        if (copied == 0)
            throw new InvalidDataException("В архиве FTB Legacy не найдены папки игры.");
    }
}
