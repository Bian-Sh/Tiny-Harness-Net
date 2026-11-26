using TinyHarness.Wpf.Localization;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shell;
using TinyHarness.Wpf.Theming;

namespace TinyHarness.Wpf.Settings;

/// <summary>为应用模态提供单一连续材质面，不改变原内容与异步结果。</summary>
public sealed partial class AppModalWindow : Window
{
    private readonly ThemeService theme;
    private readonly Window? owner;
    private readonly IInputElement? returnFocus;
    private readonly SolidColorBrush surface = new();
    private readonly AppModalSize size;
    private readonly bool isMessage;
    private bool restoresOwnerInput;
    private bool restoresNativeOwnerInput;
    private IntPtr ownerHandle;
    private bool closed;
    private bool positioning;
    private bool initialFocusSet;
    private readonly Border Card;
    internal bool IsClosed => closed;

    public AppModalWindow(Window owner, FrameworkElement content, double maxWidth, double maxHeight, bool isMessage, ThemeService? theme = null)
        : this(owner, content, new AppModalSize { Width = isMessage ? maxWidth : null, MaxWidth = maxWidth, MaxHeight = maxHeight, MinHeight = isMessage ? null : 0 }, isMessage, theme) { }

    public AppModalWindow(Window? owner, FrameworkElement content, AppModalSize size, bool isMessage, ThemeService? theme = null)
    {
        size.Validate();
        var work = GetWorkArea(owner);
        size.ValidateContent(content, work.Width - 48, work.Height - 48);
        this.owner = owner;
        this.theme = theme ?? ThemeService.Current;
        this.size = size;
        this.isMessage = isMessage;
        returnFocus = owner is null ? null : FocusManager.GetFocusedElement(owner);
        if (owner is not null) Owner = owner;
        Title = content.Tag as string ?? owner?.Title ?? UiText.Get("Shell.Title");
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = false;
        ShowInTaskbar = false;
        ShowActivated = owner?.IsActive == true;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        Background = Brushes.Transparent;
        SetResourceReference(ForegroundProperty, "TinyHarness.Text");
        SetResourceReference(FontFamilyProperty, "TinyHarness.Settings.FontFamily");
        SetResourceReference(FontSizeProperty, "TinyHarness.FontSize");
        Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/TinyHarness.Wpf;component/Themes/DialogControls.xaml")
        });
        MaterialSurface.SetIsScope(this, true);
        KeyboardNavigation.SetTabNavigation(this, KeyboardNavigationMode.Cycle);
        Card = new Border { Child = content, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(0) };
        Card.Background = surface;
        Card.SetResourceReference(Border.BorderBrushProperty, "TinyHarness.Border");
        Content = Card;
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            // 沿用常规二级窗口外壳：UI不另裁角，外轮廓由系统决定，Win10不支持圆角时保持直角。
            CaptionHeight = 0, ResizeBorderThickness = new Thickness(0), GlassFrameThickness = new Thickness(-1), CornerRadius = new CornerRadius(0), UseAeroCaptionButtons = false
        });
        WindowChromeSupport.Attach(this, Card, nativeShadow: true);
        this.theme.RegisterWindow(this);
        this.theme.Changed += OnThemeChanged;
        SourceInitialized += (_, _) => UpdateSurface();
        Loaded += (_, _) => { UpdateBounds(); UpdateSurface(); CenterOnOwner(); };
        Activated += (_, _) => Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(() =>
        {
            if (closed || initialFocusSet || !IsActive) return;
            initialFocusSet = content is AppMessageView message ? message.DefaultFocusTarget.Focus() : content.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        }));
        if (content is AppMessageView message) FocusManager.SetFocusedElement(this, message.DefaultFocusTarget);
        SizeChanged += (_, _) => CenterOnOwner();
        DpiChanged += (_, _) => { UpdateBounds(); CenterOnOwner(); };
        if (owner is not null)
        {
            owner.SizeChanged += OnOwnerSizeChanged;
            owner.LocationChanged += OnOwnerLocationChanged;
            owner.Closed += OnOwnerClosed;
        }
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Close(); } };
        Closed += OnClosed;
        UpdateBounds();
        UpdateSurface();
    }

    public void ShowOwned()
    {
        restoresOwnerInput = owner?.IsEnabled == true;
        if (restoresOwnerInput) owner!.SetCurrentValue(IsEnabledProperty, false);
        ownerHandle = owner is null ? IntPtr.Zero : new WindowInteropHelper(owner).Handle;
        AttachOwnerAttention();
        restoresNativeOwnerInput = IsWindowEnabled(ownerHandle);
        if (restoresNativeOwnerInput) EnableWindow(ownerHandle, false);
        try { Show(); }
        catch { RestoreOwnerInput(); Close(); throw; }
    }

    private void OnThemeChanged(object? sender, EventArgs e) => UpdateSurface();

    private void UpdateSurface()
    {
        if (closed) return;
        // 原生材质已先完成当前HWND的真实启用/回退；这里只绘制与宿主相同的一层叠色。
        // 配置合成只验证设计底景，不代替未知桌面或原生材质像素检查。
        surface.Color = ((SolidColorBrush)FindResource("TinyHarness.DialogSurface")).Color;
        // 保留既有模态叠色，只更新文字，不改背景或透明度映射。
        var dark = ThemeService.Luminance((Color)ColorConverter.ConvertFromString(theme.Options.Background)) < .179;
        if (dark && ThemeService.IsGlassActive(this))
            // 暗材质在白色底景仍可能偏亮；20%的暗调与用户叠色合并为同一画刷，不增加视觉层。
            surface.Color = MaterialSurface.Composite(surface.Color, Color.FromArgb(51, 0, 0, 0));
        // 配置色是明确的设计底景，不冒充未知桌面或DWM材质的实测像素。
        var designBackground = (Color)ColorConverter.ConvertFromString(theme.Options.Background);
        var background = ThemeTextContrast.Background(surface.Color, designBackground, ThemeService.IsGlassActive(this));
        theme.ApplyLocalTextPalette(Resources, background);
    }
    private void OnOwnerSizeChanged(object sender, SizeChangedEventArgs e) { UpdateBounds(); CenterOnOwner(); }
    private void OnOwnerLocationChanged(object? sender, EventArgs e) { UpdateBounds(); CenterOnOwner(); }
    private void UpdateBounds()
    {
        var work = GetWorkArea(owner ?? this);
        if (Card.Child is FrameworkElement content)
        {
            try { size.ValidateContent(content, work.Width - 48, work.Height - 48); }
            catch (ArgumentException) { Close(); return; }
        }
        size.Apply(Card,
            Math.Min(work.Width - 48, owner is { ActualWidth: > 0 } ? Math.Max(1, owner.ActualWidth - 48) : double.PositiveInfinity),
            Math.Min(work.Height - 48, owner is { ActualHeight: > 0 } ? Math.Max(1, owner.ActualHeight - 48) : double.PositiveInfinity), isMessage, Card.Child as FrameworkElement,
            work.Width - 48, work.Height - 48);
    }
    private void CenterOnOwner()
    {
        if (closed || positioning || !IsLoaded) return;
        StopAttention();
        positioning = true;
        try
        {
            var work = GetWorkArea(owner ?? this);
            var center = owner is { IsVisible: true } && PresentationSource.FromVisual(owner)?.CompositionTarget is { } target
                ? target.TransformFromDevice.Transform(owner.PointToScreen(new Point(owner.ActualWidth / 2, owner.ActualHeight / 2)))
                : new Point(work.Left + work.Width / 2, work.Top + work.Height / 2);
            Left = Math.Clamp(center.X - ActualWidth / 2, work.Left, Math.Max(work.Left, work.Right - ActualWidth));
            Top = Math.Clamp(center.Y - ActualHeight / 2, work.Top, Math.Max(work.Top, work.Bottom - ActualHeight));
        }
        finally { positioning = false; }
    }
    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        // 在销毁活动模态前恢复Owner，让系统正常归还激活；取消关闭时继续隔离输入。
        if (!e.Cancel) RestoreOwnerInput();
    }
    private void OnOwnerClosed(object? sender, EventArgs e) => Close();
    private void OnClosed(object? sender, EventArgs e)
    {
        if (closed) return;
        closed = true;
        theme.Changed -= OnThemeChanged;
        if (owner is not null)
        {
            owner.SizeChanged -= OnOwnerSizeChanged;
            owner.LocationChanged -= OnOwnerLocationChanged;
            owner.Closed -= OnOwnerClosed;
        }
        Card.Child = null;
        RestoreOwnerInput();
        // 后台检查与失焦关闭不主动激活 Owner；正常用户取消才恢复原控件焦点。
        if (owner?.IsActive == true && returnFocus is not null) Keyboard.Focus(returnFocus);
    }
    private void RestoreOwnerInput()
    {
        StopAttention();
        DetachOwnerAttention();
        if (restoresOwnerInput) owner!.SetCurrentValue(IsEnabledProperty, true);
        if (restoresNativeOwnerInput && IsWindow(ownerHandle)) EnableWindow(ownerHandle, true);
        restoresOwnerInput = false;
        restoresNativeOwnerInput = false;
    }
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr handle);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr handle);
    [DllImport("user32.dll")] private static extern bool EnableWindow(IntPtr handle, bool enabled);

    internal static Rect GetWorkArea(Window? anchor)
    {
        if (anchor is null) return SystemParameters.WorkArea;
        var handle = new WindowInteropHelper(anchor).Handle;
        var monitor = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(MonitorFromWindow(handle, 2), ref monitor)) return SystemParameters.WorkArea;
        var transform = PresentationSource.FromVisual(anchor)?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
        return new Rect(transform.Transform(new Point(monitor.Work.Left, monitor.Work.Top)), transform.Transform(new Point(monitor.Work.Right, monitor.Work.Bottom)));
    }

    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)] private struct MonitorInfo { public int Size; public NativeRect Monitor, Work; public uint Flags; }
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr handle, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Auto)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
}
