using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using TinyHarness.Configuration;
using TinyHarness.Core;
using TinyHarness.Wpf.Controls;
using TinyHarness.Wpf.Localization;

namespace TinyHarness.Wpf.Settings;

/// <summary>失焦或回车时提交；未通过校验的输入和上一次有效配置各自保留。</summary>
public partial class AiModelSettingsSection : UserControl
{
    public static readonly DependencyProperty LabelColumnWidthProperty = DependencyProperty.Register(
        nameof(LabelColumnWidth), typeof(GridLength), typeof(AiModelSettingsSection), new PropertyMetadata(new GridLength(120)));
    public GridLength LabelColumnWidth { get => (GridLength)GetValue(LabelColumnWidthProperty); private set => SetValue(LabelColumnWidthProperty, value); }

    private readonly ConfigurationService configuration;
    private readonly Func<string> providerName;
    private readonly SettingsOrderDrag<string> orderDrag;
    private ProviderProfile saved;
    private CancellationTokenSource? request;
    private CancellationTokenSource? identityRefresh;
    private bool updating = true;
    private bool failed;
    private bool discovering;
    private bool rejectedConnectionEdit;

    internal event Action<ProviderProfile>? Saved;
    internal event Action<string, bool>? SaveFeedback;
    internal event Action<ConnectionTestState>? ConfigurationStateChanged;

