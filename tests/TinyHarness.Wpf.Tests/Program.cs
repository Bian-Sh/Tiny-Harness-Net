using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TinyHarness.Core;
using TinyHarness.Wpf;

internal static partial class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            // 测试直接触发路由事件，显式使用与真实宿主相同的 WPF 续体调度。
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            if (args.Length == 2 && args[0] == "--parity-fixtures")
            {
                CaptureParity(args[1]);
                return 0;
            }
            if (args.Length == 2 && args[0] is "--native-picker" or "--native-picker-glass")
            {
                CaptureNativePicker(args[1], args[0] == "--native-picker-glass");
                return 0;
            }
            Run(args.Length == 2 && args[0] == "--snapshots" ? args[1] : null);
            CheckSkills(args.Length == 2 && args[0] == "--snapshots" ? args[1] : null);
            Console.WriteLine("通过：独立 WPF 宿主、原始控件布局、流式停止、重建草稿、工具调度、题卡、附件、失败恢复、只读历史与 Skill 审批和引用。");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static void Run(string? snapshots)
    {
        _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var store = new MemoryStore();
        var backend = new OfflineModel();
        var selection = new ModelSelection("offline", "event-plan");
        var alternate = new ModelSelection("other", "event-plan");
        var capabilities = new ModelCapabilities(Images: true, Tools: true, ThinkingLevels: ["低", "高"], TextFiles: true);
        IReadOnlyList<ModelOption> models = [new(selection, "活动模型", capabilities), new(alternate, "第二个模型", capabilities)];
        var toolCalls = 0;
        var tool = new ChatTool(new("count_guests", "合成工具：统计来宾", "{\"type\":\"object\"}"), (_, _) =>
        {
            Interlocked.Increment(ref toolCalls);
            return Task.FromResult("12 位来宾");
        });
        var hub = new ConversationHub(store, model => new ModelBinding(model, backend, capabilities), [tool]);
        var channel = hub.Create("wechat", selection);
        var incoming = hub.SendAsync(channel, "微信历史");
        WaitFor(() => incoming.IsCompleted, "微信会话准备超时");
        var pendingChannel = hub.Create("wechat", selection);
        var pendingIncoming = hub.SendAsync(pendingChannel, "追问");
        WaitFor(() => hub.Get(pendingChannel).State == TurnState.AwaitingUser, "微信待答会话准备超时");

        var panel = new ChatPanel(hub, () => models, () => selection)
        {
            CustomCardRenderer = message => message.Text == "微信历史" ? new TextBlock { Name = "ExtensionCard", Text = "宿主扩展卡" } : null
        };
        var host = new Window { Content = panel, Width = 360, Height = 560, ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000 };
        host.Show();
        try
        {
            WaitFor(() => panel.IsLoaded, "独立面板未加载");
            var input = Named<TextBox>(panel, "InputTextBox");
            var send = Named<Button>(panel, "SendButton");
            var header = Named<Border>(panel, "ConversationHeader");
            var composer = Named<Grid>(panel, "ComposerArea");
            var messages = Named<ItemsControl>(panel, "MessagesItemsControl");
            Assert(header.ActualHeight > 0 && composer.ActualHeight > 0 && header.TranslatePoint(new Point(), panel).Y < composer.TranslatePoint(new Point(), panel).Y, "原面板的标题与输入区未正确排布");
            CheckNativeChatGeometry(panel);
            Snapshot(panel, snapshots, "聊天-窄窗-空状态.png");

            var pickerToggle = Named<ToggleButton>(panel, "ModelPickerToggle");
            pickerToggle.IsChecked = true;
            CheckPopupOutline(Named<Popup>(panel, "ModelPickerPopup"));
            pickerToggle.IsChecked = false;
            Pump();

            Click(Named<Button>(panel, "ReferenceButton"));
            var toolPopup = Named<Popup>(panel, "ToolsPopup");
            var toolList = Named<ListBox>(panel, "ToolsListBox");
            WaitFor(() => toolPopup.IsOpen && toolList.Items.Count > 0, "原 @ 入口未打开已注册工具候选");
            CheckPopupOutline(toolPopup);
            toolList.SelectedItem = toolList.Items.OfType<ToolDefinition>().Single(item => item.Name == "count_guests");
            var useTool = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(panel)!, Environment.TickCount, Key.Tab) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            input.RaiseEvent(useTool);
            Assert(useTool.Handled && input.Text == "@count_guests " && toolCalls == 0, "选取工具没有只插入草稿标记，或提前执行了工具");
            var highlights = panel.FindName("ToolReferenceHighlights") as Canvas;
            WaitFor(() => highlights?.Children.Count == 1, "从 @ 候选确认的工具没有绘制行内代码样式");
            var initialLeft = Canvas.GetLeft(highlights!.Children[0]);
            Assert(!highlights.IsHitTestVisible && highlights.Children[0] is Border { Background: not null, CornerRadius.TopLeft: 3 },
                "行内代码底色未使用圆角，或拦截了原生输入");
            input.Select(0, 0);
            input.SelectedText = "请使用 ";
            input.AppendText("统计来宾");
            WaitFor(() => highlights.Children.Count == 1 && Canvas.GetLeft(highlights.Children[0]) > initialLeft, "编辑引用之外的文字后，行内底色没有跟随工具名称");
            Snapshot(panel, snapshots, "聊天-工具引用.png");

            var toolConversation = LatestDesktop(hub).Id;
            LoadHistory(panel, channel);
            LoadHistory(panel, toolConversation);
            WaitFor(() => input.Text == ToolPrompt && highlights.Children.Count == 1, "切回会话后没有恢复已确认的工具引用样式");
            Click(send);
            WaitFor(() => hub.Get(toolConversation).State == TurnState.Completed && toolCalls == 1 && DocumentContains(messages, "已生成清单"), "注册工具没有经模型调度并恢复模型轮次");
            Assert(hub.Get(toolConversation).Messages[0].Text == ToolPrompt && highlights.Children.Count == 0, "发送改写了引用文本，或清空草稿后留下了行内底色");

            input.Text = "保留草稿";
            var first = LatestDesktop(hub).Id;
            ChatPanel ReplacePanel() => new(hub, () => models, () => selection, panel);
            var replacement = ReplacePanel();
            Assert(Named<TextBox>(replacement, "InputTextBox").Text == "保留草稿", "重建面板没有保留当前会话草稿");
            var floated = 0;
            replacement.FloatRequested += (_, _) => floated++;
            Click(Named<Button>(replacement, "FloatButton"));
            Assert(floated == 1, "浮窗按钮没有请求宿主切换挂载");
            Click(Named<Button>(panel, "NewConversationButton"));
            Assert(input.Text == "" && LatestDesktop(hub).Id != first, "新建会话没有独立输入区");
            LoadHistory(panel, first);
            Assert(input.Text == "保留草稿", "切回会话没有恢复草稿");

            input.Text = "流式";
            var key = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(panel)!, Environment.TickCount, Key.Enter) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            input.RaiseEvent(key);
            WaitFor(() => hub.Get(first).State == TurnState.Running && DocumentContains(messages, "流式第一段"), "流中间态未在原生 Markdown 显示");
            Assert(key.Handled && input.Text.Length == 0 && Named<Border>(panel, "InputCard").IsVisible, "Enter 没有发送或流式时输入卡消失");
            Click(send);
            WaitFor(() => hub.Get(first).State == TurnState.Stopped, "停止键未终止原轮");

            input.Text = "故障";
            Click(send);
            WaitFor(() => hub.Get(first).State == TurnState.Failed && Named<TextBox>(panel, "TurnStatus").Text.Contains("受控故障", StringComparison.Ordinal), "失败缺少可见反馈");
            input.Text = "追问";
            Click(send);
            WaitFor(() => Named<ContentControl>(panel, "AskUserHost").Content is AskUserCard, "追问题卡没有替换输入卡");
            var askHost = Named<ContentControl>(panel, "AskUserHost");
            var ask = (AskUserCard)askHost.Content;
            Assert(!input.IsVisible, "题卡与普通输入卡同时显示");
            Assert(Elements<Expander>(messages).Last(item => item.Name == "MessageProcess").IsExpanded, "原面板在问答等待中应自动展开本轮执行过程");
            Assert(ask.MinWidth == 220 && ask.MaxHeight == 420 && ask.Padding == new Thickness(8, 6, 8, 6), "题卡尺寸不正确");
            var dismiss = ByName<Button>(ask, "CancelQuestionButton");
            Assert(dismiss.Width == 22 && dismiss.Height == 22 && ReferenceEquals(dismiss.Style, ask.FindResource("TinyHarness.CircleDangerButton")), "题卡关闭按钮没有原生危险图标样式");
            Assert(!send.IsEnabled, "未浏览或必填答案尚未完整时，原生共享发送键必须禁用");
            Assert(hub.Get(first).State == TurnState.AwaitingUser, "必填为空时错误提交");
            ByName<TextBox>(ask, "AskField_venue").Text = "公园";
            Click(ByName<Button>(ask, "NextQuestionButton"));
            ByName<RadioButton>(ask, "AskOption_small").IsChecked = true;
            var custom = ByName<TextBox>(ask, "AskCustom_group");
            Assert(custom.MinHeight == 56 && custom.Padding == new Thickness(8, 7, 8, 7) && custom.Margin == new Thickness(0, 3, 0, 3), "补充答案没有采用原生输入样式");
            custom.Text = "另有志愿者";
            var replacementAskHost = new Window { Content = ReplacePanel(), Width = 360, Height = 560, ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000 };
            replacementAskHost.Show();
            try
            {
                var copiedAsk = (AskUserCard)Named<ContentControl>((ChatPanel)replacementAskHost.Content, "AskUserHost").Content;
                Assert(ByName<TextBox>(copiedAsk, "AskCustom_group").Text == "另有志愿者" && ByName<RadioButton>(copiedAsk, "AskOption_small").IsChecked == true,
                    "重建面板没有保留当前题目、所选选项和未提交的补充答案");
            }
            finally { replacementAskHost.Close(); }
            Click(ByName<Button>(ask, "NextQuestionButton"));
            ByName<CheckBox>(ask, "AskOption_food").IsChecked = true;
            ByName<CheckBox>(ask, "AskOption_music").IsChecked = true;
            host.UpdateLayout();
            Pump();
            Snapshot(panel, snapshots, "聊天-窄窗-问答.png");
            Click(send);
            WaitFor(() => hub.Get(first).State == TurnState.Completed && DocumentContains(messages, "已生成清单"), "合法题卡未恢复原轮");
            var answered = hub.Get(first).Messages.Last(message => message.Role == ChatRole.Tool);
            using var response = JsonDocument.Parse(answered.Text);
            var values = response.RootElement.GetProperty("values");
            Assert(values.GetProperty("group").GetString() == "small" && values.GetProperty("supplies").GetArrayLength() == 2 &&
                response.RootElement.GetProperty("customAnswers").GetProperty("group").GetString() == "另有志愿者", "题卡没有分别保留单选、多选和补充答案");

            input.Text = "追问";
            Click(send);
            WaitFor(() => askHost.Content is AskUserCard, "第二组题卡没有出现");
            Click(ByName<Button>((AskUserCard)askHost.Content, "CancelQuestionButton"));
            WaitFor(() => hub.Get(first).State == TurnState.Completed, "关闭题卡被误当成停止本轮");

            var data = new DataObject();
            data.SetImage(BitmapSource.Create(2, 2, 96, 96, PixelFormats.Bgra32, null,
                new byte[] { 0, 32, 255, 255, 0, 32, 255, 255, 0, 32, 255, 255, 0, 32, 255, 255 }, 8));
            input.RaiseEvent(new DataObjectPastingEventArgs(data, false, DataFormats.Bitmap));
            WaitFor(() => Elements<Button>(panel).Any(b => b.Name == "Chip" && b.IsVisible), "粘贴位图未进入附件输入卡");
            Click(ByName<Button>(panel, "Chip"));
            Assert(Named<Grid>(panel, "ImagePreviewOverlay").IsVisible, "点击附件没有打开面板内图片预览");
            Snapshot(panel, snapshots, "聊天-窄窗-附件预览.png");
            Click(Named<Button>(panel, "PreviewDeleteButton"));
            Assert(!Named<Grid>(panel, "ImagePreviewOverlay").IsVisible && !Elements<Button>(panel).Any(b => b.Name == "Chip" && b.IsVisible), "删除草稿图片未关闭预览或移除缩略图");

            panel.RefreshModels();
            var picker = Named<ModelPickerContent>(panel, "SharedModelPicker");
            picker.ThinkingSliderControl.Value = 2;
            Assert(hub.Get(first).Selection.Thinking == "高", "模型能力中的思考档位未写入当前会话");
            models = [models[0] with { Capabilities = capabilities with { ThinkingLevels = [] } }, models[1]];
            panel.RefreshModels();
            Assert(picker.ModelListControl.SelectedIndex == -1, "已失效的思考档位仍预选旧模型，无法直接重新选择");
            picker.ModelListControl.SelectedIndex = 0;
            Assert(hub.Get(first).Selection.Thinking is null, "重新选择同一个模型没有清除已失效的思考档位");
            picker.ModelListControl.SelectedIndex = 1;
            Assert(hub.Get(first).Selection.ProviderId == "other", "只切换当前会话的模型未生效");
            models = [models[0]];
            panel.RefreshModels();
            Assert(!send.IsEnabled && Named<Border>(panel, "ModelSetupHint").IsVisible, "失效的模型引用被静默回退");

            LoadHistory(panel, pendingChannel);
            Assert(askHost.Content is null && hub.Get(pendingChannel).State == TurnState.AwaitingUser, "桌面打开微信历史时弹出可操作题卡或改变微信等待状态");
            var pending = hub.Get(pendingChannel).PendingQuestion!;
            hub.CancelQuestion(pendingChannel, pending.Id);
            WaitFor(() => pendingIncoming.IsCompletedSuccessfully, "微信待答状态未收尾");
            LoadHistory(panel, channel);
            Assert(!input.IsVisible && !send.IsVisible && !Named<ToggleButton>(panel, "ModelPickerToggle").IsVisible, "微信会话允许桌面发送或切换模型");
            Assert(ByName<TextBlock>(messages, "ExtensionCard").Text == "宿主扩展卡", "独立宿主自定义消息卡未显示");
            host.Width = 900;
            host.Height = 680;
            host.UpdateLayout();
            WaitFor(() => DocumentContains(messages, "一项安排"), "微信历史中的 Markdown 正文未恢复");
            var bubble = Elements<Border>(messages).Single(element => element.Name == "UserTextBubble" && element.IsVisible);
            Assert(bubble.ActualWidth > messages.ActualWidth - 32 && bubble.ActualHeight is > 0 and < 45 && bubble.Padding == new Thickness(12, 9, 12, 9),
                "用户消息未采用全行气泡或单行文本尺寸");
            Snapshot(panel, snapshots, "聊天-桌面-微信历史.png");
            var restored = new ConversationHub(store, model => new ModelBinding(model, backend, capabilities));
            Assert(restored.Get(first).Messages.Any(message => message.Text.Contains("已生成清单", StringComparison.Ordinal)) && restored.Get(first).PendingQuestion is null,
                "已结束问答没有恢复只读历史，或旧题卡被复活");
        }
        finally { host.Close(); }
    }

    private static ConversationSnapshot LatestDesktop(ConversationHub hub) => hub.List().First(item => item.Source == "desktop");

    private static void CheckNativeChatGeometry(ChatPanel panel)
    {
        var split = Named<Grid>(panel, "ConversationButton");
        Assert(split.Width == 40 && split.Height == 26 && split.ColumnDefinitions[0].Width.Value == 28 && split.ColumnDefinitions[1].Width.Value == 12,
            "标题的历史与新建入口没有使用 28/12 DIP 分裂按钮");
        Assert(Named<Border>(panel, "InputCard").Padding == new Thickness(8, 6, 8, 6) &&
            Named<Grid>(panel, "ComposerArea").Margin == new Thickness(12, 5, 12, 12), "输入卡间距与原布局不一致");
        Assert(Named<Border>(panel, "SendCursorHost").Width == 28 && Named<Border>(panel, "SendCursorHost").Margin == new Thickness(0, 0, 11, 10), "发送键的点按区域与边距不一致");
        var floatButton = Named<Button>(panel, "FloatButton");
        Assert(floatButton.Content is System.Windows.Shapes.Path { Width: 14, Height: 14, StrokeThickness: 2.2 }, "浮窗按钮没有保留源几何与笔画");
        var picker = Named<ModelPickerContent>(panel, "SharedModelPicker");
        var popup = Named<Popup>(panel, "ModelPickerPopup");
        Assert(picker.Content is Border { Width: 272 } && picker.ModelListControl.MaxHeight == 196 && popup.VerticalOffset == -4 && !popup.AllowsTransparency,
            "模型弹层未使用约定的原生窗口方式或宽度");
        Assert(Named<Border>(panel, "PreviewViewport").Margin == new Thickness(24) &&
            Named<Image>(panel, "PreviewImage").StretchDirection == StretchDirection.DownOnly, "图片预览不应自动放大，且保留 24 DIP 原边距");
    }

    private static void LoadHistory(ChatPanel panel, Guid id)
    {
        Click(Named<Button>(panel, "HistoryToggleButton"));
        var popup = Named<System.Windows.Controls.Primitives.Popup>(panel, "HistoryPopup");
        WaitFor(() => Elements<Button>(popup.Child).Any(button => button.Name == "HistoryLoadButton" && Equals(button.Tag, id)), "历史列表未显示当前会话");
        CheckPopupOutline(popup);
        Click(Elements<Button>(popup.Child).Single(button => button.Name == "HistoryLoadButton" && Equals(button.Tag, id)));
        Pump();
    }

    private static void CheckPopupOutline(Popup popup)
    {
        WaitFor(() => popup.IsOpen && PresentationSource.FromVisual(popup.Child) is HwndSource { UsesPerPixelOpacity: false },
            $"{popup.Name} 未打开原生非分层弹层");
        Pump();
        var win10 = Environment.OSVersion.Version.Build is >= 10240 and < 22000;
        var frame = popup.Child as Border ?? (popup.Child as UserControl)?.Content as Border;
        Assert(frame is { Effect: null } && frame.BorderThickness == new Thickness(win10 ? 1 : 0),
            $"{popup.Name} 未按系统版本使用弹层轮廓");
        if (win10)
            Assert(frame is { BorderBrush: SolidColorBrush outline, Background: SolidColorBrush background }
                && outline.Color != background.Color, $"{popup.Name} 的 Windows 10 轮廓与底色相同");
    }

    private static bool DocumentContains(DependencyObject root, string text) => Elements<ChatMarkdownView>(root).Any(view =>
        view.Document is { } doc && new TextRange(doc.ContentStart, doc.ContentEnd).Text.Contains(text, StringComparison.Ordinal));

    private static T Named<T>(FrameworkElement source, string name) where T : FrameworkElement =>
        source.FindName(name) is T element ? element : throw new InvalidOperationException($"找不到控件 {name}");

    private static T ByName<T>(DependencyObject source, string name) where T : FrameworkElement =>
        Elements<T>(source).FirstOrDefault(element => element.Name == name) ?? throw new InvalidOperationException($"找不到可视控件 {name}");

    private static IEnumerable<T> Elements<T>(DependencyObject source) where T : DependencyObject
    {
        if (source is T match) yield return match;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(source); i++)
            foreach (var child in Elements<T>(VisualTreeHelper.GetChild(source, i))) yield return child;
    }

    private static void Click(Button button)
    {
        Assert(button.IsEnabled, $"按钮 {button.Name} 未启用");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
        Pump();
    }

    private static void Pump() => Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, () => { });

    private static void WaitFor(Func<bool> ready, string message)
    {
        var deadline = DateTime.UtcNow.AddSeconds(8);
        while (!ready() && DateTime.UtcNow < deadline) { Pump(); Thread.Sleep(12); }
        Assert(ready(), message);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Snapshot(FrameworkElement view, string? directory, string fileName)
    {
        if (directory is null) return;
        Directory.CreateDirectory(directory);
        view.UpdateLayout();
        var image = new RenderTargetBitmap((int)view.ActualWidth, (int)view.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        image.Render(view);
        var output = new PngBitmapEncoder();
        output.Frames.Add(BitmapFrame.Create(image));
        using var file = File.Create(Path.Combine(directory, fileName));
        output.Save(file);
    }

    private sealed class MemoryStore : IConversationStore
    {
        private readonly Dictionary<Guid, ConversationSnapshot> items = [];
        public IReadOnlyList<ConversationSnapshot> Load() => items.Values.ToArray();
        public void Save(ConversationSnapshot conversation) => items[conversation.Id] = conversation;
    }

    private const string ToolPrompt = "请使用 @count_guests 统计来宾";

    private sealed class OfflineModel : IChatModel
    {
        public async IAsyncEnumerable<ModelEvent> StreamAsync(ModelRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            if (request.Messages.Last().Role == ChatRole.Tool)
            {
                yield return new TextDelta("## 已生成清单\n\n- 核对活动场地");
                yield break;
            }
            switch (request.Messages.Last().Text)
            {
                case "流式":
                    yield return new ThinkingDelta("正在拆分活动计划");
                    yield return new TextDelta("**流式第一段**");
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                    break;
                case "故障": throw new ChatModelException("受控故障");
                case ToolPrompt:
                    yield return new ToolRequested(new ToolCall(Guid.NewGuid().ToString("N"), "count_guests", "{}"));
                    break;
                case "合成偏好":
                    yield return new ToolRequested(new ToolCall("qa_custom", "ask_user", """
                        {"title":"合成偏好问答","question":"请选择你的偏好或补充自己的想法。","fields":[
                          {"id":"mode","label":"处理方式","type":"single","required":true,"allow_custom":true,"options":[{"id":"a","label":"建议甲"},{"id":"b","label":"建议乙"}]},
                          {"id":"note","label":"备注","type":"text","required":false}
                        ]}
                        """));
                    break;
                case "追问":
                    yield return new ToolRequested(new ToolCall(Guid.NewGuid().ToString("N"), "ask_user", """
                        {"title":"确认活动计划","question":"请确认活动需求。","fields":[
                          {"id":"venue","label":"地点","type":"text","required":true},
                          {"id":"group","label":"范围","type":"single","required":true,"allow_custom":true,"options":[{"id":"small","label":"小组"}]},
                          {"id":"supplies","label":"安排","type":"multiple","required":true,"options":[{"id":"food","label":"餐饮"},{"id":"music","label":"音乐"}]}
                        ]}
                        """));
                    break;
                default: yield return new TextDelta("## 活动计划\n\n- 一项安排"); break;
            }
        }
    }
}
