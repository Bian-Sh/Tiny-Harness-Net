using System.ComponentModel;
using System.Windows.Data;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using TinyHarness.Wpf.Localization;
using TinyHarness.Wpf.Theming;

namespace TinyHarness.Wpf;

public sealed record ThemeOptions
{
    public string Mode { get; init; } = "Light";
    public string Background { get; init; } = "#EDF2F7";
    public string BackgroundAlt { get; init; } = "";
    public bool KeepGlassWhenInactive { get; init; }
    public string Accent { get; init; } = "#2563EB";
    public bool GlassEnabled { get; init; }
    public bool ShowTableVerticalLines { get; init; } = true;
    public double Opacity { get; init; } = 0.6;

    public static ThemeOptions Light => new() { BackgroundAlt = "#FFFFFF" };
    public static ThemeOptions Dark => new() { Mode = "Dark", Background = "#0D121A", BackgroundAlt = "#18202D" };

    public ThemeOptions WithBackground(Color color) => this with
    {
        Background = ThemeColorMath.Hex(color),
        BackgroundAlt = ThemeColorMath.Hex(ThemeColorMath.BackgroundAlt(color)),
        Accent = ThemeColorMath.Hex(ThemeColorMath.Accent(color))
    };

    public ThemeOptions Normalize()
    {
        var dark = Mode == "Dark";
        static bool Valid(string? color) => color is not null && Regex.IsMatch(color, "^#[0-9a-fA-F]{6}$");
        return this with
        {
            Mode = dark ? "Dark" : "Light",
            Background = Valid(Background) ? Background.ToUpperInvariant() : (dark ? Dark.Background : Light.Background),
            BackgroundAlt = Valid(BackgroundAlt) ? BackgroundAlt.ToUpperInvariant() : (dark ? Dark.BackgroundAlt : Light.BackgroundAlt),
            Accent = Valid(Accent) ? Accent.ToUpperInvariant() : Light.Accent,
            Opacity = double.IsFinite(Opacity) ? Math.Clamp(Opacity, 0, 1) : 0.6
        };
    }
}

/// <summary>小型主题服务：配色资源、原子保存和可降级的系统磨砂，不干预业务数据。</summary>
public sealed class ThemeService
{
    public static ThemeService Current { get; } = new();
    private string? settingsPath;
    private readonly Func<bool> platformSupportsGlass;
    private readonly Func<bool> highContrast;
    private readonly Func<IntPtr, bool> enableBackdrop;
    private readonly List<WeakReference<Window>> windows = new();
    private bool watchingSystem;
    private Dictionary<string, Color>? currentPalette;
    private readonly ConditionalWeakTable<ResourceDictionary, HashSet<string>> localTextKeys = new();
    public event EventHandler? Changed;
    public ThemeOptions Options { get; private set; } = ThemeOptions.Light;
    public string? LoadWarning { get; private set; }
    public bool IsHighContrast => highContrast();
    public bool SupportsGlass => platformSupportsGlass() && !IsHighContrast;
    private const string CanvasKey = "TinyHarness.Canvas";
    private const string SettingsFontKey = "TinyHarness.Settings.FontFamily";
    private static readonly DependencyProperty WindowThemeProperty = DependencyProperty.RegisterAttached("WindowTheme", typeof(ThemeService), typeof(ThemeService));

    public ThemeService(string? settingsPath = null) : this(settingsPath,
        () => WindowsVersion.IsWindows11OrLater, () => SystemParameters.HighContrast,
        AcrylicHelper.TryEnableAcrylic) { }

    // 隔离平台和原生调用边界，允许故障注入验证真实回退，不改系统设置或ThemeOptions格式。
    internal ThemeService(string? settingsPath, Func<bool> platformSupportsGlass, Func<bool> highContrast, Func<IntPtr, bool> enableBackdrop)
    {
        this.settingsPath = settingsPath is null ? null : Path.GetFullPath(settingsPath);
        this.platformSupportsGlass = platformSupportsGlass;
        this.highContrast = highContrast;
        this.enableBackdrop = enableBackdrop;
        PopupMaterialSupport.Initialize();
    }

    private static ResourceDictionary DefaultResources() => new()
    {
        Source = new Uri("pack://application:,,,/TinyHarness.Wpf;component/Themes/ThemeResources.xaml")
    };

