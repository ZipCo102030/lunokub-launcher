using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Lunokub;

internal sealed class JavaProvisioner(string cache, HttpClient http)
{
    private const long ArchiveLimit = 350L * 1024 * 1024;
    private const long ExtractLimit = 1L << 30;

    public async Task<string> EnsureAsync(int major, Action<string> status, CancellationToken token)
    {
        if (major is not (17 or 21 or 25))
            throw new GameJavaException($"Для Minecraft нужна Java {major} x64. Выберите её в настройках Java.");
        string folder = Path.Combine(cache, "java", major.ToString(System.Globalization.CultureInfo.InvariantCulture));
        string executable = Path.Combine(folder, "bin", "java.exe");
        var existing = await JavaRuntime.CheckAsync(executable, token);
        if (existing.Success && existing.Major == major && existing.Is64Bit)
            return executable;

        string parent = Path.GetDirectoryName(folder)!;
        Directory.CreateDirectory(parent);
        using var access = new FileStream(folder + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        existing = await JavaRuntime.CheckAsync(executable, token);
        if (existing.Success && existing.Major == major && existing.Is64Bit)
            return executable;

        string work = Path.Combine(parent, ".new-" + Guid.NewGuid().ToString("N"));
        string old = Path.Combine(parent, ".old-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            status($"Скачиваем Java {major}…");
            string query = $"https://api.adoptium.net/v3/assets/latest/{major}/hotspot?architecture=x64&image_type=jre&os=windows&vendor=eclipse";
            using var response = await http.GetAsync(query, HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();
            await using var metadataStream = await response.Content.ReadAsStreamAsync(token);
            using var metadata = await JsonDocument.ParseAsync(metadataStream, cancellationToken: token);
            if (metadata.RootElement.GetArrayLength() == 0)
                throw new GameJavaException($"Adoptium не вернул Java {major} для Windows x64.");
            var package = metadata.RootElement[0].GetProperty("binary").GetProperty("package");
            string checksum = package.GetProperty("checksum").GetString() ?? "";
            long size = package.GetProperty("size").GetInt64();
            if (size is <= 0 or > ArchiveLimit || checksum.Length != 64 || !checksum.All(char.IsAsciiHexDigit) ||
                !Uri.TryCreate(package.GetProperty("link").GetString(), UriKind.Absolute, out var address) ||
                !ValidHost(address) || address.Host != "github.com" ||
                !address.AbsolutePath.StartsWith($"/adoptium/temurin{major}-binaries/releases/download/", StringComparison.Ordinal) ||
                !address.AbsolutePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Adoptium вернул некорректные данные о Java.");

            string zip = Path.Combine(work, "runtime.zip");
            await DownloadAsync(address, zip, checksum, size, token);
            status($"Проверяем и распаковываем Java {major}…");
            string runtime = Path.Combine(work, "runtime");
            await ExtractAsync(zip, runtime, token);
            var java = await JavaRuntime.CheckAsync(Path.Combine(runtime, "bin", "java.exe"), token);
            if (!java.Success || java.Major != major || !java.Is64Bit)
                throw new InvalidDataException("Скачанная Java не прошла проверку версии и архитектуры.");
            token.ThrowIfCancellationRequested();
            if (Directory.Exists(folder))
                Directory.Move(folder, old);
            try
            {
                Directory.Move(runtime, folder);
            }
            catch
            {
                if (Directory.Exists(old))
                    Directory.Move(old, folder);
                throw;
            }
            Clean(parent, old);
            return executable;
        }
        finally
        {
            Clean(parent, work);
        }
    }

    private static bool ValidHost(Uri uri) => uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0 &&
        uri.IsDefaultPort && uri.Host is "github.com" or "release-assets.githubusercontent.com" or "objects.githubusercontent.com";

    private async Task DownloadAsync(Uri address, string path, string checksum, long size, CancellationToken token)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            if (!ValidHost(address))
                throw new InvalidDataException("Java перенаправлена на неподдерживаемый сервер.");
            using var response = await http.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, token);
            if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther or
                HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                address = new Uri(address, response.Headers.Location ?? throw new InvalidDataException("Нет адреса скачивания Java."));
                continue;
            }
            response.EnsureSuccessStatusCode();
            if (!ValidHost(response.RequestMessage?.RequestUri ?? address))
                throw new InvalidDataException("Java перенаправлена на неподдерживаемый сервер.");
            await using var input = await response.Content.ReadAsStreamAsync(token);
            await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[65536];
            long length = 0;
            int count;
            while ((count = await input.ReadAsync(buffer, token)) > 0)
            {
                length += count;
                if (length > size)
                    throw new InvalidDataException("Размер архива Java больше заявленного.");
                await output.WriteAsync(buffer.AsMemory(0, count), token);
                hash.AppendData(buffer, 0, count);
            }
            if (length != size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(checksum, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Архив Java не совпал с контрольной суммой Adoptium.");
            return;
        }
        throw new HttpRequestException("Сервер Java перенаправил загрузку слишком много раз.");
    }

    private static async Task ExtractAsync(string source, string destination, CancellationToken token)
    {
        using var archive = ZipFile.OpenRead(source);
        if (archive.Entries.Count > 10_000 || archive.Entries.Count == 0)
            throw new InvalidDataException("Некорректный архив Java.");
        string top = archive.Entries[0].FullName.Split('/')[0] + "/";
        if (top.Length <= 1 || top.StartsWith(".", StringComparison.Ordinal))
            throw new InvalidDataException("В архиве отсутствует папка Java.");
        await GameCatalog.ExtractPackFolderAsync(archive, top[..^1], destination, ExtractLimit, token);
    }

    private static void Clean(string parent, string folder)
    {
        string relative = Path.GetRelativePath(Path.GetFullPath(parent), Path.GetFullPath(folder));
        if (relative != Path.GetFileName(folder) || !(relative.StartsWith(".new-", StringComparison.Ordinal) ||
            relative.StartsWith(".old-", StringComparison.Ordinal)))
            return;
        try
        {
            if (Directory.Exists(folder) && (File.GetAttributes(folder) & FileAttributes.ReparsePoint) == 0)
                Directory.Delete(folder, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
