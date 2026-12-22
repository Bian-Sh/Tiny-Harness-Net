using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using TinyHarness.Core;
using TinyHarness.Wpf.Localization;

namespace TinyHarness.Wpf;

/// <summary>可嵌入独立宿主的聊天面板。会话执行由 Core 管理，控件只保存当前窗口的输入草稿和视图状态。</summary>
public partial class ChatPanel : UserControl
{
    private readonly ConversationHub hub;
    private readonly Func<IReadOnlyList<ModelOption>> models;
    private readonly Func<ModelSelection> defaultSelection;
    private readonly ObservableCollection<MessageRow> messages = [];
    private readonly Dictionary<Guid, Draft> drafts = [];
    private readonly Dictionary<Guid, AskUserCard> pendingCards = [];
    private readonly Dictionary<Guid, AskUserCard.DraftState> inheritedQuestions = [];
    private readonly DispatcherTimer elapsedTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
    private IReadOnlyList<ModelOption> catalog = [];
    private HistoryEntry[] history = [];
    private Guid activeId;
    private ConversationSnapshot current = null!;
    private ModelOption? activeOption;
    private ModelSelection? pickerSelection;
    private Func<ChatMessage, FrameworkElement?>? customCardRenderer;
    private Func<string, string>? providerLabel;
    private EventHandler? settingsRequested;
    private bool composing;
    private bool followTail = true;
    private bool holdReading;
    private bool scrollQueued;
    private int refreshQueued;
    private bool IsWechat => string.Equals(current.Source, "wechat", StringComparison.OrdinalIgnoreCase);
    private bool CanEditAttachments => !IsWechat && current.PendingQuestion is null && !ActiveDraft.LoadingFiles;
    private Draft ActiveDraft => drafts[activeId];

    public static readonly DependencyProperty IsFloatingProperty = DependencyProperty.Register(nameof(IsFloating), typeof(bool), typeof(ChatPanel), new PropertyMetadata(false));
    public bool IsFloating { get => (bool)GetValue(IsFloatingProperty); set => SetValue(IsFloatingProperty, value); }
    public event EventHandler? FloatRequested;
    public event EventHandler? CollapseRequested;
    public Func<ConversationSnapshot, Task<bool>>? ConfirmDelete { get; set; }
    public void RequestCollapse() => CollapseRequested?.Invoke(this, EventArgs.Empty);

    public ChatPanel(ConversationHub hub, Func<IReadOnlyList<ModelOption>> models, Func<ModelSelection> defaultSelection)
        : this(hub, models, defaultSelection, null) { }

    /// <summary>重建停靠或浮窗时复用同一 Hub 的当前会话及未提交草稿，不搬移 WPF 元素。</summary>
    public ChatPanel(ConversationHub hub, Func<IReadOnlyList<ModelOption>> models, Func<ModelSelection> defaultSelection, ChatPanel? previous)
    {
        this.hub = hub ?? throw new ArgumentNullException(nameof(hub));
        this.models = models ?? throw new ArgumentNullException(nameof(models));
        this.defaultSelection = defaultSelection ?? throw new ArgumentNullException(nameof(defaultSelection));
        if (previous is not null)
        {
            previous.VerifyAccess();
            if (!ReferenceEquals(previous.hub, hub)) throw new ArgumentException("聊天状态只能在同一会话中心内继承。", nameof(previous));
            foreach (var (id, draft) in previous.drafts) drafts.Add(id, draft.Copy());
            foreach (var (id, question) in previous.inheritedQuestions) inheritedQuestions.Add(id, question);
            foreach (var (id, card) in previous.pendingCards) inheritedQuestions[id] = card.CaptureDraft();
        }
        InitializeComponent();
        ThemeService.EnsureResources(this);
        MessagesItemsControl.ItemsSource = messages;
        SharedModelPicker.SelectionRequested += SelectModel;
        RegisterName("ModelList", SharedModelPicker.ModelListControl);
        RegisterName("ThinkingSlider", SharedModelPicker.ThinkingSliderControl);
        RegisterName("ModelListEmpty", SharedModelPicker.EmptyText);
        elapsedTimer.Tick += (_, _) => messages.LastOrDefault(row => row.IsStreaming)?.RefreshElapsed();
        Loaded += (_, _) => { hub.Changed += Hub_Changed; elapsedTimer.Start(); Refresh(); };
        Unloaded += (_, _) =>
        {
            hub.Changed -= Hub_Changed;
            elapsedTimer.Stop();
            HistoryPopup.IsOpen = false;
            ModelPickerToggle.IsChecked = false;
            ToolsPopup.IsOpen = false;
            ClosePreview();
        };
        InputTextBox.LostKeyboardFocus += (_, _) => composing = false;
        TextCompositionManager.AddPreviewTextInputStartHandler(InputTextBox, (_, _) => composing = true);
        TextCompositionManager.AddPreviewTextInputHandler(InputTextBox, (_, _) => composing = false);
        DataObject.AddPastingHandler(InputTextBox, Input_Pasting);
        PropertyChangedEventManager.AddHandler(UiText.Current, CultureChanged, nameof(LocalizationService.CultureName));
        catalog = models();
        var snapshots = hub.List();
        var initial = snapshots.FirstOrDefault(item => item.Id == previous?.activeId) ?? snapshots.FirstOrDefault(item => item.Source == "desktop");
        ShowConversation(initial?.Id ?? hub.Create("desktop", defaultSelection()));
    }

