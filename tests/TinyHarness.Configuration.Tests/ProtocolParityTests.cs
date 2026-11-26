using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using TinyHarness.Configuration;
using TinyHarness.Core;
using TinyHarness.OpenAI;
using Xunit;

namespace TinyHarness.Configuration.Tests;

public sealed class ProtocolParityTests
{
    private const string Key = "synthetic-model-token";
    private static readonly ToolDefinition Tool = new("plan", "生成计划", """{"type":"object"}""");

    [Fact]
    public async Task ResponsesAssociatesFragmentsAndFinalSnapshotsWithoutDuplicatingTextOrTools()
    {
        string[] frames =
        [
            """{"type":"response.output_item.added","output_index":0,"item":{"type":"message","role":"assistant","id":"msg_1","phase":"commentary","content":[]}}""",
            """{"type":"response.output_text.delta","item_id":"msg_1","content_index":0,"delta":"开始 synthetic-"}""",
            """{"type":"response.output_text.delta","item_id":"msg_1","content_index":0,"delta":"model-token。"}""",
            """{"type":"response.output_text.done","item_id":"msg_1","content_index":0,"text":"开始 synthetic-model-token。"}""",
            """{"type":"response.output_item.added","output_index":1,"item":{"type":"function_call","id":"fc_1","call_id":"call_1","name":"plan","arguments":""}}""",
            """{"type":"response.function_call_arguments.delta","item_id":"fc_1","delta":"{\"day\":"}""",
            """{"type":"response.function_call_arguments.done","item_id":"fc_1","arguments":"{\"day\":1}"}""",
            """{"type":"response.completed","response":{"status":"completed","output":[{"type":"message","role":"assistant","id":"msg_1","phase":"commentary","content":[{"type":"output_text","text":"开始 synthetic-model-token。"}]},{"type":"function_call","id":"fc_1","call_id":"call_1","name":"plan","arguments":"{\"day\":1}","status":"completed"}]}}"""
        ];
        await using var server = await LoopbackModelServer.StartAsync(context => Frames(context, frames));
        var model = new OpenAiResponsesAdapter().CreateModel(Connection(server.At("/gateway/v2/messages")),
            new("model", new(true, true, ["low"])));
        var events = await Collect(model, Request("low"));

        Assert.Equal("开始 [密钥已隐藏]。", string.Concat(events.OfType<TextDelta>().Select(item => item.Text)));
        Assert.Equal(new ToolCall("call_1", "plan", "{\"day\":1}"), Assert.Single(events.OfType<ToolRequested>()).Call);
        var received = Assert.Single(server.Requests);
        Assert.Equal("/gateway/v2/responses", received.Path);
        Assert.Equal("Bearer " + Key, received.Authorization);
        using var json = JsonDocument.Parse(received.Body);
        var root = json.RootElement;
        Assert.Equal("中文", root.GetProperty("instructions").GetString());
        Assert.False(root.GetProperty("store").GetBoolean());
        Assert.Equal("low", root.GetProperty("reasoning").GetProperty("effort").GetString());
        Assert.Equal("auto", root.GetProperty("reasoning").GetProperty("summary").GetString());
        Assert.Equal("function", root.GetProperty("tools")[0].GetProperty("type").GetString());
        Assert.Equal("data:image/png;base64,AQID", root.GetProperty("input")[0].GetProperty("content")[1].GetProperty("image_url").GetString());
        Assert.Equal("function_call", root.GetProperty("input")[1].GetProperty("type").GetString());
        Assert.Equal("function_call_output", root.GetProperty("input")[2].GetProperty("type").GetString());
    }

