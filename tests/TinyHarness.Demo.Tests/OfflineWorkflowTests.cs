using System.IO;
using TinyHarness.Core;
using Xunit;

namespace TinyHarness.Demo.Tests;

public sealed class OfflineWorkflowTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DesktopCompletesTheOfflineSampleWithTheBundledSkill(bool explicitReference)
    {
        var binding = OfflineActivityModel.Binding(0);
        var catalog = new SkillCatalog(Path.Combine(AppContext.BaseDirectory, "skills", "builtin"));
        var hub = new ConversationHub(new MemoryConversationStore(), _ => binding,
            [OfflineActivityModel.PlanTool, OfflineActivityModel.SkillPlanTool], OfflineActivityModel.Instructions, null, catalog, source => source == "desktop");
        var id = hub.Create("desktop", binding.Selection);
        var entries = hub.ListSkills(id);
        var skill = Assert.Single(entries);
        Assert.Equal("activity-plan", skill.Id);
        var pending = new TaskCompletionSource<AskQuestion>(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.Changed += changed => { if (changed == id && hub.Get(id).PendingQuestion is { } question) pending.TrySetResult(question); };

        var run = explicitReference ? hub.SendWithSkillsAsync(id, "@activity-plan", [skill.Reference]) : hub.SendAsync(id, OfflineActivityModel.Prompt);
        var question = await pending.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(hub.Answer(id, question.Id, new Dictionary<string, AskAnswer> { ["format"] = new(["workshop"]) }).Accepted);
        var result = await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(TurnState.Completed, result.State);
        Assert.Contains("工作坊活动清单", result.Messages.Last().Text);
        Assert.Contains(result.Messages, message => message.DisplayTitle == "make_skill_activity_plan");
        Assert.Equal(explicitReference ? 0 : 1, result.Messages.Count(message => message.DisplayTitle == "load_skill"));
        Assert.Empty(hub.ListSkills(hub.Create("wechat", binding.Selection)));
    }

    [Fact]
    public async Task SimulatedWechatAnswersTheNativeQuestionAndNewDoesNotReplaceHistory()
    {
        var binding = OfflineActivityModel.Binding(0);
        var hub = new ConversationHub(new MemoryConversationStore(), _ => binding, [OfflineActivityModel.PlanTool]);
        var directory = Path.Combine(Path.GetTempPath(), "tiny-harness-demo-" + Guid.NewGuid().ToString("N"));
        using var session = new WechatConversationBridge(hub, () => binding.Selection, binding.Selection, directory);
        var replies = new List<string>();
        Task Receive(string text, CancellationToken token)
        {
            replies.Add(text);
            return Task.CompletedTask;
        }

        await session.SimulateAsync("帮我制定一份活动计划", Receive).WaitAsync(TimeSpan.FromSeconds(10));
        var pending = Assert.Single(hub.List());
        Assert.Equal("wechat", pending.Source);
        Assert.Equal(TurnState.AwaitingUser, pending.State);
        Assert.Contains("工作坊", Assert.Single(replies));
        await session.SimulateAsync("3", Receive).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(TurnState.AwaitingUser, hub.Get(pending.Id).State);
        await session.SimulateAsync("1", Receive).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(TurnState.Completed, hub.Get(pending.Id).State);
        Assert.Contains("工作坊活动清单", replies.Last());
        await session.SimulateAsync("/file", Receive).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains("activity-plan.md", replies.Last());
        await session.SimulateAsync("/new", Receive).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, hub.List().Count);
        Assert.Equal(TurnState.Completed, hub.Get(pending.Id).State);
    }
}
