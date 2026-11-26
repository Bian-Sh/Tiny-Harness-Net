using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;
using static TinyHarness.WeChat.Tests.LoopbackWechatServer;

namespace TinyHarness.WeChat.Tests;

public sealed class WechatProtocolTests
{
    private const string Token = "synthetic-wechat-token-1042";
    private const string Peer = "synthetic-peer";
    private const string Context = "synthetic-context";
    private const string Ticket = "synthetic-ticket";

    [Fact]
    public async Task 扫码绑定后只收发当前授权对端并启停输入状态()
    {
        var qrPolls = 0;
        var cursors = new ConcurrentQueue<string>();
        var typing = new ConcurrentQueue<int>();
        var sent = new ConcurrentQueue<JsonObject>();
        var deliveries = new List<WechatMessage>();
        await using var server = new LoopbackWechatServer(async context =>
        {
            switch (context.Request.Url!.AbsolutePath)
            {
                case "/ilink/bot/get_bot_qrcode":
                    Assert.Equal("3", context.Request.QueryString["bot_type"]);
                    Assert.Null(context.Request.Headers["Authorization"]);
                    await JsonAsync(context, """{"qrcode":"test&code=?","qrcode_img_content":"https://example.test/qr"}""");
                    return;
                case "/ilink/bot/get_qrcode_status":
                    Assert.Equal("test&code=?", context.Request.QueryString["qrcode"]);
                    Assert.Equal("1", context.Request.Headers["iLink-App-ClientVersion"]);
                    await JsonAsync(context, Interlocked.Increment(ref qrPolls) == 1 ? """{"status":"scaned"}""" :
                        """{"status":"confirmed","bot_token":"synthetic-wechat-token-1042","ilink_user_id":"synthetic-peer","ilink_bot_id":"synthetic-bot"}""");
                    return;
            }
            CheckAuthentication(context);
            var body = await BodyAsync(context);
            Assert.Equal("1.0.0", body["base_info"]!["channel_version"]!.GetValue<string>());
            switch (context.Request.Url.AbsolutePath)
            {
                case "/ilink/bot/getupdates":
                    cursors.Enqueue(body["get_updates_buf"]!.GetValue<string>());
                    var group = Message("18446744073709551615", Peer, "群聊消息");
                    group["group_id"] = "synthetic-group";
                    var wrongRecipient = Message("18446744073709551615", Peer, "另一个机器人");
                    wrongRecipient["to_user_id"] = "different-bot";
                    await JsonAsync(context, Batch("cursor-1", Message("18446744073709551615", "outsider", "不能执行"),
                        group, wrongRecipient, Message("18446744073709551615", Peer, "活动计划"), Message("18446744073709551615", Peer, "重复投递")));
                    break;
                case "/ilink/bot/getconfig":
                    Assert.Equal(Peer, body["ilink_user_id"]!.GetValue<string>());
                    Assert.Equal(Context, body["context_token"]!.GetValue<string>());
                    await JsonAsync(context, $$"""{"ret":0,"typing_ticket":"{{Ticket}}"}""");
                    break;
                case "/ilink/bot/sendtyping":
                    Assert.Equal(Peer, body["ilink_user_id"]!.GetValue<string>());
                    Assert.Equal(Ticket, body["typing_ticket"]!.GetValue<string>());
                    typing.Enqueue(body["status"]!.GetValue<int>());
                    await JsonAsync(context, "");
                    break;
                case "/ilink/bot/sendmessage":
                    sent.Enqueue(CheckOutgoing(body));
                    await JsonAsync(context, """{"message_id":22}""");
                    break;
                default: throw new InvalidOperationException("测试收到了未声明的协议路径。");
            }
        });
        using var http = LocalHttp();
        var store = new MemoryWechatStateStore();
        var bot = new WechatBot(server.CreateClient(http), store, async (message, reply, ct) =>
        {
            deliveries.Add(message);
            Assert.Equal(WechatDeliveryState.Sent, await reply.SendTextAsync("收到活动计划", ct));
        });
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await bot.InitializeAsync(budget.Token);
        Assert.Equal(WechatConnection.Unbound, bot.Status.Connection);
        await bot.PollOnceAsync(budget.Token);
        Assert.Empty(cursors);
        var qr = await bot.FetchQrCodeAsync(budget.Token);
        Assert.Equal("https://example.test/qr", qr.ImageContent);
        Assert.Equal(WechatBindStatus.Scanned, (await bot.PollQrStatusAsync(qr.Code, budget.Token)).Status);
        var binding = (await bot.PollQrStatusAsync(qr.Code, budget.Token)).Binding;
        Assert.NotNull(binding);
        Assert.Equal(WechatConnection.Ready, bot.Status.Connection);
        await bot.PollOnceAsync(budget.Token);

        var delivery = Assert.Single(deliveries);
        Assert.Equal(binding.Id, delivery.BindingId);
        Assert.Equal("18446744073709551615", delivery.MessageId);
        Assert.Equal("活动计划", delivery.Text);
        Assert.Equal("收到活动计划", Assert.Single(sent)["item_list"]![0]!["text_item"]!["text"]!.GetValue<string>());
        Assert.Equal([1, 2], typing.ToArray());
        Assert.Equal("", Assert.Single(cursors));
        Assert.Equal("cursor-1", (await store.LoadAsync(budget.Token)).Cursor);
    }

