using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Animation;
using TinyHarness.Core;
using TinyHarness.Wpf.Localization;

namespace TinyHarness.Wpf;

/// <summary>图标只投影所属会话的真实状态，空闲与完成仍保留固定占位。</summary>
public sealed class ConversationRuntimeIconConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value switch
    {
        TurnState.Running => IconKind.ArrowReset,
        TurnState.AwaitingUser => IconKind.Warning,
        TurnState.Failed => IconKind.ErrorCircle,
        TurnState.Stopped => IconKind.Dismiss,
        _ => IconKind.None
    };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>语言变化重新计算状态文案，不将译文用于执行判断。</summary>
public sealed class ConversationRuntimeTextConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values.FirstOrDefault() is TurnState state ? UiText.Get("Assistant.SessionState." + (state switch
        {
            TurnState.AwaitingUser => "WaitingForUser",
            TurnState.Stopped => "Cancelled",
            _ => state.ToString()
        })) : "";

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        targetTypes.Select(_ => Binding.DoNothing).ToArray();
}

/// <summary>只控制视觉旋转；系统动画资源变化与卸载会立即撤销动画，不推断执行状态。</summary>
public static class ConversationRuntimeMotion
{
    public static readonly DependencyProperty StateProperty = DependencyProperty.RegisterAttached(
        "State", typeof(TurnState), typeof(ConversationRuntimeMotion),
        new PropertyMetadata(TurnState.Idle, Changed));
    public static readonly DependencyProperty AllowAnimationProperty = DependencyProperty.RegisterAttached(
        "AllowAnimation", typeof(bool), typeof(ConversationRuntimeMotion), new PropertyMetadata(true, Changed));
    private static readonly DependencyProperty IsAttachedProperty = DependencyProperty.RegisterAttached(
        "IsAttached", typeof(bool), typeof(ConversationRuntimeMotion), new PropertyMetadata(false));

    public static TurnState GetState(DependencyObject element) => (TurnState)element.GetValue(StateProperty);
    public static void SetState(DependencyObject element, TurnState value) => element.SetValue(StateProperty, value);
    public static bool GetAllowAnimation(DependencyObject element) => (bool)element.GetValue(AllowAnimationProperty);
    public static void SetAllowAnimation(DependencyObject element, bool value) => element.SetValue(AllowAnimationProperty, value);

    private static void Changed(DependencyObject element, DependencyPropertyChangedEventArgs args)
    {
        if (element is not FrameworkElement icon) return;
        if (!(bool)icon.GetValue(IsAttachedProperty))
        {
            icon.SetValue(IsAttachedProperty, true);
            icon.Loaded += Loaded;
            icon.Unloaded += Unloaded;
        }
        Update(icon);
    }

    private static void Loaded(object sender, RoutedEventArgs args) => Update((FrameworkElement)sender);
    private static void Unloaded(object sender, RoutedEventArgs args) => Stop((FrameworkElement)sender);

    private static RotateTransform Stop(FrameworkElement icon)
    {
        if (icon.RenderTransform is not RotateTransform { IsFrozen: false } rotation)
        {
            rotation = new RotateTransform();
            icon.RenderTransform = rotation;
            icon.RenderTransformOrigin = new Point(.5, .5);
        }
        rotation.BeginAnimation(RotateTransform.AngleProperty, null);
        return rotation;
    }

    private static void Update(FrameworkElement icon)
    {
        var rotation = Stop(icon);
        if (icon.IsLoaded && GetState(icon) == TurnState.Running && GetAllowAnimation(icon))
            rotation.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(900))
            { RepeatBehavior = RepeatBehavior.Forever });
    }
}
