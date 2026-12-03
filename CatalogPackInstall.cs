using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Lunokub;

internal sealed class CurseManualFileException(PackFile file, Uri? page = null) : InvalidOperationException($"CurseForge требует скачать «{file.Title}» вручную.")
{
    public PackFile File { get; } = file;
    public Uri? Page { get; } = page;
}

internal sealed class CurseManualDownloadCancelledException : OperationCanceledException;

internal sealed partial class GameCatalog
{
    private const long PackByteLimit = 8L * 1024 * 1024 * 1024;
    private sealed record PackDependency(string? Path, PackFile? File, int ProjectId = 0, int FileId = 0);

    public async Task InstallCatalogArchiveAsync(PackProvider provider, string archivePath, string destination,
        string? curseKey, IProgress<int> progress, CancellationToken token)
    {
        TransferProgress?.Begin("Читаем список модов и файлов…");
        using var archive = ZipFile.OpenRead(archivePath);
        string manifestName = provider == PackProvider.Modrinth ? "modrinth.index.json" : "manifest.json";
        var index = archive.GetEntry(manifestName);
        if (index is null || index.Length is <= 0 or > 4 * 1024 * 1024)
            throw new InvalidDataException("Сборка не содержит подходящий манифест.");
        await using var manifestStream = index.Open();
        using var manifest = await JsonDocument.ParseAsync(manifestStream, cancellationToken: token);
        var root = manifest.RootElement;
        var dependencies = root.GetProperty("files").EnumerateArray()
            .Select(file => provider == PackProvider.Modrinth ? ReadModrinthDependency(file) : ReadCurseDependency(file))
            .OfType<PackDependency>().ToArray();
        if (dependencies.Length > 10_000 || archive.Entries.Count > 30_000)
            throw new InvalidDataException("Слишком много файлов в сборке.");

        var files = new (string Target, PackFile File)[dependencies.Length];
        var options = new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = 6 };
        await Parallel.ForAsync(0, dependencies.Length, options, async (i, cancellation) =>
        {
            var dependency = dependencies[i];
            var (path, file) = dependency.File is PackFile existing ? (dependency.Path!, existing)
                : await ResolveCurseDependencyAsync(dependency, curseKey, cancellation);
            files[i] = (SafePackPath(destination, path), file);
        });

        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long totalBytes = 0;
        foreach (var (target, file) in files)
        {
            if (!paths.Add(target))
                throw new InvalidDataException($"В сборке повторяется путь {Path.GetRelativePath(destination, target)}.");
            if (file.Size <= 0 || file.Size > PackByteLimit - totalBytes)
                throw new InvalidDataException("Проверьте размер файлов сборки. Лимит загрузки составляет 8 ГиБ.");
            totalBytes += file.Size;
        }

        var pathLock = new object();
        int completed = 0;
        int lastPercent = 0;
        progress.Report(0);
        var manualFiles = new ConcurrentBag<(string Target, CurseManualFileException Request)>();
        using var packDownload = CancellationTokenSource.CreateLinkedTokenSource(token);
        var manualChannel = provider == PackProvider.CurseForge && RequestCurseFilesAsync is not null
            ? Channel.CreateUnbounded<CurseManualFileException>() : null;
        var manualTask = CoordinateManualDownloadsAsync();
        options.CancellationToken = packDownload.Token;
        if (files.Length != 0)
            TransferProgress?.Begin("Скачиваем моды и файлы сборки…", download: true, size: totalBytes);
        try
        {
            await Parallel.ForEachAsync(files, options,
            async (entry, cancellation) =>
            {
                var (target, file) = entry;
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                try
                {
                    if (provider == PackProvider.CurseForge)
                    {
                        await DownloadCurseDependencyAsync(file, target, curseKey, cancellation, RequestCurseFilesAsync is null);
                        if (Path.GetExtension(target).Equals(".jar", StringComparison.OrdinalIgnoreCase))
                            await ModInventory.MarkAsync(destination, target, new(false, file.CurseProjectId, file.Id), cancellation);
                    }
                    else
                        await DownloadPackFileAsync(provider, file, target, IgnoreProgress.Instance, cancellation);
                }
                catch (CurseManualFileException error) when (manualChannel is not null)
                {
                    manualFiles.Add((target, error));
                    manualChannel.Writer.TryWrite(error);
                    return;
                }
                lock (pathLock)
                {
                    int percent = ++completed * 90 / files.Length;
                    if (percent > lastPercent)
                    {
                        lastPercent = percent;
                        progress.Report(percent);
                    }
                }
            });
        }
        catch (OperationCanceledException) when (packDownload.IsCancellationRequested && !token.IsCancellationRequested)
        {
            if (!await manualTask)
                throw new CurseManualDownloadCancelledException();
            throw;
        }
        catch
        {
            await packDownload.CancelAsync();
            try { await manualTask; }
            catch (OperationCanceledException) { }
            throw;
        }
        finally
        {
            manualChannel?.Writer.TryComplete();
        }

