using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace TinyHarness.Wpf.Theming;

/// <summary>弹出层以自身HWND管理材质，不借用宿主Window的成功状态。</summary>
public static class PopupMaterialSupport
{
    private static readonly DependencyProperty TrackedProperty = DependencyProperty.RegisterAttached("Tracked", typeof(bool), typeof(PopupMaterialSupport), new PropertyMetadata(false));
    private static readonly DependencyProperty StateProperty = DependencyProperty.RegisterAttached("State", typeof(PopupState), typeof(PopupMaterialSupport));
    private static bool initialized;

    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
        "Enabled", typeof(bool), typeof(PopupMaterialSupport), new PropertyMetadata(false, (target, args) =>
        { if ((bool)args.NewValue && target is Popup popup) Track(popup); }));
    public static void SetEnabled(DependencyObject target, bool value) => target.SetValue(EnabledProperty, value);
    public static bool GetEnabled(DependencyObject target) => (bool)target.GetValue(EnabledProperty);
    public static readonly DependencyProperty ReadingSurfaceProperty = DependencyProperty.RegisterAttached(
        "ReadingSurface", typeof(bool), typeof(PopupMaterialSupport), new PropertyMetadata(false));
    public static void SetReadingSurface(DependencyObject target, bool value) => target.SetValue(ReadingSurfaceProperty, value);
    public static bool GetReadingSurface(DependencyObject target) => (bool)target.GetValue(ReadingSurfaceProperty);

    public static void Initialize()
    {
        if (initialized) return;
        initialized = true;
        EventManager.RegisterClassHandler(typeof(ContextMenu), ContextMenu.OpenedEvent, new RoutedEventHandler((sender, _) =>
        {
            var menu = (ContextMenu)sender;
            Connect(menu, ThemeService.ForOwner(menu.PlacementTarget));
        }), true);
        EventManager.RegisterClassHandler(typeof(ToolTip), ToolTip.OpenedEvent, new RoutedEventHandler((sender, _) =>
        {
            var toolTip = (ToolTip)sender;
            Connect(toolTip, ThemeService.ForOwner(toolTip.PlacementTarget));
        }), true);
    }

    private static void Track(Popup popup)
    {
        if ((bool)popup.GetValue(TrackedProperty)) return;
        popup.SetValue(TrackedProperty, true);
        void ApplyTheme()
        {
            if (popup.Child is FrameworkElement root) Connect(root, ThemeService.ForOwner(popup.PlacementTarget ?? popup.TemplatedParent ?? popup));
        }
        popup.Opened += (_, _) => ApplyTheme();
        popup.Closed += (_, _) => { if (popup.Child is FrameworkElement root && root.GetValue(StateProperty) is PopupState state) state.Detach(); };
        if (popup.IsOpen) ApplyTheme();
    }

    internal static void Connect(FrameworkElement root, ThemeService? theme = null)
    {
        if (root.GetValue(StateProperty) is PopupState) return;
        if (PresentationSource.FromVisual(root) is HwndSource source)
        {
            if (WindowsVersion.IsWindows10 && !source.UsesPerPixelOpacity && GetReadingSurface(root))
            {
                var frame = root as Border ?? (root as UserControl)?.Content as Border;
                if (frame is not null && frame.BorderThickness == new Thickness(0)) WindowChromeSupport.ApplyFloatingOutline(frame);
            }
            var state = new PopupState(root, source, theme ?? ThemeService.Current);
            root.SetValue(StateProperty, state);
            state.Apply();
        }
        else root.Dispatcher.BeginInvoke(() =>
        {
            if (root.IsVisible && PresentationSource.FromVisual(root) is HwndSource) Connect(root, theme);
        }, DispatcherPriority.Loaded);
    }

    private sealed class PopupState
    {
        private readonly FrameworkElement root;
        private readonly HwndSource source;
        private readonly ThemeService theme;
        private readonly object originalScope;
        private readonly object? originalSurface;
        private readonly Dictionary<object, object> originalResources;
        private readonly HashSet<string> changedTextKeys = [];
        private readonly SolidColorBrush surface = new();
        private readonly SolidColorBrush colorSource = new();
        private bool active;
        private bool keeping;
        private bool detached;

        public PopupState(FrameworkElement root, HwndSource source, ThemeService theme)
        {
            this.root = root; this.source = source; this.theme = theme;
            originalScope = root.ReadLocalValue(MaterialSurface.IsScopeProperty);
            originalSurface = root.Resources.Contains("TinyHarness.PopupSurface") ? root.Resources["TinyHarness.PopupSurface"] : null;
            originalResources = root.Resources.Keys.Cast<object>().ToDictionary(key => key, key => root.Resources[key]);
            // 与主题共享画刷一样用绑定阻止模板密封时冻结。
            BindingOperations.SetBinding(surface, SolidColorBrush.ColorProperty, new Binding(nameof(SolidColorBrush.Color)) { Source = colorSource });
            root.Resources["TinyHarness.PopupSurface"] = surface;
            MaterialSurface.SetIsScope(root, true);
            root.Unloaded += OnUnloaded;
            theme.Changed += OnThemeChanged;
        }

        private void OnThemeChanged(object? sender, EventArgs args) => Apply();
        private void OnUnloaded(object sender, RoutedEventArgs args) => Detach();

        public void Apply()
        {
            if (detached || source.IsDisposed) return;
            var previous = active;
            // 分层Popup保留原淡入和输入语义；不能把DWM对逐像素窗口的未证实结果宣称成磨砂。
            active = theme.Options.GlassEnabled && theme.SupportsGlass && !source.UsesPerPixelOpacity && (active || theme.TryEnableBackdrop(source.Handle));
            var status = active ? "native-enabled" : !theme.Options.GlassEnabled ? "disabled" : theme.IsHighContrast ? "high-contrast" : !theme.SupportsGlass ? "unsupported" : source.UsesPerPixelOpacity ? "layered-window-fallback" : "native-failed";
            if (previous && !active) AcrylicHelper.DisableBackdrop(source.Handle);
            root.SetValue(ThemeService.GlassActiveProperty, active);
            root.SetValue(ThemeService.BackdropStatusProperty, status);
            var designBackground = (Color)ColorConverter.ConvertFromString(theme.Options.Background);
            Color? ResourceColor(string key) => ((Application.Current?.TryFindResource(key) ?? root.TryFindResource(key)) as SolidColorBrush)?.Color;
            var solid = ResourceColor("TinyHarness.SolidSurface") ?? (theme.IsHighContrast ? SystemColors.WindowColor : (Color)ColorConverter.ConvertFromString(theme.Options.BackgroundAlt));
            var dialog = ResourceColor("TinyHarness.DialogSurface") ?? Color.FromArgb((byte)Math.Round(255 * (0.08 + 0.92 * theme.Options.Opacity)), designBackground.R, designBackground.G, designBackground.B);
            colorSource.Color = active ? dialog : solid;
            theme.ApplyLocalTextPalette(root.Resources, ThemeTextContrast.Background(colorSource.Color, designBackground, active));
            changedTextKeys.UnionWith(theme.LocalTextResourceKeys(root.Resources));
            if (GetReadingSurface(root) && !source.UsesPerPixelOpacity) AcrylicHelper.TryRoundPopup(source.Handle);
            AcrylicHelper.SetDarkMode(source.Handle, ThemeService.Luminance(solid) < .179);
            // 分层窗口的透明边缘和阴影留白不能被实色清屏覆盖；回退只落在内容面。
            source.CompositionTarget.BackgroundColor = active || source.UsesPerPixelOpacity ? Colors.Transparent : solid;
            var keep = active && theme.Options.KeepGlassWhenInactive;
            if (keep != keeping)
            {
                if (keep) source.AddHook(OnMessage); else source.RemoveHook(OnMessage);
                keeping = keep;
                _ = DefWindowProc(source.Handle, 0x0086, keep ? new IntPtr(1) : IntPtr.Zero, new IntPtr(-1));
            }
        }

        private IntPtr OnMessage(IntPtr handle, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (!keeping || message != 0x0086) return IntPtr.Zero;
            handled = true;
            return DefWindowProc(handle, message, new IntPtr(1), new IntPtr(-1));
        }

        public void Detach()
        {
            if (detached) return;
            detached = true;
            theme.Changed -= OnThemeChanged;
            root.Unloaded -= OnUnloaded;
            if (!source.IsDisposed)
            {
                if (keeping) source.RemoveHook(OnMessage);
                if (active) AcrylicHelper.DisableBackdrop(source.Handle);
            }
            active = keeping = false;
            root.SetValue(ThemeService.GlassActiveProperty, false);
            root.SetValue(ThemeService.BackdropStatusProperty, "closed");
            root.ClearValue(StateProperty);
            if (originalSurface is null) root.Resources.Remove("TinyHarness.PopupSurface"); else root.Resources["TinyHarness.PopupSurface"] = originalSurface;
            // 只移除本次材质连接添加的字色资源，保留原Popup资源域。
            foreach (var key in changedTextKeys)
                if (originalResources.TryGetValue(key, out var original)) root.Resources[key] = original;
                else root.Resources.Remove(key);
            theme.ReleaseLocalTextPalette(root.Resources);
            if (ReferenceEquals(originalScope, DependencyProperty.UnsetValue)) root.ClearValue(MaterialSurface.IsScopeProperty); else root.SetValue(MaterialSurface.IsScopeProperty, originalScope);
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr DefWindowProc(IntPtr handle, int message, IntPtr wParam, IntPtr lParam);
}
