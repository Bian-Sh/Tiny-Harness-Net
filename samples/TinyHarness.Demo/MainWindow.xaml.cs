using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using TinyHarness.Configuration;
using TinyHarness.Core;
using TinyHarness.WeChat;
using TinyHarness.Wpf;
using TinyHarness.Wpf.Localization;
using TinyHarness.Wpf.Settings;

namespace TinyHarness.Demo;

public partial class MainWindow : Window
{
    private readonly CancellationTokenSource lifetime = new();
    private readonly ConfigurationService configuration;
    private readonly ConversationHub hub;
    private readonly SkillCatalog skills;
    private readonly ChatPanel chat;
    private readonly bool offlineSandbox;
    private readonly bool background;
    private readonly WechatConversationBridge bridge;
    private readonly WechatILinkClient wechatClient = new();
    private readonly WechatBot bot;
    private CancellationTokenSource? pairing;
    private CancellationTokenSource? polling;
    private Task? pollTask;
    private bool initialized;
    private bool open;
    private bool closing;
    private bool closeAllowed;
    private ImageSource? qr;
    private string? pairingStatus;
    private string? localStatus;
    private AppearanceSettingsWindow? settings;
    private Window? assistantFloat;
    private bool assistantCollapsed;
    private bool simulating;
    private bool receivingRequested;
    private double assistantWidth = 400;

    internal MainWindow(string dataDirectory, ConfigurationService configuration, bool offlineSandbox, bool background)
    {
        this.configuration = configuration;
        this.offlineSandbox = offlineSandbox;
        this.background = background;
        InitializeComponent();
        WindowChromeSupport.Attach(this, ShellFrame);
        ThemeService.Current.RegisterWindow(this);
        var offline = OfflineActivityModel.Binding();
        var secrets = new DpapiSecretProtector();
        skills = new SkillCatalog(Path.Combine(AppContext.BaseDirectory, "skills", "builtin"), Path.Combine(dataDirectory, "skills", "approved"));
        hub = new ConversationHub(new FileConversationStore(Path.Combine(dataDirectory, "history")), configuration.Resolve,
            [OfflineActivityModel.PlanTool, OfflineActivityModel.SkillPlanTool], OfflineActivityModel.Instructions,
            () => configuration.MaxConcurrentSessions, skills, source => source == "desktop");
        bridge = new(hub, () => configuration.WechatDefault, offline.Selection, dataDirectory);
        var state = new WechatFileStateStore(Path.Combine(dataDirectory, "wechat-state.bin"), secrets.Protect, secrets.Unprotect);
        bot = new(wechatClient, state, bridge.HandleLiveAsync);
        bot.StatusChanged += BotChanged;

        chat = new(hub, configuration.ListModels, () => configuration.DesktopDefault)
        {
            SuggestedPrompt = OfflineActivityModel.Prompt,
            CustomCardRenderer = RenderActivityCard,
            ProviderLabel = id => id == configuration.OfflineSelection.ProviderId ? UiText.Get("Assistant.OfflineProvider") :
                configuration.ListProviders().FirstOrDefault(item => item.Draft.Id == id)?.Draft.Name ?? id
        };
        chat.SettingsRequested += (_, _) => OpenSettings("AiModelSectionControl", Window.GetWindow(chat));
        chat.FloatRequested += (_, _) => ToggleFloat();
        chat.CollapseRequested += (_, _) => CollapseAssistant();
        chat.ConfirmDelete = snapshot => SettingsConfirmation.ShowAsync(chat, UiText.Get("Shell.Delete"),
            $"删除会话「{snapshot.Title}」？仅删除本地历史。", UiText.Get("Shell.Delete"));
        AssistantHost.Content = chat;
        AssistantSplitter.DragCompleted += (_, _) =>
        {
            assistantWidth = Math.Clamp(AssistantColumn.ActualWidth, 320, 640);
            UpdateAssistantWidth();
        };
        SizeChanged += (_, _) => UpdateAssistantWidth();
        PreviewKeyDown += Shell_PreviewKeyDown;
        configuration.Changed += ConfigurationChanged;
        hub.Changed += SessionChanged;
        SimulationInput.Text = OfflineActivityModel.Prompt;
        UpdateSimulation();
        Loaded += InitializeWechat;
    }

