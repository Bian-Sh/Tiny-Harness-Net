using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using TinyHarness.Configuration;
using TinyHarness.Core;
using TinyHarness.Wpf.Localization;
using TinyHarness.Wpf.Theming;

namespace TinyHarness.Wpf.Settings;

/// <summary>设置窗口提供分区导航、连续滚动定位和就地保存反馈。</summary>
public partial class AppearanceSettingsWindow : Window
{
    private readonly ConfigurationService configuration;
    private readonly DispatcherTimer toastTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private SkillSettingsView? skillSection;
    private Button? skillNav;
    private FrameworkElement[] Sections => skillSection is not null
        ? [GeneralSectionControl, ThemeSectionControl, AiModelSectionControl, WechatSectionControl, skillSection]
        : [GeneralSectionControl, ThemeSectionControl, AiModelSectionControl, WechatSectionControl];
    private Button[] NavButtons => skillNav is not null
        ? [GeneralNavButton, ThemeNavButton, AiModelNavButton, WechatNavButton, skillNav]
        : [GeneralNavButton, ThemeNavButton, AiModelNavButton, WechatNavButton];
    private string? pendingSection;
    private int refreshQueued;
    private bool closed;

    public string ActiveSectionName { get; private set; } = nameof(GeneralSectionControl);
    public WechatSettingsView Wechat => WechatSectionControl;

    public AppearanceSettingsWindow(ConfigurationService configuration) : this(configuration, null) { }