    public event EventHandler? SettingsRequested
    {
        add
        {
            if (settingsRequested is null) SharedModelPicker.SettingsRequested += Settings_Click;
            settingsRequested += value;
            ModelSetupAction.Visibility = Visibility.Visible;
        }
        remove
        {
            settingsRequested -= value;
            if (settingsRequested is not null) return;
            SharedModelPicker.SettingsRequested -= Settings_Click;
            ModelSetupAction.Visibility = Visibility.Collapsed;
        }
    }

    public Func<string, string>? ProviderLabel { get => providerLabel; set { providerLabel = value; RefreshModels(); } }

    public Func<ChatMessage, FrameworkElement?>? CustomCardRenderer
    {
        get => customCardRenderer;
        set
        {
            if (customCardRenderer == value) return;
            customCardRenderer = value;
            foreach (var row in messages)
            {
                row.RenderCard(value);
                foreach (var part in row.ProcessEntries) part.RenderCard(value);
            }
        }
    }

    public string? SuggestedPrompt
    {
        get => EmptyStatePrompt.Content as string;
        set { EmptyStatePrompt.Content = value; EmptyStatePrompt.Visibility = Visible(!string.IsNullOrWhiteSpace(value)); }
    }

    public void RefreshModels()
    {
        VerifyAccess();
        catalog = models();
        RenderModel(updatePicker: true);
        RenderComposer();
    }

