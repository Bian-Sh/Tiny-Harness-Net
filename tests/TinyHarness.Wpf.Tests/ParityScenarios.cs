using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TinyHarness.Core;
using TinyHarness.Wpf;
using TinyHarness.Wpf.Localization;

internal static partial class Program
{
    // 仅使用合成文本与附件，不装载真实会话。
    private const string CjkFixture = "## 只读核查结果\n\n" +
        "- **来源与范围一致：**全部查询来自隔离示例。\n" +
        "- **逐月结果完整：**每个月均完整返回。\n" +
        "- **跨月复核一致：**另行查询得到一致结果。\n" +
        "- **订单总数不等于订单号去重数：**上述一致性不能证明没有重复。\n\n" +
        "**“不可核查”不代表数量为0，也不代表数据质量通过。**本次已完成可查部分。";

    private static void CaptureParity(string destination)
    {
        _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        UiText.Initialize();
        ThemeService.Current.Initialize();
        var noModel = new ModelSelection("", "");
        var model = new ModelSelection("synthetic", "synthetic");
        var capabilities = new ModelCapabilities(Images: true, Tools: true);
        var backend = new OfflineModel();

        ChatPanel Seed(string title, params ChatMessage[] messages)
        {
            var store = new MemoryStore();
            store.Save(new(Guid.NewGuid(), title, "desktop", DateTimeOffset.UtcNow, noModel, messages, TurnState.Completed));
            var hub = new ConversationHub(store, selected => new(selected, backend, capabilities));
            var panel = new ChatPanel(hub, () => [], () => noModel);
            panel.SettingsRequested += (_, _) => { };
            return panel;
        }

        var markdown = Seed("新会话", new ChatMessage(ChatRole.Assistant, CjkFixture));
        WithWindow(markdown, 420, 944, () =>
        {
            var view = ByName<ChatMarkdownView>(markdown, "AssistantFinalContent");
            WaitFor(() => view.Document?.Blocks.FirstBlock is Paragraph, "原版 Markdown 数据没有进入实时视图");
            var document = view.Document;
            Assert(document.Blocks.FirstBlock is Paragraph heading && heading.FontSize == 17 && heading.FontWeight == FontWeights.Bold,
                "二级标题应使用 17 DIP 粗体");
            Assert(CountBold(document.Blocks) == 5 && !new TextRange(document.ContentStart, document.ContentEnd).Text.Contains("**", StringComparison.Ordinal),
                "原版 CJK 五处强调的文本范围或字重不一致");
            Snapshot(markdown, destination, "目标-Markdown-浅色.png");
            ThemeService.Current.Apply(ThemeOptions.Dark, persist: false);
            CheckMarkdownTheme(markdown, view);
            Snapshot(markdown, destination, "目标-Markdown-深色.png");
            ThemeService.Current.Apply(ThemeOptions.Light.WithBackground(Color.FromRgb(216, 232, 219)), persist: false);
            CheckMarkdownTheme(markdown, view);
            Snapshot(markdown, destination, "目标-Markdown-自定义.png");
        });

        ThemeService.Current.Apply(ThemeOptions.Light, persist: false);
        var askHub = new ConversationHub(new MemoryStore(), selected => new(selected, backend, capabilities));
        var askPanel = new ChatPanel(askHub, () => [new(model, "synthetic", capabilities)], () => model);
        WithWindow(askPanel, 380, 744, () =>
        {
            var id = LatestDesktop(askHub).Id;
            var pending = askHub.SendAsync(id, "合成偏好");
            WaitFor(() => Named<ContentControl>(askPanel, "AskUserHost").Content is AskUserCard { IsLoaded: true }, "原版问答数据没有进入题卡");
            Snapshot(askPanel, destination, "目标-问答-浅色.png");
            askHub.CancelQuestion(id, askHub.Get(id).PendingQuestion!.Id);
            WaitFor(() => pending.IsCompletedSuccessfully, "问答像素夹具没有关闭等待者");
        });

        ThemeService.Current.Apply(ThemeOptions.Dark, persist: false);
        var imagePanel = Seed("请看看这几张截图，稍后我会继续补充说明。",
            new(ChatRole.User, "请看看这几张截图，稍后我会继续补充说明。"),
            new(ChatRole.Assistant, "点击下方图片可放大查看，预览时输入框仍可编辑。"));
        WithWindow(imagePanel, 380, 864, () =>
        {
            var input = Named<TextBox>(imagePanel, "InputTextBox");
            input.Text = "我想对照图片再补充一点信息。";
            for (var index = 0; index < 3; index++)
            {
                var data = new DataObject();
                data.SetImage(CreateReferenceImage(index));
                input.RaiseEvent(new DataObjectPastingEventArgs(data, false, DataFormats.Bitmap));
            }
            WaitFor(() => Elements<Button>(imagePanel).Count(button => button is { Name: "Chip", IsVisible: true }) == 3,
                "合成图片未进入原版三连附件槽");
            Click(ByName<Button>(imagePanel, "Chip"));
            Assert(Named<Button>(imagePanel, "PreviewNextButton").IsEnabled, "原版下一张图片不可操作");
            Snapshot(imagePanel, destination, "目标-图片预览-深色.png");
        });

        var pickerPanel = CreatePickerFixture();
        ThemeService.Current.Apply(ThemeOptions.Light, persist: false);
        WithWindow(pickerPanel, 480, 616, () =>
        {
            var picker = Named<ModelPickerContent>(pickerPanel, "SharedModelPicker");
            var popup = Named<Popup>(pickerPanel, "ModelPickerPopup");
            popup.StaysOpen = true;
            Named<ToggleButton>(pickerPanel, "ModelPickerToggle").IsChecked = true;
            WaitFor(() => picker.IsLoaded && picker.ActualWidth == 272, "原版模型弹层未按 272 DIP 显示");
            Console.WriteLine($"模型候选弹层：实际 {picker.ActualWidth}×{picker.ActualHeight} DIP，{picker.ModelListControl.Items.Count} 个候选。");
            Snapshot(picker, destination, "目标-模型弹层-浅色.png");
            popup.IsOpen = false;
        });
        Console.WriteLine("通过：原版等价离线数据的 Markdown、题卡、预览和模型弹层截图，以及浅色、深色与自定义 Markdown 主题切换。");
    }

