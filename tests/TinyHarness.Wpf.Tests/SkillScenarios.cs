using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using TinyHarness.Core;
using TinyHarness.Wpf;
using TinyHarness.Wpf.Settings;

internal static partial class Program
{
    private static void CheckSkills(string? snapshots)
    {
        var root = Path.Combine(Path.GetTempPath(), "tiny-harness-skill-wpf-" + Guid.NewGuid().ToString("N"));
        var inputDir = Directory.CreateDirectory(Path.Combine(root, "source", "activity-local"));
        var path = Path.Combine(inputDir.FullName, "SKILL.md");
        File.WriteAllText(path, """
            ---
            {"name":"activity-local","title":"隔离活动","description":"只在隔离活动样例中制定安排。"}
            ---
            当前轮私有规则：使用合成活动名称。
            """);
        var catalog = new SkillCatalog(Path.Combine(root, "builtin"), Path.Combine(root, "approved"));
        var settings = new SkillSettingsView();
        settings.Configure(catalog);
        var settingsFrame = new Border { Child = settings, Padding = new Thickness(16) };
        settingsFrame.SetResourceReference(Border.BackgroundProperty, "TinyHarness.SolidSurface");
        var settingsHost = SkillHost(settingsFrame, 440);
        try
        {
            settings.PreviewImport(path);
            Pump();
            Assert(catalog.List().Count == 0 && Named<TextBox>(settings, "SkillMarkdown").Text.Contains("私有规则", StringComparison.Ordinal),
                "设置没有先展示审批内容，或预览修改了目录");
            Snapshot(settingsFrame, snapshots, "Skill-审批预览.png");
            Click(Named<Button>(settings, "ApproveSkillButton"));
            var approved = catalog.List().Single();
            Assert(approved.Enabled, "设置未批准预览的 Skill");
            Click(Named<Button>(settings, "SkillDisableButton"));
            Assert(!catalog.List().Single().Enabled, "设置未停用 Skill");
            Click(Named<Button>(settings, "SkillEnableButton"));
            Assert(catalog.List().Single() is { Enabled: true } enabled && enabled.Version != approved.Version, "设置未更新启停版本");
            Snapshot(settingsFrame, snapshots, "Skill-本地目录.png");
        }
        finally { settingsHost.Close(); }

        var model = new SkillTrackingModel();
        var selection = new ModelSelection("offline", "fixture");
        var capabilities = new ModelCapabilities(Tools: true);
        var hub = new ConversationHub(new MemoryConversationStore(), choice => new(choice, model, capabilities), [], null, null, catalog);
        var panel = new ChatPanel(hub, () => [new(selection, "隔离模型", capabilities)], () => selection);
        var chatHost = SkillHost(panel, 360);
        try
        {
            var id = LatestDesktop(hub).Id;
            var input = Named<TextBox>(panel, "InputTextBox");
            var popup = Named<Popup>(panel, "ToolsPopup");
            var choices = Named<ListBox>(panel, "ToolsListBox");
            var highlights = Named<Canvas>(panel, "ToolReferenceHighlights");
            Click(Named<Button>(panel, "ReferenceButton"));
            input.AppendText("activity-");
            input.CaretIndex = input.Text.Length;
            WaitFor(() => popup.IsOpen && choices.Items.Count == 1, "含中划线的 Skill 候选未刷新");
            var info = ByName<Border>(choices, "SkillDescriptionIcon");
            Assert(AutomationProperties.GetHelpText(info).Contains("隔离活动", StringComparison.Ordinal) && ToolTipService.GetPlacement(info) == PlacementMode.Mouse,
                "候选的说明或光标下方提示位置不正确");
            CheckPopupOutline(popup);
            Snapshot((FrameworkElement)popup.Child, snapshots, "Skill-聊天候选.png");

            var tab = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(panel)!, Environment.TickCount, Key.Tab)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            input.RaiseEvent(tab);
            WaitFor(() => tab.Handled && input.Text == "@activity-local " && highlights.Children.Count == 1, "未批准当前候选到草稿");
            Click(Named<Button>(panel, "NewConversationButton"));
            LoadHistory(panel, id);
            WaitFor(() => input.Text == "@activity-local " && highlights.Children.Count == 1, "切换会话丢失已确认的引用");

            var skill = catalog.List().Single();
            var disabled = catalog.SetEnabled(skill.Id, skill.Version, false);
            Click(Named<Button>(panel, "SendButton"));
            Assert(input.Text == "@activity-local " && highlights.Children.Count == 1 && hub.Get(id).Messages.Count == 0,
                "Skill 失效后错误接受发送或清空了草稿");
            Assert(Named<TextBox>(panel, "TurnStatus").Text.Contains("Skill", StringComparison.Ordinal), "过期引用没有提示重新选择");

            catalog.SetEnabled(skill.Id, disabled.Version, true);
            input.Clear();
            input.Text = "手动输入 @activity-local";
            Click(Named<Button>(panel, "SendButton"));
            WaitFor(() => hub.Get(id).State == TurnState.Completed, "手输内容未走普通发送");
            Assert(model.LastInstructions?.Contains("私有规则", StringComparison.Ordinal) != true, "未确认文本被作为 Skill 授权");

            Click(Named<Button>(panel, "ReferenceButton"));
            tab = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(panel)!, Environment.TickCount, Key.Tab)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            input.RaiseEvent(tab);
            Click(Named<Button>(panel, "SendButton"));
            WaitFor(() => model.LastInstructions?.Contains("私有规则", StringComparison.Ordinal) == true && hub.Get(id).State == TurnState.Completed,
                "再次确认的引用没有真正加载 Skill 正文");
        }
        finally
        {
            chatHost.Close();
            Directory.Delete(root, recursive: true);
        }
    }

    private static Window SkillHost(FrameworkElement content, double width)
    {
        var host = new Window { Content = content, Width = width, Height = 600, ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000 };
        host.Show();
        WaitFor(() => content.IsLoaded, "Skill 验收宿主未加载");
        return host;
    }

    private sealed class SkillTrackingModel : IChatModel
    {
        public string? LastInstructions { get; private set; }

        public async IAsyncEnumerable<ModelEvent> StreamAsync(ModelRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            LastInstructions = request.Instructions;
            yield return new TextDelta("活动样例完成。");
        }
    }
}
