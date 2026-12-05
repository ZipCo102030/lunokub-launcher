using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace Lunokub;

internal sealed class PackInstallProgress
{
    private readonly object sync = new();
    private string stage = "Готовим установку…";
    private bool downloading;
    private long? total;
    private long ready;
    private long network;
    private long sampledBytes;
    private long sampledAt = Stopwatch.GetTimestamp();
    private long lastDataAt;
    private double speed;
    private readonly Dictionary<long, string> activeFiles = [];
    private long nextFileId;

    internal void Begin(string label, bool download = false, long? size = null)
    {
        lock (sync)
        {
            stage = label;
            downloading = download;
            total = size is > 0 ? size : null;
            ready = network = sampledBytes = lastDataAt = 0;
            sampledAt = Stopwatch.GetTimestamp();
            speed = 0;
            activeFiles.Clear();
        }
    }

    internal void AddBytes(long bytes, bool fromNetwork)
    {
        lock (sync)
        {
            ready += bytes;
            if (fromNetwork)
            {
                network += bytes;
                lastDataAt = Stopwatch.GetTimestamp();
            }
        }
    }

    internal void SetStage(string label)
    {
        lock (sync)
            stage = label;
    }

    internal IDisposable TrackFile(string name)
    {
        lock (sync)
        {
            long id = ++nextFileId;
            activeFiles.Add(id, name);
            return new TransferFile(this, id);
        }
    }

    private sealed class TransferFile(PackInstallProgress progress, long id) : IDisposable
    {
        public void Dispose()
        {
            lock (progress.sync)
                progress.activeFiles.Remove(id);
        }
    }

    internal (string Stage, string Detail, double? Percent) Read()
    {
        lock (sync)
        {
            string label = LauncherLanguage.Text(stage);
            string currentFile = activeFiles.Values.FirstOrDefault() is string name
                ? (activeFiles.Count > 1 ? $"{name} +{activeFiles.Count - 1}" : name) : "";
            if (!downloading)
                return (label, currentFile, null);

            long now = Stopwatch.GetTimestamp();
            double elapsed = Stopwatch.GetElapsedTime(sampledAt, now).TotalSeconds;
            if (elapsed >= 0.4)
            {
                double current = (network - sampledBytes) / elapsed;
                speed = speed == 0 ? current : 0.65 * speed + 0.35 * current;
                sampledAt = now;
                sampledBytes = network;
            }
            if (lastDataAt == 0 || Stopwatch.GetElapsedTime(lastDataAt, now).TotalSeconds > 2.5)
                speed = 0;

            string volume = total is long bytes
                ? $"{Volume(Math.Min(bytes, ready))} / {Volume(bytes)}" : Volume(ready);
            string detail = string.IsNullOrEmpty(currentFile) ? volume : $"{currentFile} · {volume}";
            if (total is long complete && ready >= complete)
                return (label, $"{detail} · {LauncherLanguage.Text("Проверяем файлы…")}", 100);

            string rate = speed >= 1 ? $"{Volume(speed)}/{LauncherLanguage.Text("с")}" : LauncherLanguage.Text("Скорость рассчитывается");
            string eta = total is long expected && speed >= 1
                ? $" · {LauncherLanguage.Text("Осталось")} ≈ {TimeLeft((expected - ready) / speed)}" : "";
            return (label, $"{detail} · {rate}{eta}", total is long totalBytes ? 100.0 * ready / totalBytes : null);
        }
    }

    private static string Volume(double bytes) => bytes switch
    {
        >= 1073741824 => $"{bytes / 1073741824:0.##} {LauncherLanguage.Text("ГБ")}",
        >= 1048576 => $"{bytes / 1048576:0.##} {LauncherLanguage.Text("МБ")}",
        >= 1024 => $"{bytes / 1024:0.#} {LauncherLanguage.Text("КБ")}",
        _ => $"{bytes:0} {LauncherLanguage.Text("Б")}"
    };

    private static string TimeLeft(double seconds)
    {
        if (seconds > 86400)
            return LauncherLanguage.Text("больше суток");
        var duration = TimeSpan.FromSeconds(Math.Max(1, Math.Ceiling(seconds)));
        string minutes = $"{duration.Minutes} {LauncherLanguage.Text("мин")}";
        string remainingSeconds = $"{duration.Seconds} {LauncherLanguage.Text("с")}";
        return duration.TotalHours >= 1 ? $"{(int)duration.TotalHours} {LauncherLanguage.Text("ч")} {minutes}"
            : duration.Minutes > 0 ? $"{minutes} {remainingSeconds}" : remainingSeconds;
    }
}
