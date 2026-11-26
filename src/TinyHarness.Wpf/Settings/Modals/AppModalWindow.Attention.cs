using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace TinyHarness.Wpf.Settings;

public sealed partial class AppModalWindow
{
    private HwndSource? ownerAttentionSource;
    private DispatcherTimer? attentionReset;
    private long? lastAttentionTime;
    private double? attentionOriginLeft;
    private AdornerLayer? attentionLayer;
    private AttentionOutline? attentionOutline;

    private void AttachOwnerAttention()
    {
        if (ownerHandle == IntPtr.Zero) return;
        ownerAttentionSource = HwndSource.FromHwnd(ownerHandle);
        ownerAttentionSource?.AddHook(OnOwnerAttentionMessage);
    }

    private void DetachOwnerAttention()
    {
        if (ownerAttentionSource is { IsDisposed: false }) ownerAttentionSource.RemoveHook(OnOwnerAttentionMessage);
        ownerAttentionSource = null;
    }

    private IntPtr OnOwnerAttentionMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        var mouseMessage = message == 0x0020 ? (int)((lParam.ToInt64() >> 16) & 0xffff) : message;
        if (closed || !IsVisible || IsWindowEnabled(ownerHandle) ||
            mouseMessage is not (0x0201 or 0x0203 or 0x0204 or 0x0206 or 0x0207 or 0x0209 or 0x020b or 0x020d or
                0x00a1 or 0x00a3 or 0x00a4 or 0x00a6 or 0x00a7 or 0x00a9 or 0x00ab or 0x00ad)) return IntPtr.Zero;
        // 禁用宿主的真实点击经 WM_SETCURSOR/HTERROR 到达；也拦住后台自动化投递的直接点击。
        // 接管默认处理，避免 DefWindowProc 再响一次，或连续点击绕过节流。
        RequestAttention();
        handled = true;
        return new IntPtr(1);
    }

    private void RequestAttention()
    {
        if (closed || !IsVisible) return;
        if (OwnedWindows.OfType<AppModalWindow>().LastOrDefault(window => window.IsVisible && !window.closed) is { } nested)
        {
            nested.RequestAttention();
            return;
        }
        if (!IsEnabled || !IsWindowEnabled(new WindowInteropHelper(this).Handle)) return;
        var now = Environment.TickCount64;
        if (lastAttentionTime is { } previous && now - previous < 800) return;
        lastAttentionTime = now;
        StopAttention();
        PlayAttentionSound();
        if (TryFindResource(SystemParameters.ClientAreaAnimationKey) is true)
        {
            var left = Left;
            attentionOriginLeft = left;
            var animation = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(300), FillBehavior = FillBehavior.HoldEnd };
            foreach (var (offset, milliseconds) in new[] { (0d, 0), (-6d, 50), (5d, 100), (-3d, 150), (2d, 200), (0d, 300) })
                animation.KeyFrames.Add(new LinearDoubleKeyFrame(left + offset, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(milliseconds))));
            animation.Completed += (_, _) => StopAttention();
            BeginAnimation(LeftProperty, animation);
        }
        else if (AdornerLayer.GetAdornerLayer(Card) is { } layer)
        {
            attentionLayer = layer;
            attentionOutline = new AttentionOutline(Card) { IsHitTestVisible = false };
            layer.Add(attentionOutline);
        }
        attentionReset = new DispatcherTimer(DispatcherPriority.Render, Dispatcher) { Interval = TimeSpan.FromMilliseconds(320) };
        attentionReset.Tick += (_, _) => StopAttention();
        attentionReset.Start();
    }

    private void StopAttention()
    {
        if (attentionReset is null) return;
        attentionReset.Stop();
        attentionReset = null;
        // WM_MOVE 会把动画位置写回基础值；移除动画前先恢复真实起点。
        if (attentionOriginLeft is { } left) SetCurrentValue(LeftProperty, left);
        attentionOriginLeft = null;
        BeginAnimation(LeftProperty, null);
        if (attentionOutline is not null) attentionLayer?.Remove(attentionOutline);
        attentionOutline = null;
        attentionLayer = null;
    }

    private sealed class AttentionOutline(FrameworkElement target) : Adorner(target)
    {
        protected override void OnRender(DrawingContext drawingContext)
        {
            var brush = (Brush)target.FindResource("TinyHarness.Accent");
            drawingContext.DrawRectangle(null, new Pen(brush, 2),
                new Rect(1, 1, Math.Max(0, target.ActualWidth - 2), Math.Max(0, target.ActualHeight - 2)));
        }
    }

    internal static void PlayAttentionSound() => MessageBeep(0);

    [DllImport("user32.dll")] private static extern bool MessageBeep(uint type);
}
