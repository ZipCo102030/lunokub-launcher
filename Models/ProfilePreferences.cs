namespace Lunokub;

internal sealed record ProfileJava(bool Automatic, string Path);
internal sealed record ProfileWindow(bool Fullscreen, int Width, int Height);
internal sealed record ServerBookmark(string Name, string Address);
internal sealed record ProfilePreferences(
    ProfileJava? Java = null,
    int? MemoryMiB = null,
    ProfileWindow? Window = null,
    bool? MinimizeOnLaunch = null,
    bool? ShowJournalOnCrash = null)
{
    public LauncherSettings Apply(LauncherSettings defaults)
    {
        var java = Java is { Automatic: true } || JavaRuntime.IsJavaPath(Java?.Path) ? Java : null;
        var window = Window is { Width: >= 320 and <= 16384, Height: >= 240 and <= 16384 } ? Window : null;
        return defaults with
        {
            AutomaticJava = java?.Automatic ?? defaults.AutomaticJava,
            JavaPath = java?.Path ?? defaults.JavaPath,
            MaxMemoryMiB = MemoryMiB is >= 512 and <= 262144 ? MemoryMiB.Value : defaults.MaxMemoryMiB,
            Fullscreen = window?.Fullscreen ?? defaults.Fullscreen,
            GameWidth = window?.Width ?? defaults.GameWidth,
            GameHeight = window?.Height ?? defaults.GameHeight,
            MinimizeOnLaunch = MinimizeOnLaunch ?? defaults.MinimizeOnLaunch,
            ShowJournalOnCrash = ShowJournalOnCrash ?? defaults.ShowJournalOnCrash
        };
    }
}

internal enum QuickPlayKind { World, Server }

internal sealed record QuickPlayTarget(QuickPlayKind Kind, string Value);