    private static bool HasApplicationResources() => Application.Current is { } app
        && app.TryFindResource(CanvasKey) is Brush && app.TryFindResource(SettingsFontKey) is FontFamily;

    /// <summary>只给未配置主题的独立控件补默认字典；进入已有主题的宿主后继续继承其画刷。</summary>
    public static void EnsureResources(FrameworkElement element)
    {
        static bool HasTheme(FrameworkElement target) => target.TryFindResource(CanvasKey) is Brush
            && target.TryFindResource(SettingsFontKey) is FontFamily;
        if (HasTheme(element)) return;
        var fallback = DefaultResources();
        element.Resources.MergedDictionaries.Insert(0, fallback);
        element.Loaded += InheritHostTheme;

        void InheritHostTheme(object sender, RoutedEventArgs args)
        {
            var parent = element.Parent as FrameworkElement ?? VisualTreeHelper.GetParent(element) as FrameworkElement;
            if (!HasApplicationResources() && !(parent is not null && HasTheme(parent))) return;
            element.Resources.MergedDictionaries.Remove(fallback);
            element.Loaded -= InheritHostTheme;
        }
    }

    public void Initialize(string? settingsPath = null)
    {
        if (settingsPath is not null) this.settingsPath = Path.GetFullPath(settingsPath);
        if (Application.Current is { } app && !HasApplicationResources())
            app.Resources.MergedDictionaries.Insert(0, DefaultResources());
        LoadWarning = null;
        ThemeOptions options = ThemeOptions.Light;
        try
        {
            if (this.settingsPath is { } path && File.Exists(path))
                options = JsonSerializer.Deserialize<ThemeOptions>(File.ReadAllText(path)) ?? ThemeOptions.Light;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            LoadWarning = UiText.Get("System.ThemeReadFailed");
        }
        Apply(options, persist: false);
    }

