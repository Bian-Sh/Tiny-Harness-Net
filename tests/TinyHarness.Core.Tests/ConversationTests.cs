using System.Text.Json;
using TinyHarness.Core;
using Xunit;

namespace TinyHarness.Core.Tests;

public sealed class ConversationTests
{
    private static readonly ModelSelection Selection = new("offline", "activity");
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
    private const string Question = """
        {"title":"安排活动","question":"选择活动形式","fields":[{"id":"format","label":"形式","type":"single","required":true,"allow_custom":true,"options":[{"id":"workshop","label":"工作坊"},{"id":"meeting","label":"会议"}]}]}
        """;

    [Fact]
    public async Task AnswersTheCurrentQuestionAndResumesTheSameRound()
    {
        var model = new Script((request, _) => request.Messages.Last().Role == ChatRole.Tool
            ? ContinueAfter(request, "submitted")
            : Chunks(new TextDelta("先确认"), new ToolRequested(new("ask_1", "ask_user", Question))));
        var store = new MemoryConversationStore();
        var hub = NewHub(store, model);
        var id = hub.Create("desktop", Selection);
        var pending = Observe(hub, id, TurnState.AwaitingUser);
        var run = hub.SendAsync(id, "安排活动");
        var question = Assert.IsType<AskQuestion>((await pending).PendingQuestion);
        Assert.Equal("先确认", hub.Get(id).Messages.Last().Text);
        Assert.False(hub.Answer(id, Guid.NewGuid(), Answers("workshop")).Accepted);
        Assert.False(hub.Answer(id, question.Id, Answers("不存在")).Accepted);
        Assert.True(hub.Answer(id, question.Id, Answers("workshop", "需要投影仪")).Accepted);
        Assert.False(hub.Answer(id, question.Id, Answers("meeting")).Accepted);
        var done = await run.WaitAsync(Deadline);
        Assert.Equal(TurnState.Completed, done.State);
        Assert.Equal("已生成活动清单。", done.Messages.Last().Text);
        Assert.NotNull(done.TurnId);
        Assert.All(done.Messages, item => Assert.Equal(done.TurnId, item.TurnId));
        var restarted = NewHub(store, model).Get(id);
        Assert.Null(restarted.PendingQuestion);
        Assert.Equal(done.TurnId, restarted.TurnId);
        Assert.Equal(done.Messages.Select(x => x.Text), restarted.Messages.Select(x => x.Text));
    }

    [Fact]
    public async Task DismissingTheCardReportsCancellationWithoutStoppingTheRound()
    {
        var hub = NewHub(new MemoryConversationStore(), new Script((request, _) => request.Messages.Last().Role == ChatRole.Tool
            ? ContinueAfter(request, "cancelled") : Chunks(new ToolRequested(new("ask_1", "ask_user", Question)))));
        var id = hub.Create("wechat", Selection);
        var pending = Observe(hub, id, TurnState.AwaitingUser);
        var run = hub.SendAsync(id, "安排活动");
        var question = (await pending).PendingQuestion!;
        Assert.True(hub.CancelQuestion(id, question.Id));
        Assert.Equal(TurnState.Completed, (await run.WaitAsync(Deadline)).State);
    }