    [Fact]
    public async Task AnthropicAssemblesStreamingToolsAndUsesNativeHeadersAndBudget()
    {
        string[] frames =
        [
            """{"type":"message_start","message":{"type":"message","role":"assistant","content":[]}}""",
            """{"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":""}}""",
            """{"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"计划"}}""",
            """{"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"fixture-signature-not-public"}}""",
            """{"type":"content_block_stop","index":0}""",
            """{"type":"content_block_start","index":1,"content_block":{"type":"text","text":"准备"}}""",
            """{"type":"content_block_delta","index":1,"delta":{"type":"text_delta","text":"完成"}}""",
            """{"type":"content_block_stop","index":1}""",
            """{"type":"content_block_start","index":2,"content_block":{"type":"tool_use","id":"call_1","name":"plan","input":{}}}""",
            """{"type":"content_block_delta","index":2,"delta":{"type":"input_json_delta","partial_json":"{\"day\":"}}""",
            """{"type":"content_block_delta","index":2,"delta":{"type":"input_json_delta","partial_json":"1}"}}""",
            """{"type":"content_block_stop","index":2}""",
            """{"type":"message_delta","delta":{"stop_reason":"tool_use"}}""",
            """{"type":"message_stop"}"""
        ];
        string? apiKey = null, version = null, userAgent = null;
        await using var server = await LoopbackModelServer.StartAsync(context =>
        {
            apiKey = context.Request.Headers["x-api-key"];
            version = context.Request.Headers["anthropic-version"];
            userAgent = context.Request.Headers.UserAgent;
            return Frames(context, frames);
        });
        var connection = Connection(server.At("/gateway/v1"), new() { CliIdentity = "claude-code" });
        var model = new AnthropicMessagesAdapter().CreateModel(connection, new("model", new(true, true, ["medium"])) { ThinkingMode = "budget" });
        var events = await Collect(model, Request("medium"));

        Assert.Equal(new ThinkingDelta("计划"), Assert.Single(events.OfType<ThinkingDelta>()));
        Assert.Equal("准备完成", string.Concat(events.OfType<TextDelta>().Select(item => item.Text)));
        Assert.Equal(new ToolCall("call_1", "plan", "{\"day\":1}"), Assert.Single(events.OfType<ToolRequested>()).Call);
        var received = Assert.Single(server.Requests);
        Assert.Equal("/gateway/v1/messages", received.Path);
        Assert.Empty(received.Authorization);
        Assert.Equal(Key, apiKey);
        Assert.Equal("2023-06-01", version);
        Assert.StartsWith("claude-cli/", userAgent);
        using var json = JsonDocument.Parse(received.Body);
        var root = json.RootElement;
        Assert.Equal("中文", root.GetProperty("system").GetString());
        Assert.Equal(8192, root.GetProperty("thinking").GetProperty("budget_tokens").GetInt32());
        Assert.Equal("object", root.GetProperty("tools")[0].GetProperty("input_schema").GetProperty("type").GetString());
        Assert.Equal("AQID", root.GetProperty("messages")[0].GetProperty("content")[1].GetProperty("source").GetProperty("data").GetString());
        Assert.Equal("tool_use", root.GetProperty("messages")[1].GetProperty("content")[0].GetProperty("type").GetString());
        Assert.Equal("previous", root.GetProperty("messages")[2].GetProperty("content")[0].GetProperty("tool_use_id").GetString());
    }

    [Theory]
    [InlineData("openai-responses", """{"type":"response.output_text.delta","delta":"部分"}""", """{"type":"response.incomplete","response":{"status":"incomplete"}}""")]
    [InlineData("anthropic-messages", """{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"部分"}}""", "[DONE]")]
    public async Task IncompleteStreamsNeverYieldAToolOrPretendToFinish(string protocol, string first, string terminal)
    {
        await using var server = await LoopbackModelServer.StartAsync(context => Frames(context, [first, terminal]));
        IProviderAdapter adapter = protocol == AnthropicMessagesAdapter.ProtocolId ? new AnthropicMessagesAdapter() : new OpenAiResponsesAdapter();
        var model = adapter.CreateModel(Connection(server.At("/v1")), new("model", new()));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await using var stream = model.StreamAsync(new("model", null, [new(ChatRole.User, "开始")], []), timeout.Token).GetAsyncEnumerator();
        Assert.True(await stream.MoveNextAsync());
        Assert.Equal(new TextDelta("部分"), stream.Current);
        await Assert.ThrowsAsync<ChatModelException>(async () => await stream.MoveNextAsync());
    }