    public void Apply(ThemeOptions options, bool persist = true)
    {
        var normalized = options.Normalize();
        // 先保存后应用，避免界面显示已保存、实际写入却失败。
        if (persist && settingsPath is { } path)
        {
            PreferenceFile.Save(path, JsonSerializer.Serialize(normalized, new JsonSerializerOptions { WriteIndented = true }));
        }
        Options = normalized;
        ApplyPalette();
        windows.RemoveAll(w => !w.TryGetTarget(out _));
        foreach (var weak in windows)
            if (weak.TryGetTarget(out var window)) ApplyBackdrop(window);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void RegisterWindow(Window window)
    {
        if (windows.Any(w => w.TryGetTarget(out var target) && ReferenceEquals(target, window))) return;
        EnsureResources(window);
        window.SetValue(WindowThemeProperty, this);
        windows.Add(new(window));
        if (!watchingSystem)
        {
            SystemParameters.StaticPropertyChanged += OnSystemChanged;
            watchingSystem = true;
        }
        window.Closed += (_, _) =>
        {
            AcrylicHelper.SetKeepGlassWhenInactive(window, false);
            var handle = new WindowInteropHelper(window).Handle;
            if (handle != IntPtr.Zero && HwndSource.FromHwnd(handle) is { IsDisposed: false }) AcrylicHelper.DisableBackdrop(window);
            window.SetValue(GlassActiveProperty, false);
            window.SetValue(BackdropStatusProperty, "closed");
            if (ReferenceEquals(window.GetValue(WindowThemeProperty), this)) window.ClearValue(WindowThemeProperty);
            windows.RemoveAll(w => !w.TryGetTarget(out var target) || ReferenceEquals(target, window));
            if (windows.Count == 0)
            {
                SystemParameters.StaticPropertyChanged -= OnSystemChanged;
                watchingSystem = false;
            }
        };
        window.SourceInitialized += (_, _) => ApplyBackdrop(window);
        ApplyBackdrop(window);
    }

    internal static ThemeService ForOwner(DependencyObject? target)
    {
        var owner = target as Window ?? (target is null ? null : Window.GetWindow(target));
        return owner?.GetValue(WindowThemeProperty) as ThemeService ?? Current;
    }

    private void OnSystemChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(SystemParameters.HighContrast))
            Application.Current?.Dispatcher.BeginInvoke(() => Apply(Options, false));
    }

    public static double Luminance(Color color)
    {
        static double Linear(byte v) { var s = v / 255.0; return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4); }
        return 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);
    }

    public static Color ContrastText(Color background) => Luminance(background) > 0.179 ? Colors.Black : Colors.White;
    private static Color Parse(string value) => (Color)ColorConverter.ConvertFromString(value);
    private static Color Mix(Color a, Color b, double amount) => Color.FromRgb(
        (byte)Math.Round(a.R * (1 - amount) + b.R * amount),
        (byte)Math.Round(a.G * (1 - amount) + b.G * amount),
        (byte)Math.Round(a.B * (1 - amount) + b.B * amount));

    public static double ContrastRatio(Color a, Color b)
    {
        var x = Luminance(a); var y = Luminance(b);
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    private static Color ReadableText(Color preferred, Color background)
    {
        for (var step = 0; step <= 20; step++)
        {
            var candidate = Mix(preferred, ContrastText(background), step / 20.0);
            if (ContrastRatio(candidate, background) >= 4.5) return candidate;
        }
        return ContrastText(background);
    }

    private static Color ReadableSurface(Color preferred, Color text, Color fallback)
    {
        for (var step = 0; step <= 20; step++)
        {
            var candidate = Mix(preferred, fallback, step / 20.0);
            if (ContrastRatio(text, candidate) >= 4.5) return candidate;
        }
        return fallback;
    }

    // 逐步调色算法与DiskPilot-X的ReadableSemanticText一致，仅用于模型行图标。
    private static Color ModelActionTextColor(Color color, Color background)
    {
        var target = ContrastRatio(Colors.Black, background) >= ContrastRatio(Colors.White, background) ? Colors.Black : Colors.White;
        for (var step = 0; step < 24; step++)
        {
            if (ContrastRatio(color, background) >= 4.5) return color;
            color = Color.FromRgb((byte)Math.Round(color.R + (target.R - color.R) * .15),
                (byte)Math.Round(color.G + (target.G - color.G) * .15), (byte)Math.Round(color.B + (target.B - color.B) * .15));
        }
        return target;
    }

    private void ApplyPalette()
    {
        var app = Application.Current;
        if (app is null) return;
        app.Resources["TinyHarness.TableGridLines"] = Options.ShowTableVerticalLines
            ? System.Windows.Controls.DataGridGridLinesVisibility.All : System.Windows.Controls.DataGridGridLinesVisibility.Horizontal;
        app.Resources["TinyHarness.TableHeaderBorder"] = new Thickness(0, 0, Options.ShowTableVerticalLines ? 1 : 0, 0);
        var background = Parse(Options.Background);
        // 自定义背景决定明暗层次，防止“深色预设 + 很浅背景”导致白字不可读。
        var dark = Luminance(background) < 0.179;
        var text = ReadableText(dark ? Colors.White : Parse("#1C1C1E"), background);
        var surface = ReadableSurface(Parse(Options.BackgroundAlt), text, background);
        var accent = Parse(Options.Accent);
        var palette = new Dictionary<string, Color>
        {
            ["Canvas"] = background, ["Window"] = background, ["Surface"] = surface,
            ["SurfaceAlt"] = Mix(surface, background, 0.48), ["Sidebar"] = surface,
            ["Text"] = text, ["Muted"] = Mix(text, surface, 0.30),
            ["Border"] = Mix(surface, text, 0.14), ["Hover"] = Mix(surface, text, 0.065),
            ["Link"] = ReadableText(accent, background), ["Accent"] = accent, ["AccentText"] = ContrastText(accent),
            ["AccentSoft"] = Mix(surface, accent, dark ? 0.20 : 0.09),
            ["Selected"] = Mix(surface, accent, dark ? 0.30 : 0.14),
            ["Paid"] = dark ? Parse("#203B32") : Parse("#EAF6F1"),
            ["PaidText"] = dark ? Parse("#A4E3C2") : Parse("#226148"),
            ["Danger"] = dark ? Parse("#FFADB5") : Parse("#B42336"),
            ["DangerSoft"] = dark ? Parse("#482A32") : Parse("#FDECEF"),
            ["Warning"] = dark ? Parse("#F3CF7A") : Parse("#946200"),
            ["WarningSoft"] = dark ? Parse("#3D3420") : Parse("#FFF5D9")
        };
        foreach (var key in new[] { "Hover", "Selected", "AccentSoft", "SurfaceAlt" })
            palette[key] = ReadableSurface(palette[key], text, surface);
        var textSurfaces = new[] { background, surface, palette["SurfaceAlt"], palette["Hover"], palette["Selected"] };
        var muted = palette["Muted"];
        for (var step = 0; step <= 20; step++)
        {
            var candidate = Mix(muted, text, step / 20.0);
            if (textSurfaces.All(fill => ContrastRatio(candidate, fill) >= 4.5)) { palette["Muted"] = candidate; break; }
        }
        // 语义色也需适配自定义中灰背景，不能只校验普通正文。
        foreach (var key in new[] { "Danger", "Warning", "Link" })
            for (var step = 0; step <= 20; step++)
            {
                var candidate = Mix(palette[key], text, step / 20.0);
                if (!textSurfaces.All(fill => ContrastRatio(candidate, fill) >= 4.5)) continue;
                palette[key] = candidate; break;
            }
        if (IsHighContrast)
        {
            foreach (var key in new[] { "Canvas", "Window", "Surface", "SurfaceAlt", "Sidebar", "Hover", "Paid", "DangerSoft", "WarningSoft" }) palette[key] = SystemColors.WindowColor;
            foreach (var key in new[] { "Text", "Muted", "PaidText", "Danger", "Warning", "Link", "Border" }) palette[key] = SystemColors.WindowTextColor;
            palette["Accent"] = palette["Selected"] = palette["AccentSoft"] = SystemColors.HighlightColor;
            palette["AccentText"] = SystemColors.HighlightTextColor;
        }
        var chartPalette = ChartPalette.ForTheme(surface);
        for (var index = 0; index < chartPalette.Length; index++)
            palette["Chart.Series" + (index + 1)] = IsHighContrast ? SystemColors.WindowTextColor : chartPalette[index];
        var opaqueSurface = IsHighContrast ? SystemColors.WindowColor : surface;
        palette["PopupSurface"] = opaqueSurface;
        palette["FloatingOutline"] = IsHighContrast ? SystemColors.WindowTextColor : Mix(opaqueSurface, ContrastText(opaqueSurface), .28);
        palette["DangerText"] = ContrastText(palette["Danger"]);
        var overlay = dark ? Colors.White : Colors.Black;
        Color Overlay(byte alpha) => Color.FromArgb(alpha, overlay.R, overlay.G, overlay.B);
        palette["Sidebar"] = Colors.Transparent;
        palette["Footer"] = IsHighContrast ? SystemColors.WindowColor : Overlay(5);
        if (Options.GlassEnabled && SupportsGlass)
        {
            palette["Surface"] = Color.FromArgb(18, background.R, background.G, background.B);
            palette["SurfaceAlt"] = Overlay(12);
            palette["Hover"] = Overlay(32);
            palette["Border"] = Overlay(32);
            palette["Selected"] = Color.FromArgb(64, accent.R, accent.G, accent.B);
            palette["AccentSoft"] = Color.FromArgb(36, accent.R, accent.G, accent.B);
            var paid = palette["Paid"]; palette["Paid"] = Color.FromArgb(42, paid.R, paid.G, paid.B);
        }
        palette["Settings.BackgroundAltBrush"] = Parse(Options.BackgroundAlt);
        palette["Settings.TextPrimaryBrush"] = palette["Text"];
        palette["Settings.TextSecondaryBrush"] = palette["Muted"];
        palette["Settings.TextTertiaryBrush"] = palette["Muted"];
        palette["Settings.ModelActionAccentBrush"] = ModelActionTextColor(accent, Parse(Options.BackgroundAlt));
        palette["Settings.ModelActionDangerBrush"] = ModelActionTextColor(Parse("#FF453A"), Parse(Options.BackgroundAlt));
        palette["Settings.AccentBrush"] = palette["Accent"];
        palette["Settings.AccentHoverBrush"] = ReadableSurface(Options.Accent == "#2563EB" ? Parse("#3B82F6") : Color.FromRgb((byte)Math.Min(255, accent.R + 20), (byte)Math.Min(255, accent.G + 20), (byte)Math.Min(255, accent.B + 20)), palette["AccentText"], palette["Accent"]);
        palette["Settings.SurfaceBrush"] = Overlay(26);
        palette["Settings.SurfaceHoverBrush"] = Overlay((byte)(Options.Mode == "Light" ? 40 : 34));
        palette["Settings.SurfaceActiveBrush"] = Overlay((byte)(Options.Mode == "Light" ? 55 : 43));
        palette["Settings.SettingsCardBrush"] = Overlay(30);
        palette["Settings.BorderLightBrush"] = Overlay(47);
        palette["Settings.BorderSubtleBrush"] = Overlay(32);
        if (IsHighContrast)
        {
            foreach (var key in new[] { "Settings.BackgroundAltBrush", "Settings.SurfaceBrush", "Settings.SurfaceHoverBrush", "Settings.SurfaceActiveBrush", "Settings.SettingsCardBrush" }) palette[key] = SystemColors.WindowColor;
            foreach (var key in new[] { "Settings.TextPrimaryBrush", "Settings.TextSecondaryBrush", "Settings.TextTertiaryBrush", "Settings.BorderLightBrush", "Settings.BorderSubtleBrush", "Settings.ModelActionAccentBrush", "Settings.ModelActionDangerBrush" }) palette[key] = SystemColors.WindowTextColor;
        }
        if (Options.GlassEnabled && SupportsGlass)
            palette["Window"] = Color.FromArgb((byte)Math.Round(255 * (0.08 + 0.92 * Options.Opacity)), background.R, background.G, background.B);
        // 根叠色只绘制一次；文字和静态控件不再额外铺底。
        palette["DialogSurface"] = palette["Window"];
        palette["SolidSurface"] = opaqueSurface;
        // 交互状态是文字承载面，不把透明色叠到任意饱和背景上。
        var fallback = ContrastText(palette["Text"]);
        var inks = new[] { palette["Text"], palette["Muted"], palette["Link"] };
        Color StableSurface(Color preferred)
        {
            for (var step = 0; step <= 20; step++)
            {
                var candidate = Mix(preferred, fallback, step / 20.0);
                if (inks.All(ink => ContrastRatio(ink, candidate) >= 4.5)) return candidate;
            }
            return fallback;
        }
        if (Options.GlassEnabled && SupportsGlass)
        {
            palette["Hover"] = StableSurface(Mix(opaqueSurface, palette["Text"], 0.065));
            palette["Selected"] = StableSurface(Mix(opaqueSurface, accent, 0.25));
            palette["AccentSoft"] = StableSurface(Mix(opaqueSurface, accent, 0.12));
        }
        palette["Settings.BackgroundAltBrush"] = opaqueSurface;
        palette["Settings.SurfaceBrush"] = Colors.Transparent;
        palette["Settings.SurfaceHoverBrush"] = StableSurface(Mix(opaqueSurface, palette["Text"], 0.065));
        palette["Settings.SurfaceActiveBrush"] = StableSurface(Mix(opaqueSurface, palette["Text"], 0.10));
        palette["Settings.SettingsCardBrush"] = Colors.Transparent;
        // 聊天轻提示只降低底色透明度，不淡化文字；高对比度保留系统实色。
        Color ChatFill(Color fill, double factor) => IsHighContrast ? SystemColors.WindowColor
            : Color.FromArgb((byte)Math.Round(fill.A * factor), fill.R, fill.G, fill.B);
        palette["ChatSoftSurface"] = ChatFill(palette["Hover"], .60);
        palette["ChatSoftHover"] = ChatFill(palette["Selected"], .75);
        palette["BorderSubtle"] = IsHighContrast ? SystemColors.WindowTextColor : Overlay(24);
        // 辅助文字跟随主题；轮廓只作用于字形，不给通透标题和输入区铺底。
        palette["TextTertiary"] = palette["Muted"];
        app.Resources["TinyHarness.ChatTextOutlineColor"] = ContrastText(palette["Text"]);
        palette["ModalSurface"] = Options.GlassEnabled && SupportsGlass ? Overlay(18) : opaqueSurface;
        palette["ModalScrim"] = Color.FromArgb((byte)(Options.GlassEnabled && SupportsGlass ? 32 + 48 * Options.Opacity : 96), 0, 0, 0);
        // 标题只用主题强调色的柔和混色；警示等级由正文矢量和语义色表达。
        var modalHeader = IsHighContrast ? SystemColors.WindowColor : Mix(opaqueSurface, accent, .18);
        foreach (var key in new[] { "ModalNormalHeader", "ModalWarningHeader", "ModalDangerHeader" }) palette[key] = modalHeader;
        palette["ModalHeaderText"] = IsHighContrast ? SystemColors.WindowTextColor : ReadableText(palette["Text"], modalHeader);
        // 次要按钮用稳定中性填充保留层次；描边对自身各状态至少3:1，文字沿用4.5保护。
        var secondarySurface = IsHighContrast ? SystemColors.ControlColor : opaqueSurface;
        // 中灰自定义主题可能已靠近文字对比度下限，此时反向调色，避免三个状态被保护算法压成同色。
        var secondaryTint = ContrastRatio(palette["Text"], Mix(secondarySurface, palette["Text"], .16)) >= 4.5
            ? palette["Text"] : ContrastText(palette["Text"]);
        palette["ModalSecondarySurface"] = IsHighContrast ? secondarySurface : ReadableSurface(Mix(secondarySurface, secondaryTint, .08), palette["Text"], secondarySurface);
        palette["ModalSecondaryHover"] = IsHighContrast ? secondarySurface : ReadableSurface(Mix(secondarySurface, secondaryTint, .12), palette["Text"], secondarySurface);
        palette["ModalSecondaryPressed"] = IsHighContrast ? secondarySurface : ReadableSurface(Mix(secondarySurface, secondaryTint, .16), palette["Text"], secondarySurface);
        palette["ModalSecondaryBorder"] = IsHighContrast ? SystemColors.ControlTextColor : palette["Text"];
        if (!IsHighContrast)
        {
            var secondaryFills = new[] { secondarySurface, palette["ModalSecondarySurface"], palette["ModalSecondaryHover"], palette["ModalSecondaryPressed"] };
            for (var step = 4; step <= 20; step++)
            {
                var candidate = Mix(secondarySurface, palette["Text"], step / 20.0);
                if (!secondaryFills.All(fill => ContrastRatio(candidate, fill) >= 3)) continue;
                palette["ModalSecondaryBorder"] = candidate; break;
            }
        }
        palette["ModalSecondaryFocus"] = IsHighContrast ? SystemColors.HighlightColor : ReadableText(palette["Link"], palette["ModalSecondaryPressed"]);
        // 状态底色只用于标题栏；选择同一调色方向，避免自定义中灰上按下态跨过文字4.5边界。
        var captionBackground = IsHighContrast ? SystemColors.WindowColor : background;
        var captionInk = palette["Text"];
        var captionTint = ContrastRatio(captionInk, Mix(captionBackground, captionInk, .22)) >= 4.5
            ? captionInk : ContrastText(captionInk);
        // 深底上的强调色图标也需可辨；悬停轻抬亮度，按下回落，不把背景抬到蓝色图标附近。
        var liftDarkCaption = Luminance(captionBackground) < .179 && captionTint == captionInk;
        palette["CaptionHover"] = Mix(captionBackground, captionTint, liftDarkCaption ? .055 : .12);
        palette["CaptionPressed"] = Mix(captionBackground, liftDarkCaption ? ContrastText(captionInk) : captionTint, liftDarkCaption ? .22 : .18);
        // 标题栏关闭不继承模态正文为了磨砂可读性而增强的局部语义色。
        palette["CaptionText"] = palette["Text"];
        palette["CaptionMuted"] = palette["Muted"];
        palette["CaptionCloseHover"] = palette["Danger"];
        // 下载入口固定天蓝实色与黑色前景，不复用系统按钮和用户强调色；高对比度尊重系统配色。
        palette["UpdateEntryBackground"] = IsHighContrast ? SystemColors.HighlightColor : Parse("#70C9F2");
        palette["UpdateEntryHoverBackground"] = IsHighContrast ? SystemColors.HighlightColor : Parse("#8CD9FA");
        palette["UpdateEntryPressedBackground"] = IsHighContrast ? SystemColors.HighlightColor : Parse("#55B6E3");
        palette["UpdateEntryForeground"] = IsHighContrast ? SystemColors.HighlightTextColor : Colors.Black;
        palette["Settings.AccentPressedBrush"] = ReadableSurface(Mix(accent, ContrastText(palette["AccentText"]), 0.12), palette["AccentText"], accent);
        var root = ThemeTextContrast.Background(palette["Window"], palette["Canvas"], Options.GlassEnabled && SupportsGlass);
        foreach (var (key, value) in TextPalette(palette, root)) palette[key] = value;
        currentPalette = palette;
        foreach (var (key, value) in palette) UpdateBrush(app.Resources, "TinyHarness." + key, value);
    }

    private static void UpdateBrush(ResourceDictionary resources, string key, Color value)
    {
        // 保持画刷身份，已有弹窗与模板中的共享引用也能即时更新。
        if (resources[key] is SolidColorBrush brush &&
                BindingOperations.GetBinding(brush, SolidColorBrush.ColorProperty)?.Source is ThemeColor existing) existing.Value = value;
        else
        {
            var source = new ThemeColor { Value = value };
            var shared = new SolidColorBrush();
            BindingOperations.SetBinding(shared, SolidColorBrush.ColorProperty, new Binding(nameof(ThemeColor.Value)) { Source = source });
            resources[key] = shared;
        }
    }

    internal void ApplyLocalTextPalette(ResourceDictionary resources, Color root)
    {
        if (currentPalette is null) return;
        var owned = localTextKeys.GetOrCreateValue(resources);
        foreach (var (key, value) in TextPalette(currentPalette, root))
        {
            var resourceKey = "TinyHarness." + key;
            // 相同字色继续继承应用共享画刷，不给普通窗口和Popup制造无意义的副本。
            if (value == currentPalette[key])
            {
                if (owned.Remove(resourceKey)) resources.Remove(resourceKey);
                continue;
            }
            UpdateBrush(resources, resourceKey, value);
            owned.Add(resourceKey);
        }
    }

    internal IEnumerable<string> LocalTextResourceKeys(ResourceDictionary resources) => localTextKeys.TryGetValue(resources, out var keys) ? keys : [];

    // 调用方归还原资源后释放覆盖归属，重连时不能误删已恢复的字色。
    internal void ReleaseLocalTextPalette(ResourceDictionary resources) => localTextKeys.Remove(resources);

    private Dictionary<string, Color> TextPalette(IReadOnlyDictionary<string, Color> palette, Color root)
    {
        // 背景先按既有逻辑全部生成，再独立校正Foreground，避免字色反过来改写底色。
        // 子表面在实色窗口内也可能有alpha，必须继续逐层合成，不能直接丢弃alpha。
        var text = new Dictionary<string, Color>();
        Color Face(string key) => MaterialSurface.Composite(palette[key], root);
        Color Ink(Color preferred, params Color[] faces) => ThemeTextContrast.Solve(preferred, faces).Color;
        foreach (var key in new[] { "Text", "Muted", "Link" }) text[key] = IsHighContrast ? palette[key] : Ink(palette[key], root, palette["SolidSurface"], Face("Hover"), Face("Selected"));
        foreach (var (key, face) in new[] { ("PaidText", Face("Paid")), ("ModalHeaderText", palette["ModalNormalHeader"]),
            ("Settings.ModelActionAccentBrush", palette["SolidSurface"]), ("Settings.ModelActionDangerBrush", palette["SolidSurface"]) })
            text[key] = IsHighContrast ? palette[key] : Ink(palette[key], face);
        foreach (var (surface, prefix) in new[] { ("Surface", "Surface"), ("SurfaceAlt", "SurfaceAlt"),
            ("ChatSoftSurface", "ChatSoft"), ("ChatSoftHover", "ChatSoftHover"), ("Footer", "Footer") })
        {
            var face = Face(surface);
            foreach (var (source, suffix) in new[] { ("Text", "Text"), ("Muted", "Muted"), ("Link", "Link") })
                text[prefix + suffix] = IsHighContrast ? palette[source] : Ink(palette[source], face);
        }
        foreach (var (surface, prefix) in new[] { ("Hover", "Hover"), ("Selected", "Selected"),
            ("Settings.SurfaceHoverBrush", "Settings.SurfaceHover"), ("Settings.SurfaceActiveBrush", "Settings.SurfaceActive") })
        {
            var face = Face(surface);
            text[prefix + "Text"] = IsHighContrast ? palette["Text"] : Ink(palette["Text"], face);
            text[prefix + "Muted"] = IsHighContrast ? palette["Muted"] : Ink(palette["Muted"], face);
        }
        text["Settings.TextPrimaryBrush"] = IsHighContrast ? palette["Text"] : Ink(palette["Text"], root, palette["SolidSurface"], Face("Settings.SurfaceHoverBrush"), Face("Settings.SurfaceActiveBrush"));
        text["Settings.TextSecondaryBrush"] = text["Settings.TextTertiaryBrush"] = IsHighContrast ? palette["Muted"] : Ink(palette["Muted"], root, palette["SolidSurface"], Face("Settings.SurfaceHoverBrush"), Face("Settings.SurfaceActiveBrush"));
        text["TextTertiary"] = text["Muted"];
        text["CaptionText"] = IsHighContrast ? palette["Text"] : Ink(palette["Text"], root, palette["CaptionHover"], palette["CaptionPressed"]);
        text["CaptionMuted"] = IsHighContrast ? palette["Muted"] : Ink(palette["Muted"], root, palette["CaptionHover"], palette["CaptionPressed"]);
        return text;
    }

    public static readonly DependencyProperty GlassActiveProperty = DependencyProperty.RegisterAttached("GlassActive", typeof(bool), typeof(ThemeService), new PropertyMetadata(false));
    public static bool GetGlassActive(DependencyObject element) => (bool)element.GetValue(GlassActiveProperty);
    public static bool IsGlassActive(Window window) => GetGlassActive(window);
    public static readonly DependencyProperty BackdropStatusProperty = DependencyProperty.RegisterAttached("BackdropStatus", typeof(string), typeof(ThemeService), new PropertyMetadata("not-created"));
    public static string GetBackdropStatus(DependencyObject element) => (string)element.GetValue(BackdropStatusProperty);

    internal bool TryEnableBackdrop(IntPtr handle) => enableBackdrop(handle);

    private void ApplyBackdrop(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero || !OperatingSystem.IsWindows()) return;
        AcrylicHelper.SetDarkMode(window, Luminance(Parse(Options.Background)) < 0.179);
        var wasActive = IsGlassActive(window);
        var active = Options.GlassEnabled && SupportsGlass && !window.AllowsTransparency && (wasActive || TryEnableBackdrop(handle));
        var reason = active ? "native-enabled" : !Options.GlassEnabled ? "disabled" : IsHighContrast ? "high-contrast" : !SupportsGlass ? "unsupported" : window.AllowsTransparency ? "layered-window-fallback" : "native-failed";
        window.SetValue(BackdropStatusProperty, reason);
        AcrylicHelper.SetKeepGlassWhenInactive(window, active && Options.KeepGlassWhenInactive);
        if (!active && wasActive) AcrylicHelper.DisableBackdrop(window);
        window.SetValue(GlassActiveProperty, active);
        var background = Parse(Options.Background);
        // Loaded 可能处于应用资源切换/退出边界，缺失画刷时仍按同一透明度契约计算，不能解引用空资源。
        var color = active
            ? Application.Current?.TryFindResource("TinyHarness.DialogSurface") is SolidColorBrush themed ? themed.Color
                : Color.FromArgb((byte)Math.Round(255 * (0.08 + 0.92 * Options.Opacity)), background.R, background.G, background.B)
            : IsHighContrast ? SystemColors.WindowColor : background;
        // 回退属于本HWND，不让一扇失败窗口改变其他窗口的正常材质。
        foreach (var key in new[] { "TinyHarness.DialogSurface", "TinyHarness.Window" })
        {
            if (window.Resources[key] is SolidColorBrush local && !local.IsFrozen) local.Color = color;
            else window.Resources[key] = new SolidColorBrush(color);
        }
        ApplyLocalTextPalette(window.Resources, ThemeTextContrast.Background(color, background, active));
        if (HwndSource.FromHwnd(handle)?.CompositionTarget is { } target)
            target.BackgroundColor = active ? Colors.Transparent : color;
    }

    // 绑定阻止 WPF 密封 Style 时冻结共享画刷；模板和已脱离视觉树的控件仍能更新。
    private sealed class ThemeColor : INotifyPropertyChanged
    {
        private Color value;
        public Color Value { get => value; set { this.value = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Value))); } }
        public event PropertyChangedEventHandler? PropertyChanged;
    }
}