    [Fact]
    public async Task 转发原件并拒绝不可信声明和错误文件类型()
    {
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jDXsAAAAASUVORK5CYII=");
        var file = Encoding.UTF8.GetBytes("合成文件\n");
        var key = Convert.FromHexString("0102030405060708090A0B0C0D0E0F10");
        var uploaded = new ConcurrentDictionary<string, JsonObject>();
        var received = new ConcurrentQueue<JsonObject>();
        var downloaded = new ConcurrentQueue<string>();
        JsonObject Media(string query) => new() { ["encrypt_query_param"] = query, ["aes_key"] = Convert.ToBase64String(key), ["encrypt_type"] = 1 };
        JsonObject Image(JsonObject media) => new() { ["type"] = 2, ["image_item"] = new JsonObject { ["media"] = media } };
        JsonObject File(string name, JsonObject media, int? length = null) => new()
        {
            ["type"] = 4,
            ["file_item"] = new JsonObject { ["file_name"] = name, ["media"] = media, ["len"] = (length ?? file.Length).ToString() }
        };
        var external = Media("external");
        external["full_url"] = "https://example.invalid/c2c/download?t=1";
        var input = Message("33", Peer, "转发两份原件");
        var items = input["item_list"]!.AsArray();
        items.Add(Image(Media("picture")));
        items.Add(File("活动计划.txt", Media("text")));
        items.Add(File("../escape.txt", Media("unsafe-name")));
        items.Add(Image(external));
        items.Add(File("伪装.png", Media("false-png")));
        items.Add(File("长度不符.txt", Media("bad-length"), 2));
        await using var server = new LoopbackWechatServer(async context =>
        {
            var path = context.Request.Url!.AbsolutePath;
            if (path == "/c2c/download")
            {
                Assert.Null(context.Request.Headers["Authorization"]);
                var query = context.Request.QueryString["encrypted_query_param"]!;
                downloaded.Enqueue(query);
                var bytes = query switch
                {
                    "picture" => png,
                    "text" or "false-png" or "bad-length" => file,
                    _ => throw new InvalidOperationException("错误声明不应触发下载。")
                };
                using var aes = Aes.Create(); aes.Key = key;
                await BytesAsync(context, aes.EncryptEcb(bytes, PaddingMode.PKCS7));
                return;
            }
            if (path == "/c2c/upload")
            {
                Assert.Null(context.Request.Headers["Authorization"]);
                var declaration = uploaded[context.Request.QueryString["filekey"]!];
                using var buffer = new MemoryStream();
                await context.Request.InputStream.CopyToAsync(buffer);
                Assert.Equal(declaration["filesize"]!.GetValue<int>(), buffer.Length);
                using var aes = Aes.Create(); aes.Key = Convert.FromHexString(declaration["aeskey"]!.GetValue<string>());
                var bytes = aes.DecryptEcb(buffer.ToArray(), PaddingMode.PKCS7);
                Assert.Equal(declaration["rawsize"]!.GetValue<int>(), bytes.Length);
                Assert.Equal(declaration["rawfilemd5"]!.GetValue<string>(), Convert.ToHexStringLower(MD5.HashData(bytes)));
                Assert.Equal(declaration["media_type"]!.GetValue<int>() == 1 ? png : file, bytes);
                context.Response.Headers["x-encrypted-param"] = "synthetic-download";
                await BytesAsync(context, []);
                return;
            }
            CheckAuthentication(context);
            var body = await BodyAsync(context);
            switch (path)
            {
                case "/ilink/bot/getupdates": await JsonAsync(context, Batch("media-cursor", input)); break;
                case "/ilink/bot/getconfig": await JsonAsync(context, """{"ret":403}"""); break;
                case "/ilink/bot/getuploadurl":
                    uploaded[body["filekey"]!.GetValue<string>()] = body;
                    if (body["media_type"]!.GetValue<int>() == 1) await JsonAsync(context, """{"upload_param":"synthetic-upload"}""");
                    else
                    {
                        var origin = context.Request.Url!.GetLeftPart(UriPartial.Authority);
                        var full = origin + "/c2c/upload?filekey=" + body["filekey"]!.GetValue<string>();
                        await JsonAsync(context, new JsonObject { ["upload_full_url"] = full }.ToJsonString());
                    }
                    break;
                case "/ilink/bot/sendmessage":
                    received.Enqueue(CheckOutgoing(body)["item_list"]!.AsArray()[0]!.AsObject());
                    await JsonAsync(context, "{}");
                    break;
                default: throw new InvalidOperationException("测试收到了未声明的协议路径。");
            }
        });
        using var http = LocalHttp();
        var bot = new WechatBot(server.CreateClient(http), new MemoryWechatStateStore(BoundState(server.BaseUri)), async (message, reply, ct) =>
        {
            Assert.Equal("转发两份原件", message.Text);
            Assert.Equal(6, message.Attachments.Count);
            Assert.Equal("image/png", message.Attachments[0].MediaType);
            Assert.Equal("活动计划.txt", message.Attachments[1].FileName);
            Assert.Equal(png, message.Attachments[0].Content);
            Assert.Equal(file, message.Attachments[1].Content);
            Assert.All(message.Attachments.Skip(2), attachment => { Assert.Null(attachment.Content); Assert.NotNull(attachment.Error); });
            foreach (var attachment in message.Attachments.Take(2))
                Assert.Equal(WechatDeliveryState.Sent, await reply.SendMediaAsync(attachment.Kind, attachment.FileName, attachment.MediaType, attachment.Content!, ct));
            Assert.Equal(WechatDeliveryState.Failed, await reply.SendMediaAsync(WechatMediaKind.File, "../test.txt", "text/plain", file, ct));
        });
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await bot.PollOnceAsync(budget.Token);

        Assert.Equal(["picture", "text", "false-png", "bad-length"], downloaded.ToArray());
        Assert.Equal([1, 3], uploaded.Values.Select(value => value["media_type"]!.GetValue<int>()).Order());
        var entries = received.ToArray();
        Assert.Equal([2, 4], entries.Select(item => item["type"]!.GetValue<int>()));
        Assert.Equal("synthetic-download", entries[0]["image_item"]!["media"]!["encrypt_query_param"]!.GetValue<string>());
        Assert.Equal("活动计划.txt", entries[1]["file_item"]!["file_name"]!.GetValue<string>());
        Assert.Equal(file.Length.ToString(), entries[1]["file_item"]!["len"]!.GetValue<string>());
    }

