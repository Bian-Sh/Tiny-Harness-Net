using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace TinyHarness.Wpf.Settings;

/// <summary>两个排序列表共用拖拽阈值、边缘滚动和插入线。</summary>
internal sealed class SettingsOrderDrag<T>(ItemsControl list, Func<ScrollViewer?> scroll, Func<T[]> items, Func<T, int, bool> move, string rowName)
    where T : class
{
    private Thumb? handle;
    private FrameworkElement? row;
    private T[]? snapshot;
    private T? item;
    private int target;
    private double distance;
    private AdornerLayer? layer;
    private Adorner? insertionLine;

    internal void Start(object sender, DragStartedEventArgs e)
    {
        if (sender is not Thumb { DataContext: T current } thumb) return;
        handle = thumb;
        item = current;
        snapshot = items(); target = Array.IndexOf(snapshot, item); distance = 0;
        for (var parent = VisualTreeHelper.GetParent(handle); parent is not null; parent = VisualTreeHelper.GetParent(parent))
            if (parent is FrameworkElement element && element.Name == rowName) { row = element; break; }
        if (row is not null) row.Opacity = .55;
        thumb.Focus();
        e.Handled = true;
    }

    internal void Delta(DragDeltaEventArgs e)
    {
        if (snapshot is null || row is null || item is null || target < 0) return;
        if (!snapshot.SequenceEqual(items())) { Cancel(); return; }
        distance = Math.Max(distance, Math.Abs(e.VerticalChange));
        if (distance < SystemParameters.MinimumVerticalDragDistance) return;
        var pointer = row.TranslatePoint(new Point(0, row.ActualHeight / 2), list).Y + e.VerticalChange;
        if (scroll() is { } viewport)
        {
            var y = list.TranslatePoint(new Point(0, pointer), viewport).Y;
            if (y < 18) viewport.ScrollToVerticalOffset(viewport.VerticalOffset - 12);
            else if (y > viewport.ViewportHeight - 18) viewport.ScrollToVerticalOffset(viewport.VerticalOffset + 12);
        }
        list.UpdateLayout();
        var index = snapshot.Length;
        double lineY = 0;
        for (var n = 0; n < snapshot.Length; n++)
        {
            if (list.ItemContainerGenerator.ContainerFromIndex(n) is not FrameworkElement container) continue;
            var top = container.TranslatePoint(new Point(), list).Y;
            lineY = top + container.ActualHeight;
            if (pointer < top + container.ActualHeight / 2) { index = n; lineY = top; break; }
        }
        var source = Array.IndexOf(snapshot, item);
        target = Math.Clamp(index > source ? index - 1 : index, 0, snapshot.Length - 1);
        ClearLine();
        if (target != source && AdornerLayer.GetAdornerLayer(list) is { } next)
        {
            layer = next;
            insertionLine = new InsertionLine(list, lineY, (Brush?)list.TryFindResource("TinyHarness.Settings.AccentBrush") ?? Brushes.DodgerBlue);
            layer.Add(insertionLine);
        }
        e.Handled = true;
    }

    internal void Complete(DragCompletedEventArgs e)
    {
        var current = item; var index = target;
        var commit = !e.Canceled && distance >= SystemParameters.MinimumVerticalDragDistance && snapshot?.SequenceEqual(items()) == true;
        Reset();
        if (commit && current is not null) move(current, index);
        e.Handled = true;
    }

    internal void HandleEscape(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && handle is not null) { Cancel(); e.Handled = true; }
    }

    internal void HandleKey(object sender, KeyEventArgs e)
    {
        HandleEscape(e);
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (Keyboard.Modifiers != ModifierKeys.Alt || key is not (Key.Up or Key.Down) || sender is not Thumb { DataContext: T current }) return;
        var source = Array.IndexOf(items(), current);
        var index = source + (key == Key.Up ? -1 : 1);
        if (source >= 0 && move(current, index))
        {
            list.UpdateLayout();
            if (list.ItemContainerGenerator.ContainerFromIndex(index) is DependencyObject container) FindHandle(container)?.Focus();
        }
        e.Handled = true;
    }

    internal void Cancel() { handle?.CancelDrag(); Reset(); }
    private void ClearLine()
    {
        if (insertionLine is not null) layer?.Remove(insertionLine);
        layer = null; insertionLine = null;
    }

    private void Reset()
    {
        ClearLine();
        if (row is not null) row.Opacity = 1;
        row = null; handle = null; snapshot = null; item = null;
    }

    private static Thumb? FindHandle(DependencyObject root)
    {
        if (root is Thumb thumb) return thumb;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (FindHandle(VisualTreeHelper.GetChild(root, i)) is { } child) return child;
        return null;
    }

    private sealed class InsertionLine(UIElement element, double y, Brush brush) : Adorner(element)
    {
        protected override void OnRender(DrawingContext context) =>
            context.DrawLine(new Pen(brush, 2), new Point(1, y), new Point(Math.Max(1, AdornedElement.RenderSize.Width - 1), y));

        protected override HitTestResult? HitTestCore(PointHitTestParameters hitTestParameters) => null;
    }
}