    internal void OpenSettings(string? section = null, Window? source = null)
    {
        if (closing) return;
        if (settings is null)
        {
            var owner = source ?? this;
            settings = new AppearanceSettingsWindow(configuration, skills) { Owner = owner, ShowActivated = !background && owner.IsActive };
            settings.Wechat.PairingRequested += PairingRequested;
            settings.Wechat.ConnectionRequested += ConnectionRequested;
            settings.Wechat.UnbindRequested += UnbindRequested;
            settings.Closed += (_, _) => { pairing?.Cancel(); settings = null; };
            if (section is not null) settings.NavigateToSection(section);
            RefreshBotState();
            settings.Show();
        }
        else
        {
            if (section is not null) settings.NavigateToSection(section);
            if (settings.WindowState == WindowState.Minimized) settings.WindowState = WindowState.Normal;
            if (!background) settings.Activate();
        }
    }

    private void Settings_Click(object sender, RoutedEventArgs e) => OpenSettings();
    internal void ShowMigrationStatus(string status, bool error)
    {
        MigrationStatus.Text = status;
        MigrationStatus.SetResourceReference(TextBlock.ForegroundProperty, error ? "TinyHarness.Danger" : "TinyHarness.Muted");
    }
    private void Assistant_Click(object sender, RoutedEventArgs e) => ToggleAssistant();

