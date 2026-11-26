using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;

namespace TinyHarness.Wpf.Infrastructure;

public static partial class ScrollWheelRouter
{
    private static readonly DependencyProperty DocumentScrollProperty = DependencyProperty.RegisterAttached(
        "DocumentScroll", typeof(DocumentScrollSession), typeof(ScrollWheelRouter), new PropertyMetadata(null));

    internal static DocumentScrollSession? CaptureDocumentScroll(FlowDocumentScrollViewer document)
    {
        document.ApplyTemplate();
        if (document.Template?.FindName("PART_ContentHost", document) is not ScrollViewer viewer || viewer.ViewportHeight <= 0) return null;
        return new DocumentScrollSession(document, viewer);
    }

    internal sealed class DocumentScrollSession : IDisposable
    {
        private readonly FlowDocumentScrollViewer document;
        private readonly ScrollViewer viewer;
        private readonly ScrollContentPresenter? content;
        private readonly DispatcherTimer timer;
        private readonly Stopwatch elapsed = new();
        private readonly double amount;
        private readonly bool animate;
        private double start, target, requested;
        private int direction;

        internal DocumentScrollSession(FlowDocumentScrollViewer document, ScrollViewer viewer)
        {
            this.document = document; this.viewer = viewer;
            content = viewer.Template?.FindName("PART_ScrollContentPresenter", viewer) as ScrollContentPresenter;
            var text = document.Document;
            var lineHeight = double.IsFinite(text.LineHeight) ? text.LineHeight : text.FontFamily.LineSpacing * text.FontSize;
            var lines = SystemParameters.WheelScrollLines;
            // 富文本的 extent/viewport/offset 已是 DIP；每次展开捕获一次，不再次乘 DPI 或在滚轮中重新计算。
            var density = Math.Max(1.5, 1 + Math.Clamp(Math.Log2(Math.Max(1, viewer.ExtentHeight / viewer.ViewportHeight)), 0, 3) * .3);
            amount = lines < 0 ? viewer.ViewportHeight : lines == 0 ? 0
                : Math.Min(lineHeight * lines * density, Math.Min(viewer.ViewportHeight * .42, lineHeight * 8));
            animate = SystemParameters.ClientAreaAnimation;
            timer = new DispatcherTimer(DispatcherPriority.Render, viewer.Dispatcher) { Interval = TimeSpan.FromMilliseconds(16) };
            timer.Tick += Tick;
            document.MouseLeave += Leave;
            if (content is not null) content.MouseLeave += Leave;
            viewer.PreviewMouseDown += MouseDown;
            viewer.ScrollChanged += ScrollChanged;
            viewer.SetValue(DocumentScrollProperty, this);
        }

        internal bool TryScroll(MouseWheelEventArgs e)
        {
            if (!IsContentSource(e.OriginalSource as DependencyObject)) { Stop(); return false; }
            var offset = viewer.VerticalOffset;
            if (viewer.ScrollableHeight <= 0 || viewer.VerticalScrollBarVisibility == ScrollBarVisibility.Disabled) return false;
            if (!timer.IsEnabled && (e.Delta > 0 ? offset <= 0 : offset >= viewer.ScrollableHeight)) return false;
            if (amount == 0) return true;
            var nextDirection = Math.Sign(e.Delta);
            // 同向合并尚未完成的目标；反向从当前可见位置开始，不等待旧动画。
            var origin = timer.IsEnabled && direction == nextDirection ? target : offset;
            target = Math.Clamp(origin - e.Delta / 120.0 * amount, 0, viewer.ScrollableHeight);
            start = offset; direction = nextDirection; requested = offset;
            if (!animate) { Stop(); viewer.ScrollToVerticalOffset(target); }
            else { elapsed.Restart(); timer.Start(); }
            return true;
        }

        private bool IsContentSource(DependencyObject? source)
        {
            for (var current = source; current is not null; current = GetParent(current))
            {
                if (current is ScrollBar) return false;
                if (ReferenceEquals(current, document.Document) || ReferenceEquals(current, content) || ReferenceEquals(current, viewer)) return true;
                if (ReferenceEquals(current, document)) return false;
            }
            return false;
        }

        private void Tick(object? sender, EventArgs e)
        {
            var progress = Math.Min(1, elapsed.Elapsed.TotalMilliseconds / 140);
            var eased = 1 - Math.Pow(1 - progress, 3);
            requested = Math.Clamp(start + (target - start) * eased, 0, viewer.ScrollableHeight);
            viewer.ScrollToVerticalOffset(requested);
            if (progress >= 1) Stop();
        }

        private void ScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            if (timer.IsEnabled && e.VerticalChange != 0 && Math.Abs(viewer.VerticalOffset - requested) > 1) Stop();
        }
        private void Leave(object sender, MouseEventArgs e) => Stop();
        private void MouseDown(object sender, MouseButtonEventArgs e) => Stop();
        private void Stop() { timer.Stop(); elapsed.Stop(); }

        public void Dispose()
        {
            Stop(); timer.Tick -= Tick;
            document.MouseLeave -= Leave;
            if (content is not null) content.MouseLeave -= Leave;
            viewer.PreviewMouseDown -= MouseDown; viewer.ScrollChanged -= ScrollChanged;
            if (ReferenceEquals(viewer.GetValue(DocumentScrollProperty), this)) viewer.ClearValue(DocumentScrollProperty);
        }
    }
}
