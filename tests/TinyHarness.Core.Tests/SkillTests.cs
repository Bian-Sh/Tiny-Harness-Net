using System.Runtime.CompilerServices;
using System.Text.Json;
using TinyHarness.Core;
using Xunit;

namespace TinyHarness.Core.Tests;

public sealed class SkillTests : IDisposable
{
    private static readonly ModelSelection Selection = new("offline", "activity");
    private readonly string root = Path.Combine(Path.GetTempPath(), "tiny-harness-skills-" + Guid.NewGuid().ToString("N"));
    private string BuiltIn => Path.Combine(root, "builtin");
    private string Users => Path.Combine(root, "users");
    private SkillCatalog Catalog() => new(BuiltIn, Users);

    [Fact]
    public void CatalogOnlyFindsValidPublishedDirectChildren()
    {
        WriteSkill(BuiltIn, "activity-plan", "按活动目标整理。", "\"required_tools\":[\"make_plan\"]");
        WriteSkill(BuiltIn, "retired-plan", "旧版。", "\"lifecycle\":\"retired\"");
        WriteSkill(BuiltIn, "dev-plan", "未发布。", "\"lifecycle\":\"development\"");
        WriteSkill(BuiltIn, "invalid-plan", "未知声明。", "\"script\":\"run\"");
        WriteSkill(BuiltIn, "repeated-plan", "重复声明。", "\"name\":\"repeated-plan\"");
        WriteSkill(Path.Combine(BuiltIn, "container"), "hidden-plan", "不是直接子目录。");
        var skill = Assert.Single(Catalog().List());
        Assert.Equal("activity-plan", skill.Id);
        Assert.True(skill.IsBuiltIn);

        var hub = Hub(Catalog(), new Script(_ => [new TextDelta("完成")]));
        Assert.Empty(hub.ListSkills(hub.Create("desktop", Selection)));
    }

    [Fact]
    public void LinkedPackagesAreNotDiscoveredOrApprovedAndBuiltInIdsAreReserved()
    {
        var outside = WriteSkill(Path.Combine(root, "input"), "linked-plan", "源目录外的文件。");
        WriteSkill(BuiltIn, "reserved-plan", "退役的内置包。", "\"lifecycle\":\"retired\"");
        var replacement = WriteSkill(Path.Combine(root, "input"), "reserved-plan", "用户包不能接管。");
        var link = Path.Combine(BuiltIn, "linked-plan");
        Directory.CreateSymbolicLink(link, Path.GetDirectoryName(outside)!);
        try
        {
            var catalog = Catalog();
            Assert.Empty(catalog.List());
            Assert.Throws<InvalidDataException>(() => catalog.PreviewImport(Path.Combine(link, "SKILL.md")));
            Assert.Throws<InvalidOperationException>(() => catalog.PreviewImport(replacement));
        }
        finally { Directory.Delete(link); }
    }

    [Fact]
    public void ApprovalBindsPreviewAndSeparatesContentFromEnableState()
    {
        var input = Path.Combine(root, "input");
        var path = WriteSkill(input, "activity-plan", "第一版正文。");
        var catalog = Catalog();
        var preview = catalog.PreviewImport(path);
        Assert.Empty(catalog.List());
        WriteSkill(input, "activity-plan", "未获批准的第二版。");
        var saved = catalog.Approve(preview);
        Assert.Contains("第一版正文。", Catalog().ReadMarkdown(saved.Id));
        Assert.Throws<InvalidOperationException>(() => catalog.Approve(preview));

        var stale = catalog.PreviewImport(path);
        var disabled = catalog.SetEnabled(saved.Id, saved.Version, false);
        Assert.NotEqual(saved.Version, disabled.Version);
        Assert.False(Assert.Single(Catalog().List()).Enabled);
        Assert.Single(Directory.GetFiles(Users, "SKILL.md", SearchOption.AllDirectories));
        Assert.Throws<InvalidOperationException>(() => catalog.Approve(stale));
        Assert.Throws<InvalidOperationException>(() => catalog.SetEnabled(saved.Id, saved.Version, true));

        var next = catalog.Approve(catalog.PreviewImport(path));
        Assert.False(next.Enabled);
        Assert.Equal(2, Directory.GetFiles(Users, "SKILL.md", SearchOption.AllDirectories).Length);
        Assert.Contains("第二版", Catalog().ReadMarkdown(next.Id));
    }

