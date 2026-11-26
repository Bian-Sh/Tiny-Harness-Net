using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using TinyHarness.Configuration;
using TinyHarness.Wpf.Localization;

namespace TinyHarness.Wpf.Settings;

public partial class AiModelSettingsSection
{
    private readonly Dictionary<string, (TextBlock Label, Button? Refresh)> identities = [];
    private string? thinkingModel;
    private ModelProfile? ThinkingModel => saved.Draft.Models.FirstOrDefault(model => model.Model == thinkingModel);

    private void ModelThinkingEdit_Click(object sender, RoutedEventArgs e)
    {
        if (discovering || sender is not Button { DataContext: string name } button || !Flush()) return;
        thinkingModel = name;
        RefreshThinkingPopup();
        ModelThinkingPopup.PlacementTarget = button.Tag as UIElement ?? button;
        ModelThinkingPopup.IsOpen = true;
    }

    private void RefreshThinkingPopup()
    {
        if (ThinkingModel is not { } model || Protocol is not { } protocol) return;
        updating = true;
        try
        {
            var mode = ThinkingCapabilities.GetControlMode(protocol.Id, model);
            var anthropic = protocol.Id == "anthropic-messages";
            ThinkingControlModeLabel.Visibility = ThinkingControlModePicker.Visibility = anthropic ? Visibility.Visible : Visibility.Collapsed;
            ThinkingControlModePicker.SelectedItem = mode;
            SupportedThinkingLevels.Items.Clear();
            foreach (var level in ThinkingCapabilities.GetCandidates(protocol.Id, mode).Where(level => protocol.Capabilities.ThinkingLevels?.Contains(level) == true))
            {
                var box = new CheckBox { Tag = level, IsChecked = model.Capabilities.ThinkingLevels?.Contains(level) == true, Margin = new Thickness(0, 4, 14, 4) };
                var key = "Settings.AI.Thinking" + (level == "xhigh" ? "ExtraHigh" : char.ToUpperInvariant(level[0]) + level[1..]);
                UiText.Bind(box, ContentControl.ContentProperty, key);
                UiText.Bind(box, AutomationProperties.NameProperty, key);
                box.SetResourceReference(StyleProperty, "TinyHarness.Settings.CheckBox");
                box.Checked += ThinkingLevel_Changed;
                box.Unchecked += ThinkingLevel_Changed;
                SupportedThinkingLevels.Items.Add(box);
            }
            ThinkingCapabilityHint.Text = UiText.Get("Settings.AI.ThinkingHint") + " " +
                UiText.Get(anthropic && mode == "budget" ? "Settings.AI.ThinkingBudgetHint" : "Settings.AI.ThinkingDefaultHint");
        }
        finally { updating = false; }
    }

    private void ThinkingLevel_Changed(object sender, RoutedEventArgs e)
    {
        if (updating || ThinkingModel is not { } model) return;
        var levels = SupportedThinkingLevels.Items.OfType<CheckBox>().Where(item => item.IsChecked == true).Select(item => (string)item.Tag).ToArray();
        if (levels.Length == 0 || !UpdateThinking(model, model.ThinkingMode, levels)) RefreshThinkingPopup();
    }