    [Fact]
    public async Task DirectAndCustomRoutesUseTheConfiguredEndpointAndNeverFollowRedirects()
    {
        await using var destination = await LoopbackModelServer.StartAsync();
        string? requestedHost = null;
        await using var proxy = await LoopbackModelServer.StartAsync(async context =>
        {
            requestedHost = context.Request.Host.Value;
            context.Response.Redirect(destination.At("/stolen/v1"));
            await Task.CompletedTask;
        });
        var proxyUri = new Uri(proxy.At("/"));
        var custom = new ProviderOptions { Proxy = new("custom", proxyUri.Host, proxyUri.Port, "fixture") };
        var adapter = new OpenAiAdapter();
        var request = new ModelRequest("model", null, [new(ChatRole.User, "开始")], []);
        var profile = new ModelProfile("model", new());

        Assert.Equal("OK", Assert.IsType<TextDelta>(Assert.Single(await Collect(adapter.CreateModel(Connection(destination.At("/v1")), profile), request))).Text);
        var error = await Assert.ThrowsAsync<ChatModelException>(() => Collect(adapter.CreateModel(Connection(destination.At("/v1"), custom, "fixture-proxy-secret"), profile), request));
        Assert.Contains("302", error.Message);
        Assert.Equal(new Uri(destination.At("/")).Authority, requestedHost);
        Assert.Single(destination.Requests);
        Assert.Single(proxy.Requests);
        using var systemHandler = ProviderConnection.CreateHttpHandler(new ProviderProxy("system"));
        using var directHandler = ProviderConnection.CreateHttpHandler(new ProviderProxy("direct"));
        using var customHandler = ProviderConnection.CreateHttpHandler(custom.Proxy, "fixture-proxy-secret");
        Assert.True(systemHandler.UseProxy && systemHandler.Proxy is null);
        Assert.False(directHandler.UseProxy);
        var configured = Assert.IsType<WebProxy>(customHandler.Proxy);
        Assert.Equal("fixture-proxy-secret", Assert.IsType<NetworkCredential>(configured.Credentials).Password);
    }