    private void CultureChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!Dispatcher.CheckAccess()) { _ = Dispatcher.InvokeAsync(() => CultureChanged(sender, e)); return; }
        if (activeId == Guid.Empty) return;
        foreach (var item in messages) item.NotifyAll();
        Refresh();
    }

    private void ShowConversation(Guid id)
    {
        current = hub.Get(id);
        activeId = id;
        if (!drafts.TryGetValue(id, out var draft)) drafts[id] = draft = new Draft();
        ClosePreview();
        HistoryPopup.IsOpen = false;
        ModelPickerToggle.IsChecked = false;
        ToolsPopup.IsOpen = false;
        InputTextBox.Text = draft.Text;
        ToolReferenceHighlights.InvalidateArrange();
        AttachmentsRow.ItemsSource = draft.Attachments;
        messages.Clear();
        pickerSelection = null;
        holdReading = false;
        followTail = true;
        Refresh();
        FocusInput();
    }

    private void Hub_Changed(Guid id)
    {
        // 一批模型增量合并为一次 UI 投影，切换会话后只从 Core 读取当前快照。
        if (Interlocked.Exchange(ref refreshQueued, 1) != 0) return;
        _ = Dispatcher.InvokeAsync(() =>
        {
            Interlocked.Exchange(ref refreshQueued, 0);
            if (IsLoaded) Refresh();
        }, DispatcherPriority.Background);
    }

    private void Refresh()
    {
        var snapshots = hub.List();
        if (snapshots.FirstOrDefault(item => item.Id == activeId) is not { } snapshot)
        {
            ShowConversation(snapshots.FirstOrDefault(item => item.Source == "desktop")?.Id ?? hub.Create("desktop", defaultSelection()));
            return;
        }
        current = snapshot;
        ConversationTitleText.Text = current.Messages.Count == 0 ? UiText.Get("Assistant.UntitledConversation") : current.Title;
        WechatTitleText.Visibility = Visible(IsWechat);
        EmptyState.Visibility = Visible(!IsWechat && current.Messages.Count == 0);
        RenderMessages();
        RenderQuestion(snapshots);
        RenderModel();
        RenderComposer();
        RenderStatus();
        if (HistoryPopup.IsOpen) RenderHistory(snapshots);
        QueueScroll();
    }

    private void RenderMessages()
    {
        var source = current.Messages;
        var offset = 0;
        var rowIndex = 0;
        var starts = ActiveDraft.TurnStarts;
        if (current.IsBusy && current.TurnId is Guid activeTurn) starts.TryAdd(activeTurn, current.UpdatedAt);
        while (offset < source.Count)
        {
            var first = source[offset];
            var turnId = first.TurnId;
            var started = turnId is Guid id && starts.TryGetValue(id, out var start) ? start : (DateTimeOffset?)null;
            if (first.Role == ChatRole.User)
            {
                GetRow().UpdateUser(first, started, customCardRenderer);
                offset++;
            }
            var parts = new List<ChatMessage>();
            while (offset < source.Count && source[offset].Role != ChatRole.User) parts.Add(source[offset++]);
            var isLatest = offset == source.Count && (turnId == current.TurnId || turnId is null);
            var state = isLatest ? current.State : parts.Any(item => item.IsPartial) ? TurnState.Stopped : TurnState.Completed;
            if (parts.Count == 0 && (!isLatest || state == TurnState.Idle)) continue;
            var ended = isLatest && !current.IsBusy ? current.UpdatedAt : (DateTimeOffset?)null;
            var row = GetRow();
            row.UpdateAssistant(parts.ToArray(), state, started, ended ?? row.Timestamp, customCardRenderer);
        }
        while (messages.Count > rowIndex) messages.RemoveAt(messages.Count - 1);

        MessageRow GetRow()
        {
            if (rowIndex == messages.Count) messages.Add(new());
            return messages[rowIndex++];
        }
    }

    private void RenderQuestion(IReadOnlyList<ConversationSnapshot> snapshots)
    {
        foreach (var id in pendingCards.Keys.Where(id => snapshots.FirstOrDefault(item => item.Id == id)?.PendingQuestion?.Id != pendingCards[id].QuestionId).ToArray())
            pendingCards.Remove(id);
        foreach (var id in inheritedQuestions.Keys.Where(id => snapshots.FirstOrDefault(item => item.Id == id)?.PendingQuestion?.Id != inheritedQuestions[id].QuestionId).ToArray())
            inheritedQuestions.Remove(id);
        if (IsWechat || current.PendingQuestion is not { } question)
        {
            if (AskUserHost.Content is not null)
            {
                AskUserHost.Content = null;
                AskUserHost.Visibility = Visibility.Collapsed;
                if (IsLoaded) _ = Dispatcher.InvokeAsync(FocusInput, DispatcherPriority.Input);
            }
            return;
        }

        if (!pendingCards.TryGetValue(activeId, out var card) || card.QuestionId != question.Id)
        {
            var id = activeId;
            inheritedQuestions.Remove(id, out var draft);
            card = new AskUserCard(question, answers => hub.Answer(id, question.Id, answers), () => hub.CancelQuestion(id, question.Id), draft);
            card.DraftChanged += () => { if (activeId == id && ReferenceEquals(AskUserHost.Content, card)) RenderComposer(); };
            pendingCards[id] = card;
        }
        if (ReferenceEquals(AskUserHost.Content, card)) return;
        ClosePreview();
        ModelPickerToggle.IsChecked = false;
        ToolsPopup.IsOpen = false;
        AskUserHost.Visibility = Visibility.Visible;
        AskUserHost.Content = card;
    }

    private void RenderModel(bool updatePicker = false, bool skipPicker = false)
    {
        var selection = current.Selection;
        activeOption = catalog.FirstOrDefault(item => ModelPickerContent.CanRestore(item, selection));
        ModelDisplayName.Text = string.IsNullOrWhiteSpace(selection.Model) ? UiText.Get("Assistant.NoModelConfigured")
            : (activeOption is null ? UiText.Get("Provider.Unavailable") : providerLabel?.Invoke(selection.ProviderId) ?? selection.ProviderId) + " · " + selection.Model;
        ThinkingPickerLabel.Text = ModelPickerContent.DescribeThinking(selection.Thinking);
        ModelSetupHint.Visibility = Visible(!IsWechat && activeOption is null);
        ModelSetupAction.Visibility = Visible(settingsRequested is not null);
        if (!skipPicker && (updatePicker || pickerSelection != selection)) SharedModelPicker.SetCatalog(catalog, selection, providerLabel);
        pickerSelection = selection;
    }

    private void RenderComposer()
    {
        var card = AskUserHost.Content as AskUserCard;
        var asking = card is not null;
        var running = current.State == TurnState.Running;
        var enabled = !IsWechat && (card is not null ? card.CanSubmit : running ||
            ((activeOption is not null || string.IsNullOrWhiteSpace(current.Selection.Model)) && !ActiveDraft.LoadingFiles));
        InputCard.Visibility = Visible(!IsWechat && !asking);
        WechatReadOnlyHint.Visibility = Visible(IsWechat);
        SendCursorHost.Visibility = Visible(!IsWechat);
        SendButton.IsEnabled = enabled;
        SendButton.Focusable = asking;
        var action = UiText.Get(asking ? "Assistant.SubmitAnswer" : running ? "Assistant.StopTask" : "Assistant.Send");
        SendButton.ToolTip = asking && !enabled ? UiText.Get("Assistant.AnswersIncomplete") : action;
        AutomationProperties.SetName(SendButton, action);
        SendArrow.Visibility = Visible(!running);
        StopIcon.Visibility = Visible(running);
        AttachButton.IsEnabled = CanEditAttachments;
        ReferenceButton.IsEnabled = !IsWechat && !current.IsBusy;
        if (!ReferenceButton.IsEnabled) ToolsPopup.IsOpen = false;
        AttachmentsRow.Visibility = Visible(ActiveDraft.Attachments.Count != 0);
        ModelPickerToggle.IsEnabled = !current.IsBusy;
        EmptyStatePrompt.IsEnabled = !current.IsBusy && activeOption is not null;
    }

    private void RenderStatus()
    {
        TurnStatus.Text = ActiveDraft.Notice ?? current.Error ?? "";
        TurnStatusBanner.Visibility = Visible(TurnStatus.Text.Length > 0);
    }

    private bool CanSendDraft() => activeOption is not null && !ActiveDraft.LoadingFiles &&
        (!string.IsNullOrWhiteSpace(ActiveDraft.Text) || ActiveDraft.Attachments.Count != 0);

    private async Task SendFromInputAsync(bool allowStop)
    {
        var snapshot = hub.Get(activeId);
        if (IsWechat) return;
        if (snapshot.State == TurnState.AwaitingUser)
        {
            if (AskUserHost.Content is AskUserCard card && card.QuestionId == snapshot.PendingQuestion?.Id) card.Submit();
            return;
        }
        if (snapshot.State == TurnState.Running)
        {
            if (allowStop) hub.Stop(snapshot.Id);
            return;
        }
        if (!CanSendDraft())
        {
            if (activeOption is null && (!string.IsNullOrWhiteSpace(ActiveDraft.Text) || ActiveDraft.Attachments.Count > 0))
                SetNotice(UiText.Get("Assistant.ModelSetupHint"));
            return;
        }
        var draft = ActiveDraft;
        draft.Notice = null;
        var skills = draft.ToolReferences.Where(item => item.Skill.HasValue).Select(item => item.Skill!.Value).Distinct().ToArray();
        try
        {
            var request = hub.SendWithSkillsAsync(snapshot.Id, draft.Text, skills, draft.Attachments.Select(item => item.Value).ToArray());
            if (!request.IsFaulted && !request.IsCanceled)
            {
                draft.Text = "";
                draft.ToolReferences.Clear();
                draft.Attachments.Clear();
                InputTextBox.Clear();
                ClosePreview();
                holdReading = false;
                followTail = true;
                Refresh();
            }
            await request;
        }
        catch (SkillReferenceException) { draft.Notice = UiText.Get("Skill.ReferenceUnavailable"); }
        catch (ChatModelException error) { draft.Notice = error.Message; }
        catch (InvalidOperationException)
        {
            draft.Notice = string.IsNullOrWhiteSpace(draft.Text) && draft.Attachments.Count > 0
                ? "当前模型无法直接读取这些附件。请添加说明文字或切换模型。"
                : "未能发送，请检查消息长度、附件和模型配置后重试。";
        }
        catch (Exception) { draft.Notice = "未能发送，请检查 AI 配置后重试。"; }
        if (IsLoaded && activeId == snapshot.Id) Refresh();
    }

    private async void Send_Click(object sender, RoutedEventArgs e) => await SendFromInputAsync(allowStop: true);

    private async void Input_KeyDown(object sender, KeyEventArgs e)
    {
        if (composing || e.Key is Key.ImeProcessed or Key.DeadCharProcessed || HandleToolsKey(e)) return;
        var modifiers = e.KeyboardDevice.Modifiers;
        if (e.Key == Key.V && modifiers.HasFlag(ModifierKeys.Control) && CanEditAttachments)
        {
            try { if (!e.IsRepeat && Clipboard.GetDataObject() is { } data) e.Handled = TryPasteAttachment(data); }
            catch (ExternalException) { SetNotice("暂时无法读取剪贴板。"); }
            return;
        }
        if (e.Key != Key.Enter || modifiers.HasFlag(ModifierKeys.Shift) || current.IsBusy) return;
        e.Handled = true;
        if (!e.IsRepeat) await SendFromInputAsync(allowStop: false);
    }

    private void Input_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (activeId == Guid.Empty || sender is not TextBox box) return;
        var draft = ActiveDraft;
        if (draft.Text != box.Text) TrackToolReferenceEdits(draft.ToolReferences, box.Text, e.Changes);
        draft.Text = box.Text;
        RenderComposer();
        if (ShouldRefreshTools()) _ = Dispatcher.InvokeAsync(() => { if (ShouldRefreshTools()) RefreshTools(); }, DispatcherPriority.Input);

        bool ShouldRefreshTools() => (box.IsKeyboardFocused || ToolsPopup.IsOpen) && !composing && !updatingReference;
    }

    private async void SuggestedPrompt_Click(object sender, RoutedEventArgs e)
    {
        if (SuggestedPrompt is not { Length: > 0 } prompt || IsWechat || current.IsBusy || ActiveDraft.Text.Length > 0) return;
        InputTextBox.Text = prompt;
        await SendFromInputAsync(allowStop: false);
    }

    private void NewConversation_Click(object sender, RoutedEventArgs e)
    {
        try { ShowConversation(hub.Create("desktop", defaultSelection())); }
        catch (Exception) { SetNotice("无法创建新会话，请检查存储和 AI 配置。"); }
    }

    private void HistoryToggle_Click(object sender, RoutedEventArgs e)
    {
        if (!HistoryPopup.IsOpen) RenderHistory(hub.List());
        HistoryPopup.IsOpen = !HistoryPopup.IsOpen;
    }

    private void HistoryLoad_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: Guid id } && hub.List().Any(item => item.Id == id)) ShowConversation(id);
    }

    private void RenderHistory(IReadOnlyList<ConversationSnapshot> snapshots)
    {
        var items = snapshots.Select(item => new HistoryEntry(item.Id, item.Messages.Count == 0 ? UiText.Get("Assistant.UntitledConversation") : item.Title,
            item.Id == activeId, string.Equals(item.Source, "wechat", StringComparison.OrdinalIgnoreCase),
            item.UpdatedAt.ToLocalTime().ToString("g", UiText.Culture), item.State, hub.TryGetStoragePath(item.Id) is not null, hub.CanDelete(item.Id))).ToArray();
        if (items.SequenceEqual(history)) return;
        HistoryItemsControl.ItemsSource = history = items;
        HistoryEmpty.Visibility = Visible(items.Length == 0);
    }

    private void History_Opened(object? sender, EventArgs e)
    {
        if (Window.GetWindow(this)?.IsActive != true) return;
        HistoryItemsControl.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
    }

    private void History_Closed(object? sender, EventArgs e) => HistoryCopyFeedback.Visibility = Visibility.Collapsed;

    private void CopyHistoryPath_Click(object sender, RoutedEventArgs e)
    {
        CopyFeedback.Reset(sender);
        if (sender is not Button { DataContext: HistoryEntry row } || hub.TryGetStoragePath(row.Id) is not { } path) return;
        try { Clipboard.SetText(path); CopyFeedback.Show(sender); HistoryCopyFeedback.Visibility = Visibility.Visible; }
        catch (ExternalException) { SetNotice("暂时无法写入剪贴板。"); }
    }

    private async void DeleteHistory_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: HistoryEntry row } || !hub.CanDelete(row.Id) || hub.List().FirstOrDefault(item => item.Id == row.Id) is not { } item) return;
        HistoryPopup.IsOpen = false;
        try
        {
            var confirmed = ConfirmDelete is { } confirm ? await confirm(item) : ConfirmHistoryDelete(item);
            if (!confirmed) return;
            if (!hub.TryDelete(item.Id)) { SetNotice("无法删除该会话。"); return; }
            drafts.Remove(item.Id);
            pendingCards.Remove(item.Id);
            inheritedQuestions.Remove(item.Id);
            Refresh();
        }
        catch (Exception) { SetNotice("无法删除该会话。"); }
    }

    private bool ConfirmHistoryDelete(ConversationSnapshot item)
    {
        var text = UiText.Format("Assistant.HistoryDeleteConfirm", item.Title);
        var title = UiText.Get("Assistant.DeleteConversation");
        return (Window.GetWindow(this) is { } owner
            ? MessageBox.Show(owner, text, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
            : MessageBox.Show(text, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)) == MessageBoxResult.Yes;
    }

    private void History_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        HistoryPopup.IsOpen = false;
        HistoryToggleButton.Focus();
        e.Handled = true;
    }

    private void ModelPickerToggle_Checked(object sender, RoutedEventArgs e) => RefreshModels();

    private void ModelPicker_Opened(object? sender, EventArgs e)
    {
        if (Window.GetWindow(this)?.IsActive != true) return;
        SharedModelPicker.ModelListControl.Focus();
    }

    private void ModelPicker_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        ModelPickerToggle.IsChecked = false;
        ModelPickerToggle.Focus();
        e.Handled = true;
    }

    private void SelectModel(ModelSelection selected)
    {
        if (IsWechat || current.IsBusy) return;
        var changedModel = activeOption is null || !ModelPickerContent.SameModel(current.Selection, selected);
        try
        {
            if (!hub.TrySelectModel(activeId, selected)) { RefreshModels(); return; }
            current = hub.Get(activeId);
            ActiveDraft.Notice = null;
            RenderModel(skipPicker: true);
            RenderComposer();
            RenderStatus();
            if (changedModel) { ModelPickerToggle.IsChecked = false; FocusInput(); }
        }
        catch (Exception)
        {
            RefreshModels();
            SetNotice("该模型不可用，请重新选择或修改 AI 配置。");
        }
    }

    private void Settings_Click(object? sender, EventArgs e)
    {
        ModelPickerToggle.IsChecked = false;
        settingsRequested?.Invoke(this, EventArgs.Empty);
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        CopyFeedback.Reset(sender);
        if (sender is not Button { DataContext: MessageRow { CanCopy: true } row }) return;
        try { Clipboard.SetText(row.DisplayText); CopyFeedback.Show(sender); }
        catch (ExternalException) { SetNotice("暂时无法写入剪贴板。"); }
    }

    private void SetNotice(string message)
    {
        ActiveDraft.Notice = message;
        RenderStatus();
    }

    public void FocusInput()
    {
        if (AskUserHost.Content is AskUserCard ask) { ask.FocusCurrentField(); return; }
        if (InputTextBox.IsVisible && Window.GetWindow(this)?.IsActive == true)
        {
            InputTextBox.Focus();
            InputTextBox.CaretIndex = InputTextBox.Text.Length;
        }
    }

    public void SetComposerText(string text)
    {
        if (IsWechat) return;
        InputTextBox.Text = text ?? "";
        InputTextBox.CaretIndex = InputTextBox.Text.Length;
    }

    private void Float_Click(object sender, RoutedEventArgs e) => FloatRequested?.Invoke(this, EventArgs.Empty);

    private bool IsNearLatest => MessagesScrollViewer.ScrollableHeight - MessagesScrollViewer.VerticalOffset < 24;

    private void QueueScroll()
    {
        if (scrollQueued || !IsLoaded) return;
        scrollQueued = true;
        _ = Dispatcher.InvokeAsync(() =>
        {
            scrollQueued = false;
            if (followTail && !holdReading) MessagesScrollViewer.ScrollToEnd();
            UpdateJumpButton();
        }, DispatcherPriority.Background);
    }

    private void Messages_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, MessagesScrollViewer)) return;
        if (e.VerticalChange != 0 && e.ExtentHeightChange == 0 && e.ViewportHeightChange == 0)
        {
            followTail = IsNearLatest;
            holdReading = false;
        }
        else if (followTail) QueueScroll();
        UpdateJumpButton();
    }

    private void ProcessHeader_PreviewMouseDown(object sender, MouseButtonEventArgs e) { holdReading = true; followTail = false; }
    private void Messages_PreviewMouseDown(object sender, MouseButtonEventArgs e) => holdReading = false;
    private void Messages_PreviewMouseWheel(object sender, MouseWheelEventArgs e) => holdReading = false;
    private void ProcessHeader_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Space or Key.Return) { holdReading = true; followTail = false; }
    }

    private void Process_ExpansionChanged(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(sender, e.OriginalSource)) return;
        if (!holdReading) { QueueScroll(); return; }
        var offset = MessagesScrollViewer.VerticalOffset;
        _ = Dispatcher.InvokeAsync(() => MessagesScrollViewer.ScrollToVerticalOffset(offset), DispatcherPriority.Loaded);
    }

    private void Jump_Click(object sender, RoutedEventArgs e)
    {
        holdReading = false;
        followTail = true;
        MessagesScrollViewer.ScrollToEnd();
        JumpButton.Visibility = Visibility.Collapsed;
    }

    private void UpdateJumpButton() => JumpButton.Visibility = Visible(!followTail && !IsNearLatest && messages.Count != 0);
    private static Visibility Visible(bool shown) => shown ? Visibility.Visible : Visibility.Collapsed;

    private sealed class Draft
    {
        internal string Text { get; set; } = "";
        internal List<ToolReference> ToolReferences { get; } = [];
        internal string? Notice { get; set; }
        internal bool LoadingFiles { get; set; }
        internal ObservableCollection<AttachmentView> Attachments { get; } = [];
        internal Dictionary<Guid, DateTimeOffset> TurnStarts { get; } = [];

        internal Draft Copy()
        {
            var copy = new Draft { Text = Text, Notice = Notice };
            copy.ToolReferences.AddRange(ToolReferences);
            foreach (var item in Attachments) copy.Attachments.Add(item);
            foreach (var (id, started) in TurnStarts) copy.TurnStarts.Add(id, started);
            return copy;
        }
    }

    private sealed record HistoryEntry(Guid Id, string DisplayTitle, bool IsCurrent, bool HasWechatSource,
        string DisplayUpdatedAtText, TurnState RuntimeState, bool CanCopyPath, bool CanDelete);
}
