using System.Windows;
using System.Windows.Controls;

namespace TinyHarness.Wpf;

/// <summary>绘制标题与按钮；拖动、双击和边缘缩放交由 WindowChrome 的原生非客户区处理。</summary>
public partial class WindowTitleBar : UserControl
{
    public static readonly DependencyProperty BrandingVisibilityProperty = DependencyProperty.Register(nameof(BrandingVisibility), typeof(Visibility), typeof(WindowTitleBar), new PropertyMetadata(Visibility.Visible));
    public static readonly DependencyProperty ApplicationToolsVisibilityProperty = DependencyProperty.Register(nameof(ApplicationToolsVisibility), typeof(Visibility), typeof(WindowTitleBar), new PropertyMetadata(Visibility.Collapsed));
    public static readonly DependencyProperty MinimizeButtonVisibilityProperty = DependencyProperty.Register(nameof(MinimizeButtonVisibility), typeof(Visibility), typeof(WindowTitleBar), new PropertyMetadata(Visibility.Visible));
    public static readonly DependencyProperty MaximizeButtonVisibilityProperty = DependencyProperty.Register(nameof(MaximizeButtonVisibility), typeof(Visibility), typeof(WindowTitleBar), new PropertyMetadata(Visibility.Visible));
    public static readonly DependencyProperty AssistantHasPendingProperty = DependencyProperty.Register(nameof(AssistantHasPending), typeof(bool), typeof(WindowTitleBar), new PropertyMetadata(false));
    public static readonly DependencyProperty AssistantIsFloatingProperty = DependencyProperty.Register(nameof(AssistantIsFloating), typeof(bool), typeof(WindowTitleBar), new PropertyMetadata(false));

    public Visibility BrandingVisibility { get => (Visibility)GetValue(BrandingVisibilityProperty); set => SetValue(BrandingVisibilityProperty, value); }
    public Visibility ApplicationToolsVisibility { get => (Visibility)GetValue(ApplicationToolsVisibilityProperty); set => SetValue(ApplicationToolsVisibilityProperty, value); }
    public Visibility MinimizeButtonVisibility { get => (Visibility)GetValue(MinimizeButtonVisibilityProperty); set => SetValue(MinimizeButtonVisibilityProperty, value); }
    public Visibility MaximizeButtonVisibility { get => (Visibility)GetValue(MaximizeButtonVisibilityProperty); set => SetValue(MaximizeButtonVisibilityProperty, value); }

    /// <summary>有待确认事项时显示强调色。</summary>
    public bool AssistantHasPending { get => (bool)GetValue(AssistantHasPendingProperty); set => SetValue(AssistantHasPendingProperty, value); }

    /// <summary>助手已浮出时，入口改为激活窗口。</summary>
    public bool AssistantIsFloating { get => (bool)GetValue(AssistantIsFloatingProperty); set => SetValue(AssistantIsFloatingProperty, value); }

    public event RoutedEventHandler? AssistantRequested;
    public event RoutedEventHandler? SettingsRequested;
    public event RoutedEventHandler? CloseRequested;

    public WindowTitleBar()
    {
        InitializeComponent();
        ThemeService.EnsureResources(this);
    }

    private void Assistant_Click(object sender, RoutedEventArgs e) => AssistantRequested?.Invoke(this, e);
    private void Settings_Click(object sender, RoutedEventArgs e) => SettingsRequested?.Invoke(this, e);

    private void Minimize_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is { } window) SystemCommands.MinimizeWindow(window);
    }

    private void Maximize_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is not { } window) return;
        if (window.WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(window);
        else SystemCommands.MaximizeWindow(window);
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        if (CloseRequested is not null) CloseRequested.Invoke(this, e);
        else if (Window.GetWindow(this) is { } window) SystemCommands.CloseWindow(window);
    }
}