        if (!manualFiles.IsEmpty)
        {
            var pending = manualFiles.OrderBy(entry => entry.Request.File.Title, StringComparer.CurrentCultureIgnoreCase).ToArray();
            TransferProgress?.Begin(string.Format(LauncherLanguage.Text("Ожидаем файлы CurseForge · {0}"), pending.Length));
            if (!await manualTask)
                throw new CurseManualDownloadCancelledException();
            foreach (var (target, request) in pending)
            {
                await DownloadPackFileAsync(provider, request.File with { DownloadUrl = null }, target, IgnoreProgress.Instance, token);
                if (Path.GetExtension(target).Equals(".jar", StringComparison.OrdinalIgnoreCase))
                    await ModInventory.MarkAsync(destination, target, new(false, request.File.CurseProjectId, request.File.Id), token);
            }
        }
        else
            await manualTask;

        string overrides = provider == PackProvider.Modrinth ? "overrides" : OptionalText(root, "overrides") ?? "overrides";
        TransferProgress?.Begin("Устанавливаем настройки сборки…");
        ValidatePackPath(overrides);
        long remaining = PackByteLimit - totalBytes;
        remaining = await ExtractPackFolderAsync(archive, overrides, destination, remaining, token);
        if (provider == PackProvider.Modrinth)
            await ExtractPackFolderAsync(archive, "client-overrides", destination, remaining, token);
        progress.Report(100);

