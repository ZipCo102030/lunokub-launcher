using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Lunokub;

internal sealed record PackGame(PackProvider Provider, string Name, string Minecraft, ModLoader Loader, string Release,
    string? LoaderVersion = null);

internal static class PackArchive
{
    private const long MaximumArchiveSize = 2L * 1024 * 1024 * 1024;
    private static readonly HashSet<string> CurseHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "edge.forgecdn.net", "media.forgecdn.net", "mediafilez.forgecdn.net"
    };

    public static PackGame Read(string path)
    {
        using ZipArchive source = ZipFile.OpenRead(path);
        ZipArchiveEntry entry = source.GetEntry("modrinth.index.json")
            ?? source.GetEntry("manifest.json")
            ?? throw new InvalidDataException("В архиве нет манифеста Modrinth или CurseForge.");
        if (entry.Length is <= 0 or > 4 * 1024 * 1024)
            throw new InvalidDataException("В архиве некорректный манифест.");

        using Stream stream = entry.Open();
        using var document = JsonDocument.Parse(stream);
        JsonElement manifest = document.RootElement;
        if (entry.FullName == "modrinth.index.json")
        {
            if (manifest.GetProperty("game").GetString() != "minecraft")
                throw new InvalidDataException("Архив не относится к Minecraft.");
            var dependencies = manifest.GetProperty("dependencies");
            string version = dependencies.GetProperty("minecraft").GetString() ?? "";
            var loaders = dependencies.EnumerateObject().Select(dependency => dependency.Name == "fabric-loader" ? "Fabric" :
                dependency.Name == "quilt-loader" ? "Quilt" : dependency.Name);
            ModLoader loader = GameCatalog.ParseLoader(loaders);
            string key = loader is ModLoader.Fabric or ModLoader.Quilt ? $"{loader.ToString().ToLowerInvariant()}-loader"
                : loader.ToString().ToLowerInvariant();
            return Verify(new PackGame(PackProvider.Modrinth, manifest.GetProperty("name").GetString() ?? "",
                version, loader, manifest.GetProperty("versionId").GetString() ?? "",
                dependencies.TryGetProperty(key, out var revision) ? revision.GetString() : null));
        }

        if (manifest.GetProperty("manifestType").GetString() != "minecraftModpack")
            throw new InvalidDataException("В архиве не найдена сборка Minecraft CurseForge.");
        JsonElement minecraft = manifest.GetProperty("minecraft");
        var mods = minecraft.GetProperty("modLoaders").EnumerateArray().ToArray();
        var loaderNames = mods.Where(loader => loader.TryGetProperty("primary", out var primary) && primary.GetBoolean())
            .Select(loader => loader.GetProperty("id").GetString() ?? "").ToArray();
        if (loaderNames.Length == 0)
            loaderNames = mods.Select(loader => loader.GetProperty("id").GetString() ?? "").ToArray();
        ModLoader curseLoader = GameCatalog.ParseLoader(loaderNames);
        string prefix = curseLoader + "-";
        string? selected = loaderNames.FirstOrDefault(name => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        return Verify(new PackGame(PackProvider.CurseForge, manifest.GetProperty("name").GetString() ?? "",
            minecraft.GetProperty("version").GetString() ?? "", curseLoader,
            manifest.GetProperty("version").GetString() ?? "", selected?[prefix.Length..]));
    }

    private static PackGame Verify(PackGame result)
    {
        if (!GameProfile.IsValidVersion(result.Minecraft) ||
            (result.LoaderVersion is not null && !GameProfile.IsValidVersion(result.LoaderVersion)))
            throw new InvalidDataException("В архиве указана некорректная версия Minecraft.");
        return result;
    }

    public static async Task CopyAsync(string source, string destination, CancellationToken token)
    {
        await using var input = File.OpenRead(source);
        if (input.Length is <= 0 or > MaximumArchiveSize)
            throw new InvalidDataException("Размер архива должен быть не больше 2 ГиБ.");
        await using var output = File.Create(destination);
        await input.CopyToAsync(output, token);
    }

    public static async Task DownloadAsync(HttpClient http, PackProvider provider, PackFile file, string destination,
        IProgress<int> progress, CancellationToken cancellation) =>
        await DownloadCoreAsync(http, provider, file, destination, progress, cancellation, resume: false);

    private static HashAlgorithmName FileAlgorithm(PackFile file)
    {
        var hashLength = file.Algorithm switch { "SHA512" => 128, "SHA256" => 64, "SHA1" => 40, "MD5" => 32, _ => 0 };
        if (hashLength == 0 || file.Hash is null || file.Hash.Length != hashLength || !file.Hash.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("У файла нет подходящей контрольной суммы.");
        return new HashAlgorithmName(file.Algorithm);
    }

    internal static async Task DownloadWithCacheAsync(HttpClient http, PackProvider provider, PackFile file, string destination,
        string? cache, IProgress<int> progress, CancellationToken token, PackInstallProgress? transfer = null)
    {
        using var tracked = transfer?.TrackFile(file.Title);
        if (cache is null)
        {
            await DownloadFreshAsync();
            return;
        }
        var algorithm = FileAlgorithm(file);
        string saved = CacheFilePath(cache, file);
        Directory.CreateDirectory(Path.GetDirectoryName(saved)!);
        using var access = await LockDownloadAsync(saved, token);
        if (!await MatchesFileAsync(saved, file, algorithm, token))
        {
            string partial = saved + ".part";
            try
            {
                if (!await MatchesFileAsync(partial, file, algorithm, token))
                    await DownloadFileAsync(partial);
                else
                    transfer?.AddBytes(file.Size, fromNetwork: false);
                File.Move(partial, saved, overwrite: true);
            }
            catch (InvalidDataException)
            {
                File.Delete(partial);
                throw;
            }
        }
        else
            transfer?.AddBytes(file.Size, fromNetwork: false);
        if (file.Size == 0)
        {
            using var empty = new FileStream(destination, FileMode.CreateNew);
        }
        else
            await CopyAsync(saved, destination, token);
        progress.Report(100);

        async Task DownloadFreshAsync()
        {
            try
            {
                await DownloadCoreAsync(http, provider, file, destination, progress, token, resume: false,
                    transfer is null ? null : transfer.AddBytes);
            }
            catch (Exception error) when (!token.IsCancellationRequested && DownloadFailures.IsTransferError(error))
            {
                throw new PackFileDownloadException(file.Title, error);
            }
        }

        async Task DownloadFileAsync(string destinationPath)
        {
            try
            {
                await DownloadFailures.RetryAsync(async () =>
                {
                    long counted = 0;
                    try
                    {
                        await DownloadCoreAsync(http, provider, file, destinationPath, progress, token, resume: true, Report);
                        return true;
                    }
                    catch
                    {
                        transfer?.AddBytes(-counted, fromNetwork: false);
                        throw;
                    }
                    void Report(long bytes, bool network)
                    {
                        counted += bytes;
                        transfer?.AddBytes(bytes, fromNetwork: network);
                    }
                }, token);
            }
            catch (Exception error) when (!token.IsCancellationRequested && DownloadFailures.IsTransferError(error))
            {
                throw new PackFileDownloadException(file.Title, error);
            }
        }
    }

    internal static async Task SupplyManualFileAsync(string cache, PackFile file, string path, CancellationToken token)
    {
        if (!await MatchesFileAsync(path, file, token))
            throw new InvalidDataException("Выбранный файл не совпал с версией мода, требуемой сборкой.");
        string saved = CacheFilePath(cache, file);
        Directory.CreateDirectory(Path.GetDirectoryName(saved)!);
        using var access = await LockDownloadAsync(saved, token);
        string temporary = saved + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await CopyAsync(path, temporary, token);
            if (!await MatchesFileAsync(temporary, file, token))
                throw new InvalidDataException("Выбранный файл изменился во время копирования.");
            File.Move(temporary, saved, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    internal static string CacheFilePath(string cache, PackFile file) =>
        Path.Combine(cache, FileAlgorithm(file).Name!, $"{file.Hash!.ToLowerInvariant()}-{file.Size}");

    private static async Task<FileStream> LockDownloadAsync(string path, CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException error) when ((error.HResult & 0xFFFF) == 32 && attempt < 3600)
            {
                await Task.Delay(150, token);
            }
        }
    }

    internal static async Task<bool> MatchesFileAsync(string path, PackFile file, CancellationToken token) =>
        await MatchesFileAsync(path, file, FileAlgorithm(file), token);

    private static async Task<bool> MatchesFileAsync(string path, PackFile file, HashAlgorithmName algorithm, CancellationToken token)
    {
        if (!File.Exists(path) || new FileInfo(path).Length != file.Size)
            return false;
        using var hash = IncrementalHash.CreateHash(algorithm);
        await using var input = File.OpenRead(path);
        await HashExistingAsync(input, hash, new byte[65536], token);
        return Convert.ToHexString(hash.GetHashAndReset()).Equals(file.Hash, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task HashExistingAsync(Stream input, IncrementalHash hash, byte[] buffer, CancellationToken token)
    {
        int read;
        while ((read = await input.ReadAsync(buffer, token)) > 0)
            hash.AppendData(buffer, 0, read);
    }

    private static async Task DownloadCoreAsync(HttpClient http, PackProvider provider, PackFile file, string destination,
        IProgress<int> progress, CancellationToken cancellation, bool resume, Action<long, bool>? reportBytes = null)
    {
        if (provider is not (PackProvider.Modrinth or PackProvider.CurseForge or PackProvider.Ftb))
            throw new InvalidDataException("Для этого каталога загрузка архива в Lunokub пока недоступна.");
        if (!file.CanDownload || file.Size is < 0 or > MaximumArchiveSize || (file.Size == 0 && provider != PackProvider.Ftb))
            throw new InvalidDataException("Каталог не предоставляет архив для загрузки или его размер превышает 2 ГиБ.");
        var algorithm = FileAlgorithm(file);

        CancellationToken token = cancellation;
        Uri url = CheckedUrl(provider, file.DownloadUrl);
        long offset = resume && File.Exists(destination) ? new FileInfo(destination).Length : 0;
        if (offset >= file.Size)
            offset = 0;
        using var response = await OpenFileResponseAsync();
        if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            var range = response.Content.Headers.ContentRange;
            if (offset == 0 || range?.From != offset || range.To != file.Size - 1 || range.Length != file.Size)
                throw new InvalidDataException("Сервер вернул неверный диапазон скачивания.");
        }
        else
            offset = 0;
        if (response.Content.Headers.ContentLength is long actual && actual != file.Size - offset)
            throw new InvalidDataException("Размер ответа не совпал с размером архива в каталоге.");

        await using var input = await response.Content.ReadAsStreamAsync(token);
        await using var output = new FileStream(destination, resume ? FileMode.OpenOrCreate : FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None, 65536, useAsync: true);
        using var hash = IncrementalHash.CreateHash(algorithm);
        var buffer = new byte[65536];
        if (offset > 0)
            await HashExistingAsync(output, hash, buffer, token);
        else
            output.SetLength(0);
        long received = offset;
        if (offset > 0)
            reportBytes?.Invoke(offset, false);
        int lastPercent = -1;
        int read;
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        while ((read = await ReadChunkAsync()) != 0)
        {
            received += read;
            if (received > file.Size)
                throw new InvalidDataException("Загруженный архив больше указанного в каталоге размера.");
            hash.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), token);
            reportBytes?.Invoke(read, true);
            int percent = (int)(received * 100 / file.Size);
            if (percent > lastPercent)
            {
                lastPercent = percent;
                progress.Report(percent);
            }
        }

        if (received != file.Size)
            throw new DownloadInterruptedException("Сервер прервал передачу файла до её завершения.");
        if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(file.Hash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Размер или контрольная сумма архива не совпали с каталогом.");

        async Task<HttpResponseMessage> OpenFileResponseAsync()
        {
            try
            {
                return await OpenDownloadAsync(http, provider, url, token, offset);
            }
            catch (HttpRequestException error) when (offset > 0 && error.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                offset = 0;
                return await OpenDownloadAsync(http, provider, url, token);
            }
        }

        async ValueTask<int> ReadChunkAsync()
        {
            try
            {
                idle.CancelAfter(TimeSpan.FromSeconds(60));
                return await input.ReadAsync(buffer, idle.Token);
            }
            catch (OperationCanceledException error) when (!token.IsCancellationRequested)
            {
                throw new DownloadInterruptedException("Сервер не передавал данные 60 секунд.", error);
            }
            catch (IOException error) when (!token.IsCancellationRequested)
            {
                throw new DownloadInterruptedException("Соединение с сервером прервалось во время передачи файла.", error);
            }
            finally
            {
                idle.CancelAfter(Timeout.InfiniteTimeSpan);
            }
        }
    }

    internal static async Task<HttpResponseMessage> OpenDownloadAsync(HttpClient http, PackProvider provider, Uri url,
        CancellationToken token, long offset = 0)
    {
        for (int attempt = 0; attempt < 4; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("Lunokub/0.1 (Windows Minecraft launcher prototype)");
            if (offset > 0)
                request.Headers.Range = new RangeHeaderValue(offset, null);
            var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (response.IsSuccessStatusCode)
                return response;

            using (response)
            {
                if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or
                    HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
                {
                    if (response.Headers.Location is not Uri location)
                        break;
                    url = CheckedUrl(provider, new Uri(url, location).AbsoluteUri);
                    continue;
                }
                throw DownloadHttpException.From(response);
            }
        }
        throw new HttpRequestException("Каталог перенаправил загрузку слишком много раз.");
    }

    internal static Uri CheckedUrl(PackProvider provider, string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps ||
            !url.IsDefaultPort || url.UserInfo.Length != 0 || !IsDownloadHost(provider, url.Host) ||
            (provider == PackProvider.FtbLegacy && !url.AbsolutePath.StartsWith("/FTB2/modpacks/", StringComparison.Ordinal)))
            throw new InvalidDataException("Каталог указал неподдерживаемый адрес файла.");
        return url;
    }

    private static bool IsDownloadHost(PackProvider provider, string host) => provider switch
    {
        PackProvider.Modrinth => host == "cdn.modrinth.com",
        PackProvider.CurseForge => CurseHosts.Contains(host),
        PackProvider.Ftb => host is "files.feed-the-beast.com" or "cdn.feed-the-beast.com" || CurseHosts.Contains(host),
        PackProvider.FtbLegacy => host == "dist.creeper.host",
        _ => false
    };
}