    [Fact]
    public async Task 重启使用受保护游标并忽略旧消息和未知投递()
    {
        var cursors = new ConcurrentQueue<string>();
        var sent = 0;
        await using var server = new LoopbackWechatServer(async context =>
        {
            CheckAuthentication(context);
            var body = await BodyAsync(context);
            switch (context.Request.Url!.AbsolutePath)
            {
                case "/ilink/bot/getupdates":
                    var cursor = body["get_updates_buf"]!.GetValue<string>();
                    cursors.Enqueue(cursor);
                    await JsonAsync(context, cursor.Length == 0 ? Batch("first-cursor", Message("501", Peer, "旧消息")) :
                        Batch("next-cursor", Message("501", Peer, "迟到消息"), Message("502", Peer, "/new")));
                    break;
                case "/ilink/bot/getconfig": await JsonAsync(context, """{"ret":0}"""); break;
                case "/ilink/bot/sendmessage":
                    CheckOutgoing(body);
                    Interlocked.Increment(ref sent);
                    await JsonAsync(context, """{"ret":"ambiguous"}""");
                    break;
                default: throw new InvalidOperationException("测试收到了未声明的协议路径。");
            }
        });
        using var http = LocalHttp();
        var directory = Directory.CreateTempSubdirectory("tiny-wechat-test-");
        var path = Path.Combine(directory.FullName, "isolated.bin");
        try
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var store = new WechatFileStateStore(path, TestProtect, TestUnprotect);
            await store.SaveAsync(BoundState(server.BaseUri), budget.Token);
            var executed = new List<string>();
            var bot = new WechatBot(server.CreateClient(http), store, async (message, reply, ct) =>
            {
                executed.Add(message.Text);
                Assert.Equal(WechatDeliveryState.Unknown, await reply.SendTextAsync("请勿重发", ct));
            });
            await bot.PollOnceAsync(budget.Token);
            Assert.Equal(WechatDeliveryState.Unknown, bot.Status.LastDelivery);
            var bytes = await File.ReadAllBytesAsync(path, budget.Token);
            var protectedState = Encoding.UTF8.GetString(bytes);
            Assert.DoesNotContain(Token, protectedState);
            Assert.DoesNotContain("first-cursor", protectedState);
            Assert.Contains("501", (await store.LoadAsync(budget.Token)).SeenMessageIds);

            var restoredStore = new WechatFileStateStore(path, TestProtect, TestUnprotect);
            var restarted = new WechatBot(server.CreateClient(http), restoredStore, (message, _, _) =>
            {
                executed.Add(message.Text);
                return Task.CompletedTask;
            });
            await restarted.PollOnceAsync(budget.Token);
            Assert.Equal(["旧消息", "/new"], executed);
            Assert.Equal(["", "first-cursor"], cursors.ToArray());
            Assert.Equal(1, sent);
            Assert.Equal("next-cursor", (await restoredStore.LoadAsync(budget.Token)).Cursor);
        }
        finally { File.Delete(path); directory.Delete(); }
    }

    [Fact]
    public void 格式化只替换受控图片并保留原始Markdown()
    {
        var formatted = WechatMessageFormatter.Format("**标题** ![一](wechat-media:first)\n![一](wechat-media:again) ![空](wechat-media:missing) `![例](wechat-media:first)`",
            new Dictionary<string, string> { ["wechat-media:first"] = "abcd", ["wechat-media:again"] = "abcd" },
            ordinal => $"图{ordinal}", "图片不可用");
        Assert.Equal("**标题** 图1\n图1 图片不可用 `![例](wechat-media:first)`", formatted.Text);
        Assert.Equal("abcd", Assert.Single(formatted.ImageResourceKeys));
    }

    [Fact]
    public async Task 换绑取消正在进行的轮询并阻止旧回复()
    {
        var secondPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldPollCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var polled = 0;
        var sent = 0;
        using var http = new HttpClient(new ScriptedHttpHandler(async (request, ct) =>
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/ilink/bot/getupdates":
                    if (Interlocked.Increment(ref polled) == 1) return ScriptedHttpHandler.Json(Batch("cold", Message("1", Peer, "旧上下文")));
                    secondPoll.TrySetResult();
                    try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
                    catch (OperationCanceledException) { oldPollCancelled.TrySetResult(); throw; }
                    throw new InvalidOperationException();
                case "/ilink/bot/getconfig": return ScriptedHttpHandler.Json("""{"ret":0}""");
                case "/ilink/bot/get_bot_qrcode": return ScriptedHttpHandler.Json("""{"qrcode":"new-qr","qrcode_img_content":"offline-new"}""");
                case "/ilink/bot/get_qrcode_status": return ScriptedHttpHandler.Json("""{"status":"confirmed","bot_token":"new-token","ilink_user_id":"other-peer"}""");
                case "/ilink/bot/sendmessage": Interlocked.Increment(ref sent); return ScriptedHttpHandler.Json("{}");
                default: throw new InvalidOperationException("测试收到了未声明的协议路径。");
            }
        }));
        var store = new MemoryWechatStateStore(BoundState(new Uri(WechatILinkClient.DefaultBaseUrl)));
        IWechatReply? lateReply = null;
        var bot = new WechatBot(new WechatILinkClient(http), store, (_, reply, _) =>
        {
            lateReply = reply;
            return Task.CompletedTask;
        });
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await bot.PollOnceAsync(budget.Token);
        Assert.NotNull(lateReply);
        var pending = bot.PollOnceAsync(budget.Token);
        await secondPoll.Task.WaitAsync(budget.Token);
        var qr = await bot.FetchQrCodeAsync(budget.Token);
        var status = await bot.PollQrStatusAsync(qr.Code, budget.Token);
        Assert.Equal(WechatBindStatus.Confirmed, status.Status);
        Assert.Equal("other-peer", bot.Status.PeerId);
        await oldPollCancelled.Task.WaitAsync(budget.Token);
        await pending;
        Assert.Equal(WechatDeliveryState.Cancelled, await lateReply.SendTextAsync("不能用旧绑定发送", budget.Token));
        Assert.Equal(0, sent);
        var state = await store.LoadAsync(budget.Token);
        Assert.Empty(state.Cursor);
        Assert.Empty(state.SeenMessageIds);
    }

    [Fact]
    public async Task 截断轮询不移动游标且重试时可继续收取()
    {
        var poll = 0;
        var messages = new List<string>();
        using var http = new HttpClient(new ScriptedHttpHandler(async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath == "/ilink/bot/getconfig") return ScriptedHttpHandler.Json("""{"ret":0}""");
            Assert.Equal("/ilink/bot/getupdates", request.RequestUri.AbsolutePath);
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct));
            Assert.Equal("old-cursor", body!["get_updates_buf"]!.GetValue<string>());
            return ScriptedHttpHandler.Json(Interlocked.Increment(ref poll) == 1 ? """{"get_updates_buf":"fake-next","msgs":[{""" :
                Batch("new-cursor", Message("81", Peer, "仍可恢复")));
        }));
        var store = new MemoryWechatStateStore(BoundState(new Uri(WechatILinkClient.DefaultBaseUrl)) with { Cursor = "old-cursor" });
        var bot = new WechatBot(new WechatILinkClient(http), store, (message, _, _) =>
        {
            messages.Add(message.Text);
            return Task.CompletedTask;
        });
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await bot.PollOnceAsync(budget.Token);
        Assert.Empty(messages);
        Assert.Equal(WechatConnection.Faulted, bot.Status.Connection);
        Assert.Equal("old-cursor", (await store.LoadAsync(budget.Token)).Cursor);
        await bot.PollOnceAsync(budget.Token);
        Assert.Equal("仍可恢复", Assert.Single(messages));
        Assert.Equal("new-cursor", (await store.LoadAsync(budget.Token)).Cursor);
    }

    [Fact]
    public async Task 轮询保持连接状态且停止后回复失效()
    {
        var requestCount = 0;
        var goingToPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var replyReady = new TaskCompletionSource<IWechatReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        var states = new ConcurrentQueue<WechatConnection>();
        using var http = new HttpClient(new ScriptedHttpHandler(async (request, ct) =>
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/ilink/bot/getupdates":
                    if (Interlocked.Increment(ref requestCount) == 1) return ScriptedHttpHandler.Json(Batch("cursor", Message("91", Peer, "旧回调")));
                    goingToPoll.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    throw new InvalidOperationException();
                case "/ilink/bot/getconfig": return ScriptedHttpHandler.Json("""{"ret":0}""");
                default: throw new InvalidOperationException("停止后不得发送旧回复。");
            }
        }));
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
        var bot = new WechatBot(new WechatILinkClient(http), new MemoryWechatStateStore(BoundState(new Uri(WechatILinkClient.DefaultBaseUrl))), (_, reply, _) =>
        {
            replyReady.TrySetResult(reply);
            return Task.CompletedTask;
        });
        bot.StatusChanged += status => states.Enqueue(status.Connection);
        var running = bot.RunAsync(stopping.Token);
        try
        {
            var reply = await replyReady.Task.WaitAsync(budget.Token);
            await goingToPoll.Task.WaitAsync(budget.Token);
            Assert.Equal([WechatConnection.Ready, WechatConnection.Polling], states.ToArray());
            stopping.Cancel();
            await running.WaitAsync(budget.Token);
            Assert.Equal(WechatConnection.Ready, bot.Status.Connection);
            Assert.Equal(WechatDeliveryState.Cancelled, await reply.SendTextAsync("不应发出", budget.Token));
        }
        finally
        {
            stopping.Cancel();
            await running;
        }
    }

    [Fact]
    public async Task 多段文本只发送到未知回执位置且不会外发本地路径()
    {
        var messages = new ConcurrentQueue<string>();
        using var http = new HttpClient(new ScriptedHttpHandler(async (request, ct) =>
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/ilink/bot/getupdates": return ScriptedHttpHandler.Json(Batch("cursor", Message("101", Peer, "请求长回复")));
                case "/ilink/bot/getconfig": return ScriptedHttpHandler.Json("""{"ret":0}""");
                case "/ilink/bot/sendmessage":
                    var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!.AsObject();
                    var outgoing = CheckOutgoing(body)["item_list"]![0]!["text_item"]!["text"]!.GetValue<string>();
                    messages.Enqueue(outgoing);
                    return ScriptedHttpHandler.Json(messages.Count == 1 ? "{}" : """{"unexpected":true}""");
                default: throw new InvalidOperationException("测试收到了未声明的协议路径。");
            }
        }));
        var bot = new WechatBot(new WechatILinkClient(http), new MemoryWechatStateStore(BoundState(new Uri(WechatILinkClient.DefaultBaseUrl))),
            async (_, reply, ct) =>
            {
                var text = @"报告：C:\local\secret.txt [内网](http://127.0.0.1/auth) [详情](https://example.test/plan) " + new string('测', 15_000);
                await reply.SendTextAsync(text, ct);
            });
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await bot.PollOnceAsync(budget.Token);
        var chunks = messages.ToArray();
        Assert.Equal(2, chunks.Length);
        Assert.StartsWith("报告： 内网 [详情](https://example.test/plan)", chunks[0]);
        Assert.DoesNotContain("secret.txt", chunks[0]);
        Assert.All(chunks, text => Assert.InRange(Encoding.UTF8.GetByteCount(text), 16_381, 16_384));
        Assert.Equal(WechatDeliveryState.Unknown, bot.Status.LastDelivery);
    }

    [Fact]
    public async Task 凭据保护或解密失败时不覆盖有效状态()
    {
        var directory = Directory.CreateTempSubdirectory("tiny-wechat-test-");
        var path = Path.Combine(directory.FullName, "isolated.bin");
        try
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var state = BoundState(new Uri(WechatILinkClient.DefaultBaseUrl));
            var store = new WechatFileStateStore(path, TestProtect, TestUnprotect);
            await store.SaveAsync(state, budget.Token);
            var before = await File.ReadAllBytesAsync(path, budget.Token);
            var copy = new WechatFileStateStore(path, plain => plain.ToArray(), _ => throw new CryptographicException("合成解密错误"));
            await Assert.ThrowsAsync<CryptographicException>(() => copy.SaveAsync(WechatState.Empty, budget.Token));
            await Assert.ThrowsAsync<InvalidDataException>(() => copy.LoadAsync(budget.Token));
            Assert.Equal(before, await File.ReadAllBytesAsync(path, budget.Token));
            Assert.Equal(state.Binding, (await store.LoadAsync(budget.Token)).Binding);
        }
        finally { File.Delete(path); directory.Delete(); }
    }

    [Fact]
    public async Task 本机协议端点默认不访问正式CDN()
    {
        var local = new Uri("http://127.0.0.1:43230/");
        var seen = new ConcurrentQueue<Uri>();
        using var http = new HttpClient(new ScriptedHttpHandler((request, _) =>
        {
            seen.Enqueue(request.RequestUri!);
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/ilink/bot/getupdates":
                    var input = Message("14", Peer, "本机图片");
                    input["item_list"]!.AsArray().Add(JsonNode.Parse("""
                        {"type":2,"image_item":{"media":{"encrypt_query_param":"synthetic","encrypt_type":0}}}
                        """));
                    return Task.FromResult(ScriptedHttpHandler.Json(Batch("loopback-cursor", input)));
                case "/ilink/bot/getconfig": return Task.FromResult(ScriptedHttpHandler.Json("""{"ret":0}"""));
                case "/c2c/download": return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                default: throw new InvalidOperationException("测试收到了未声明的协议路径。");
            }
        }));
        var bot = new WechatBot(new WechatILinkClient(http, local), new MemoryWechatStateStore(BoundState(local)),
            (_, _, _) => Task.CompletedTask);
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await bot.PollOnceAsync(budget.Token);
        Assert.Contains(seen, uri => uri.AbsolutePath == "/c2c/download");
        Assert.All(seen, uri => Assert.Equal(local.GetLeftPart(UriPartial.Authority), uri.GetLeftPart(UriPartial.Authority)));
        Assert.Throws<ArgumentException>(() => new WechatILinkClient(http, local, new Uri(WechatILinkClient.DefaultCdnUrl)));
    }

    [Fact]
    public async Task 长时间生成会续报输入状态且停止时尝试清除()
    {
        var typing = new ConcurrentQueue<int>();
        var refreshed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new ScriptedHttpHandler(async (request, ct) =>
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/ilink/bot/getupdates": return ScriptedHttpHandler.Json(Batch("cursor", Message("91", Peer, "耗时回复")));
                case "/ilink/bot/getconfig": return ScriptedHttpHandler.Json("""{"ret":0,"typing_ticket":"synthetic-ticket"}""");
                case "/ilink/bot/sendtyping":
                    var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct));
                    Assert.Equal(Ticket, body!["typing_ticket"]!.GetValue<string>());
                    var status = body["status"]!.GetValue<int>();
                    typing.Enqueue(status);
                    if (status == 1 && typing.Count == 2) refreshed.TrySetResult();
                    return ScriptedHttpHandler.Json("");
                default: throw new InvalidOperationException("测试收到了未声明的协议路径。");
            }
        }));
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
        var bot = new WechatBot(new WechatILinkClient(http), new MemoryWechatStateStore(BoundState(new Uri(WechatILinkClient.DefaultBaseUrl))),
            (_, _, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct));
        var running = bot.RunAsync(stop.Token);
        try
        {
            await refreshed.Task.WaitAsync(budget.Token);
            stop.Cancel();
            await running.WaitAsync(budget.Token);
            Assert.Equal([1, 1, 2], typing.ToArray());
        }
        finally
        {
            stop.Cancel();
            await running;
        }
    }

    private static HttpClient LocalHttp() => new(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false });

    private static WechatState BoundState(Uri api) => new(new WechatBinding(Guid.NewGuid(), Token, Peer, "synthetic-bot", api.AbsoluteUri, DateTimeOffset.UtcNow), "", []);

    private static void CheckAuthentication(HttpListenerContext context)
    {
        Assert.Equal("POST", context.Request.HttpMethod);
        Assert.Equal($"Bearer {Token}", context.Request.Headers["Authorization"]);
        Assert.Equal("ilink_bot_token", context.Request.Headers["AuthorizationType"]);
        Assert.True(uint.TryParse(Encoding.UTF8.GetString(Convert.FromBase64String(context.Request.Headers["X-WECHAT-UIN"]!)), out _));
    }

    private static JsonObject CheckOutgoing(JsonObject body)
    {
        var message = body["msg"]!.AsObject();
        Assert.Equal(Peer, message["to_user_id"]!.GetValue<string>());
        Assert.Equal(Context, message["context_token"]!.GetValue<string>());
        Assert.Equal(2, message["message_type"]!.GetValue<int>());
        Assert.Equal(2, message["message_state"]!.GetValue<int>());
        Assert.True(Guid.TryParseExact(message["client_id"]!.GetValue<string>(), "N", out _));
        return message;
    }

    private static JsonObject Message(string id, string peer, string text) => new()
    {
        ["message_id"] = ulong.Parse(id), ["message_type"] = 1, ["message_state"] = 2,
        ["from_user_id"] = peer, ["context_token"] = Context,
        ["item_list"] = new JsonArray(new JsonObject { ["type"] = 1, ["text_item"] = new JsonObject { ["text"] = text } })
    };

    private static string Batch(string cursor, params JsonObject[] messages) => new JsonObject
    {
        ["ret"] = 0, ["get_updates_buf"] = cursor, ["msgs"] = new JsonArray(messages.Select(message => message.DeepClone()).ToArray())
    }.ToJsonString();

    private static byte[] TestProtect(byte[] plain)
    {
        var result = new byte[12 + 16 + plain.Length];
        RandomNumberGenerator.Fill(result.AsSpan(0, 12));
        using var aes = new AesGcm(new byte[32], 16);
        aes.Encrypt(result.AsSpan(0, 12), plain, result.AsSpan(28), result.AsSpan(12, 16));
        return result;
    }

    private static byte[] TestUnprotect(byte[] protectedBytes)
    {
        var plain = new byte[protectedBytes.Length - 28];
        using var aes = new AesGcm(new byte[32], 16);
        aes.Decrypt(protectedBytes.AsSpan(0, 12), protectedBytes.AsSpan(28), protectedBytes.AsSpan(12, 16), plain);
        return plain;
    }
}