        async Task<bool> CoordinateManualDownloadsAsync()
        {
            if (manualChannel is null || !await manualChannel.Reader.WaitToReadAsync(packDownload.Token))
                return true;
            try
            {
                bool accepted = await RequestCurseFilesAsync!(manualChannel.Reader, packDownload.Token);
                if (!accepted)
                    await packDownload.CancelAsync();
                return accepted;
            }
            catch
            {
                await packDownload.CancelAsync();
                throw;
            }
        }
    }

    private static PackDependency? ReadModrinthDependency(JsonElement file)
    {
        if (file.TryGetProperty("env", out var environment) && OptionalText(environment, "client") is "unsupported" or "optional")
            return null;
        string path = Text(file, "path");
        var hashes = file.GetProperty("hashes");
        string? sha512 = OptionalText(hashes, "sha512");
        string algorithm = sha512 is null ? "SHA1" : "SHA512";
        string? hash = sha512 ?? OptionalText(hashes, "sha1");
        string? url = file.GetProperty("downloads").EnumerateArray().Select(entry => entry.GetString())
            .FirstOrDefault(address => Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Host == "cdn.modrinth.com");
        if (url is null)
            throw new InvalidDataException($"Файл {path} недоступен на CDN Modrinth.");
        return new PackDependency(path, new PackFile("", path, "", ModLoader.Vanilla, url,
            file.GetProperty("fileSize").GetInt64(), hash, algorithm));
    }

    private static PackDependency? ReadCurseDependency(JsonElement file)
    {
        if (file.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.False)
            return null;
        int project = file.GetProperty("projectID").GetInt32(), id = file.GetProperty("fileID").GetInt32();
        if (project <= 0 || id <= 0)
            throw new InvalidDataException("В сборке указан некорректный файл CurseForge.");
        return new PackDependency(null, null, project, id);
    }

    private async Task<(string Path, PackFile File)> ResolveCurseDependencyAsync(PackDependency dependency, string? key,
        CancellationToken token, JsonElement? metadata = null)
    {
        string address = $"{CurseForge}/mods/{dependency.ProjectId}/files/{dependency.FileId}";
        using var response = metadata is null ? await ForProvider(PackProvider.CurseForge, address, key, token) : null;
        var file = metadata ?? response!.RootElement.GetProperty("data");
        if (file.GetProperty("id").GetInt32() != dependency.FileId || file.GetProperty("modId").GetInt32() != dependency.ProjectId)
            throw new InvalidDataException("CurseForge вернул другой файл сборки.");
        string name = Text(file, "fileName");
        if (!ValidSegment(name))
            throw new InvalidDataException("Некорректное имя файла CurseForge.");
        var hashes = file.GetProperty("hashes").EnumerateArray();
        string? hash = hashes.Where(entry => entry.GetProperty("algo").GetInt32() == 1)
            .Select(entry => OptionalText(entry, "value")).FirstOrDefault();
        if (hash is null)
            throw new InvalidDataException($"CurseForge не предоставил SHA-1 для «{name}».");
        string folder = name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) ? "mods" : "resourcepacks";
        var dependencyFile = new PackFile(dependency.FileId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            name, "", ModLoader.Vanilla, OptionalText(file, "downloadUrl"), file.GetProperty("fileLength").GetInt64(), hash, "SHA1")
        { CurseProjectId = dependency.ProjectId };
        if (await HasCurseFileAsync(dependencyFile, token))
            return ($"{folder}/{name}", dependencyFile);

        string? download = dependencyFile.DownloadUrl;
        if (string.IsNullOrEmpty(download))
        {
            try
            {
                using var link = await ForProvider(PackProvider.CurseForge, address + "/download-url", key, token);
                download = OptionalText(link.RootElement, "data");
            }
            catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound) { }
            catch (InvalidOperationException) { }
        }
        return ($"{folder}/{name}", dependencyFile with { DownloadUrl = string.IsNullOrWhiteSpace(download) ? null : download });
    }

    private async Task DownloadCurseDependencyAsync(PackFile file, string destination, string? key, CancellationToken token,
        bool requestManual = true)
    {
        if (file.CanDownload || await HasCurseFileAsync(file, token))
        {
            try
            {
                await DownloadPackFileAsync(PackProvider.CurseForge, file, destination, IgnoreProgress.Instance, token);
                return;
            }
            catch (PackFileDownloadException error) when (error.InnerException is HttpRequestException
                   { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone }) { }
        }

        if (!requestManual)
            throw new CurseManualFileException(file, await CurseDownloadPageAsync(file, key, token));
        await manualCurseGate.WaitAsync(token);
        try
        {
            if (!await HasCurseFileAsync(file, token))
            {
                var manual = new CurseManualFileException(file, await CurseDownloadPageAsync(file, key, token));
                if (RequestCurseFileAsync is null)
                    throw manual;
                if (!await RequestCurseFileAsync(manual, token))
                    throw new CurseManualDownloadCancelledException();
            }
        }
        finally
        {
            manualCurseGate.Release();
        }
        await DownloadPackFileAsync(PackProvider.CurseForge, file with { DownloadUrl = null }, destination, IgnoreProgress.Instance, token);
    }

    private Task<bool> HasCurseFileAsync(PackFile file, CancellationToken token) =>
        DownloadCache is string cache
            ? PackArchive.MatchesFileAsync(PackArchive.CacheFilePath(cache, file), file, token)
            : Task.FromResult(false);

    private async Task<Uri?> CurseDownloadPageAsync(PackFile file, string? key, CancellationToken token)
    {
        try
        {
            using var response = await ForProvider(PackProvider.CurseForge, $"{CurseForge}/mods/{file.CurseProjectId}", key, token);
            var project = response.RootElement.GetProperty("data");
            string? website = NestedText(project, "links", "websiteUrl");
            if (Number(project, "id") == file.CurseProjectId && Uri.TryCreate(website, UriKind.Absolute, out var uri) &&
                uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0 && uri.IsDefaultPort &&
                uri.Host is "www.curseforge.com" or "curseforge.com")
            {
                string path = uri.AbsolutePath.TrimEnd('/');
                var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 3 && parts[0] == "minecraft" && parts[1] is "mc-mods" or "modpacks" or "texture-packs" or "shaders")
                    return new Uri($"https://www.curseforge.com{path}/download/{file.Id}");
            }
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or InvalidOperationException or KeyNotFoundException ||
            error is OperationCanceledException && !token.IsCancellationRequested) { }
        return null;
    }

    internal static async Task<long> ExtractPackFolderAsync(ZipArchive archive, string folder, string destination,
        long remaining, CancellationToken token)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string prefix = folder + "/";
        byte[] buffer = new byte[65536];
        foreach (var entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (!entry.FullName.StartsWith(prefix, StringComparison.Ordinal) || entry.Name.Length == 0)
                continue;
            string target = SafePackPath(destination, entry.FullName[prefix.Length..]);
            if (!paths.Add(target) || entry.Length > remaining || entry.Length > 2L * 1024 * 1024 * 1024)
                throw new InvalidDataException("Некорректный размер или повторяющийся файл настроек сборки.");
            remaining -= entry.Length;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await using var input = entry.Open();
            await using var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None);
            long written = 0;
            int read;
            while ((read = await input.ReadAsync(buffer, token)) != 0)
            {
                written += read;
                if (written > entry.Length)
                    throw new InvalidDataException("Файл настроек больше заявленного размера.");
                await output.WriteAsync(buffer.AsMemory(0, read), token);
            }
            if (written != entry.Length)
                throw new InvalidDataException("Файл настроек сборки повреждён.");
        }
        return remaining;
    }

    private static string[] ValidatePackPath(string relative)
    {
        string[] segments = relative.Split('/');
        if (segments.Any(segment => !ValidSegment(segment)) || relative.Length > 240)
            throw new InvalidDataException($"Недопустимый путь в сборке «{relative}».");
        return segments;
    }

    private static string SafePackPath(string destination, string relative) =>
        Path.Combine(destination, Path.Combine(ValidatePackPath(relative)));
}
