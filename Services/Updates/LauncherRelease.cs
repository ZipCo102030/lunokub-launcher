using System;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Lunokub;

internal sealed record LauncherRelease(Version Version, Uri? Page, string Notes)
{
    private const string GitHubFeed = "https://api.github.com/repos/ZipCo102030/lunokub-launcher/releases/latest";
    public static Version Installed => typeof(LauncherRelease).Assembly.GetName().Version ?? new Version(0, 0, 0, 0);

    public static async Task<LauncherRelease?> CheckAsync(HttpClient http, string dataFolder, CancellationToken token)
    {
        string? address = Environment.GetEnvironmentVariable("LUNOKUB_RELEASE_FEED");
        string configuration = Path.Combine(dataFolder, "release-feed.txt");
        if (string.IsNullOrWhiteSpace(address) && File.Exists(configuration))
            address = (await File.ReadAllTextAsync(configuration, token)).Trim();
        bool defaultFeed = string.IsNullOrWhiteSpace(address);

        Uri feed = Https(defaultFeed ? GitHubFeed : address!.Trim()) ??
            throw new InvalidDataException("Для канала обновлений нужен адрес HTTPS.");
        using var request = new HttpRequestMessage(HttpMethod.Get, feed);
        request.Headers.UserAgent.ParseAdd($"Lunokub/{Installed.ToString(3)}");
        using var response = await http.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: token);
        var root = json.RootElement;
        string versionText = defaultFeed ? Text(root, "tag_name").TrimStart('v', 'V') : Text(root, "version");
        if (!Version.TryParse(versionText, out var parsed))
            throw new InvalidDataException("Канал обновлений вернул некорректный номер версии.");

        var version = new Version(parsed.Major, parsed.Minor, Math.Max(0, parsed.Build), Math.Max(0, parsed.Revision));
        return new LauncherRelease(version, Https(Text(root, defaultFeed ? "html_url" : "page")),
            Text(root, defaultFeed ? "body" : "notes"));
    }

    public static Uri? Https(string? value) => Uri.TryCreate(value, UriKind.Absolute, out var address) &&
        address.Scheme == Uri.UriSchemeHttps && address.UserInfo.Length == 0 ? address : null;

    private static string Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
}
