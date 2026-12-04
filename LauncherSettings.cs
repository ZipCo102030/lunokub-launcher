using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lunokub;

internal sealed record LauncherSettings
{
    public string ProfilesFolder { get; init; } = SettingsStore.DefaultProfilesFolder;
    public bool RememberProfile { get; init; } = true;
    public Guid? LastProfileId { get; init; }
    public bool ShowPanorama { get; init; } = true;
    public bool CompactPanorama { get; init; }
    public LauncherTheme Theme { get; init; }
    public bool EnableAnimations { get; init; } = true;
    public bool ShowWallpaper { get; init; } = true;
    public bool EnableMeteors { get; init; } = true;
    public string? WallpaperPath { get; init; }
    public bool Fullscreen { get; init; }
    public int GameWidth { get; init; } = 1280;
    public int GameHeight { get; init; } = 720;
    public bool MinimizeOnLaunch { get; init; }
    public bool RestoreAfterGame { get; init; } = true;
    public bool ShowJournalOnCrash { get; init; } = true;
    public bool AutomaticJava { get; init; } = true;
    public string JavaPath { get; init; } = "";
    public int MaxMemoryMiB { get; init; } = 4096;
    public string[] LocalPlayers { get; init; } = [];
    public string? DefaultPlayer { get; init; }
    public bool AppearanceOfferSeen { get; init; }
    public bool UseSystemFormats { get; init; }
    public string Language { get; init; } = "ru";
    public string MetadataUrl { get; init; } = "";
    public string ResourcesUrl { get; init; } = "";
    public ProxyMode Proxy { get; init; }
    public string ProxyHost { get; init; } = "";
    public int ProxyPort { get; init; } = 8080;

    public static bool IsPlayerName(string? name) =>
        name is not null && Regex.IsMatch(name, @"\A[A-Za-z0-9_]{3,16}\z", RegexOptions.CultureInvariant);
}

internal enum ProxyMode
{
    System,
    Direct,
    Http,
    Socks5
}

internal enum LauncherTheme { Dark, Light, Sakura, Meadow, Sunset, End }

internal sealed class SettingsStore(string filePath)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly string DataFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lunokub");

    public static string DefaultProfilesFolder => Path.Combine(DataFolder, "profiles");
    public string DataDirectory => Path.GetDirectoryName(filePath)!;

    public SettingsStore() : this(Path.Combine(DataFolder, "settings.json"))
    {
    }

    public LauncherSettings Load(out string? warning)
    {
        warning = null;
        try
        {
            if (!File.Exists(filePath))
                return new LauncherSettings();

            var saved = JsonSerializer.Deserialize<LauncherSettings>(File.ReadAllText(filePath));
            if (saved is not null && Path.IsPathFullyQualified(saved.ProfilesFolder ?? "") &&
                saved.GameWidth is >= 320 and <= 16384 && saved.GameHeight is >= 240 and <= 16384 &&
                saved.MaxMemoryMiB is >= 512 and <= 262144 &&
                (saved.AutomaticJava || JavaRuntime.IsJavaPath(saved.JavaPath)))
            {
                var players = (saved.LocalPlayers ?? []).Where(LauncherSettings.IsPlayerName)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                return saved with
                {
                    JavaPath = saved.JavaPath ?? "",
                    LocalPlayers = players,
                    DefaultPlayer = players.FirstOrDefault(name => name.Equals(saved.DefaultPlayer, StringComparison.OrdinalIgnoreCase)),
                    Theme = Enum.IsDefined(saved.Theme) ? saved.Theme : LauncherTheme.Dark,
                    Language = LauncherLanguage.Normalize(saved.Language),
                    WallpaperPath = Path.IsPathFullyQualified(saved.WallpaperPath ?? "") ? saved.WallpaperPath : null,
                    MetadataUrl = saved.MetadataUrl ?? "",
                    ResourcesUrl = saved.ResourcesUrl ?? "",
                    Proxy = Enum.IsDefined(saved.Proxy) ? saved.Proxy : ProxyMode.System,
                    ProxyHost = saved.ProxyHost ?? "",
                    ProxyPort = saved.ProxyPort is >= 1 and <= 65535 ? saved.ProxyPort : 8080
                };
            }
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
            warning = "Не удалось прочитать сохранённые настройки. Загружены значения по умолчанию.";
            return new LauncherSettings();
        }

        warning = "Файл настроек содержит некорректные значения. Загружены значения по умолчанию.";
        return new LauncherSettings();
    }

    public void Save(LauncherSettings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        string temporaryFile = $"{filePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporaryFile, JsonSerializer.Serialize(settings, JsonOptions));
            File.Move(temporaryFile, filePath, overwrite: true);
        }
        finally
        {
            File.Delete(temporaryFile);
        }
    }
}
