using System;
using System.Diagnostics;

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

    internal (string Stage, string Detail, double? Percent) Read()
    {
        lock (sync)
        {
            if (!downloading)
                return (stage, "", null);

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

            string volume = total is long bytes ? $"{Volume(Math.Min(bytes, ready))} из {Volume(bytes)}" : $"{Volume(ready)} получено";
            if (total is long complete && ready >= complete)
                return (stage, $"{volume} · Проверяем файлы…", 100);

            string rate = speed >= 1 ? $"{Volume(speed)}/с" : "Скорость рассчитывается";
            string eta = total is long expected && speed >= 1
                ? $" · Осталось ≈ {TimeLeft((expected - ready) / speed)}" : "";
            return (stage, $"{volume} · {rate}{eta}", total is long totalBytes ? 100.0 * ready / totalBytes : null);
        }
    }

    private static string Volume(double bytes) => bytes switch
    {
        >= 1073741824 => $"{bytes / 1073741824:0.##} ГБ",
        >= 1048576 => $"{bytes / 1048576:0.##} МБ",
        >= 1024 => $"{bytes / 1024:0.#} КБ",
        _ => $"{bytes:0} Б"
    };

    private static string TimeLeft(double seconds)
    {
        if (seconds > 86400)
            return "больше суток";
        var duration = TimeSpan.FromSeconds(Math.Max(1, Math.Ceiling(seconds)));
        return duration.TotalHours >= 1 ? $"{(int)duration.TotalHours} ч {duration.Minutes} мин"
            : duration.Minutes > 0 ? $"{duration.Minutes} мин {duration.Seconds} с" : $"{duration.Seconds} с";
    }
}