    internal AiModelSettingsSection(ConfigurationService configuration, ProviderProfile profile, Func<string> providerName)
    {
        this.configuration = configuration;
        this.providerName = providerName;
        saved = profile;
        InitializeComponent();
        orderDrag = new(ModelOrderList, () => ModelOrderScroll, () => saved.Draft.Models.Select(item => item.Model).ToArray(), MoveModel, "ModelRow");
        ApiFormatBox.ItemsSource = configuration.Protocols.Select(item => item.Id).ToArray();
        ApiFormatBox.SelectedItem = profile.Draft.Protocol;
        foreach (var (value, key) in new[] { ("system", "SystemProxy"), ("direct", "DirectProxy"), ("custom", "CustomProxy") })
        {
            var item = new ComboBoxItem { Tag = value };
            UiText.Bind(item, ContentControl.ContentProperty, "Settings.AI." + key);
            ProxyModeBox.Items.Add(item);
        }
        ThinkingControlModePicker.ItemsSource = new[] { "budget", "effort" };
        CreateIdentityChoices();
        BaseUrlInput.Text = profile.Draft.Endpoint;
        ModelsUrlInput.Text = profile.Draft.ModelsEndpoint ?? "";
        var options = profile.Draft.Options;
        CliIdentityPicker.SelectedValue = options.CliIdentity;
        ProxyModeBox.SelectedValue = options.Proxy.Mode;
        ProxyHostInput.Text = options.Proxy.Host;
        ProxyPortInput.Text = options.Proxy.Port.ToString(CultureInfo.InvariantCulture);
        ProxyUsernameInput.Text = options.Proxy.Username;
        VisionCheck.IsChecked = profile.Draft.Models.Any(model => model.Capabilities.Images);
        ToolsCheck.IsChecked = profile.Draft.Models.Any(model => model.Capabilities.Tools);
        RefreshModelList();
        RefreshSecretHints();
        RefreshIdentity();
        RebuildReconnectChips();
        UpdateProxyState();
        UpdateCapabilityState();
        updating = false;
        RefreshTest();
        AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler(InputChanged));
        AddHandler(PasswordBox.PasswordChangedEvent, new RoutedEventHandler(InputChanged));
        PropertyChangedEventManager.AddHandler(UiText.Current, LanguageChanged, nameof(LocalizationService.CultureName));
        Unloaded += (_, _) => CancelPendingOperations();
    }

    internal void UseEmbeddedPresentation()
    {
        SectionHeading.Visibility = Visibility.Collapsed;
        SettingsCard.BorderThickness = new Thickness(0);
        SettingsCard.CornerRadius = new CornerRadius(0);
        SettingsCard.Background = Brushes.Transparent;
    }

    private void RefreshSecretHints()
    {
        const string masked = "●●●●●●●●";
        if (saved.HasApiKey) PlaceholderTextBox.SetPlaceholderText(ApiKeyBox, masked);
        else UiText.Bind(ApiKeyBox, PlaceholderTextBox.PlaceholderTextProperty, "Settings.AI.ApiKeyPlaceholder");
        if (saved.HasProxyPassword) PlaceholderTextBox.SetPlaceholderText(ProxyPasswordBox, masked);
        else UiText.Bind(ProxyPasswordBox, PlaceholderTextBox.PlaceholderTextProperty, "Settings.AI.ProxyPasswordPlaceholder");
        PasswordInput.SetRevealEnabled(ApiKeyBox, true);
        PasswordInput.SetRevealEnabled(ProxyPasswordBox, true);
    }

    private string? ApiEdit => ApiKeyBox.Password.Length == 0 ? null : ApiKeyBox.Password;
    private string? ProxyEdit => ProxyPasswordBox.Password.Length == 0 ? null : ProxyPasswordBox.Password;
    private ProviderProtocol? Protocol => configuration.Protocols.FirstOrDefault(item => item.Id == ApiFormatBox.SelectedItem as string);
    private static string? TestModel(ProviderDraft draft) => draft.Models.FirstOrDefault(item => item.Model == draft.Options.DefaultModel)?.Model ?? draft.Models.FirstOrDefault()?.Model;
    internal bool Flush() => updating || Commit();
    internal bool IsConnectionAction(IInputElement? target) => ReferenceEquals(target, TestButton) ||
        ReferenceEquals(target, DiscoverButton) || ReferenceEquals(target, CancelButton);

    private ProviderDraft ReadDraft(IReadOnlyList<ModelProfile>? models = null, ProviderOptions? options = null)
    {
        if (Protocol is not { } protocol) throw new InvalidOperationException(UiText.Get("Settings.AI.InvalidApiFormat"));
        var previous = saved.Draft;
        var port = 7890;
        var portText = ProxyPortInput.Text.Trim();
        if (portText.Length > 0 && (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535))
            throw new InvalidOperationException(UiText.Get("Settings.AI.InvalidProxyPort"));
        options ??= previous.Options;
        models ??= previous.Models;
        if (protocol.Id != previous.Protocol) models = models.Select(model => ForProtocol(model, protocol)).ToArray();
        options = options with
        {
            CliIdentity = CliIdentityPicker.SelectedValue as string ?? "none",
            Proxy = new(ProxyModeBox.SelectedValue as string ?? "system", ProxyHostInput.Text.Trim(), port, ProxyUsernameInput.Text.Trim()),
            DefaultModel = models.Any(model => model.Model == options.DefaultModel) ? options.DefaultModel : null
        };
        var modelsUrl = ModelsUrlInput.Text.Trim();
        return previous with { Name = providerName().Trim(), Protocol = protocol.Id, Endpoint = BaseUrlInput.Text.Trim(),
            ModelsEndpoint = modelsUrl.Length == 0 ? null : modelsUrl, Models = models, Options = options };
    }

    private static ModelProfile ForProtocol(ModelProfile model, ProviderProtocol protocol)
    {
        var mode = ThinkingCapabilities.GetControlMode(protocol.Id, model);
        var available = ThinkingCapabilities.GetCandidates(protocol.Id, mode);
        var levels = (model.Capabilities.ThinkingLevels ?? []).Where(level => available.Contains(level) && protocol.Capabilities.ThinkingLevels?.Contains(level) == true).ToArray();
        return model with { Capabilities = new(model.Capabilities.Images && protocol.Capabilities.Images,
            model.Capabilities.Tools && protocol.Capabilities.Tools, levels, model.Capabilities.TextFiles && protocol.Capabilities.TextFiles),
            ThinkingMode = mode, DefaultThinking = Array.IndexOf(levels, model.DefaultThinking) >= 0 ? model.DefaultThinking : null };
    }

    private bool Commit(IReadOnlyList<ModelProfile>? models = null, ProviderOptions? options = null, string feedback = "Settings.AI.Saved")
    {
        if (updating) return true;
        try
        {
            var candidate = ReadDraft(models, options);
            if (candidate == saved.Draft && ApiEdit is null && ProxyEdit is null)
            {
                rejectedConnectionEdit = false;
                if (failed) { SetStatus("", false); SaveFeedback?.Invoke("", false); }
                return true;
            }
            if (rejectedConnectionEdit || request is not null) return false;
            configuration.SaveProvider(candidate, ApiEdit, ProxyEdit);
            var listChanged = !saved.Draft.Models.Select(item => item.Model).SequenceEqual(candidate.Models.Select(item => item.Model));
            saved = configuration.ListProviders().Single(item => item.Draft.Id == candidate.Id);
            updating = true;
            try
            {
                PasswordInput.Hide(ApiKeyBox); PasswordInput.Hide(ProxyPasswordBox);
                ApiKeyBox.Clear(); ProxyPasswordBox.Clear();
                RefreshSecretHints();
                ProxyHostInput.Text = saved.Draft.Options.Proxy.Host;
                ProxyPortInput.Text = saved.Draft.Options.Proxy.Port.ToString(CultureInfo.InvariantCulture);
                if (listChanged) RefreshModelList();
            }
            finally { updating = false; }
            Saved?.Invoke(saved);
            RefreshTest();
            SetStatus(UiText.Get(feedback == "Settings.AI.Saved" ? "Settings.AI.SavedDetail" : "Settings.AI.ModelListSavedDetail"), false);
            SaveFeedback?.Invoke(UiText.Get(feedback), false);
            return true;
        }
        catch (InvalidOperationException error)
        {
            SetStatus(error.Message, true);
            SaveFeedback?.Invoke(error.Message, true);
            ConfigurationStateChanged?.Invoke(ConnectionTestState.Failed);
            return false;
        }
    }

    private void InputChanged(object sender, RoutedEventArgs e)
    {
        if (updating || PasswordInput.IsRevealEditor(e.OriginalSource) || ReferenceEquals(e.OriginalSource, ReconnectCodeInput) ||
            ReferenceEquals(e.OriginalSource, ReconnectNoteInput) || ReferenceEquals(e.OriginalSource, ModelAddInput)) return;
        rejectedConnectionEdit = false;
        if (request is not null) CancelConnection();
        RefreshTest();
    }

    private void Choice_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updating || !ReferenceEquals(sender, e.OriginalSource)) return;
        rejectedConnectionEdit = false;
        CancelConnection();
        UpdateProxyState();
        UpdateCapabilityState();
        RefreshIdentity();
        ModelThinkingPopup.IsOpen = false;
        Commit();
    }

    private void ConnectionEdit_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        // “验证／拉取”只读当前输入副本；鼠标点击按钮引起的失焦不算提交。
        if (!updating && !IsConnectionAction(e.NewFocus) && !PasswordInput.IsPresentationFocus(sender, e.NewFocus) &&
            !ReferenceEquals(sender, ModelAddInput)) Commit();
    }

    private void ConnectionEdit_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { Commit(); e.Handled = true; }
    }

    private void UpdateProxyState()
    {
        var custom = ProxyModeBox.SelectedValue as string == "custom";
        CustomProxyDetails.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
        if (!custom) PasswordInput.Hide(ProxyPasswordBox);
    }

    private void UpdateCapabilityState()
    {
        VisionCheck.IsEnabled = Protocol?.Capabilities.Images == true;
        ToolsCheck.IsEnabled = Protocol?.Capabilities.Tools == true;
    }

    private void Edit_Changed(object sender, RoutedEventArgs e)
    {
        if (updating || Protocol is not { } protocol) return;
        var vision = ReferenceEquals(sender, VisionCheck);
        var enabled = ((CheckBox)sender).IsChecked == true;
        var models = saved.Draft.Models.Select(model => model with { Capabilities = vision
            ? model.Capabilities with { Images = enabled && protocol.Capabilities.Images }
            : model.Capabilities with { Tools = enabled && protocol.Capabilities.Tools } }).ToArray();
        if (models.Length > 0 && !Commit(models))
        {
            updating = true;
            ((CheckBox)sender).SetCurrentValue(ToggleButton.IsCheckedProperty, !enabled);
            updating = false;
        }
    }

    private void RefreshModelList()
    {
        orderDrag.Cancel();
        ModelThinkingPopup.IsOpen = false;
        ModelOrderList.ItemsSource = saved.Draft.Models.Select(model => model.Model).ToArray();
        ModelListHint.Visibility = saved.Draft.Models.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private ModelProfile NewModel(string name)
    {
        var protocol = Protocol!;
        var levels = ThinkingCapabilities.GetCandidates(protocol.Id, "budget").Where(level => protocol.Capabilities.ThinkingLevels?.Contains(level) == true).ToArray();
        return new(name, new(VisionCheck.IsChecked == true && protocol.Capabilities.Images, ToolsCheck.IsChecked == true && protocol.Capabilities.Tools, levels, protocol.Capabilities.TextFiles));
    }

    private bool SaveModelList(IReadOnlyList<ModelProfile> models) => Commit(models, feedback: "Settings.AI.ModelListSaved");
    private void AddModelButton_Click(object sender, RoutedEventArgs e) => AddModelFromInput();
    private void ModelAdd_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) { AddModelFromInput(); e.Handled = true; } }
    private void AddModelFromInput()
    {
        var name = ModelAddInput.Text.Trim();
        if (discovering || Protocol is null || name.Length == 0 || saved.Draft.Models.Any(model => model.Model == name)) return;
        if (SaveModelList([.. saved.Draft.Models, NewModel(name)])) ModelAddInput.Clear();
    }

    private void RemoveModel_Click(object sender, RoutedEventArgs e)
    {
        if (!discovering && sender is FrameworkElement { DataContext: string name })
            SaveModelList(saved.Draft.Models.Where(model => model.Model != name).ToArray());
    }

    private bool MoveModel(string name, int index)
    {
        if (discovering) return false;
        var models = saved.Draft.Models.ToList();
        var source = models.FindIndex(model => model.Model == name);
        if (source < 0 || index < 0 || index >= models.Count || source == index) return false;
        var model = models[source];
        models.RemoveAt(source); models.Insert(index, model);
        return SaveModelList(models);
    }

    private void Section_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        LabelColumnWidth = new GridLength(e.NewSize.Width < 440 ? 82 : 120);
        ThinkingPopupSurface.MinWidth = Math.Min(280, Math.Max(220, e.NewSize.Width - 30));
    }

    private void Section_PreviewKeyDown(object sender, KeyEventArgs e) => orderDrag.HandleEscape(e);
    private void ModelHandle_DragStarted(object sender, DragStartedEventArgs e) { if (!discovering) orderDrag.Start(sender, e); }
    private void ModelHandle_DragDelta(object sender, DragDeltaEventArgs e) => orderDrag.Delta(e);
    private void ModelHandle_DragCompleted(object sender, DragCompletedEventArgs e) => orderDrag.Complete(e);
    private void ModelHandle_PreviewKeyDown(object sender, KeyEventArgs e) => orderDrag.HandleKey(sender, e);

    private void RefreshTest()
    {
        if (request is not null) return;
        try
        {
            var draft = ReadDraft();
            ShowTest(configuration.GetTestResult(draft, ApiEdit, TestModel(draft), ProxyEdit));
        }
        catch (InvalidOperationException) { ShowTest(new(ConnectionTestState.Untested, "")); }
    }

    private void ShowTest(ConnectionTestResult result)
    {
        ValidationStatusText.Text = result.State == ConnectionTestState.Untested ? UiText.Get("Settings.AI.Unverified") : result.Message;
        ValidationStatusText.SetResourceReference(TextBlock.ForegroundProperty, result.State == ConnectionTestState.Failed ? "TinyHarness.Danger" : "TinyHarness.Settings.TextTertiaryBrush");
        UiText.Bind(ValidationStatusText, ToolTipProperty, result.State == ConnectionTestState.Success ? "Settings.AI.ValidatedHint" : "Settings.AI.NotValidatedHint");
        ConfigurationStateChanged?.Invoke(result.State);
    }

    private async void TestButton_Click(object sender, RoutedEventArgs e) => await ConnectAsync(false);
    private async void DiscoverButton_Click(object sender, RoutedEventArgs e) => await ConnectAsync(true);
    private void CancelButton_Click(object sender, RoutedEventArgs e) { CancelConnection(); SetStatus(UiText.Get("Settings.AI.ConnectionCanceled"), false); }

    private async Task ConnectAsync(bool discover)
    {
        if (request is not null) return;
        ProviderDraft draft;
        try { draft = ReadDraft(); }
        catch (InvalidOperationException error) { SetStatus(error.Message, true); return; }
        var original = saved.Draft;
        var apiKey = ApiEdit;
        var proxyPassword = ProxyEdit;
        var hasPendingEdit = draft != original || apiKey is not null || proxyPassword is not null;
        var model = TestModel(draft);
        if ((!saved.HasApiKey && apiKey is null) || (!discover && model is null))
        {
            SetStatus(UiText.Get(discover ? "Settings.AI.ApiKeyRequired" : "Settings.AI.VerificationFieldsRequired"), true);
            return;
        }
        using var pending = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        request = pending;
        discovering = discover;
        SetBusy(true);
        try
        {
            if (discover)
            {
                SetStatus(UiText.Get("Settings.AI.Discovering"), false);
                var discovered = await configuration.DiscoverModelsAsync(draft, apiKey, proxyPassword, pending.Token);
                if (!ReferenceEquals(request, pending) || pending.IsCancellationRequested || !ReferenceEquals(original, saved.Draft)) return;
                var available = discovered.ToHashSet(StringComparer.Ordinal);
                var models = draft.Models.Where(item => available.Remove(item.Model)).Concat(discovered.Where(available.Contains).Select(NewModel)).ToArray();
                // 拉取完成且副本仍是当前请求，此时才允许提交目录。
                request = null;
                discovering = false;
                SetBusy(false);
                rejectedConnectionEdit = false;
                if (SaveModelList(models)) SetStatus(UiText.Format("Settings.AI.ModelsDiscovered", discovered.Count), false);
            }
            else
            {
                ValidationStatusText.Text = UiText.Get("Settings.AI.Verifying");
                var result = await configuration.TestConnectionAsync(draft, apiKey, model, proxyPassword, pending.Token);
                if (ReferenceEquals(request, pending) && !pending.IsCancellationRequested && ReferenceEquals(original, saved.Draft))
                {
                    rejectedConnectionEdit = hasPendingEdit && result.State == ConnectionTestState.Failed;
                    ShowTest(result);
                }
            }
        }
        catch (OperationCanceledException) when (pending.IsCancellationRequested)
        { if (ReferenceEquals(request, pending)) SetStatus(UiText.Get("Settings.AI.ConnectionCanceled"), false); }
        catch (InvalidOperationException error)
        {
            if (ReferenceEquals(request, pending) && ReferenceEquals(original, saved.Draft))
            {
                rejectedConnectionEdit = hasPendingEdit;
                SetStatus(error.Message, true);
            }
        }
        finally
        {
            if (ReferenceEquals(request, pending)) { request = null; discovering = false; SetBusy(false); }
        }
    }

    private void SetBusy(bool value)
    {
        TestButton.IsEnabled = DiscoverButton.IsEnabled = !value;
        CancelButton.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        ModelOrderList.IsEnabled = !discovering;
    }

    private void CancelConnection()
    {
        if (request is null) return;
        request.Cancel(); request = null; discovering = false; SetBusy(false); RefreshTest();
    }

    internal void CancelPendingOperations()
    {
        CancelConnection();
        identityRefresh?.Cancel();
        orderDrag.Cancel();
        ModelThinkingPopup.IsOpen = ReconnectRulePopup.IsOpen = false;
        PasswordInput.Hide(ApiKeyBox); PasswordInput.Hide(ProxyPasswordBox);
    }

    private void SetStatus(string message, bool error)
    {
        failed = error;
        StatusText.Text = message;
        StatusText.Visibility = message.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        StatusText.SetResourceReference(TextBlock.ForegroundProperty, error ? "TinyHarness.Danger" : "TinyHarness.Settings.TextTertiaryBrush");
    }
}
