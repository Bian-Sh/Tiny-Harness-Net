using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace TinyHarness.Wpf;

internal static class CopyFeedback
{
    private static readonly DependencyProperty TimerProperty = DependencyProperty.RegisterAttached(
        "Timer", typeof(DispatcherTimer), typeof(CopyFeedback));

    public static void Show(object? target)
    {
        if (GetIcon(target) is not { } icon) return;
        Reset(icon);
        icon.SetCurrentValue(AppIcon.KindProperty, IconKind.Checkmark);
        var timer = new DispatcherTimer(DispatcherPriority.Normal, icon.Dispatcher) { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => Reset(icon);
        icon.SetValue(TimerProperty, timer);
        icon.Unloaded += IconUnloaded;
        icon.DataContextChanged += IconRebound;
        timer.Start();
    }

    public static void Reset(object? target)
    {
        if (GetIcon(target) is not { } icon || icon.GetValue(TimerProperty) is not DispatcherTimer timer) return;
        timer.Stop();
        icon.ClearValue(TimerProperty);
        icon.Unloaded -= IconUnloaded;
        icon.DataContextChanged -= IconRebound;
        icon.SetCurrentValue(AppIcon.KindProperty, IconKind.Copy);
    }

    private static void IconUnloaded(object sender, RoutedEventArgs e) => Reset(sender);
    private static void IconRebound(object sender, DependencyPropertyChangedEventArgs e) => Reset(sender);
    private static AppIcon? GetIcon(object? target) => target switch
    {
        AppIcon icon => icon,
        Button { Content: AppIcon icon } => icon,
        MenuItem { Icon: AppIcon icon } => icon,
        _ => null
    };
}