    private void ThinkingControlMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updating || ThinkingModel is not { } model || Protocol is not { } protocol || ThinkingControlModePicker.SelectedItem is not string mode) return;
        var levels = ThinkingCapabilities.GetCandidates(protocol.Id, mode).Where(level => protocol.Capabilities.ThinkingLevels?.Contains(level) == true).ToArray();
        UpdateThinking(model, mode, levels);
        RefreshThinkingPopup();
    }

    private bool UpdateThinking(ModelProfile model, string? mode, string[] levels) => Commit(saved.Draft.Models.Select(item => item.Model != model.Model ? item :
        item with { ThinkingMode = mode, DefaultThinking = Array.IndexOf(levels, item.DefaultThinking) >= 0 ? item.DefaultThinking : levels.FirstOrDefault(),
            Capabilities = item.Capabilities with { ThinkingLevels = levels } }).ToArray());

    private void CreateIdentityChoices()
    {
        foreach (var identity in new[] { "none", "claude-code", "codex", "grok" })
        {
            var panel = new DockPanel();
            var label = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            Button? refresh = null;
            if (identity != "none")
            {
                refresh = new Button { Content = "↻", Width = 26, Height = 26, MinWidth = 0, Padding = new(2), Margin = new(6, 0, 0, 0), IsEnabled = identity != "grok" };
                UiText.Bind(refresh, ToolTipProperty, identity == "grok" ? "Settings.AI.IdentityRefreshUnavailable" : "Settings.AI.IdentityRefreshHint");
                refresh.PreviewMouseLeftButtonDown += async (_, e) => { e.Handled = true; await RefreshIdentityVersion(identity); };
                refresh.Click += async (_, e) => { e.Handled = true; await RefreshIdentityVersion(identity); };
                DockPanel.SetDock(refresh, Dock.Right);
                panel.Children.Add(refresh);
            }
            panel.Children.Add(label);
            CliIdentityPicker.Items.Add(new ComboBoxItem { Tag = identity, Content = panel });
            identities.Add(identity, (label, refresh));
        }
    }

    private void RefreshIdentity()
    {
        var options = saved.Draft.Options with { CliIdentity = CliIdentityPicker.SelectedValue as string ?? "none" };
        foreach (var (identity, (label, button)) in identities)
        {
            label.Text = identity == "none" ? UiText.Get("Settings.AI.NoIdentity") : ModelClientIdentity.GetDisplayLabel(options, identity);
            label.ToolTip = label.Text;
            if (button is not null) AutomationProperties.SetName(button, UiText.Format("Settings.AI.RefreshIdentityName", label.Text));
        }
        var headers = ModelClientIdentity.BuildHeaders(options);
        CliIdentitySummary.Text = headers.TryGetValue("User-Agent", out var agent) ? agent : UiText.Get("Settings.AI.NoIdentitySummary");
        CliIdentitySummary.ToolTip = headers.Count == 0 ? UiText.Get("Settings.AI.NoIdentityHint") :
            UiText.Format("Settings.AI.IdentityHeadersHint", string.Join("\n", headers.Select(item => item.Key + ": " + item.Value)));
    }

    private async Task RefreshIdentityVersion(string identity)
    {
        if (identityRefresh is not null || identity is not ("claude-code" or "codex") || !Flush()) return;
        using var pending = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        identityRefresh = pending;
        SetIdentityRefreshEnabled(false);
        try
        {
            var next = await ModelClientIdentity.RefreshVersionAsync(saved.Draft.Options, identity, pending.Token);
            if (pending.IsCancellationRequested) return;
            if (next is null) { SetStatus(UiText.Get("Settings.AI.IdentityRefreshFailed"), true); return; }
            if (Commit(options: saved.Draft.Options with { CliIdentityVersions = next.CliIdentityVersions }))
            { RefreshIdentity(); SetStatus(UiText.Get("Settings.AI.IdentityRefreshed"), false); }
        }
        catch (OperationCanceledException) when (pending.IsCancellationRequested) { }
        finally { identityRefresh = null; SetIdentityRefreshEnabled(true); }
    }

    private void SetIdentityRefreshEnabled(bool value)
    {
        foreach (var (identity, (_, button)) in identities)
            if (button is not null) button.IsEnabled = value && identity != "grok";
    }

    private void LanguageChanged(object? sender, PropertyChangedEventArgs e)
    {
        RefreshIdentity(); RebuildReconnectChips(); RefreshTest();
        if (ModelThinkingPopup.IsOpen) RefreshThinkingPopup();
    }

    private sealed record ReconnectChip(int Code, string Label, string Description, bool Enabled, bool Custom);
    private ContentPresenter ReconnectAddItem => (ContentPresenter)FindResource("ReconnectAddItem");
    private Button ReconnectAddButton => (Button)ReconnectAddItem.Content;
    private ProviderReconnectPolicy Reconnect => saved.Draft.Options.Reconnect;

    private void RebuildReconnectChips()
    {
        var chips = ProviderReconnectPolicy.BuiltInStatusCodes.Select(code => new ReconnectChip(code,
            code.ToString(CultureInfo.InvariantCulture), UiText.Get($"Settings.AI.ReconnectHttp{code}"), Reconnect.IsEnabled(code), false));
        var custom = Reconnect.CustomRules.Select(rule => new ReconnectChip(rule.StatusCode, rule.StatusCode.ToString(CultureInfo.InvariantCulture),
            string.IsNullOrEmpty(rule.Note) ? UiText.Format("Settings.AI.ReconnectCustomHint", rule.StatusCode) : rule.Note, rule.Enabled, true));
        ReconnectChips.Items.Clear();
        foreach (var chip in chips.Concat(custom)) ReconnectChips.Items.Add(chip);
        ReconnectChips.Items.Add(ReconnectAddItem);
    }

    private bool SaveReconnect(ProviderReconnectPolicy candidate) => Commit(options: saved.Draft.Options with { Reconnect = candidate });

    private void ReconnectToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (updating || sender is not ToggleButton { IsLoaded: true, DataContext: ReconnectChip chip } button) return;
        var enabled = button.IsChecked == true;
        if (Reconnect.IsEnabled(chip.Code) == enabled) return;
        var candidate = chip.Custom ? Reconnect with { CustomRules = Reconnect.CustomRules.Select(rule => rule.StatusCode == chip.Code ? rule with { Enabled = enabled } : rule).ToArray() }
            : Reconnect with { EnabledStatusCodes = enabled ? [.. Reconnect.EnabledStatusCodes, chip.Code] : Reconnect.EnabledStatusCodes.Where(value => value != chip.Code).ToArray() };
        if (!SaveReconnect(candidate)) button.SetCurrentValue(ToggleButton.IsCheckedProperty, !enabled);
    }

    private void ReconnectDelete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ReconnectChip { Custom: true } chip }) return;
        if (SaveReconnect(Reconnect with { CustomRules = Reconnect.CustomRules.Where(rule => rule.StatusCode != chip.Code).ToArray() }))
        {
            RebuildReconnectChips(); ReconnectAddButton.BringIntoView(); ReconnectAddButton.Focus();
        }
        e.Handled = true;
    }

    private static CustomPopupPlacement[] PlaceReconnectPopup(Size popup, Size button, Point offset) =>
        [new(new Point(button.Width - popup.Width, button.Height + 3), PopupPrimaryAxis.Horizontal),
         new(new Point(button.Width - popup.Width, -popup.Height - 3), PopupPrimaryAxis.Horizontal)];

    private void ReconnectAdd_Click(object sender, RoutedEventArgs e)
    {
        if (ReconnectRulePopup.IsOpen) { CloseReconnectPopup(); return; }
        ReconnectCodeInput.Clear(); ReconnectNoteInput.Clear(); ReconnectInputError.Visibility = Visibility.Collapsed;
        ReconnectRulePopup.CustomPopupPlacementCallback = PlaceReconnectPopup;
        ReconnectRulePopup.PlacementTarget = ReconnectAddButton;
        ReconnectRulePopup.IsOpen = true;
        _ = Dispatcher.InvokeAsync(() => { if (ReconnectRulePopup.IsOpen) ReconnectCodeInput.Focus(); }, DispatcherPriority.Input);
    }

    private void ReconnectConfirm_Click(object sender, RoutedEventArgs e) => ConfirmReconnectRule();
    private void ReconnectCancel_Click(object sender, RoutedEventArgs e) => CloseReconnectPopup();

    private void ReconnectPopup_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { CloseReconnectPopup(); e.Handled = true; }
        else if (e.Key == Key.Enter && e.OriginalSource is TextBox) { ConfirmReconnectRule(); e.Handled = true; }
    }

    private void CloseReconnectPopup() { ReconnectRulePopup.IsOpen = false; ReconnectAddButton.Focus(); }

    private void ConfirmReconnectRule()
    {
        var text = ReconnectCodeInput.Text.Trim();
        if (text.Length != 3 || !text.All(char.IsAsciiDigit) || !int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var code) || code is < 400 or > 599)
        { ShowReconnectError("ReconnectCodeInvalid"); return; }
        if (ProviderReconnectPolicy.BuiltInStatusCodes.Contains(code) || Reconnect.CustomRules.Any(rule => rule.StatusCode == code))
        { ShowReconnectError("ReconnectDuplicate"); return; }
        if (!ProviderReconnectPolicy.AllowsCustomStatus(code)) { ShowReconnectError("ReconnectCodeExcluded"); return; }
        var note = ReconnectNoteInput.Text.Trim();
        if (note.Length > 80 || note.Any(char.IsControl)) { ShowReconnectError("ReconnectNoteInvalid"); return; }
        if (!SaveReconnect(Reconnect with { CustomRules = [.. Reconnect.CustomRules, new(code, note)] })) { ShowReconnectError("ReconnectSaveFailed"); return; }
        RebuildReconnectChips(); CloseReconnectPopup();
        _ = Dispatcher.InvokeAsync(() => { ReconnectChipScroll.ScrollToBottom(); ReconnectAddButton.Focus(); }, DispatcherPriority.Loaded);
    }

    private void ShowReconnectError(string key)
    {
        UiText.Bind(ReconnectInputError, TextBlock.TextProperty, "Settings.AI." + key);
        ReconnectInputError.Visibility = Visibility.Visible;
    }
}