    private static ChatPanel CreatePickerFixture()
    {
        var providers = new[] { "生产连接", "备用连接" };
        var models = providers.SelectMany(provider => Enumerable.Range(1, 30).Select(index =>
        {
            var name = $"model-{index}";
            return new ModelOption(new(provider, name), name, new ModelCapabilities(ThinkingLevels: ["default", "low", "medium", "high"]));
        })).ToArray();
        var backend = new OfflineModel();
        var hub = new ConversationHub(new MemoryStore(), selected => new(selected, backend, new()));
        var panel = new ChatPanel(hub, () => models, () => models[0].Selection);
        panel.SettingsRequested += (_, _) => { };
        return panel;
    }

    private static void CaptureNativePicker(string destination, bool glass)
    {
        Directory.CreateDirectory(destination);
        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        UiText.Initialize();
        ThemeService.Current.Initialize();
        ThemeService.Current.Apply(ThemeOptions.Light with { GlassEnabled = glass, KeepGlassWhenInactive = glass, Opacity = .35 }, persist: false);
        var panel = CreatePickerFixture();
        var window = new Window { Content = panel, Width = 480, Height = 700, Left = 48, Top = 48, ShowActivated = false,
            UseLayoutRounding = true, SnapsToDevicePixels = true, Title = "模型弹层 · 合成验收" };
        ThemeService.Current.RegisterWindow(window);
        var popup = Named<Popup>(panel, "ModelPickerPopup");
        popup.StaysOpen = true;
        popup.Opened += (_, _) =>
        {
            if (PresentationSource.FromVisual(popup.Child) is HwndSource source)
            {
                SetPopupTitle(source.Handle, "模型弹层 · 合成验收（Popup）");
                File.WriteAllText(Path.Combine(destination, "model-popup-hwnd.txt"), source.Handle.ToInt64().ToString(CultureInfo.InvariantCulture));
            }
        };
        window.ContentRendered += (_, _) => Named<ToggleButton>(panel, "ModelPickerToggle").IsChecked = true;
        var timeout = new DispatcherTimer { Interval = TimeSpan.FromMinutes(3) };
        timeout.Tick += (_, _) => window.Close();
        window.Closed += (_, _) => { timeout.Stop(); application.Shutdown(); };
        window.Show();
        timeout.Start();
        application.Run();
    }

