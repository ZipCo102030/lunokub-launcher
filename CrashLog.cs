using System;
using System.IO;

namespace Lunokub;

/// <summary>
/// Writes unexpected launcher exceptions to a file so a crash can be diagnosed
/// after the window is gone. Never throws: a failure to log must not mask the original error.
/// </summary>
internal static class CrashLog
{
    private static readonly object Gate = new();

    internal static string FilePath => Path.Combine(new SettingsStore().DataDirectory, "logs", "launcher-crash.log");

    internal static void Write(Exception error, string source)
    {
        try
        {
            string path = FilePath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string entry = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}] {source}{Environment.NewLine}" +
                $"{error}{Environment.NewLine}{Environment.NewLine}";
            lock (Gate)
                File.AppendAllText(path, entry);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Logging must never crash the launcher.
        }
    }
}
