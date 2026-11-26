using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace TinyHarness.Wpf.Theming;

/// <summary>通过系统 DWM 应用统一 Acrylic，调用失败时回退实色背景。</summary>
public static class AcrylicHelper
{
    private const int DWMWA_NCRENDERING_POLICY = 2;
    private const int DWMNCRP_ENABLED = 2;
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
    private const int DWMSBT_NONE = 1;
    private const int DWMSBT_TRANSIENTWINDOW = 3;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(
        IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);

    public static void SetDarkMode(Window window, bool enabled) => SetDarkMode(new WindowInteropHelper(window).EnsureHandle(), enabled);
    public static void SetDarkMode(IntPtr handle, bool enabled) => TrySetAttribute(handle, DWMWA_USE_IMMERSIVE_DARK_MODE, enabled ? 1 : 0);
    internal static bool TryRoundPopup(IntPtr handle) => TrySetAttribute(handle, 33, 2);

    /// <summary>
    /// 启用磨砂材质：Windows 11 22H2+ 用系统 DWM 材质；更旧的 Windows 10 / Windows 11 21H2
    /// 只能走 SetWindowCompositionAttribute 的 AccentPolicy 亚克力路径（拖动时有轻微迟滞，属系统实现限制）。
    /// </summary>
    public static bool TryEnableAcrylic(Window window) => TryEnableAcrylic(new WindowInteropHelper(window).EnsureHandle());
    public static bool TryEnableAcrylic(IntPtr handle) => TryEnableAcrylic(handle, IsWindows11_22H2OrLater());
    internal static bool TryEnableAcrylic(IntPtr handle, bool modern)
    {
        if (!modern) return SetAccentState(handle, ACCENT_ENABLE_ACRYLICBLURBEHIND);
        if (handle == IntPtr.Zero) return false;
        try
        {
            // Popup没有WindowChrome；先开启非客户区绘制，否则材质API成功也会显示实色。
            var margins = new Margins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
            return TrySetAttribute(handle, DWMWA_NCRENDERING_POLICY, DWMNCRP_ENABLED)
                && DwmExtendFrameIntoClientArea(handle, ref margins) >= 0
                && TrySetAttribute(handle, DWMWA_SYSTEMBACKDROP_TYPE, DWMSBT_TRANSIENTWINDOW);
        }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Margins { public int Left, Right, Top, Bottom; }
    [DllImport("dwmapi.dll", PreserveSig = true)] private static extern int DwmExtendFrameIntoClientArea(IntPtr handle, ref Margins margins);

    public static void DisableBackdrop(Window window) => DisableBackdrop(new WindowInteropHelper(window).Handle);
    public static void DisableBackdrop(IntPtr handle)
    {
        if (handle == IntPtr.Zero) return;
        if (IsWindows11_22H2OrLater())
            TrySetAttribute(handle, DWMWA_SYSTEMBACKDROP_TYPE, DWMSBT_NONE);
        else
            SetAccentState(handle, ACCENT_DISABLED);
    }

    // ── Windows 10 / 旧版 Windows 11 亚克力回退路径 ──────────────────
    private const int WCA_ACCENT_POLICY = 19;
    private const int ACCENT_DISABLED = 0;
    private const int ACCENT_ENABLE_ACRYLICBLURBEHIND = 4;
    // 亚克力要求 GradientColor 的 alpha ≥ 1 才会真正出模糊；主题色由 WPF 叠色层负责，这里只留近乎全透明的白。
    private const uint ACCENT_TINT_COLOR = 0x01FFFFFF;

    [StructLayout(LayoutKind.Sequential)]
    private struct AccentPolicy
    {
        public int AccentState;
        public int AccentFlags;
        public uint GradientColor;
        public int AnimationId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowCompositionAttributeData
    {
        public int Attribute;
        public IntPtr Data;
        public int SizeOfData;
    }

    [DllImport("user32.dll")]
    private static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);

    private static bool SetAccentState(IntPtr hwnd, int accentState)
    {
        try
        {
            if (hwnd == IntPtr.Zero) return false;
            var accent = new AccentPolicy
            {
                AccentState = accentState,
                AccentFlags = 2,
                GradientColor = accentState == ACCENT_DISABLED ? 0u : ACCENT_TINT_COLOR
            };
            var size = Marshal.SizeOf<AccentPolicy>();
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(accent, buffer, false);
                var data = new WindowCompositionAttributeData { Attribute = WCA_ACCENT_POLICY, Data = buffer, SizeOfData = size };
                return SetWindowCompositionAttribute(hwnd, ref data) != 0;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
    }

    private static readonly DependencyProperty BackgroundGlassStateProperty = DependencyProperty.RegisterAttached(
        "BackgroundGlassState",typeof(BackgroundGlassState),typeof(AcrylicHelper),new PropertyMetadata(null));

    /// <summary>保持非客户区材质的活跃绘制，不发送 WM_ACTIVATE、不改变输入焦点。</summary>
    public static bool SetKeepGlassWhenInactive(Window window,bool enabled)
    {
        var state=(BackgroundGlassState?)window.GetValue(BackgroundGlassStateProperty);
        if(!enabled)
        {
            window.ClearValue(BackgroundGlassStateProperty);
            state?.Detach(restore:true);
            return false;
        }
        if(state is null)
        {
            var source=HwndSource.FromHwnd(new WindowInteropHelper(window).EnsureHandle());
            if(source is null) return false;
            state=new BackgroundGlassState(window,source);
            window.SetValue(BackgroundGlassStateProperty,state);
        }
        state.Refresh();
        return true;
    }

    public static bool IsKeepingGlassWhenInactive(Window window) => window.GetValue(BackgroundGlassStateProperty) is BackgroundGlassState;

    private sealed class BackgroundGlassState
    {
        private readonly Window window;
        private readonly HwndSource source;
        private bool detached;
        public BackgroundGlassState(Window window,HwndSource source)
        {
            this.window=window;this.source=source;
            source.AddHook(OnMessage);
            window.Deactivated+=OnDeactivated;
            window.Closed+=OnClosed;
        }
        public void Refresh()
        {
            if(!detached && !source.IsDisposed)
                _=DefWindowProc(source.Handle,0x0086,new IntPtr(1),new IntPtr(-1));
        }
        private IntPtr OnMessage(IntPtr hwnd,int message,IntPtr wParam,IntPtr lParam,ref bool handled)
        {
            if(detached || message!=0x0086) return IntPtr.Zero;
            handled=true;
            return DefWindowProc(hwnd,message,new IntPtr(1),new IntPtr(-1));
        }
        private void OnDeactivated(object? sender,EventArgs args) => Refresh();
        private void OnClosed(object? sender,EventArgs args)
        {
            window.ClearValue(BackgroundGlassStateProperty);
            Detach(restore:false);
        }
        public void Detach(bool restore)
        {
            if(detached) return;
            detached=true;
            window.Deactivated-=OnDeactivated;
            window.Closed-=OnClosed;
            if(!source.IsDisposed)
            {
                source.RemoveHook(OnMessage);
                if(restore) _=DefWindowProc(source.Handle,0x0086,window.IsActive ? new IntPtr(1) : IntPtr.Zero,new IntPtr(-1));
            }
        }
    }
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern IntPtr DefWindowProc(IntPtr hwnd,int message,IntPtr wParam,IntPtr lParam);
    private static bool TrySetAttribute(IntPtr hwnd, int attribute, int value)
    {
        try
        {
            if (hwnd == IntPtr.Zero) return false;
            return DwmSetWindowAttribute(hwnd, attribute, ref value, Marshal.SizeOf<int>()) >= 0;
        }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
    }

    public static bool IsWindows11_22H2OrLater() =>
        Environment.OSVersion.Platform == PlatformID.Win32NT
        && Environment.OSVersion.Version.Build >= 22621;
}
