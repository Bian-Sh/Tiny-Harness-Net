using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using TinyHarness.Core;
using TinyHarness.Wpf.Localization;

namespace TinyHarness.Wpf.Settings;

public partial class SkillSettingsView : UserControl
{
    private SkillCatalog? catalog;
    private SkillPreview? preview;

    public SkillSettingsView()
    {
        InitializeComponent();
        ThemeService.EnsureResources(this);
        PropertyChangedEventManager.AddHandler(UiText.Current, (_, _) => ShowState(), nameof(LocalizationService.CultureName));
    }

    public void Configure(SkillCatalog catalog)
    {
        this.catalog = catalog;
        PreviewSkillButton.IsEnabled = catalog.CanManageUserSkills;
        Reload(null);
    }

    /// <summary>预览文件内容，不修改已批准版本。</summary>
    public void PreviewImport(string path)
    {
        if (catalog is null) return;
        try
        {
            preview = catalog.PreviewImport(path);
            ShowPreview(UiText.Format("Skill.PendingPreview", preview.Title, preview.Id), preview.Markdown);
            ApprovalActions.Visibility = Visibility.Visible;
            SkillEnableButton.Visibility = SkillDisableButton.Visibility = Visibility.Collapsed;
            SkillStatus.Visibility = Visibility.Collapsed;
        }
        catch (Exception error) when (IsSkillError(error))
        {
            ShowSelection();
            Report("Skill.ImportFailed", true);
        }
    }

    private void Reload(string? id)
    {
        try
        {
            var entries = catalog?.List() ?? [];
            SkillList.ItemsSource = entries;
            SkillList.SelectedValue = id ?? entries.FirstOrDefault()?.Id;
            ShowSelection();
        }
        catch (Exception error) when (IsSkillError(error)) { Report("Skill.CatalogUnavailable", true); }
    }

    private void Choose_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = UiText.Get("Skill.Choose"), Filter = "SKILL.md|SKILL.md", CheckFileExists = true };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) PreviewImport(dialog.FileName);
    }

    private void Approve_Click(object sender, RoutedEventArgs e)
    {
        if (catalog is null || preview is not { } candidate) return;
        try
        {
            var entry = catalog.Approve(candidate);
            Reload(entry.Id);
            Report("Skill.Saved", false);
        }
        catch (Exception error) when (IsSkillError(error))
        {
            Reload(SkillList.SelectedValue as string);
            Report("Skill.SaveFailed", true);
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => ShowSelection();
    private void Enable_Click(object sender, RoutedEventArgs e) => SetEnabled(true);
    private void Disable_Click(object sender, RoutedEventArgs e) => SetEnabled(false);

    private void SetEnabled(bool enabled)
    {
        if (catalog is null || SkillList.SelectedItem is not SkillInfo item || item.IsBuiltIn || preview is not null) return;
        try
        {
            catalog.SetEnabled(item.Id, item.Version, enabled);
            Reload(item.Id);
            Report("Skill.Saved", false);
        }
        catch (Exception error) when (IsSkillError(error))
        {
            Reload(item.Id);
            Report("Skill.SaveFailed", true);
        }
    }

    private void SkillList_SelectionChanged(object sender, SelectionChangedEventArgs e) => ShowSelection();

    private void ShowSelection()
    {
        preview = null;
        ApprovalActions.Visibility = Visibility.Collapsed;
        SkillStatus.Visibility = Visibility.Collapsed;
        ShowPreview(null, null);
        ShowState();
        if (SkillList.SelectedItem is not SkillInfo item || catalog is null) return;
        try { ShowPreview(item.Title, catalog.ReadMarkdown(item.Id)); }
        catch (Exception error) when (IsSkillError(error)) { Report("Skill.CatalogUnavailable", true); }
    }

    private void ShowState()
    {
        if (!Dispatcher.CheckAccess()) { _ = Dispatcher.InvokeAsync(ShowState); return; }
        var entry = SkillList.SelectedItem as SkillInfo;
        SkillState.Text = UiText.Get(entry is null ? "Skill.Empty" : entry.IsBuiltIn ? "Skill.BuiltIn" : entry.Enabled ? "Skill.Enabled" : "Skill.Disabled");
        SkillEnableButton.Visibility = preview is null && entry is { IsBuiltIn: false, Enabled: false } ? Visibility.Visible : Visibility.Collapsed;
        SkillDisableButton.Visibility = preview is null && entry is { IsBuiltIn: false, Enabled: true } ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowPreview(string? title, string? markdown)
    {
        SkillPreviewTitle.Text = title ?? "";
        SkillMarkdown.Text = markdown ?? "";
        SkillPreviewTitle.Visibility = SkillMarkdown.Visibility = markdown is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Report(string key, bool failed)
    {
        SkillStatus.Text = UiText.Get(key);
        SkillStatus.SetResourceReference(TextBlock.ForegroundProperty, failed ? "TinyHarness.Danger" : "TinyHarness.Settings.TextSecondaryBrush");
        SkillStatus.Visibility = Visibility.Visible;
    }

    private static bool IsSkillError(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException
        or InvalidOperationException or JsonException or ArgumentException;
}
