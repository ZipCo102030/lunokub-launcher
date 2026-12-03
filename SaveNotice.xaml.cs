using System;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Lunokub;

public partial class SaveNotice : UserControl
{
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(2400) };
    private readonly TranslateTransform slide = new();
    private int revision;

    public SaveNotice()
    {
        InitializeComponent();
        RenderTransform = slide;
        timer.Tick += Dismiss;
        Unloaded += (_, _) =>
        {
            timer.Stop();
            revision++;
            Visibility = Visibility.Collapsed;
        };
    }

    internal void Show(string message)
    {
        timer.Stop();
        revision++;
        BeginAnimation(OpacityProperty, null);
        slide.BeginAnimation(TranslateTransform.YProperty, null);
        Message.Text = message;
        Visibility = Visibility.Visible;
        timer.Start();
        if (LauncherAppearance.AnimationsEnabled)
        {
            LauncherAppearance.Enter(this, 145);
            slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(8, 0,
                TimeSpan.FromMilliseconds(145))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            });
        }
        (UIElementAutomationPeer.FromElement(Message) ?? UIElementAutomationPeer.CreatePeerForElement(Message))
            ?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void Dismiss(object? sender, EventArgs e)
    {
        timer.Stop();
        if (!LauncherAppearance.AnimationsEnabled)
        {
            Visibility = Visibility.Collapsed;
            return;
        }

        int current = revision;
        var fade = new DoubleAnimation(Opacity, 0, TimeSpan.FromMilliseconds(135));
        fade.Completed += (_, _) =>
        {
            if (current != revision)
                return;
            Visibility = Visibility.Collapsed;
            BeginAnimation(OpacityProperty, null);
        };
        BeginAnimation(OpacityProperty, fade);
    }
}
