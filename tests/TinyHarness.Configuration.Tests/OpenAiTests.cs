using System.Text.Json;
using Microsoft.AspNetCore.Http;
using TinyHarness.Configuration;
using TinyHarness.Core;
using TinyHarness.OpenAI;
using Xunit;

namespace TinyHarness.Configuration.Tests;

public sealed class OpenAiTests
{
    [Fact]
    public async Task StreamsTextBeforeCompletionAndAssemblesToolArguments()
    {
        var continueResponse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = await LoopbackModelServer.StartAsync(async context =>
        {
            context.Response.ContentType = "text/event-stream";
            await LoopbackModelServer.Frame(context, """{"choices":[{"index":0,"delta":{"reasoning_content":"计划","content":"先检查。"},"finish_reason":null}]}""");
            await continueResponse.Task.WaitAsync(context.RequestAborted);
            await LoopbackModelServer.Frame(context, """{"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"call_1","type":"function","function":{"name":"plan","arguments":"{\"day\":"}}]},"finish_reason":null}]}""");
            await LoopbackModelServer.Frame(context, """{"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"function":{"arguments":"1}"}}]},"finish_reason":null}]}""");
            await LoopbackModelServer.Frame(context, """{"choices":[{"index":0,"delta":{},"finish_reason":"tool_calls"}]}""");
            await LoopbackModelServer.Frame(context, "[DONE]");
        });
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false });
        var capabilities = new ModelCapabilities(Images: true, Tools: true, ThinkingLevels: ["low"]);
        var model = new OpenAiAdapter(http).CreateModel(new(new Uri(server.At("/proxy/v1/chat/completions")), null, "synthetic-token"), new("model", capabilities));
        var messages = new ChatMessage[]
        {
            new(ChatRole.User, "看图片", [new("fixture.png", "image/png", [1, 2, 3])]),
            new(ChatRole.Assistant, "", ToolCalls: [new("previous", "plan", "{}")]),
            new(ChatRole.Tool, "已执行", ToolCallId: "previous")
        };
        var request = new ModelRequest("model", "low", messages, [new("plan", "生成计划", "{\"type\":\"object\"}")], "用中文回复");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await using var stream = model.StreamAsync(request, timeout.Token).GetAsyncEnumerator();

        Assert.True(await stream.MoveNextAsync());
        Assert.Equal(new ThinkingDelta("计划"), stream.Current);
        Assert.True(await stream.MoveNextAsync());
        Assert.Equal(new TextDelta("先检查。"), stream.Current);
        continueResponse.SetResult();
        Assert.True(await stream.MoveNextAsync());
        Assert.Equal(new ToolRequested(new ToolCall("call_1", "plan", "{\"day\":1}")), stream.Current);
        Assert.False(await stream.MoveNextAsync());

        var received = Assert.Single(server.Requests);
        Assert.Equal("/proxy/v1/chat/completions", received.Path);
        Assert.Equal("Bearer synthetic-token", received.Authorization);
        using var json = JsonDocument.Parse(received.Body);
        var root = json.RootElement;
        Assert.True(root.GetProperty("stream").GetBoolean());
        Assert.Equal("model", root.GetProperty("model").GetString());
        Assert.Equal("low", root.GetProperty("reasoning_effort").GetString());
        Assert.Equal("object", root.GetProperty("tools")[0].GetProperty("function").GetProperty("parameters").GetProperty("type").GetString());
        var sentMessages = root.GetProperty("messages");
        Assert.Equal("system", sentMessages[0].GetProperty("role").GetString());
        Assert.Equal("data:image/png;base64,AQID", sentMessages[1].GetProperty("content")[1].GetProperty("image_url").GetProperty("url").GetString());
        Assert.Equal("previous", sentMessages[2].GetProperty("tool_calls")[0].GetProperty("id").GetString());
        Assert.Equal("previous", sentMessages[3].GetProperty("tool_call_id").GetString());
    }

    [Theory]
    [InlineData("""{"choices":[{"index":0,"delta":{},"finish_reason":"length"}]}""")]
    [InlineData("[DONE]")]
    [InlineData("""{"error":{"message":"synthetic-token"}}""")]
    public async Task IncompleteOrRejectedStreamCannotAppearSuccessful(string terminal)
    {
        await using var server = await LoopbackModelServer.StartAsync(async context =>
        {
            context.Response.ContentType = "text/event-stream";
            await LoopbackModelServer.Frame(context, """{"choices":[{"index":0,"delta":{"content":"partial"}}]}""");
            await LoopbackModelServer.Frame(context, terminal);
        });
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false });
        var model = new OpenAiAdapter(http).CreateModel(new(new Uri(server.At("/v1")), null, "synthetic-token"), new("model", new()));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await using var stream = model.StreamAsync(new("model", null, [new(ChatRole.User, "开始")], []), timeout.Token).GetAsyncEnumerator();

        Assert.True(await stream.MoveNextAsync());
        Assert.Equal(new TextDelta("partial"), stream.Current);
        var error = await Assert.ThrowsAsync<ChatModelException>(async () => await stream.MoveNextAsync());
        Assert.DoesNotContain("synthetic-token", error.ToString());
    }

    [Fact]
    public async Task UnsupportedAttachmentsNeverReachTheEndpoint()
    {
        await using var server = await LoopbackModelServer.StartAsync();
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false });
        var model = new OpenAiAdapter(http).CreateModel(new(new Uri(server.At("/v1")), null, "synthetic-token"), new("model", new()));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await using var stream = model.StreamAsync(new("model", null, [new(ChatRole.User, "文本", [new("fixture.png", "image/png", [1, 2, 3])])], []), timeout.Token).GetAsyncEnumerator();

        await Assert.ThrowsAsync<ChatModelException>(async () => await stream.MoveNextAsync());
        Assert.Empty(server.Requests);
    }
}