    [DllImport("user32.dll", EntryPoint = "SetWindowTextW", CharSet = CharSet.Unicode)]
    private static extern bool SetPopupTitle(nint window, string title);

    private static void WithWindow(FrameworkElement content, double width, double height, Action check)
    {
        var host = new Window { Width = width, Height = height, Content = content, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
            UseLayoutRounding = true, SnapsToDevicePixels = true,
            ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000 };
        host.Show();
        try
        {
            host.UpdateLayout();
            WaitFor(() => content.IsLoaded && content.ActualWidth == width && content.ActualHeight == height, "独立验收窗没有采用源尺寸");
            Assert(VisualTreeHelper.GetDpi(content).PixelsPerDip == 1, "此测试夹具需要在 96 DPI 下运行");
            check();
        }
        finally { host.Close(); }
    }

    private static void CheckMarkdownTheme(FrameworkElement owner, ChatMarkdownView view)
    {
        var expected = ((SolidColorBrush)owner.FindResource("TinyHarness.Text")).Color;
        WaitFor(() => view.Document.Foreground is SolidColorBrush brush && brush.Color == expected, "聊天 Markdown 正文没有同步主题配色");
    }

    private static int CountBold(BlockCollection blocks) => blocks.Sum(block => block switch
    {
        Paragraph paragraph => CountSpans(paragraph.Inlines),
        Section section => CountBold(section.Blocks),
        System.Windows.Documents.List list => list.ListItems.Sum(item => CountBold(item.Blocks)),
        _ => 0
    });

    private static int CountSpans(InlineCollection inlines) => inlines.OfType<Span>().Sum(span =>
        (span.ReadLocalValue(TextElement.FontWeightProperty).Equals(FontWeights.Bold) ? 1 : 0) + CountSpans(span.Inlines));

    private static BitmapSource CreateReferenceImage(int index)
    {
        var drawing = new DrawingVisual();
        using (var dc = drawing.RenderOpen())
        {
            dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(245, 248, 252)), null, new Rect(0, 0, 960, 600), 18, 18);
            var accent = new[] { Colors.RoyalBlue, Colors.SeaGreen, Colors.DarkOrange }[index];
            dc.DrawRectangle(new SolidColorBrush(accent), null, new Rect(0, 0, 960, 76));
            void Text(string value, double x, double y, double size, Brush brush) => dc.DrawText(new FormattedText(value, UiText.Culture,
                FlowDirection.LeftToRight, new Typeface("Microsoft YaHei UI"), size, brush, 1), new Point(x, y));
            Text($"图片预览 {index + 1} / 3 · 虚构示例", 32, 18, 28, Brushes.White);
            Text(new[] { "订单资料示例", "参数与颜色对照", "截图中的补充信息" }[index], 36, 112, 32, Brushes.Black);
            for (var row = 0; row < 4; row++)
            {
                var y = 185 + row * 82;
                dc.DrawRoundedRectangle(Brushes.White, new Pen(new SolidColorBrush(Color.FromRgb(220, 226, 234)), 1), new Rect(34, y, 892, 64), 8, 8);
                dc.DrawRoundedRectangle(new SolidColorBrush(accent), null, new Rect(54, y + 16, 32, 32), 6, 6);
                Text($"示例项目 {row + 1}    尺寸：{1200 + row * 100} × 600 mm    数量：{row + 1}", 108, y + 15, 23, Brushes.DimGray);
            }
            Text("仅本地预览 · 滚轮缩放 · 放大后拖动 · 输入框可继续补充", 36, 544, 22, Brushes.SlateGray);
        }
        var image = new RenderTargetBitmap(960, 600, 96, 96, PixelFormats.Pbgra32);
        image.Render(drawing);
        image.Freeze();
        return image;
    }
}
