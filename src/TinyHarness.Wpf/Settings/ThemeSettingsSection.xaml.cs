using TinyHarness.Wpf.Localization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using TinyHarness.Wpf.Theming;

namespace TinyHarness.Wpf.Settings;

/// <summary>对照 DiskPilot-X 的主题分区，沿用即时预览、预设保留材质偏好和自动保存交互。</summary>
public partial class ThemeSettingsSection : UserControl
{
    private bool updating = true;
    private bool pending;
    private readonly DispatcherTimer saveTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    public event Action<string, bool>? SaveFeedback;

    public ThemeSettingsSection()
    {
        InitializeComponent();
        ThemeService.EnsureResources(this);
        GlassToggle.IsEnabled = !WindowsVersion.IsWindows10;
        if (WindowsVersion.IsWindows10) UiText.Bind(GlassHint, TextBlock.TextProperty, "Settings.Theme.GlassWindows10");
        saveTimer.Tick += (_, _) => Flush();
        Reload();
        Loaded += (_, _) =>
        {
            ThemeService.Current.Changed -= OnThemeChanged;
            ThemeService.Current.Changed += OnThemeChanged;
            Reload();
            Dispatcher.BeginInvoke(UpdateHint, DispatcherPriority.Loaded);
        };
        Unloaded += (_, _) => { ThemeService.Current.Changed -= OnThemeChanged; saveTimer.Stop(); };
    }

    private void OnThemeChanged(object? sender, EventArgs args) => Reload();

    private void Reload()
    {
        updating = true;
        var options = ThemeService.Current.Options;
        ThemeColorPicker.SelectedColor = (Color)ColorConverter.ConvertFromString(options.Background);
        GlassToggle.IsChecked = !WindowsVersion.IsWindows10 && options.GlassEnabled;
        KeepBackgroundGlassToggle.IsChecked = !WindowsVersion.IsWindows10 && options.KeepGlassWhenInactive;
        GlassTransparencySlider.Value = options.Opacity * 100;
        OpacityText.Text = $"{options.Opacity * 100:F0}%";
        updating = false;
        UpdateHint();
    }

    private void UpdateHint()
    {
        var window = Window.GetWindow(this);
        var showHint = WindowsVersion.IsWindows10
            || (ThemeService.Current.Options.GlassEnabled && window is not null && window.IsLoaded && !ThemeService.IsGlassActive(window));
        GlassHint.Visibility = showHint ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Preview(ThemeOptions options)
    {
        if (updating) return;
        ThemeService.Current.Apply(options, persist: false);
        pending = true;
        OpacityText.Text = $"{options.Opacity * 100:F0}%";
        UpdateHint();
        saveTimer.Stop(); saveTimer.Start();
    }

    public bool Flush()
    {
        ThemeColorPicker.CommitInput();
        saveTimer.Stop();
        if (!pending) return true;
        try
        {
            ThemeService.Current.Apply(ThemeService.Current.Options);
            pending = false;
            SaveFeedback?.Invoke(UiText.Get("Settings.Theme.Applied"), false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SaveFeedback?.Invoke(UiText.Get("Settings.Theme.SaveFailed"), true);
            return false;
        }
    }

    private void ApplyPreset(ThemeOptions preset, Button button)
    {
        var current = ThemeService.Current.Options;
        Preview(preset with { GlassEnabled = current.GlassEnabled, KeepGlassWhenInactive = current.KeepGlassWhenInactive, Opacity = current.Opacity, ShowTableVerticalLines = current.ShowTableVerticalLines });
        Reload();
        if (!SystemParameters.ClientAreaAnimation) return;
        button.RenderTransformOrigin = new Point(.5, .5);
        var scale = new ScaleTransform(1, 1); button.RenderTransform = scale;
        var pulse = new DoubleAnimation(.95, 1, TimeSpan.FromMilliseconds(130));
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, pulse); scale.BeginAnimation(ScaleTransform.ScaleYProperty, pulse);
    }

    private void LightPreset_Click(object sender, RoutedEventArgs e) => ApplyPreset(ThemeOptions.Light, (Button)sender);
    private void DarkPreset_Click(object sender, RoutedEventArgs e) => ApplyPreset(ThemeOptions.Dark, (Button)sender);
    private void ThemeColorPicker_Changed(object sender, RoutedPropertyChangedEventArgs<Color> e)
    {
        if (!updating) Preview(ThemeService.Current.Options.WithBackground(e.NewValue));
    }
    private void Glass_Changed(object sender, RoutedEventArgs e)
    {
        if (!updating && !WindowsVersion.IsWindows10) Preview(ThemeService.Current.Options with { GlassEnabled = GlassToggle.IsChecked == true, KeepGlassWhenInactive = KeepBackgroundGlassToggle.IsChecked == true });
    }
    private void Transparency_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!updating && !WindowsVersion.IsWindows10) Preview(ThemeService.Current.Options with { Opacity = e.NewValue / 100 });
    }
}