    [Fact]
    public async Task StopDoesNotWaitForAnUncooperativeProviderAndDiscardsLateOutput()
    {
        var enteredWait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async IAsyncEnumerable<ModelEvent> Delay()
        {
            try
            {
                yield return new TextDelta("可见片段");
                enteredWait.TrySetResult();
                await release.Task;
                yield return new TextDelta("迟到片段");
            }
            finally { disposed.TrySetResult(); }
        }

        var hub = NewHub(new MemoryConversationStore(), new Script((_, _) => Delay()));
        var id = hub.Create("desktop", Selection);
        var run = hub.SendAsync(id, "开始");
        try
        {
            await enteredWait.Task.WaitAsync(Deadline);
            Assert.True(hub.Stop(id));
            var stopped = await run.WaitAsync(Deadline);
            Assert.Equal(TurnState.Stopped, stopped.State);
            Assert.Equal("可见片段", stopped.Messages.Last().Text);
        }
        finally { release.TrySetResult(); }
        await disposed.Task.WaitAsync(Deadline);
        Assert.DoesNotContain(hub.Get(id).Messages, x => x.Text.Contains("迟到片段", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ToolRoundUsesTheOriginalModelBindingAndAnExplicitlyRegisteredTool()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timesRun = 0;
        async IAsyncEnumerable<ModelEvent> Original(ModelRequest request)
        {
            if (request.Messages.Last().Role != ChatRole.Tool)
            {
                Assert.Contains(request.Tools, tool => tool.Name == "agenda");
                entered.TrySetResult();
                await resume.Task;
                yield return new ToolRequested(new("1", "agenda", "{\"minutes\":45}"));
            }
            else
            {
                Assert.Equal("45 分钟", request.Messages.Last().Text);
                yield return new TextDelta("已安排");
            }
        }

        var model = (IChatModel)new Script((request, _) => Original(request));
        var tool = new ChatTool(new("agenda", "计算时间", "{\"type\":\"object\"}"), (input, _) =>
        {
            Interlocked.Increment(ref timesRun);
            return Task.FromResult($"{input.GetProperty("minutes").GetInt32()} 分钟");
        });
        var hub = new ConversationHub(new MemoryConversationStore(), selection => new(selection, model, new(Tools: true)), [tool]);
        var id = hub.Create("desktop", Selection);
        var run = hub.SendAsync(id, "安排活动");
        await entered.Task.WaitAsync(Deadline);
        model = new Script((_, _) => Chunks(new TextDelta("不应切换")));
        Assert.False(hub.TrySelectModel(id, new("replacement", "other")));
        resume.TrySetResult();
        Assert.Equal("已安排", (await run.WaitAsync(Deadline)).Messages.Last().Text);
        Assert.Equal(1, timesRun);
    }

    [Fact]
    public async Task StoppedPartialOutputIsRestoredForDisplayButNotReplayedToTheProvider()
    {
        var temp = Path.Combine(Path.GetTempPath(), "tiny-harness-history-" + Guid.NewGuid().ToString("N"));
        var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async IAsyncEnumerable<ModelEvent> Delay([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            yield return new TextDelta("仅供显示");
            seen.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }

        var hub = NewHub(new FileConversationStore(temp), new Script((_, token) => Delay(token)));
        var id = hub.Create("desktop", Selection);
        var run = hub.SendAsync(id, "开始");
        await seen.Task.WaitAsync(Deadline);
        hub.Stop(id);
        await run.WaitAsync(Deadline);
        var restored = NewHub(new FileConversationStore(temp), new Script((request, _) =>
        {
            Assert.DoesNotContain(request.Messages, x => x.Text == "仅供显示");
            return Chunks(new TextDelta("收到新问题"));
        }));
        Assert.Contains(restored.Get(id).Messages, x => x.Text == "仅供显示");
        Assert.Equal("收到新问题", (await restored.SendAsync(id, "新问题")).Messages.Last().Text);
    }

    [Fact]
    public async Task SwitchingToATextOnlyModelProjectsHistoryWithoutToolProtocolMessages()
    {
        var tool = new ChatTool(new("answer", "计算", "{\"type\":\"object\"}"), (_, _) => Task.FromResult("内部工具结果"));
        var toolModel = new Script((request, _) => request.Messages.Last().Role == ChatRole.Tool
            ? Chunks(new TextDelta("公开回复")) : Chunks(new ToolRequested(new("answer_1", "answer", "{}"))));
        var textModel = new Script((request, _) =>
        {
            Assert.Empty(request.Tools);
            Assert.Contains(request.Messages, item => item.Role == ChatRole.Assistant && item.Text == "公开回复");
            Assert.DoesNotContain(request.Messages, item => item.Role == ChatRole.Tool || item.ToolCalls is { Count: > 0 });
            return Chunks(new TextDelta("继续回复"));
        });
        var hub = new ConversationHub(new MemoryConversationStore(), selection => selection.Model == "text-only"
            ? new(selection, textModel, new()) : new(selection, toolModel, new(Tools: true)), [tool]);
        var id = hub.Create("desktop", Selection);
        Assert.Equal(TurnState.Completed, (await hub.SendAsync(id, "使用工具")).State);
        Assert.True(hub.TrySelectModel(id, new("other", "text-only")));
        Assert.Equal("继续回复", (await hub.SendAsync(id, "继续")).Messages.Last().Text);
    }

    [Fact]
    public async Task AttachmentsStayInHistoryButNeverUploadInAnotherRound()
    {
        var firstProvider = new Script((request, _) =>
        {
            Assert.Empty(request.Messages.Last().Attachments!);
            return Chunks(new TextDelta("收到文字"));
        });
        var secondProvider = new Script((request, _) =>
        {
            Assert.All(request.Messages, item => Assert.True(item.Attachments?.Count is null or 0));
            Assert.Contains(request.Messages, item => item.Text == "请输入图片说明");
            return Chunks(new TextDelta("只收到本轮文字"));
        });
        var hub = new ConversationHub(new MemoryConversationStore(), selection => selection.Model == "images"
            ? new(selection, secondProvider, new(Images: true)) : new(selection, firstProvider, new()));
        var id = hub.Create("desktop", Selection);
        var first = await hub.SendAsync(id, "请输入图片说明", [new("本地图片.png", "image/png", [1, 2, 3])]);
        Assert.Equal(TurnState.Completed, first.State);
        Assert.True(hub.TrySelectModel(id, new("images", "images")));
        var next = await hub.SendAsync(id, "继续对话");
        Assert.Equal("只收到本轮文字", next.Messages.Last().Text);
        Assert.NotEqual(first.TurnId, next.TurnId);
        Assert.Equal("本地图片.png", next.Messages.First().Attachments!.Single().Name);
    }

    [Fact]
    public async Task HistoryRemovalIsScopedAndRejectsRunningConversations()
    {
        var directory = Path.Combine(Path.GetTempPath(), "tiny-harness-removal-" + Guid.NewGuid().ToString("N"));
        var store = new FileConversationStore(directory);
        var model = new Script((request, _) => request.Messages.Last().Role == ChatRole.Tool
            ? ContinueAfter(request, "cancelled") : Chunks(new ToolRequested(new(Guid.NewGuid().ToString("N"), "ask_user", Question))));
        var hub = NewHub(store, model);
        var active = hub.Create("desktop", Selection);
        var remove = hub.Create("desktop", Selection);
        var removePath = Assert.IsType<string>(hub.TryGetStoragePath(remove));
        var waiter = Observe(hub, active, TurnState.AwaitingUser);
        var run = hub.SendAsync(active, "开始");
        await waiter;
        Assert.False(hub.TryDelete(active));
        Assert.True(hub.TryDelete(remove));
        Assert.Null(hub.TryGetStoragePath(remove));
        Assert.False(File.Exists(removePath));
        Assert.Equal(active, Assert.Single(store.Load()).Id);
        Assert.True(hub.Stop(active));
        await run.WaitAsync(Deadline);
    }

    [Fact]
    public async Task LiveSessionLimitDoesNotInterruptAnAcceptedRound()
    {
        var limit = 2;
        var model = new Script((_, _) => Chunks(new ToolRequested(new(Guid.NewGuid().ToString("N"), "ask_user", Question))));
        var hub = new ConversationHub(new MemoryConversationStore(), choice => new(choice, model, new(Tools: true)), maxConcurrentSessions: () => limit);
        var ids = Enumerable.Range(0, 4).Select(_ => hub.Create("desktop", Selection)).ToArray();
        var signals = ids.Take(2).Select(id => Observe(hub, id, TurnState.AwaitingUser)).ToArray();
        var turns = ids.Take(2).Select(id => hub.SendAsync(id, "开始")).ToList();
        try
        {
            await Task.WhenAll(signals);
            await Assert.ThrowsAsync<InvalidOperationException>(() => hub.SendAsync(ids[2], "拒绝"));
            Assert.Equal(TurnState.Idle, hub.Get(ids[2]).State);
            limit = 3;
            var pending = Observe(hub, ids[2], TurnState.AwaitingUser);
            turns.Add(hub.SendAsync(ids[2], "可以"));
            await pending;
            Assert.Equal(TurnState.AwaitingUser, hub.Get(ids[0]).State);
        }
        finally
        {
            foreach (var id in ids) hub.Stop(id);
            await Task.WhenAll(turns).WaitAsync(Deadline);
        }
    }

    private static ConversationHub NewHub(IConversationStore store, IChatModel model)
        => new(store, selection => new(selection, model, new(Tools: true)));

    private static async Task<ConversationSnapshot> Observe(ConversationHub hub, Guid id, TurnState expected)
    {
        var signal = new TaskCompletionSource<ConversationSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(Guid changed)
        {
            if (changed == id && hub.Get(id) is { } snapshot && snapshot.State == expected) signal.TrySetResult(snapshot);
        }
        hub.Changed += OnChanged;
        try { return await signal.Task.WaitAsync(Deadline); }
        finally { hub.Changed -= OnChanged; }
    }

    private static Dictionary<string, AskAnswer> Answers(string option, string? text = null) => new() { ["format"] = new([option], text) };

    private static IAsyncEnumerable<ModelEvent> ContinueAfter(ModelRequest request, string state)
    {
        var response = request.Messages.Last();
        Assert.Equal("ask_1", response.ToolCallId);
        using var json = JsonDocument.Parse(response.Text);
        Assert.Equal(state, json.RootElement.GetProperty("status").GetString());
        if (state == "submitted")
        {
            Assert.Equal("workshop", json.RootElement.GetProperty("values").GetProperty("format").GetString());
            Assert.Equal("需要投影仪", json.RootElement.GetProperty("customAnswers").GetProperty("format").GetString());
        }
        return Chunks(new TextDelta("已生成活动"), new TextDelta("清单。"));
    }

    private static async IAsyncEnumerable<ModelEvent> Chunks(params ModelEvent[] events)
    {
        await Task.Yield();
        foreach (var item in events) yield return item;
    }

    private sealed class Script(Func<ModelRequest, CancellationToken, IAsyncEnumerable<ModelEvent>> run) : IChatModel
    {
        public IAsyncEnumerable<ModelEvent> StreamAsync(ModelRequest request, CancellationToken cancellationToken) => run(request, cancellationToken);
    }
}
