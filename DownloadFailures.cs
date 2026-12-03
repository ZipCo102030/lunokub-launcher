using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Lunokub;

internal sealed class DownloadHttpException(HttpStatusCode code, TimeSpan? wait)
    : HttpRequestException($"HTTP {(int)code}", null, code)
{
    internal TimeSpan? Wait { get; } = wait;

    internal static DownloadHttpException From(HttpResponseMessage response)
    {
        var after = response.Headers.RetryAfter;
        var wait = after?.Delta ?? (after?.Date is DateTimeOffset date ? date - DateTimeOffset.UtcNow : null);
        return new DownloadHttpException(response.StatusCode, wait);
    }
}

internal sealed class DownloadInterruptedException(string message, Exception? inner = null) : IOException(message, inner);

internal sealed class PackFileDownloadException(string fileName, Exception error)
    : IOException($"«{fileName}» · {DownloadFailures.Describe(error)}", error);

internal static class DownloadFailures
{
    internal static async Task<T> RetryAsync<T>(Func<Task<T>> action, CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                return await action();
            }
            catch (Exception error) when (!token.IsCancellationRequested && attempt < 2 && IsTransient(error))
            {
                var serverWait = (error as DownloadHttpException)?.Wait;
                if (serverWait > TimeSpan.FromSeconds(15))
                    throw;
                var delay = TimeSpan.FromSeconds(1 << attempt);
                await Task.Delay(serverWait > delay ? serverWait.Value : delay, token);
            }
        }
    }

    internal static bool IsTransferError(Exception error) =>
        error is HttpRequestException or DownloadInterruptedException or OperationCanceledException;

    private static bool IsTransient(Exception error) => error switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests } => true,
        HttpRequestException { StatusCode: HttpStatusCode code } => (int)code >= 500,
        HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } => false,
        _ => IsTransferError(error)
    };

    internal static string Describe(Exception error) => error switch
    {
        PackFileDownloadException => error.Message,
        HttpRequestException { StatusCode: HttpStatusCode.NotFound } => LauncherLanguage.Text("Файл недоступен на сервере (HTTP 404). Попробуйте другую версию сборки."),
        HttpRequestException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized } blocked =>
            string.Format(LauncherLanguage.Text("Сервер отклонил запрос (HTTP {0})."), (int)blocked.StatusCode!.Value),
        HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => LauncherLanguage.Text("Сервер ограничил число запросов (HTTP 429). Повторите немного позже."),
        HttpRequestException { StatusCode: HttpStatusCode code } => string.Format(LauncherLanguage.Text("Сервер вернул ошибку HTTP {0}."), (int)code),
        HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError } => LauncherLanguage.Text("Не удалось найти сервер загрузки."),
        HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } => LauncherLanguage.Text("Не удалось установить защищённое соединение с сервером."),
        HttpRequestException => LauncherLanguage.Text("Не удалось связаться с сервером загрузки."),
        OperationCanceledException => LauncherLanguage.Text("Истекло время ожидания ответа от сервера."),
        _ => error.Message
    };
}