    private void Shell_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Oem3 && Keyboard.Modifiers == ModifierKeys.Control) { ToggleAssistant(); e.Handled = true; }
    }

    private void ToggleAssistant()
    {
        if (assistantFloat is not null)
        {
            if (assistantFloat.WindowState == WindowState.Minimized) assistantFloat.WindowState = WindowState.Normal;
            if (!background) assistantFloat.Activate();
            return;
        }
        if (!assistantCollapsed) { CollapseAssistant(); return; }
        assistantCollapsed = false;
        UpdateAssistantWidth();
        chat.FocusInput();
    }

    private void CollapseAssistant()
    {
        assistantCollapsed = true;
        assistantFloat?.Close();
        UpdateAssistantWidth();
    }

    private void UpdateAssistantWidth()
    {
        var visible = !assistantCollapsed && assistantFloat is null;
        AssistantHost.Visibility = AssistantSplitter.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        var available = Math.Max(320, ActualWidth - 760);
        AssistantColumn.Width = new GridLength(visible ? Math.Min(assistantWidth, Math.Min(640, available)) : 0);
    }

    private void ToggleFloat()
    {
        if (assistantFloat is not null) { assistantFloat.Close(); return; }
        AssistantHost.Content = null;
        var frame = new Border { Child = chat };
        var window = new Window
        {
            Width = 450, Height = 760, MinWidth = 340, MinHeight = 540, Owner = this,
            ShowInTaskbar = false, ShowActivated = !background && IsActive,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = Brushes.Transparent, Content = frame
        };
        UiText.Bind(window, TitleProperty, "Shell.AssistantFloatingTitle");
        WindowChromeSupport.Attach(window, frame);
        ThemeService.Current.RegisterWindow(window);
        window.PreviewKeyDown += Shell_PreviewKeyDown;
        window.Closed += (_, _) =>
        {
            frame.Child = null;
            assistantFloat = null;
            chat.IsFloating = TitleBar.AssistantIsFloating = false;
            if (!closing) { AssistantHost.Content = chat; UpdateAssistantWidth(); }
        };
        assistantFloat = window;
        chat.IsFloating = TitleBar.AssistantIsFloating = true;
        UpdateAssistantWidth();
        window.Show();
    }

    private void SessionChanged(Guid _) => OnUi(() => TitleBar.AssistantHasPending = hub.List().Any(item => item.PendingQuestion is not null));

    private void PrepareActivity_Click(object sender, RoutedEventArgs e)
    {
        if (chat.IsFloating) { if (!background) assistantFloat?.Activate(); }
        else if (assistantCollapsed) ToggleAssistant();
        chat.SetComposerText($"帮我制定一份活动计划。\n活动主题：{ActivityTitle.Text.Trim()}\n补充要求：{ActivityNotes.Text.Trim()}");
        chat.FocusInput();
    }

    private async void InitializeWechat(object sender, RoutedEventArgs e)
    {
        if (initialized) return;
        initialized = true;
        try
        {
            await bot.InitializeAsync(lifetime.Token);
            open = true;
        }
        catch (OperationCanceledException) when (closing) { }
        catch (Exception) { localStatus = "无法读取已保存的微信绑定，原文件未改动。"; }
        RefreshBotState();
    }

    private async void PairingRequested()
    {
        if (offlineSandbox) { localStatus = UiText.Get("Wechat.Offline"); RefreshBotState(); return; }
        if (pairing is not null) { pairing.Cancel(); return; }
        if (!open || polling is not null || closing) return;
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        operation.CancelAfter(TimeSpan.FromMinutes(3));
        pairing = operation;
        localStatus = null;
        pairingStatus = "正在获取绑定二维码…";
        RefreshBotState();
        try
        {
            var code = await bot.FetchQrCodeAsync(operation.Token);
            qr = QrCodeRenderer.Render(code.ImageContent);
            pairingStatus = "等待微信扫码";
            RefreshBotState();
            while (!operation.IsCancellationRequested)
            {
                var progress = await bot.PollQrStatusAsync(code.Code, operation.Token);
                if (progress.Status == WechatBindStatus.Confirmed && progress.Binding is not null) break;
                if (progress.Status == WechatBindStatus.Expired) { localStatus = "二维码已过期，请重新绑定。"; break; }
                pairingStatus = progress.Status == WechatBindStatus.Scanned ? "已扫码，等待确认" : "等待微信扫码";
                RefreshBotState();
                await Task.Delay(TimeSpan.FromSeconds(1), operation.Token);
            }
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { if (!closing) localStatus = "扫码已取消或超时。"; }
        catch (Exception) { localStatus = "微信绑定未完成，请重试。"; }
        finally
        {
            qr = null;
            pairingStatus = null;
            pairing = null;
            if (receivingRequested && bot.Status.PeerId is not null && !closing) ConnectionRequested(true);
            else RefreshBotState();
        }
    }

    private void ConnectionRequested(bool enable)
    {
        if (closing || !open || offlineSandbox) return;
        receivingRequested = enable;
        if (!enable)
        {
            polling?.Cancel();
            bridge.StopLive();
            RefreshBotState();
            return;
        }
        if (polling is not null || pairing is not null || bot.Status.PeerId is null) { RefreshBotState(); return; }
        localStatus = null;
        polling = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        pollTask = RunBotAsync(polling);
        RefreshBotState();
    }

    private async Task RunBotAsync(CancellationTokenSource operation)
    {
        try { await bot.RunAsync(operation.Token); }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        catch (Exception) { receivingRequested = false; localStatus = "微信连接已中止，请重新启用。"; }
        finally
        {
            polling = null;
            operation.Dispose();
            bridge.StopLive();
            RefreshBotState();
        }
    }

    private async void UnbindRequested()
    {
        if (!open || pairing is not null || closing) return;
        open = false;
        localStatus = "正在解除微信绑定…";
        RefreshBotState();
        try
        {
            polling?.Cancel();
            if (pollTask is not null) await pollTask;
            bridge.StopLive();
            await bot.UnbindAsync(lifetime.Token);
            receivingRequested = false;
            localStatus = null;
        }
        catch (OperationCanceledException) when (closing) { }
        catch (Exception) { localStatus = "解除绑定失败，原设置未改动。"; }
        finally { open = true; RefreshBotState(); }
    }

    private async void SimulationSend_Click(object sender, RoutedEventArgs e)
    {
        var text = SimulationInput.Text.Trim();
        if (closing || simulating || text.Length == 0) return;
        simulating = true;
        SimulationInput.Clear();
        UpdateSimulation();
        ShowSimulationReply("正在处理…");
        try
        {
            await bridge.SimulateAsync(text, async (reply, token) =>
            {
                await Dispatcher.InvokeAsync(() => ShowSimulationReply(reply), System.Windows.Threading.DispatcherPriority.Normal, token);
            }, lifetime.Token);
        }
        catch (OperationCanceledException) when (closing) { }
        catch (Exception) { ShowSimulationReply("模拟微信处理失败，未访问网络。"); }
        finally { simulating = false; UpdateSimulation(); }
    }

    private void SimulationInput_Changed(object sender, TextChangedEventArgs e) => UpdateSimulation();
    private void UpdateSimulation()
    {
        if (SimulationSend is not null) SimulationSend.IsEnabled = !simulating && !string.IsNullOrWhiteSpace(SimulationInput.Text);
    }

    private void ShowSimulationReply(string text) { SimulationResponse.Text = text; SimulationResponse.ScrollToHome(); }

    private void BotChanged(WechatBotStatus _) => OnUi(RefreshBotState);

    private void RefreshBotState()
    {
        if (closing || settings is null) return;
        var status = bot.Status;
        var text = pairingStatus ?? localStatus ?? (status.Connection switch
        {
            WechatConnection.Ready => polling is { IsCancellationRequested: false } ? "微信正在轮询" : null,
            WechatConnection.Polling => "微信正在轮询",
            WechatConnection.Faulted => status.Error ?? "微信连接异常",
            _ => receivingRequested ? UiText.Get("Wechat.Unbound") : null
        });
        var stopping = polling is { IsCancellationRequested: true };
        if (stopping) text = "正在停止微信轮询…";
        if (pairingStatus is null && status.LastDelivery is WechatDeliveryState.Unknown)
            text += "。上一次投递状态未知，未自动重发。";
        else if (pairingStatus is null && status.LastDelivery is WechatDeliveryState.Failed)
            text += "。上一次投递失败。";
        settings.Wechat.SetConnection(text, open && !stopping, status.PeerId is not null, receivingRequested, pairing is not null, qr);
    }

    private void ConfigurationChanged() => OnUi(chat.RefreshModels);

    private void OnUi(Action action)
    {
        if (closing || Dispatcher.HasShutdownStarted) return;
        if (Dispatcher.CheckAccess()) action();
        else _ = Dispatcher.BeginInvoke(action);
    }

    private static FrameworkElement? RenderActivityCard(ChatMessage message)
    {
        if (message.Role != ChatRole.Tool || message.DisplayTitle != "make_activity_plan" || !message.Text.StartsWith("## ", StringComparison.Ordinal))
            return null;
        var title = message.Text.Split('\n', 2)[0][3..];
        var text = new TextBlock { Text = "清单已生成 · " + title, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.Medium };
        text.SetResourceReference(TextBlock.ForegroundProperty, "TinyHarness.Accent");
        return text;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (closeAllowed) return;
        e.Cancel = true;
        if (closing) return;
        if (settings is { } existing)
        {
            existing.Close();
            if (settings is not null) return;
        }
        closing = true;
        _ = Dispatcher.BeginInvoke(new Action(async () =>
        {
            lifetime.Cancel();
            bridge.Dispose();
            configuration.Changed -= ConfigurationChanged;
            hub.Changed -= SessionChanged;
            bot.StatusChanged -= BotChanged;
            try { if (pollTask is not null) await pollTask.WaitAsync(TimeSpan.FromSeconds(3)); }
            catch (Exception) { }
            lifetime.Dispose();
            closeAllowed = true;
            Close();
        }));
    }
}
