using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace TinyHarness.Wpf.Infrastructure;

/// <summary>管理页内层优先消费滚轮，只有方向边界才交给外层，避免同一事件重复滚动。</summary>
public static partial class ScrollWheelRouter
{
    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(ScrollWheelRouter), new PropertyMetadata(false, OnIsEnabledChanged));

    public static bool GetIsEnabled(DependencyObject element) => (bool)element.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject element, bool value) => element.SetValue(IsEnabledProperty, value);

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UIElement element) return;
        if ((bool)e.OldValue) element.PreviewMouseWheel -= OnPreviewMouseWheel;
        if ((bool)e.NewValue) element.PreviewMouseWheel += OnPreviewMouseWheel;
    }

    private static void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
        => Route((DependencyObject)sender, e);

    internal static void Route(DependencyObject scope, MouseWheelEventArgs e)
    {
        if (e.Handled || e.Delta == 0 || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) return;
        for (var current = e.OriginalSource as DependencyObject; current != null; current = GetParent(current))
        {
            // 富文本的逻辑祖先跳过模板内层滚动器，正文与普通视觉内容仍共用同一消费规则。
            var viewer = current as ScrollViewer ?? (current is FlowDocumentScrollViewer document
                ? document.Template?.FindName("PART_ContentHost", document) as ScrollViewer : null);
            if (viewer?.GetValue(DocumentScrollProperty) is DocumentScrollSession smooth && smooth.TryScroll(e))
            {
                e.Handled = true;
                return;
            }
            if (viewer is not null && viewer.VerticalScrollBarVisibility != ScrollBarVisibility.Disabled
                && viewer.ScrollableHeight > 0 && (e.Delta > 0 ? viewer.VerticalOffset > 0 : viewer.VerticalOffset < viewer.ScrollableHeight))
            {
                var lines = SystemParameters.WheelScrollLines;
                // 系统配置为零时不滚动；负数表示一次一页。
                if (lines == 0) { e.Handled = true; return; }
                var amount = lines < 0 ? viewer.ViewportHeight
                    : lines * (viewer.CanContentScroll ? 1 : Math.Max(12, viewer.FontSize + 4));
                viewer.ScrollToVerticalOffset(Math.Clamp(viewer.VerticalOffset - e.Delta / 120.0 * amount, 0, viewer.ScrollableHeight));
                e.Handled = true;
                return;
            }
            if (ReferenceEquals(current, scope)) break;
        }
    }

    private static DependencyObject? GetParent(DependencyObject element) => element switch
    {
        Visual or Visual3D => VisualTreeHelper.GetParent(element),
        FrameworkContentElement content => content.Parent,
        _ => LogicalTreeHelper.GetParent(element)
    };
}
