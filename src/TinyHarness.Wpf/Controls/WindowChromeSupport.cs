using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Shell;
using TinyHarness.Wpf.Theming;

namespace TinyHarness.Wpf;

/// <summary>沿用 DiskPilot-X 的工作区最大化约束；DWM 统一负责外轮廓，避免边缘越界与重复白边。</summary>
public static class WindowChromeSupport
{
    public static void Attach(Window window, Border frame, bool nativeShadow = false)
    {
        window.SetCurrentValue(Window.WindowStyleProperty, WindowStyle.None);
        if (WindowChrome.GetWindowChrome(window) is null)
            WindowChrome.SetWindowChrome(window, new WindowChrome
            {
                CaptionHeight = 36,
                ResizeBorderThickness = new Thickness(window.ResizeMode == ResizeMode.NoResize ? 0 : 6),
                GlassFrameThickness = new Thickness(-1),
                CornerRadius = new CornerRadius(0),
                UseAeroCaptionButtons = false
            });
        window.UseLayoutRounding = true;
        window.SnapsToDevicePixels = true;
        frame.CornerRadius = new CornerRadius(0);
        frame.BorderThickness = new Thickness(0);
        var legacyToolWindow = WindowsVersion.IsWindows10 && !nativeShadow && !window.AllowsTransparency && window.ResizeMode == ResizeMode.NoResize;
        if (legacyToolWindow) ApplyFloatingOutline(frame);
        var attached = false;
        void ApplyChrome()
        {
            if (attached) return;
            attached = true;
            var handle = new WindowInteropHelper(window).Handle;
            if (nativeShadow || legacyToolWindow)
            {
                // 无边框模态及 Windows 10 固定工具窗显式请求系统阴影，不放开调整大小。
                var nonClientPolicy = 2;
                _ = DwmSetWindowAttribute(handle, 2, ref nonClientPolicy, sizeof(int));
            }
            var source = HwndSource.FromHwnd(handle);
            source?.AddHook(ConstrainMaximize);
            var rounded = 2;
            _ = DwmSetWindowAttribute(handle, 33, ref rounded, sizeof(int));
            var noBorder = unchecked((int)0xFFFFFFFE);
            _ = DwmSetWindowAttribute(handle, 34, ref noBorder, sizeof(int));
            window.Closed += (_, _) => { if (source is { IsDisposed: false }) source.RemoveHook(ConstrainMaximize); };
        }
        window.SourceInitialized += (_, _) => ApplyChrome();
        if (new WindowInteropHelper(window).Handle != IntPtr.Zero) ApplyChrome();
    }

    internal static void ApplyFloatingOutline(Border frame)
    {
        frame.SetResourceReference(Border.BorderBrushProperty, "TinyHarness.FloatingOutline");
        frame.BorderThickness = new Thickness(1);
    }

    private static IntPtr ConstrainMaximize(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != 0x0024) return IntPtr.Zero;
        var monitor = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(MonitorFromWindow(hwnd, 2), ref monitor)) return IntPtr.Zero;
        var bounds = Marshal.PtrToStructure<MinMaxInfo>(lParam);
        bounds.MaxPosition = new NativePoint(monitor.Work.Left - monitor.Monitor.Left, monitor.Work.Top - monitor.Monitor.Top);
        bounds.MaxSize = new NativePoint(monitor.Work.Right - monitor.Work.Left, monitor.Work.Bottom - monitor.Work.Top);
        Marshal.StructureToPtr(bounds, lParam, false);
        // 继续交给 WPF 写入按当前 DPI 换算的最小、最大跟踪尺寸。
        handled = false;
        return IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint(int x, int y) { public int X = x, Y = y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo { public NativePoint Reserved, MaxSize, MaxPosition, MinTrackSize, MaxTrackSize; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MonitorInfo { public int Size; public NativeRect Monitor, Work; public uint Flags; }
    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
}