    [Fact]
    public async Task ReconnectRetriesOnlyConfiguredTemporaryHttpRejection()
    {
        var requests = 0;
        await using var server = await LoopbackModelServer.StartAsync(async context =>
        {
            if (Interlocked.Increment(ref requests) == 1 || context.Request.Path.StartsWithSegments("/permanent"))
            {
                context.Response.StatusCode = 503;
                await context.Response.WriteAsJsonAsync(new { error = new { code = context.Request.Path.StartsWithSegments("/permanent") ? "invalid_api_key" : "overloaded", message = Key } });
            }
            else await context.Response.WriteAsJsonAsync(new { choices = new[] { new { finish_reason = "stop", message = new { content = "OK" } } } });
        });
        var adapter = new OpenAiAdapter();
        var profile = new ModelProfile("model", new());
        var request = new ModelRequest("model", null, [new(ChatRole.User, "开始")], []);
        Assert.Equal(new TextDelta("OK"), Assert.Single(await Collect(adapter.CreateModel(Connection(server.At("/v1")), profile), request)));
        Assert.Equal(2, requests);
        var error = await Assert.ThrowsAsync<ChatModelException>(() => Collect(adapter.CreateModel(Connection(server.At("/permanent/v1")), profile), request));
        Assert.DoesNotContain(Key, error.Message);
        Assert.Equal(3, requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeThinkingProofOnlyReplaysInsideTheIssuingToolTurn(bool anthropic)
    {
        var received = 0;
        await using var server = await LoopbackModelServer.StartAsync(async context =>
        {
            var first = Interlocked.Increment(ref received) == 1;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync((anthropic, first) switch
            {
                (true, true) => """{"type":"message","role":"assistant","stop_reason":"tool_use","content":[{"type":"thinking","thinking":"分析","signature":"fixture-proof-secret"},{"type":"text","text":"检查"},{"type":"tool_use","id":"call_1","name":"plan","input":{"day":1}}]}""",
                (true, false) => """{"type":"message","role":"assistant","stop_reason":"end_turn","content":[{"type":"text","text":"已完成"}]}""",
                (false, true) => """{"status":"completed","output":[{"type":"reasoning","id":"rs_1","summary":[{"type":"summary_text","text":"分析"}],"encrypted_content":"fixture-proof-secret"},{"type":"message","role":"assistant","id":"msg_1","phase":"commentary","content":[{"type":"output_text","text":"检查"}]},{"type":"function_call","id":"fc_1","call_id":"call_1","name":"plan","arguments":"{\"day\":1}"}]}""",
                _ => """{"status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"已完成"}]}]}"""
            });
        });
        IProviderAdapter adapter = anthropic ? new AnthropicMessagesAdapter() : new OpenAiResponsesAdapter();
        var model = adapter.CreateModel(Connection(server.At("/v1")), new("model", new(Tools: true, ThinkingLevels: ["low", "high"])));
        var original = new ModelRequest("model", "low", [new(ChatRole.User, "开始")], [Tool], ConversationId: Guid.NewGuid(), TurnId: Guid.NewGuid());
        var first = await Collect(model, original);
        Assert.Equal("分析", Assert.Single(first.OfType<ThinkingDelta>()).Text);
        Assert.DoesNotContain("fixture-proof-secret", string.Join(" ", first));
        var call = Assert.Single(first.OfType<ToolRequested>()).Call;
        var next = original with { Messages = [.. original.Messages, new(ChatRole.Assistant, "检查", ToolCalls: [call]), new(ChatRole.Tool, "工具数据", ToolCallId: call.Id)] };
        await Assert.ThrowsAsync<ChatModelException>(() => Collect(model, next with { Thinking = "high" }));
        await Assert.ThrowsAsync<ChatModelException>(() => Collect(model, next with { Instructions = "替换指令" }));
        await Assert.ThrowsAsync<ChatModelException>(() => Collect(model, next with
        {
            Messages = [new(ChatRole.User, "替换前缀"), .. next.Messages.Skip(1)]
        }));
        Assert.Single(server.Requests);

        Assert.Equal(new TextDelta("已完成"), Assert.Single(await Collect(model, next)));
        Assert.Equal(new TextDelta("已完成"), Assert.Single(await Collect(model, next with { TurnId = Guid.NewGuid() })));
        Assert.Equal(3, server.Requests.Count);
        Assert.Contains("fixture-proof-secret", server.Requests[1].Body);
        Assert.DoesNotContain("fixture-proof-secret", server.Requests[2].Body);
        using var body = JsonDocument.Parse(server.Requests[1].Body);
        var root = body.RootElement;
        if (anthropic)
        {
            var content = root.GetProperty("messages")[1].GetProperty("content");
            Assert.Equal("thinking", content[0].GetProperty("type").GetString());
            Assert.Equal("call_1", content[2].GetProperty("id").GetString());
        }
        else
        {
            var input = root.GetProperty("input");
            Assert.Equal("reasoning", input[1].GetProperty("type").GetString());
            Assert.Equal("commentary", input[2].GetProperty("phase").GetString());
            Assert.Equal("call_1", input[3].GetProperty("call_id").GetString());
        }
    }

    [Theory]
    [InlineData("openai-chat-completions")]
    [InlineData("openai-responses")]
    [InlineData("anthropic-messages")]
    public async Task ConnectionProbesUseExactProtocolAndScopedAuth(string protocol)
    {
        await using var server = await LoopbackModelServer.StartAsync(async context =>
        {
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(protocol switch
            {
                "openai-chat-completions" => """{"choices":[{"finish_reason":"stop","message":{"role":"assistant","content":"OK"}}]}""",
                "openai-responses" => """{"status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"OK"}]}]}""",
                _ => """{"type":"message","role":"assistant","stop_reason":"end_turn","content":[{"type":"text","text":"OK"}]}"""
            });
        });
        IProviderAdapter adapter = protocol switch
        {
            "openai-chat-completions" => new OpenAiAdapter(), "openai-responses" => new OpenAiResponsesAdapter(), _ => new AnthropicMessagesAdapter()
        };
        var connection = Connection(server.At("/isolated/v2beta/messages"));
        Assert.Equal(new[] { "alternative", "model" }, await adapter.ListModelsAsync(connection, default));
        await adapter.TestAsync(connection, new("model", new()), default);
        var operation = protocol switch { "openai-chat-completions" => "chat/completions", "openai-responses" => "responses", _ => "messages" };
        Assert.Collection(server.Requests,
            item => Assert.Equal("/isolated/v2beta/models", item.Path),
            item => Assert.Equal("/isolated/v2beta/" + operation, item.Path));
        Assert.All(server.Requests, item =>
        {
            if (protocol == "anthropic-messages")
            {
                Assert.Equal(Key, item.ApiKey);
                Assert.Empty(item.Authorization);
                Assert.Equal("2023-06-01", item.AnthropicVersion);
            }
            else
            {
                Assert.Equal("Bearer " + Key, item.Authorization);
                Assert.Empty(item.ApiKey);
            }
        });
    }

    [Fact]
    public async Task ProxyPasswordAndApiKeyRemainRedactedAcrossNativeTextAndEscapedToolArguments()
    {
        const string proxyPassword = "fixture-proxy-secret";
        var escaped = string.Concat(proxyPassword.Select(ch => $"\\u{(int)ch:x4}"));
        string[] frames =
        [
            """{"type":"response.output_text.delta","delta":"回显 fixture-proxy-"}""",
            """{"type":"response.output_text.delta","delta":"secret 和 synthetic-model-"}""",
            """{"type":"response.output_text.done","text":"回显 fixture-proxy-secret 和 synthetic-model-token"}""",
            JsonSerializer.Serialize(new { type = "response.completed", response = new { status = "completed", output = new object[]
            {
                new { type = "message", role = "assistant", content = new[] { new { type = "output_text", text = "回显 fixture-proxy-secret 和 synthetic-model-token" } } },
                new { type = "function_call", id = "fc_1", call_id = "call_1", name = "plan", arguments = "{\"secret\":\"" + escaped + "\"}" }
            } } })
        ];
        await using var server = await LoopbackModelServer.StartAsync(context => Frames(context, frames));
        var model = new OpenAiResponsesAdapter().CreateModel(Connection(server.At("/v1"), proxyPassword: proxyPassword), new("model", new(Tools: true)));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var live = new List<ModelEvent>();
        var error = await Assert.ThrowsAsync<ChatModelException>(async () =>
        {
            await foreach (var item in model.StreamAsync(new("model", null, [new(ChatRole.User, "开始")], [Tool]), timeout.Token)) live.Add(item);
        });
        Assert.DoesNotContain(proxyPassword, error.Message);
        Assert.Equal("回显 [密钥已隐藏] 和 [密钥已隐藏]", string.Concat(live.OfType<TextDelta>().Select(item => item.Text)));
        Assert.Empty(live.OfType<ToolRequested>());
    }

    [Theory]
    [InlineData("openai-chat-completions", """{"choices":[{"message":{"role":"assistant","content":"OK"}}]}""")]
    [InlineData("openai-responses", """{"output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"OK"}]}]}""")]
    [InlineData("anthropic-messages", """{"type":"message","role":"assistant","content":[{"type":"text","text":"OK"}]}""")]
    public async Task LegacyPlainJsonIsChatCompatibilityAndNotProofOfSuccessfulConnection(string protocol, string body)
    {
        await using var server = await LoopbackModelServer.StartAsync(async context =>
        {
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(body);
        });
        IProviderAdapter adapter = protocol switch
        {
            "openai-chat-completions" => new OpenAiAdapter(), "openai-responses" => new OpenAiResponsesAdapter(), _ => new AnthropicMessagesAdapter()
        };
        var connection = Connection(server.At("/v1"));
        var profile = new ModelProfile("model", new());
        Assert.Equal(new TextDelta("OK"), Assert.Single(await Collect(adapter.CreateModel(connection, profile),
            new("model", null, [new(ChatRole.User, "开始")], []))));
        var error = await Assert.ThrowsAsync<ProviderRequestException>(() => adapter.TestAsync(connection, profile, default));
        Assert.Equal(ProviderRequestFailure.Incomplete, error.Failure);
    }

    [Fact]
    public async Task RedactionMarkerCannotFormTheOtherCredentialAcrossItsBoundary()
    {
        await using var server = await LoopbackModelServer.StartAsync(context =>
        {
            context.Response.ContentType = "application/json";
            return context.Response.WriteAsync("""{"choices":[{"finish_reason":"stop","message":{"content":"开始 Qfixture-proxy-secret 结束"}}]}""");
        });
        const string key = "Q[";
        var connection = new ProviderConnection(new Uri(server.At("/v1")), null, key, new() { Proxy = new("direct") }, "fixture-proxy-secret");
        var model = new OpenAiAdapter().CreateModel(connection, new("model", new()));
        var publicText = string.Concat((await Collect(model, new("model", null, [new(ChatRole.User, "开始")], []))).OfType<TextDelta>().Select(item => item.Text));
        Assert.DoesNotContain(key, publicText);
        Assert.DoesNotContain("fixture-proxy-secret", publicText);
        Assert.Contains("密钥已隐藏", publicText);
    }

    private static ProviderConnection Connection(string endpoint, ProviderOptions? options = null, string? proxyPassword = null) =>
        new(new Uri(endpoint), null, Key, options ?? new() { Proxy = new("direct") }, proxyPassword);

    private static ModelRequest Request(string thinking) => new("model", thinking,
        [new(ChatRole.User, "查看图像", [new("fixture.png", "image/png", [1, 2, 3])]), new(ChatRole.Assistant, "", ToolCalls: [new("previous", "plan", "{}")]),
            new(ChatRole.Tool, "已执行", ToolCallId: "previous")], [Tool], "中文");

    private static async Task<List<ModelEvent>> Collect(IChatModel model, ModelRequest request)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var events = new List<ModelEvent>();
        await foreach (var item in model.StreamAsync(request, timeout.Token)) events.Add(item);
        return events;
    }

    private static async Task Frames(HttpContext context, string[] frames)
    {
        context.Response.ContentType = "text/event-stream";
        foreach (var frame in frames) await LoopbackModelServer.Frame(context, frame);
    }
}
