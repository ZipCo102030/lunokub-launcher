using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Lunokub;

public partial class StartupSplash : UserControl
{
    private Storyboard? playing;

    public StartupSplash()
    {
        InitializeComponent();
        Unloaded += (_, _) => Stop();
    }

    internal void Prepare(LauncherTheme theme)
    {
        bool light = LauncherAppearance.IsLight(theme);
        var center = light ? Color.FromRgb(243, 244, 220) : Color.FromRgb(38, 90, 80);
        var edge = light ? Color.FromRgb(187, 219, 210) : Color.FromRgb(12, 21, 29);
        Sky.Background = new RadialGradientBrush(center, edge)
        {
            Center = new Point(0.5, 0.52), GradientOrigin = new Point(0.5, 0.52), RadiusX = 0.68, RadiusY = 0.62
        };
        var glow = light ? Color.FromArgb(214, 182, 255, 220) : Color.FromArgb(107, 113, 245, 202);
        var transparent = Color.FromArgb(0, glow.R, glow.G, glow.B);
        Glow.Fill = new RadialGradientBrush(glow, transparent) { RadiusX = 0.46, RadiusY = 0.45 };
        Wordmark.Foreground = new SolidColorBrush(light ? Color.FromRgb(24, 60, 52) : Color.FromRgb(232, 244, 239));
        Visibility = Visibility.Visible;
    }

    internal void Play()
    {
        if (Visibility != Visibility.Visible)
            return;
        if (!LauncherAppearance.AnimationsEnabled)
        {
            Stop();
            return;
        }

        playing = ((Storyboard)Resources["Moonrise"]).Clone();
        playing.Completed += OnCompleted;
        playing.Begin(this, isControllable: true);
    }

    private void OnCompleted(object? sender, EventArgs e) => Stop();

    private void Stop()
    {
        Visibility = Visibility.Collapsed;
        if (playing is not null)
        {
            playing.Completed -= OnCompleted;
            playing.Remove(this);
            playing = null;
        }
    }
}