    public AppearanceSettingsWindow(ConfigurationService configuration, SkillCatalog? skills)
    {
        this.configuration = configuration;
        InitializeComponent();
        SetResourceReference(StyleProperty, typeof(Window));
        MaterialSurface.SetIsScope(this, true);
        WindowChromeSupport.Attach(this, Frame);
        ThemeService.Current.RegisterWindow(this);

        LanguageCombo.ItemsSource = LocalizationService.Languages;
        LanguageCombo.SelectedValue = UiText.Current.CultureName;
        LanguageCombo.SelectionChanged += LanguageCombo_SelectionChanged;

        toastTimer.Tick += (_, _) => { toastTimer.Stop(); SettingsToast.Visibility = Visibility.Collapsed; };
        ThemeSectionControl.SaveFeedback += ShowSaveToast;
        AiModelSectionControl.SaveFeedback += ShowSaveToast;
        Wechat.SaveFeedback += ShowSaveToast;
        Wechat.OpenAiSettings += () => NavigateToSection(nameof(AiModelSectionControl));
        AiModelSectionControl.Configure(configuration);
        Wechat.Configure(configuration);
        if (skills is not null) AddSkillSection(skills);
        configuration.Changed += QueueWechatRefresh;
        SetActiveNavButton(ActiveSectionName);

        Loaded += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (closed) return;
            UpdateBottomScrollSpacer();
            if (pendingSection is { } target)
            {
                pendingSection = null;
                GoToSection(target);
            }
            else UpdateActiveSection();
            if (ThemeService.Current.LoadWarning is { } warning) ShowSaveToast(warning, true);
            if (UiText.Current.LoadWarning is { } languageWarning) ShowSaveToast(UiText.Get(languageWarning), true);
        }));
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { Close(); e.Handled = true; } };
    }

    private void AddSkillSection(SkillCatalog skills)
    {
        skillSection = new SkillSettingsView { Name = "SkillSectionControl", Margin = new Thickness(0, 18, 0, 0) };
        skillSection.Configure(skills);
        RegisterName(skillSection.Name, skillSection);
        SettingsContentPanel.Children.Insert(SettingsContentPanel.Children.IndexOf(BottomScrollSpacer), skillSection);

        skillNav = new Button { Name = "SkillNavButton", Tag = skillSection.Name, Style = (Style)FindResource("SettingsNavButtonStyle") };
        UiText.Bind(skillNav, ContentControl.ContentProperty, "Skill.Title");
        skillNav.Click += SettingsNavButton_Click;
        RegisterName(skillNav.Name, skillNav);
        SettingsNavPanel.Children.Add(skillNav);
    }

    public void NavigateToSection(string sectionName)
    {
        if (!Sections.Any(section => section.Name == sectionName)) return;
        if (!IsLoaded) pendingSection = sectionName;
        else Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => GoToSection(sectionName)));
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel) return;
        var themeOk = ThemeSectionControl.Flush();
        var aiOk = AiModelSectionControl.Flush();
        e.Cancel = !themeOk || !aiOk;
        if (e.Cancel) NavigateToSection(aiOk ? nameof(ThemeSectionControl) : nameof(AiModelSectionControl));
        else
        {
            AiModelSectionControl.CancelPendingOperations();
            Wechat.WechatModelSelector.ClosePopup();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        closed = true;
        configuration.Changed -= QueueWechatRefresh;
        toastTimer.Stop();
        base.OnClosed(e);
    }

    private void QueueWechatRefresh()
    {
        if (Interlocked.Exchange(ref refreshQueued, 1) != 0) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            Interlocked.Exchange(ref refreshQueued, 0);
            if (closed) return;
            var selector = Wechat.WechatModelSelector;
            // 弹层内的点击也会保存配置；保持打开时的列表和滑块，重新打开时再取完整目录。
            selector.Refresh(refreshPopup: !selector.ModelPickerPopup.IsOpen);
        }));
    }

    private void LanguageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LanguageCombo.SelectedValue is not string language || language == UiText.Current.CultureName) return;
        try
        {
            UiText.SetLanguage(language);
            ShowSaveToast(UiText.Get("Shell.Saved"), false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LanguageCombo.SelectedValue = UiText.Current.CultureName;
            ShowSaveToast(UiText.Get("Shell.LanguageSaveFailed"), true);
        }
    }

    private void ShowSaveToast(string message, bool error)
    {
        toastTimer.Stop();
        SaveToastText.Text = message;
        if (string.IsNullOrEmpty(message)) { SettingsToast.Visibility = Visibility.Collapsed; return; }
        SettingsToast.SetResourceReference(Border.BackgroundProperty, error ? "TinyHarness.DangerSoft" : "TinyHarness.Accent");
        SaveToastText.SetResourceReference(TextBlock.ForegroundProperty, error ? "TinyHarness.Danger" : "TinyHarness.AccentText");
        SettingsToast.Visibility = Visibility.Visible;
        if (!error) toastTimer.Start();
    }

    private void SettingsNavButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string name }) GoToSection(name);
    }

    private void GoToSection(string name)
    {
        if (closed || !SettingsScrollViewer.IsLoaded || Sections.FirstOrDefault(section => section.Name == name) is not { } target) return;
        if (target != WechatSectionControl) Wechat.WechatModelSelector.ClosePopup();
        UpdateBottomScrollSpacer();
        SettingsScrollViewer.UpdateLayout();
        SettingsScrollViewer.ScrollToVerticalOffset(Math.Clamp(GetSectionOffset(target), 0, SettingsScrollViewer.ScrollableHeight));
        SetActiveNavButton(name);
    }

    private void SettingsContentPanel_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateBottomScrollSpacer();

    private void SettingsScrollViewer_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, SettingsScrollViewer) || e.VerticalChange == 0 && e.ExtentHeightChange == 0 && e.ViewportHeightChange == 0) return;
        UpdateBottomScrollSpacer();
        UpdateActiveSection();
    }

    private void UpdateBottomScrollSpacer()
    {
        if (!SettingsScrollViewer.IsLoaded || SettingsScrollViewer.ViewportHeight <= 0 || !WechatSectionControl.IsLoaded) return;
        var withoutSpacer = SettingsContentPanel.ActualHeight - BottomScrollSpacer.ActualHeight;
        var required = Math.Max(0, GetSectionOffset(Sections[^1]) + SettingsScrollViewer.ViewportHeight - withoutSpacer);
        if (Math.Abs(BottomScrollSpacer.Height - required) > .5) BottomScrollSpacer.Height = required;
    }

    private double GetSectionOffset(FrameworkElement section) => section.TransformToAncestor(SettingsContentPanel).Transform(new Point(0, 0)).Y;

    private void UpdateActiveSection()
    {
        if (!SettingsContentPanel.IsLoaded) return;
        var offset = SettingsScrollViewer.VerticalOffset + 64;
        var active = GeneralSectionControl.Name;
        foreach (var section in Sections)
            if (GetSectionOffset(section) <= offset) active = section.Name;
        SetActiveNavButton(active);
    }

    private void SetActiveNavButton(string name)
    {
        ActiveSectionName = name;
        foreach (var button in NavButtons)
        {
            var active = string.Equals(button.Tag as string, name, StringComparison.Ordinal);
            if (active) button.SetResourceReference(Control.BackgroundProperty, "TinyHarness.Settings.SurfaceHoverBrush");
            else button.Background = Brushes.Transparent;
            button.SetResourceReference(Control.ForegroundProperty, active ? "TinyHarness.Settings.TextPrimaryBrush" : "TinyHarness.Settings.TextSecondaryBrush");
            button.FontWeight = active ? FontWeights.SemiBold : FontWeights.Medium;
        }
    }
}
