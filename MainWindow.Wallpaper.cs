using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Lunokub;

public partial class MainWindow
{
    private readonly DispatcherTimer meteorTimer = new();
    private (LauncherTheme Theme, string? Path)? renderedWallpaper;

    private void InitializeWallpaper()
    {
        meteorTimer.Tick += ShowMeteor;
        Activated += (_, _) => UpdateMeteorSchedule();
        Deactivated += (_, _) => UpdateMeteorSchedule();
        IsVisibleChanged += (_, _) => UpdateMeteorSchedule();
    }

    private void ApplyWallpaper()
    {
        WallpaperLayer.Visibility = settings.ShowWallpaper ? Visibility.Visible : Visibility.Collapsed;
        var choice = (settings.Theme, settings.WallpaperPath);
        if (renderedWallpaper != choice)
        {
            renderedWallpaper = choice;
            var themeArtwork = LauncherWallpaper.LoadTheme(settings.Theme);
            WallpaperBrush.ImageSource = themeArtwork;
            LibraryPage.SetPanoramaSource(themeArtwork);
            if (settings.WallpaperPath is string path)
            {
                try { WallpaperBrush.ImageSource = LauncherWallpaper.LoadLocal(path); }
                catch (Exception error) when (LauncherWallpaper.IsImageError(error)) { }
            }
        }
        UpdateMeteorSchedule();
    }

    private bool CanShowMeteor => IsActive && IsVisible && WindowState != WindowState.Minimized &&
        settings.Theme == LauncherTheme.Dark && settings.ShowWallpaper && settings.WallpaperPath is null &&
        settings.EnableMeteors && LauncherAppearance.AnimationsEnabled;

    private void UpdateMeteorSchedule()
    {
        if (WallpaperMeteor is null)
            return;
        if (CanShowMeteor)
        {
            if (!meteorTimer.IsEnabled)
            {
                meteorTimer.Interval = TimeSpan.FromSeconds(Random.Shared.Next(6, 12));
                meteorTimer.Start();
            }
            return;
        }
        meteorTimer.Stop();
        WallpaperMeteor.BeginAnimation(OpacityProperty, null);
        MeteorMotion.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty, null);
        MeteorMotion.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, null);
    }

    private void ShowMeteor(object? sender, EventArgs e)
    {
        if (!CanShowMeteor)
        {
            UpdateMeteorSchedule();
            return;
        }
        meteorTimer.Interval = TimeSpan.FromSeconds(Random.Shared.Next(22, 38));
        if (WallpaperSky.ActualWidth < 280)
            return;
        Canvas.SetLeft(WallpaperMeteor, WallpaperSky.ActualWidth * (0.50 + Random.Shared.NextDouble() * 0.20));
        Canvas.SetTop(WallpaperMeteor, 24 + Random.Shared.NextDouble() * 60);
        var duration = TimeSpan.FromMilliseconds(680);
        MeteorMotion.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty, new DoubleAnimation(0, -180, duration) { FillBehavior = FillBehavior.Stop });
        MeteorMotion.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, new DoubleAnimation(0, 86, duration) { FillBehavior = FillBehavior.Stop });
        var fade = new DoubleAnimationUsingKeyFrames { Duration = duration, FillBehavior = FillBehavior.Stop };
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(0.94, KeyTime.FromPercent(0.17)));
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
        WallpaperMeteor.BeginAnimation(OpacityProperty, fade);
    }
}
