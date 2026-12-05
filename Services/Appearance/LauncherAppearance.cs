using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Lunokub;

internal static class LauncherAppearance
{
    private static readonly string[] Colors =
    [
        "Background", "Surface", "Control", "Line", "Ink", "Muted", "Mint", "DarkInk", "Warning",
        "SelectedSurface", "TileGreen", "TilePending", "TileArchive", "ArtworkBadge", "ArtworkText"
    ];
    private static readonly uint[] Dark =
    [
        0x151A21, 0x1C232D, 0x252E39, 0x343E4C, 0xF3F6FB, 0xB5C0CD, 0x84F1D7, 0x10221E, 0xFFC372,
        0x22352F, 0x26423B, 0x2C3745, 0x343351, 0xC01B222C, 0x84F1D7
    ];
    private static readonly uint[] Light =
    [
        0xF3F6FA, 0xFFFFFF, 0xE8EDF4, 0xBFCBDA, 0x152436, 0x47586B, 0x086653, 0xFFFFFF, 0x855000,
        0xD6EEE6, 0xDCEFE9, 0xDFE8F3, 0xEAE5F8, 0xDC203247, 0xF1FFF9
    ];
    private static readonly uint[] Sakura =
    [
        0xFBF0F5, 0xFFF9FC, 0xF5E0EB, 0xDBACBF, 0x382334, 0x69465C, 0x9F365F, 0xFFFFFF, 0x864612,
        0xF6DCE9, 0xF0DEE8, 0xF0DFE9, 0xEADCF1, 0xDF502C43, 0xFFF5FA
    ];
    private static readonly uint[] Meadow =
    [
        0xEFF3E7, 0xFBFCF5, 0xE4EBDC, 0xBACAAF, 0x263628, 0x52654E, 0x39633B, 0xFFFFFF, 0x805016,
        0xDBE9D1, 0xD6E8D0, 0xE1ECE0, 0xEDE6CE, 0xDF263829, 0xF5FFE8
    ];
    private static readonly uint[] Sunset =
    [
        0x231A21, 0x30222A, 0x3F2B32, 0x65505A, 0xFFF1E4, 0xD9B6AD, 0xFFC28D, 0x322019, 0xFFD787,
        0x4B3332, 0x5F403A, 0x503539, 0x46344A, 0xD936241F, 0xFFE0BD
    ];
    private static readonly uint[] End =
    [
        0x1B1728, 0x252035, 0x322A46, 0x4D4164, 0xF2EBFA, 0xC5B7D7, 0xD6AFFB, 0x2F1745, 0xFFD08C,
        0x3F3054, 0x48365F, 0x342C49, 0x4B3261, 0xDF261C38, 0xF9DFFF
    ];

    internal static bool IsLight(LauncherTheme theme) => theme is LauncherTheme.Light or LauncherTheme.Sakura or LauncherTheme.Meadow;
    internal static string ThemeName(LauncherTheme theme) => LauncherLanguage.Text(theme switch
    {
        LauncherTheme.Light => "Светлая",
        LauncherTheme.Sakura => "Сакура",
        LauncherTheme.Meadow => "Лесная поляна",
        LauncherTheme.Sunset => "Янтарный закат",
        LauncherTheme.End => "Край",
        _ => "Лунная ночь"
    });

    private static LauncherTheme? applied;
    private static bool animations = true;
    internal static bool AnimationsEnabled => animations && SystemParameters.ClientAreaAnimation;

    public static void Apply(LauncherSettings settings)
    {
        animations = settings.EnableAnimations;
        if (applied == settings.Theme)
            return;

        applied = settings.Theme;
        var resources = Application.Current.Resources;
        var palette = settings.Theme switch
        {
            LauncherTheme.Light => Light, LauncherTheme.Sakura => Sakura, LauncherTheme.Meadow => Meadow,
            LauncherTheme.Sunset => Sunset, LauncherTheme.End => End, _ => Dark
        };
        for (int i = 0; i < Colors.Length; i++)
        {
            uint value = palette[i];
            var brush = new SolidColorBrush(Color.FromArgb((byte)(value > 0xFFFFFF ? value >> 24 : 255),
                (byte)(value >> 16), (byte)(value >> 8), (byte)value));
            brush.Freeze();
            resources[Colors[i]] = brush;
        }
        var backgroundColor = ((SolidColorBrush)resources["Background"]).Color;
        resources["WallpaperFadeTop"] = Color.FromArgb(238, backgroundColor.R, backgroundColor.G, backgroundColor.B);
        resources["WallpaperFadeMiddle"] = Color.FromArgb(137, backgroundColor.R, backgroundColor.G, backgroundColor.B);
        resources["WallpaperFadeBottom"] = Color.FromArgb(229, backgroundColor.R, backgroundColor.G, backgroundColor.B);

        resources[SystemColors.WindowBrushKey] = resources["Background"];
        resources[SystemColors.WindowTextBrushKey] = resources["Ink"];
        resources[SystemColors.ControlBrushKey] = resources["Control"];
        resources[SystemColors.ControlTextBrushKey] = resources["Ink"];
        resources[SystemColors.MenuBrushKey] = resources["Surface"];
        resources[SystemColors.MenuTextBrushKey] = resources["Ink"];
        resources[SystemColors.HighlightBrushKey] = resources["Mint"];
        resources[SystemColors.HighlightTextBrushKey] = resources["DarkInk"];
        resources[SystemColors.InactiveSelectionHighlightBrushKey] = resources["SelectedSurface"];
        resources[SystemColors.InactiveSelectionHighlightTextBrushKey] = resources["Ink"];

        foreach (Window window in Application.Current.Windows)
            ApplyCaption(window);
    }

    public static void ApplyCaption(Window window)
    {
        IntPtr handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero)
            return;

        const int immersiveDarkMode = 20;
        const int captionColor = 35;
        const int captionTextColor = 36;
        int dark = applied is LauncherTheme theme && IsLight(theme) ? 0 : 1;
        DwmSetWindowAttribute(handle, immersiveDarkMode, ref dark, sizeof(int));

        if (window.TryFindResource("Surface") is SolidColorBrush surface &&
            window.TryFindResource("Ink") is SolidColorBrush ink)
        {
            int background = ToColorRef(surface.Color);
            int foreground = ToColorRef(ink.Color);
            DwmSetWindowAttribute(handle, captionColor, ref background, sizeof(int));
            DwmSetWindowAttribute(handle, captionTextColor, ref foreground, sizeof(int));
        }
    }

    private static int ToColorRef(Color color) => color.R | (color.G << 8) | (color.B << 16);

    public static void Enter(FrameworkElement element, int milliseconds = 150)
    {
        element.BeginAnimation(UIElement.OpacityProperty, null);
        if (!AnimationsEnabled)
            return;

        element.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.30, element.Opacity,
            TimeSpan.FromMilliseconds(milliseconds))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        });
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
}