    [Fact]
    public async Task LoadLocksToolVisibilityAndDoesNotPersistSkillBody()
    {
        WriteSkill(BuiltIn, "resident-guide", "常驻规则。", "\"loading_scope\":\"resident\"");
        WriteSkill(BuiltIn, "prerequisite", "依赖规则。");
        WriteSkill(BuiltIn, "activity-plan", "仅供本轮的详细规则。", "\"required_tools\":[\"make_plan\"],\"required_skills\":[\"prerequisite\"]");
        WriteSkill(BuiltIn, "broken-plan", "无效依赖。", "\"required_skills\":[\"broken-plan\"]");
        var calls = 0;
        var model = new Script(request =>
        {
            var step = request.Messages.Count(message => message.Role == ChatRole.Tool);
            return step switch
            {
                0 => [new ToolRequested(new("load", "load_skill", "{\"id\":\"activity-plan\"}")), new ToolRequested(new("masked", "make_plan", "{}"))],
                2 => [new ToolRequested(new("allowed", "make_plan", "{}"))],
                _ => [new TextDelta("已完成活动计划。")]
            };
        });
        var scoped = new ChatTool(new("make_plan", "生成活动计划", "{}"), (_, _) =>
        {
            calls++;
            return Task.FromResult("已执行");
        }) { RequiresSkill = true };
        var hub = Hub(Catalog(), model, scoped);
        var id = hub.Create("desktop", Selection);

        var done = await hub.SendAsync(id, "活动计划");

        Assert.Equal(TurnState.Completed, done.State);
        Assert.Equal(1, calls);
        Assert.Contains("activity-plan", model.Requests[0].Instructions);
        Assert.Contains("常驻规则", model.Requests[0].Instructions);
        Assert.DoesNotContain("broken-plan", model.Requests[0].Instructions);
        Assert.DoesNotContain("仅供本轮", model.Requests[0].Instructions);
        Assert.DoesNotContain(model.Requests[0].Tools, tool => tool.Name == "make_plan");
        Assert.Contains("仅供本轮", model.Requests[1].Instructions);
        Assert.Contains("依赖规则", model.Requests[1].Instructions);
        Assert.Contains(model.Requests[1].Tools, tool => tool.Name == "make_plan");
        Assert.Contains("skill_required", done.Messages.Single(message => message.ToolCallId == "masked").Text);
        Assert.DoesNotContain("仅供本轮", JsonSerializer.Serialize(done, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    }

    [Fact]
    public async Task ExplicitReferencesAreVersionedAndRevocationBlocksTheNextTool()
    {
        var path = WriteSkill(Path.Combine(root, "input"), "activity-plan", "本轮规则。", "\"required_tools\":[\"make_plan\"]");
        var catalog = Catalog();
        var saved = catalog.Approve(catalog.PreviewImport(path));
        var calls = 0;
        var model = new Script(_ =>
        {
            catalog.SetEnabled(saved.Id, saved.Version, false);
            return [new ToolRequested(new("late", "make_plan", "{}"))];
        });
        var scoped = new ChatTool(new("make_plan", "生成活动计划", "{}"), (_, _) =>
        {
            calls++;
            return Task.FromResult("不应执行");
        }) { RequiresSkill = true };
        var hub = Hub(catalog, model, scoped);
        var id = hub.Create("desktop", Selection);
        var reference = new SkillReference(saved.Id, saved.Version);

        var done = await hub.SendWithSkillsAsync(id, "@activity-plan", [reference]);
        Assert.Contains("本轮规则", Assert.Single(model.Requests).Instructions);
        Assert.Equal(TurnState.Failed, done.State);
        Assert.Equal(0, calls);
        var next = hub.Create("desktop", Selection);
        await Assert.ThrowsAsync<SkillReferenceException>(() => hub.SendWithSkillsAsync(next, "@activity-plan", [reference]));
        Assert.Empty(hub.Get(next).Messages);
    }

    private static ConversationHub Hub(SkillCatalog catalog, Script model, params ChatTool[] tools)
        => new(new MemoryConversationStore(), choice => new(choice, model, new(Tools: true)), tools, null, null, catalog);

    private static string WriteSkill(string directory, string id, string body, string fields = "")
    {
        var skillDirectory = Path.Combine(directory, id);
        Directory.CreateDirectory(skillDirectory);
        var path = Path.Combine(skillDirectory, "SKILL.md");
        File.WriteAllText(path, "---\n{\"name\":\"" + id + "\",\"title\":\"活动\",\"description\":\"用于制定计划。\"" +
            (fields.Length == 0 ? "" : "," + fields) + "}\n---\n" + body);
        return path;
    }

    private sealed class Script(Func<ModelRequest, ModelEvent[]> run) : IChatModel
    {
        public List<ModelRequest> Requests { get; } = [];

        public async IAsyncEnumerable<ModelEvent> StreamAsync(ModelRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Requests.Add(request);
            await Task.Yield();
            foreach (var item in run(request))
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return item;
            }
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
}
