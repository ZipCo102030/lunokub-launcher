using System;
using System.IO;
using System.Windows.Media.Imaging;

namespace Lunokub;

internal static class LauncherWallpaper
{
    internal static BitmapSource LoadTheme(LauncherTheme theme)
    {
        string asset = theme switch
        {
            LauncherTheme.Sakura => "wallpaper-sakura.jpg",
            LauncherTheme.Sunset => "wallpaper-sunset.jpg",
            LauncherTheme.End => "wallpaper-end.jpg",
            LauncherTheme.Light or LauncherTheme.Meadow => "wallpaper-meadow.jpg",
            _ => "wallpaper-night.jpg"
        };
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.UriSource = new Uri($"pack://application:,,,/Lunokub;component/Assets/{asset}");
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.DecodePixelWidth = 1440;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    internal static BitmapSource LoadLocal(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length is <= 0 or > 32L * 1024 * 1024)
            throw new InvalidDataException("Выберите изображение размером до 32 МБ.");
        var decoder = BitmapDecoder.Create(file, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
        if (decoder is not (PngBitmapDecoder or JpegBitmapDecoder or BmpBitmapDecoder))
            throw new InvalidDataException("Поддерживаются изображения PNG, JPG и BMP.");
        var frame = decoder.Frames[0];
        int width = frame.PixelWidth, height = frame.PixelHeight;
        if (width <= 0 || height <= 0 || (long)width * height > 64_000_000)
            throw new InvalidDataException("Изображение слишком большое.");
        file.Position = 0;
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.StreamSource = file;
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        if (Math.Max(width, height) > 1600)
        {
            if (width >= height)
                bitmap.DecodePixelWidth = 1600;
            else
                bitmap.DecodePixelHeight = 1600;
        }
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    internal static bool IsImageError(Exception error) => error is IOException or UnauthorizedAccessException or
        FileFormatException or ArgumentException or NotSupportedException or InvalidOperationException;
}
