using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;
using TinyHarness.Configuration;
using TinyHarness.Core;
using TinyHarness.Wpf;
using TinyHarness.Wpf.Controls;
using TinyHarness.Wpf.Localization;
using TinyHarness.Wpf.Settings;
using TinyHarness.Wpf.Theming;

internal static class Program
{
    [STAThread]
    private static int Main()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var failed = new[]
        {
            Check("原始 Fluent 图标及小尺寸描边", Icons),
            Check("未配置宿主的独立标题栏和主题设置", Standalone),
            Check("默认主题字典与基础样式", () => LoadTheme(app)),
            Check("浅色、深色、自定义和高对比度画刷", () => Palette(app)),
            Check("窗口与弹层各自回退实色", () => Backdrops(app)),
            Check("注入路径的主题与语言读写", Preferences),
            Check("36 DIP 自绘标题栏与窗口命令", Chrome),
            Check("四区设置定位、即时应用和微信弹层连续操作", AppearanceSettings),
            Check("模型弹层仅显示已声明档位", DeclaredThinkingLevels),
            Check("未提交连接验证失败时保留旧方案", ProviderValidationDraft),
            Check("连接验证未完成不能提交草稿", PendingProviderValidationDraft),
            Check("模型目录请求成功后才落盘", DiscoveredModelsAfterSuccess),
            Check("不受协议支持的能力不可勾选", RestrictedProviderCapabilities)
        }.Count(result => !result);
        app.Shutdown();
        return failed == 0 ? 0 : 1;
    }

    private static bool Check(string name, Action test)
    {
        try { test(); Console.WriteLine($"通过：{name}"); return true; }
        catch (Exception error) { Console.Error.WriteLine($"失败：{name}\n{error}"); return false; }
    }

    private static void Icons()
    {
        var required = new[] { "Bot", "Calculator", "Settings", "Subtract", "Square", "SquareMultiple", "Dismiss", "Wechat", "Eye", "EyeOff" };
        var geometries = new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/TinyHarness.Wpf;component/Assets/Icons/Fluent.Regular.xaml")
        };
        foreach (var key in required.Concat(Enum.GetNames<IconKind>().Where(name => name != nameof(IconKind.None))).Distinct())
            Assert(geometries[key] is Geometry { Bounds.Width: > 0, Bounds.Height: > 0 }, $"缺少可绘制的原图标 {key}。");
        Assert(geometries.Cast<System.Collections.DictionaryEntry>().All(entry => Enum.TryParse<IconKind>((string)entry.Key, out _)), "图标字典存在无对应枚举的几何。");
        var icon = new AppIcon { Kind = IconKind.Subtract, FontSize = 11, Foreground = Brushes.Black };
        var plain = Ink(icon);
        icon.StrokeThickness = 0.8;
        var thick = Ink(icon);
        Assert(plain > 0 && thick > plain, "描边未增加原图标可见像素。");
        Assert(icon.DesiredSize == new Size(11, 11) && icon.RenderSize == new Size(11, 11), "图标大小不是 11 DIP。");
        Assert(!icon.Focusable && !icon.IsHitTestVisible, "装饰性图标抢占按钮输入。");
    }

    private static void Standalone()
    {
        var bar = new WindowTitleBar { ApplicationToolsVisibility = Visibility.Visible };
        bar.Measure(new Size(440, 36));
        bar.Arrange(new Rect(0, 0, 440, 36));
        var button = (Button)bar.FindName("AssistantButton");
        Assert(bar.ActualHeight == 36 && button.ActualWidth == 46 && button.Background == Brushes.Transparent, "独立标题栏未加载原样式。");
        var settings = new ThemeSettingsSection();
        var colorPicker = (ColorPickerControl)settings.FindName("ThemeColorPicker");
        Assert(colorPicker.Width == 260 && colorPicker.Height == 220 && settings.TryFindResource("TinyHarness.CaptionHover") is SolidColorBrush,
            "独立设置缺少原色板尺寸或主题字典。");
    }

    private static long Ink(AppIcon icon)
    {
        var size = new Size(11, 11);
        icon.Measure(size);
        icon.Arrange(new Rect(size));
        Pump();
        var rendered = new RenderTargetBitmap(22, 22, 192, 192, PixelFormats.Pbgra32);
        rendered.Render(icon);
        var pixels = new byte[22 * 22 * 4];
        rendered.CopyPixels(pixels, 22 * 4, 0);
        long ink = 0;
        for (var index = 3; index < pixels.Length; index += 4) ink += pixels[index];
        return ink;
    }

    private static void LoadTheme(Application app)
    {
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/TinyHarness.Wpf;component/Themes/ThemeResources.xaml")
        });
        Assert(Brush(app, "Window").Color == ColorValue("#F5F6F8"), "原默认字典窗口色缺失。");
        Assert(app.TryFindResource("TinyHarness.CaptionButton") is Style && app.TryFindResource("TinyHarness.Settings.ConnectionComboBox") is Style, "缺少标题栏或连接样式。");
        Assert(app.TryFindResource("TinyHarness.Settings.FontFamily") is FontFamily { Source: "Segoe UI, Microsoft YaHei UI" }, "设置字体顺序不正确。");
        Assert(Brush(app, "FloatingOutline").Color == ColorValue("#B8B8B8"), "独立 Windows 10 窗体没有原实色轮廓。");
        Assert(Brush(app, "Settings.ModelActionAccentBrush").Color == ColorValue("#2563EB"), "独立模型编辑器没有原操作图标颜色。");
    }

    private static void Palette(Application app)
    {
        var highContrast = false;
        var service = TestTheme(() => highContrast, _ => false);
        void Apply(ThemeOptions options) => service.Apply(options, persist: false);

        Apply(ThemeOptions.Light);
        var canvas = Brush(app, "Canvas");
        Assert(canvas.Color == ColorValue("#EDF2F7") && Brush(app, "CaptionHover").Color == ColorValue("#D4D8DD"), "浅色预设或标题悬停色不正确。");
        Apply(ThemeOptions.Dark);
        Assert(ReferenceEquals(canvas, Brush(app, "Canvas")) && canvas.Color == ColorValue("#0D121A"), "切换深色未刷新原共享画刷。");
        Assert(Brush(app, "SolidSurface").Color == ColorValue("#18202D") && Brush(app, "CaptionHover").Color == ColorValue("#1A1F27"), "深色承载面或标题悬停色不正确。");
        var custom = ThemeOptions.Dark.WithBackground(ColorValue("#808080"));
        Assert(custom is { BackgroundAlt: "#8C8C8C", Accent: "#3985AC" }, "自定义底色没有沿用原 HSL 派色。");
        Apply(custom);
        var ink = Brush(app, "Text").Color;
        var background = Brush(app, "Window").Color;
        Assert(ThemeService.ContrastRatio(ink, background) >= 4.5, "自定义背景文字未保持 4.5:1 对比度。");
        highContrast = true;
        Apply(ThemeOptions.Dark);
        Assert(Brush(app, "Window").Color == SystemColors.WindowColor && Brush(app, "Text").Color == SystemColors.WindowTextColor, "高对比度未采用系统窗口和正文颜色。");
        highContrast = false;
        Apply(ThemeOptions.Light);
    }

    private static ThemeService TestTheme(Func<bool> highContrast, Func<IntPtr, bool> native)
    {
        var constructor = typeof(ThemeService).GetConstructor(BindingFlags.NonPublic | BindingFlags.Instance, null,
            [typeof(string), typeof(Func<bool>), typeof(Func<bool>), typeof(Func<IntPtr, bool>)], null)!;
        return (ThemeService)constructor.Invoke([null, (Func<bool>)(() => true), highContrast, native]);
    }

    private static void Backdrops(Application app)
    {
        var win10 = Environment.OSVersion.Version.Build is >= 10240 and < 22000;
        Assert(!win10 || !ThemeService.Current.SupportsGlass, "Windows 10 不应启用磨砂。");
        var highContrast = false;
        var nativeFails = true;
        var calls = 0;
        var service = TestTheme(() => highContrast, _ => { calls++; return !nativeFails; });
        var glass = ThemeOptions.Dark with { GlassEnabled = true, Opacity = .60, KeepGlassWhenInactive = true };
        service.Apply(glass, persist: false);
        Assert(Brush(app, "DialogSurface").Color == ColorValue("#A10D121A"), "磨砂对话框的透明度不正确。");

        var frame = new Border();
        var original = Brushes.Orange;
        var popupSurface = new Border { Width = 160, Height = 80 };
        popupSurface.Resources["TinyHarness.PopupSurface"] = original;
        PopupMaterialSupport.SetReadingSurface(popupSurface, true);
        var popup = new Popup { Child = popupSurface, PlacementTarget = frame };
        PopupMaterialSupport.SetEnabled(popup, true);
        var panel = new Grid();
        panel.Children.Add(frame);
        panel.Children.Add(popup);
        var window = TestWindow(panel);
        WindowChromeSupport.Attach(window, frame);
        service.RegisterWindow(window);
        window.Show();
        try
        {
            Assert(ThemeService.GetBackdropStatus(window) == "native-failed" && !AcrylicHelper.IsKeepingGlassWhenInactive(window), "原生失败后窗口仍误报材质启用。");
            Assert(window.Resources["TinyHarness.Window"] is SolidColorBrush brush && brush.Color == ColorValue("#0D121A"), "失败窗口没有使用自己的实色。");
            popup.IsOpen = true;
            WaitFor(() => ThemeService.GetBackdropStatus(popupSurface) == "native-failed", "弹层没有沿用宿主主题并独立验证材质。");
            Assert(calls == 2 && (popupSurface.Resources["TinyHarness.PopupSurface"] as SolidColorBrush)?.Color == ColorValue("#18202D"), "弹层没有单独尝试磨砂或未使用实色承载面。");
            Assert(popupSurface.Effect is null && popupSurface.BorderThickness == new Thickness(win10 ? 1 : 0)
                && (!win10 || ReferenceEquals(popupSurface.BorderBrush, Brush(app, "FloatingOutline"))), "回退实色的弹层轮廓不符合系统规则。");
            highContrast = true;
            service.Apply(glass, persist: false);
            Assert(calls == 2 && ThemeService.GetBackdropStatus(window) == "high-contrast" && ThemeService.GetBackdropStatus(popupSurface) == "high-contrast", "高对比度模式仍尝试启用磨砂。");
            if (win10) Assert((popupSurface.BorderBrush as SolidColorBrush)?.Color == SystemColors.WindowTextColor, "弹层轮廓未跟随高对比度。");
            popup.IsOpen = false;
            Pump();
            Assert(ReferenceEquals(original, popupSurface.Resources["TinyHarness.PopupSurface"]) && !MaterialSurface.GetIsScope(popupSurface), "弹层关闭后没有恢复自己的资源及作用域。");

            highContrast = false;
            nativeFails = false;
            service.Apply(glass, persist: false);
            Assert(ThemeService.GetGlassActive(window) && AcrylicHelper.IsKeepingGlassWhenInactive(window) && !window.IsActive,
                "保留背景磨砂没有进入非客户区保持状态，或错误激活了窗口。");
            service.Apply(glass with { KeepGlassWhenInactive = false }, persist: false);
            Assert(ThemeService.GetGlassActive(window) && !AcrylicHelper.IsKeepingGlassWhenInactive(window) && !window.IsActive,
                "关闭保持选项时未解除保持状态，或改变了输入焦点。");
        }
        finally
        {
            popup.IsOpen = false;
            window.Close();
            highContrast = false;
            service.Apply(ThemeOptions.Light, persist: false);
        }
    }

    private static void Preferences()
    {
        var folder = Directory.CreateTempSubdirectory("tiny-harness-theme-");
        var appearance = Path.Combine(folder.FullName, "appearance.json");
        var language = Path.Combine(folder.FullName, "language.json");
        try
        {
            UiText.Initialize(language);
            var label = new TextBlock();
            UiText.Bind(label, TextBlock.TextProperty, "Shell.Close");
            Assert(label.Text == "关闭", "未加载原简体中文文案。");
            UiText.SetLanguage("en-US");
            Pump();
            Assert(label.Text == "Close" && UiText.Get("Assistant.WechatReadOnly") == "WeChat conversation · Read-only" && UiText.Get("Wechat.Title") == "WeChat Bot",
                "切换语言没有刷新绑定或微信词条缺失。");
            UiText.SetLanguage("zh-TW");
            Assert(File.ReadAllText(language).Contains("zh-TW", StringComparison.Ordinal), "语言没有写入注入路径。");
            UiText.Initialize(language);
            Assert(UiText.Current.CultureName == "zh-TW" && UiText.Get("Shell.Close") == "關閉", "未从目标文件读回繁体设置。");

            ThemeService.Current.Initialize(appearance);
            var section = new ThemeSettingsSection();
            Click((Button)section.FindName("DarkPreset"));
            Assert(ThemeService.Current.Options.Mode == "Dark" && !File.Exists(appearance), "预览没有即时应用，或预览过早保存。");
            var picker = (ColorPickerControl)section.FindName("ThemeColorPicker");
            ((TextBox)picker.FindName("HexTextBox")).Text = "#335577";
            Assert(section.Flush() && File.ReadAllText(appearance).Contains("#335577", StringComparison.Ordinal), "关闭前没有保存文本框里的自定义色。");
            ThemeService.Current.Initialize(appearance);
            Assert(ThemeService.Current.Options.Background == "#335577", "未从目标文件读回自定义色。");
            File.WriteAllText(appearance, "{");
            ThemeService.Current.Initialize(appearance);
            Assert(ThemeService.Current.LoadWarning is not null && File.ReadAllText(appearance) == "{", "损坏的主题文件被覆盖，或未提供读取失败提示。");
        }
        finally
        {
            UiText.SetLanguage("zh-CN");
            File.Delete(language);
            File.Delete(appearance);
            folder.Delete();
        }
    }

    private static void Chrome()
    {
        var bar = new WindowTitleBar { ApplicationToolsVisibility = Visibility.Visible };
        var frame = new Border { Child = bar, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6) };
        var window = TestWindow(frame);
        WindowChromeSupport.Attach(window, frame);
        Assert(window.WindowStyle == WindowStyle.None && frame.BorderThickness == new Thickness(0) && frame.CornerRadius == new CornerRadius(0), "出现系统标题栏或重复边框。");
        Assert(WindowChrome.GetWindowChrome(window) is { CaptionHeight: 36, UseAeroCaptionButtons: false, ResizeBorderThickness: var resize } && resize == new Thickness(6), "未使用 36 DIP 原生拖动区及 6 DIP 缩放边缘。");
        window.Show();
        try
        {
            window.UpdateLayout();
            Pump();
            var buttons = Elements<Button>(bar).Where(button => button.IsVisible).ToArray();
            var icons = buttons.Select(button => (AppIcon)button.Content).ToArray();
            Assert(bar.ActualHeight == 36 && buttons.Length == 5 && bar.FindName("CalculatorButton") is null,
                "标题栏应保留原 36 DIP，只显示助手、设置和三个窗控，不保留计算器占位。");
            Assert(buttons.All(button => button.ActualWidth == 46 && button.ActualHeight == 36 && WindowChrome.GetIsHitTestVisibleInChrome(button)), "按钮点按区域偏离原 46×36 DIP。");
            Assert(icons.Select(icon => icon.Kind.ToString()).SequenceEqual(["Bot", "Settings", "Subtract", "Square", "Dismiss"]), "标题按钮顺序或原矢量不正确。");
            Assert(icons.Select(icon => icon.FontSize).SequenceEqual([16d, 16, 11, 11, 11]), "标题栏图标没有区分 16 / 11 DIP。");
            Assert(buttons[0].Template.FindName("Chrome", buttons[0]) is Border { CornerRadius: var radius } && radius == new CornerRadius(6), "标题按钮没有使用原模板。");

            var hits = new List<string>();
            bar.AssistantRequested += (_, _) => hits.Add(nameof(WindowTitleBar.AssistantRequested));
            bar.SettingsRequested += (_, _) => hits.Add(nameof(WindowTitleBar.SettingsRequested));
            bar.AssistantIsFloating = true;
            Pump();
            Assert(Equals(buttons[0].ToolTip, UiText.Get("Shell.ActivateAssistant")), "浮窗态的助手缺少激活提示。");
            bar.AssistantHasPending = true;
            Pump();
            Assert(Equals(buttons[0].ToolTip, UiText.Get("Shell.AssistantPending")) && ReferenceEquals(buttons[0].Foreground, Brush(Application.Current, "Accent")),
                "助手待确认态没有强调色或提示。");
            foreach (var button in buttons.Take(2)) Click(button);
            Assert(hits.SequenceEqual(["AssistantRequested", "SettingsRequested"]), "应用工具未分发原事件。");

            Click(buttons[2]);
            WaitFor(() => window.WindowState == WindowState.Minimized, "最小化未发送给宿主窗口。");
            window.WindowState = WindowState.Normal;
            Click(buttons[3]);
            WaitFor(() => window.WindowState == WindowState.Maximized && icons[3].Kind == IconKind.SquareMultiple, "最大化没有切换到原还原图标。");
            Click(buttons[3]);
            WaitFor(() => window.WindowState == WindowState.Normal && icons[3].Kind == IconKind.Square, "还原没有恢复原最大化图标。");
            window.ResizeMode = ResizeMode.NoResize;
            Pump();
            Assert(!buttons[3].IsEnabled, "固定尺寸窗口仍可最大化。");
            Click(buttons[4]);
            WaitFor(() => !window.IsVisible, "关闭按钮未关闭宿主窗口。");
        }
        finally { if (window.IsVisible) window.Close(); }
    }

    private static Window TestWindow(object content) => new()
    {
        Title = "标题栏测试", Content = content, Width = 440, Height = 180, Left = -10000, Top = -10000,
        ShowActivated = false, ShowInTaskbar = false
    };

    private static void AppearanceSettings()
    {
        var folder = Directory.CreateTempSubdirectory("tiny-harness-settings-window-");
        var appearance = Path.Combine(folder.FullName, "appearance.json");
        var language = Path.Combine(folder.FullName, "language.json");
        var providers = Path.Combine(folder.FullName, "providers.json");
        UiText.Initialize(language);
        ThemeService.Current.Initialize(appearance);
        ThemeService.Current.Apply(ThemeOptions.Light with { ShowTableVerticalLines = false });
        var binding = new ModelBinding(new("offline", "activity"), new Offline(), new(ThinkingLevels: ["low", "high"]));
        var configuration = new ConfigurationService(providers, new DpapiSecretProtector(), [], binding);
        var window = new AppearanceSettingsWindow(configuration)
        {
            WindowStartupLocation = WindowStartupLocation.Manual, ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000
        };
        try
        {
            window.NavigateToSection("WechatSectionControl");
            Pump();
            window.Show();
            var panel = (StackPanel)window.FindName("SettingsContentPanel");
            var scroll = (ScrollViewer)window.FindName("SettingsScrollViewer");
            var nav = (ScrollViewer)window.FindName("SettingsNavScrollViewer");
            Assert(window.Width == 760 && window.Height == 600 && window.MinWidth == 560 && window.MinHeight == 420 && !window.IsActive, "设置窗原尺寸改变或后台启动抢占了焦点。");
            Assert(Elements<Button>(nav).Count() == 4, "设置导航不是原四区。");
            var wechat = window.Wechat;
            var ai = (FrameworkElement)window.FindName("AiModelSectionControl");
            Assert(ReferenceEquals(wechat, window.FindName("WechatSectionControl")), "Wechat API 没有取到内嵌视图。");
            WaitFor(() => window.ActiveSectionName == "WechatSectionControl" && Math.Abs(scroll.VerticalOffset - Offset(wechat)) <= 1.0,
                "显示前请求微信直达后，末尾分区未吸附在视口顶部。");
            Assert(window.FindName("TableVerticalLinesToggle") is null, "常规设置不应提供表格竖线选项。");
            Assert(ReferenceEquals(scroll.Content, panel) && panel.Children.Contains(wechat) && panel.Children.Contains(ai)
                && ai.IsVisible && wechat.IsVisible && ai.Margin == wechat.Margin && Offset(wechat) > Offset(ai),
                "微信和 AI 应连续排列在同一个滚动容器，导航不能隐藏其它设置分区。");

            var selector = (WechatModelPicker)wechat.FindName("WechatModelSelector");
            var toggle = (ToggleButton)selector.FindName("ModelPickerToggle");
            var popup = (Popup)selector.FindName("ModelPickerPopup");
            var picker = (ModelPickerContent)selector.FindName("SharedModelPicker");
            toggle.IsChecked = true;
            WaitFor(() => popup.IsOpen && picker.ModelListControl.SelectedIndex == 0, "微信弹层未加载当前模型。");
            var win10 = Environment.OSVersion.Version.Build is >= 10240 and < 22000;
            Assert(picker.Content is Border { Effect: null } border && border.BorderThickness == new Thickness(win10 ? 1 : 0)
                && (!win10 || (border.BorderBrush as SolidColorBrush)?.Color == Brush(Application.Current, "FloatingOutline").Color),
                "微信模型弹层轮廓不符合系统规则。");
            var rows = picker.ModelListControl.ItemsSource;
            picker.ThinkingSliderControl.Value = 2;
            Pump();
            Assert(popup.IsOpen && ReferenceEquals(rows, picker.ModelListControl.ItemsSource) && picker.ThinkingSliderControl.Value == 2 && configuration.WechatDefault.Thinking == "high",
                "保存微信思考档位后重建了正在操作的弹层，或未保存独立选择。");
            Task.Run(() => configuration.SetWechatDefault(binding.Selection with { Thinking = "low" })).GetAwaiter().GetResult();
            WaitFor(() => selector.ThinkingPickerLabel == ModelPickerContent.DescribeThinking("low"), "后台配置变更未调度到设置窗。");
            Assert(ReferenceEquals(rows, picker.ModelListControl.ItemsSource) && picker.ThinkingSliderControl.Value == 2,
                "后台变更打断了打开的模型选择器。");
            toggle.IsChecked = false;
            Pump();
            toggle.IsChecked = true;
            WaitFor(() => popup.IsOpen && picker.ThinkingSliderControl.Value == 1, "重新打开模型选择器后未读取最新档位。");

            Click((Button)window.FindName("AiModelNavButton"));
            WaitFor(() => window.ActiveSectionName == "AiModelSectionControl" && Math.Abs(scroll.VerticalOffset - Offset(ai)) <= 1.0, "AI 设置导航未定位。");
            Assert(wechat.IsVisible && !popup.IsOpen && !Elements<WechatModelPicker>(ai).Any(),
                "切到 AI 应关闭微信弹层，但保留共享滚动的微信分区；AI 区不得包含微信选择器。");
            scroll.ScrollToVerticalOffset(Offset(wechat));
            WaitFor(() => window.ActiveSectionName == "WechatSectionControl", "向下连续滚动到微信区时，导航高亮未同步。");

            Click((Button)window.FindName("GeneralNavButton"));
            WaitFor(() => window.ActiveSectionName == "GeneralSectionControl" && Math.Abs(scroll.VerticalOffset - Offset((FrameworkElement)window.FindName("GeneralSectionControl"))) <= 1.0,
                "常规导航未定位到目标区域。");
            var languageCombo = (ComboBox)window.FindName("LanguageCombo");
            languageCombo.SelectedValue = "en-US";
            Pump();
            Assert(UiText.Current.CultureName == "en-US" && ((Border)window.FindName("SettingsToast")).Visibility == Visibility.Visible &&
                Equals(((TextBlock)window.FindName("SaveToastText")).Text, UiText.Get("Shell.Saved")), "常规语言未实时应用或没有原保存提示。");
            var theme = (ThemeSettingsSection)window.FindName("ThemeSectionControl");
            Click((Button)theme.FindName("DarkPreset"));
            Assert(!ThemeService.Current.Options.ShowTableVerticalLines && configuration.DesktopDefault == binding.Selection, "已有外观偏好或桌面模型被意外修改。");
            window.Close();
            Assert(!window.IsVisible && File.ReadAllText(appearance).Contains("\"Mode\": \"Dark\"", StringComparison.Ordinal), "关闭设置时没有保存最后的主题修改。");

            double Offset(FrameworkElement section) => section.TransformToAncestor(panel).Transform(new Point()).Y;
        }
        finally
        {
            if (window.IsVisible) window.Close();
            File.Delete(providers);
            File.Delete(language);
            File.Delete(appearance);
            folder.Delete();
        }
    }

    private static void DeclaredThinkingLevels()
    {
        var picker = new ModelPickerContent();
        var option = new ModelOption(new("fixture", "explicit", "off"), "合成模型", new(ThinkingLevels: ["off", "high"]));
        picker.SetCatalog([option], option.Selection);
        Assert(picker.ThinkingSliderControl.Maximum == 1 && picker.ThinkingSliderControl.Value == 0,
            "明示只有关、高两档的模型被加进了默认档，关档不再是首项。");
        ModelSelection? request = null;
        picker.SelectionRequested += result => request = result;
        picker.ThinkingSliderControl.Value = 1;
        Assert(request?.Thinking == "high", "滑块应切到模型实际声明的高档。");
    }

    private static void ProviderValidationDraft() => WithProviderEditor((configuration, editor, path) =>
    {
        var original = File.ReadAllBytes(path);
        var input = (TextBox)editor.FindName("BaseUrlInput");
        var previous = input.Text;
        var status = (TextBlock)editor.FindName("ValidationStatusText");
        try
        {
            input.Text = "http://127.0.0.1:1/bad/v1";
            Assert(File.ReadAllBytes(path).SequenceEqual(original), "仅编辑输入不应保存。");
            var verify = (Button)editor.FindName("TestButton");
            LoseFocus(input, verify);
            Assert(File.ReadAllBytes(path).SequenceEqual(original), "从字段切到验证按钮不应提前保存。");
            Click(verify);
            WaitFor(() => status.Text.Contains("401", StringComparison.Ordinal), "未收到合成连接验证失败。");
            LoseFocus(input, (Button)editor.FindName("AddModelButton"));
            Assert(File.ReadAllBytes(path).SequenceEqual(original) && configuration.ListProviders()[0].Draft.Endpoint == previous,
                "连接测试失败把未提交的地址覆盖到了旧配置。");
            input.Text = "http://127.0.0.1:1/good-alternate/v1";
            LoseFocus(input, (Button)editor.FindName("AddModelButton"));
            Assert(configuration.ListProviders()[0].Draft.Endpoint == input.Text, "修正后的普通失焦不再保存。");
        }
        finally { input.Text = previous; }

        static void LoseFocus(TextBox from, Button to) => from.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, 0, from, to)
        { RoutedEvent = Keyboard.LostKeyboardFocusEvent });
    });

    private static void RestrictedProviderCapabilities() => WithProviderEditor((_, editor, _) =>
    {
        Assert(editor.FindName("VisionCheck") is CheckBox { IsEnabled: false } && editor.FindName("ToolsCheck") is CheckBox { IsEnabled: false },
            "独立宿主注册不支持图片、工具的协议时，界面仍允许选中这两项。");
    });

    private static void PendingProviderValidationDraft()
    {
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        WithProviderEditor((configuration, editor, path) =>
        {
            var original = File.ReadAllBytes(path);
            var input = (TextBox)editor.FindName("BaseUrlInput");
            var previous = input.Text;
            try
            {
                input.Text = "http://127.0.0.1:1/bad/v1";
                Click((Button)editor.FindName("TestButton"));
                Assert(!answer.Task.IsCompleted && ((Button)editor.FindName("CancelButton")).IsVisible, "连接验证未进入等待状态。");
                input.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, 0, input, (Button)editor.FindName("AddModelButton"))
                { RoutedEvent = Keyboard.LostKeyboardFocusEvent });
                Assert(File.ReadAllBytes(path).SequenceEqual(original) && configuration.ListProviders()[0].Draft.Endpoint == previous,
                    "等待验证响应时，焦点切换仍能提交未验证草稿。");
            }
            finally
            {
                answer.TrySetResult();
                WaitFor(() => !((Button)editor.FindName("CancelButton")).IsVisible, "异步验证未完成清理。");
                input.Text = previous;
            }
        }, new RestrictedAdapter { PendingTest = answer.Task });
    }

    private static void DiscoveredModelsAfterSuccess()
    {
        var response = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        WithProviderEditor((configuration, editor, path) =>
        {
            var before = File.ReadAllBytes(path);
            Click((Button)editor.FindName("DiscoverButton"));
            Assert(!response.Task.IsCompleted && File.ReadAllBytes(path).SequenceEqual(before), "等待目录时不应写入配置。");
            response.SetResult();
            WaitFor(() => configuration.ListProviders()[0].Draft.Models.Select(model => model.Model).SequenceEqual(["model", "new-model"]),
                "成功获取模型后没有保存目录。");
        }, new RestrictedAdapter { PendingCatalog = response.Task });
    }

    private static void WithProviderEditor(Action<ConfigurationService, AiModelSettingsSection, string> run, RestrictedAdapter? adapter = null)
    {
        var folder = Directory.CreateTempSubdirectory("tiny-harness-provider-ui-");
        var path = Path.Combine(folder.FullName, "providers.json");
        adapter ??= new RestrictedAdapter();
        var offline = new ModelBinding(new("offline", "activity"), new Offline(), new());
        var configuration = new ConfigurationService(path, new DpapiSecretProtector(), [adapter], offline);
        configuration.SaveProvider(new("fixture", "测试专用", adapter.Protocol.Id, "http://127.0.0.1:1/good/v1", [new("model", new())]), "synthetic-key");
        var view = new AiSettingsView(configuration);
        var window = TestWindow(view);
        window.Width = 640;
        window.Height = 520;
        var previousContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(window.Dispatcher));
        try
        {
            window.Show(); Pump();
            Elements<ToggleButton>(view).Single(item => item.Name == "EditProvider").IsChecked = true;
            Pump();
            run(configuration, Elements<AiModelSettingsSection>(view).Single(), path);
        }
        finally
        {
            window.Close();
            SynchronizationContext.SetSynchronizationContext(previousContext);
            File.Delete(path);
            folder.Delete();
        }
    }

    private sealed class RestrictedAdapter : IProviderAdapter
    {
        public Task? PendingTest { get; init; }
        public Task? PendingCatalog { get; init; }
        public ProviderProtocol Protocol { get; } = new("fixture-protocol", "测试协议", new());
        public IChatModel CreateModel(ProviderConnection connection, ModelProfile model) => new Offline();
        public async Task<IReadOnlyList<string>> ListModelsAsync(ProviderConnection connection, CancellationToken cancellationToken)
        {
            if (PendingCatalog is not null) await PendingCatalog.WaitAsync(cancellationToken);
            return ["model", "new-model"];
        }
        public async Task TestAsync(ProviderConnection connection, ModelProfile model, CancellationToken cancellationToken)
        {
            if (PendingTest is not null) await PendingTest.WaitAsync(cancellationToken);
            if (connection.Endpoint.AbsolutePath.StartsWith("/bad", StringComparison.Ordinal))
                throw new ProviderRequestException(ProviderRequestFailure.Http, 401);
        }
    }

    private sealed class Offline : IChatModel
    {
        public async IAsyncEnumerable<ModelEvent> StreamAsync(ModelRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            yield return new TextDelta("隔离配置用例");
        }
    }

    private static SolidColorBrush Brush(Application app, string name) => app.TryFindResource($"TinyHarness.{name}") as SolidColorBrush
        ?? throw new InvalidOperationException($"缺少主题画刷 TinyHarness.{name}。");

    private static Color ColorValue(string hex) => (Color)ColorConverter.ConvertFromString(hex);

    private static IEnumerable<T> Elements<T>(DependencyObject source) where T : DependencyObject
    {
        if (source is T match) yield return match;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(source); index++)
            foreach (var element in Elements<T>(VisualTreeHelper.GetChild(source, index))) yield return element;
    }

    private static void Click(Button button) { button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button)); Pump(); }
    private static void Pump() => Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, () => { });
    private static void WaitFor(Func<bool> ready, string message)
    {
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (!ready() && DateTime.UtcNow < deadline) { Pump(); Thread.Sleep(10); }
        Assert(ready(), message);
    }
    private static void Assert(bool result, string message) { if (!result) throw new InvalidOperationException(message); }
}
