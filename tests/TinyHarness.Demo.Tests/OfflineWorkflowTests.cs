using System.IO;
using TinyHarness.Core;
using Xunit;

namespace TinyHarness.Demo.Tests;

public sealed class OfflineWorkflowTests
{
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
