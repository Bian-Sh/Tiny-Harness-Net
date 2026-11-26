using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TinyHarness.Core;
using TinyHarness.WeChat;

namespace TinyHarness.Demo;

internal sealed class WechatConversationBridge : IDisposable
{
    private readonly ConversationHub hub;
    private readonly Func<ModelSelection> liveDefault;
    private readonly ModelSelection offline;
    private readonly CancellationTokenSource shutdown = new();
    private readonly ConcurrentDictionary<string, Route> active = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Guid> saved;
    private readonly string path;

    public WechatConversationBridge(ConversationHub hub, Func<ModelSelection> liveDefault, ModelSelection offline, string dataDirectory)
    {
        this.hub = hub;
        this.liveDefault = liveDefault;
        this.offline = offline;
        path = Path.Combine(dataDirectory, "wechat-routes.json");
        saved = LoadRoutes(path);
    }

    public Task SimulateAsync(string text, Func<string, CancellationToken, Task> reply, CancellationToken cancellationToken = default)
        => HandleAsync("simulation", offline, text, [], reply, (media, token) => reply($"已模拟发送文件：{media.Name}", token), cancellationToken);

    public Task HandleLiveAsync(WechatMessage message, IWechatReply channel, CancellationToken cancellationToken)
    {
        var key = "live-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{message.BindingId}\n{message.PeerId}")));
        var media = new List<ChatAttachment>();
        var bytes = 0;
        foreach (var item in message.Attachments)
        {
            if (item.Content is not { Length: > 0 } content || media.Count >= ChatAttachment.MaxCountPerMessage ||
                content.Length > ChatAttachment.MaxBytesPerMessage - bytes) continue;
            bytes += content.Length;
            media.Add(new(item.FileName, item.MediaType, content));
        }
        var skipped = message.Attachments.Count - media.Count;
        return HandleAsync(key, liveDefault(), message.Text, media, async (text, token) =>
        {
            if (skipped > 0) text = $"有 {skipped} 个附件不可读取或超过限制，未提交给模型。\n" + text;
            await channel.SendTextAsync(text, token).ConfigureAwait(false);
        }, async (attachment, token) =>
        {
            if (await channel.SendMediaAsync(WechatMediaKind.File, attachment.Name, attachment.MediaType, attachment.Content, token).ConfigureAwait(false)
                == WechatDeliveryState.Failed)
                await channel.SendTextAsync("文件未送达，可在桌面历史查看清单。", token).ConfigureAwait(false);
        }, cancellationToken);
    }

    public void StopLive()
    {
        foreach (var (key, route) in active)
            if (key.StartsWith("live-", StringComparison.Ordinal) && route.Id is { } id) hub.Stop(id);
    }

    private async Task HandleAsync(string key, ModelSelection selection, string text, IReadOnlyList<ChatAttachment> attachments,
        Func<string, CancellationToken, Task> reply, Func<ChatAttachment, CancellationToken, Task> sendFile, CancellationToken cancellationToken)
    {
        text = text.Trim();
        using var waitCancellation = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token, cancellationToken);
        var token = waitCancellation.Token;
        var route = active.GetOrAdd(key, CreateRoute);
        await route.Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            if (text.Equals("/new", StringComparison.OrdinalIgnoreCase))
            {
                if (route.Id is { } previous) hub.Stop(previous);
                route.Work = null;
                CreateSession(route, key, selection);
                await reply("已开启新会话，原会话历史已保留。", token).ConfigureAwait(false);
                return;
            }
            if (text.Equals("/file", StringComparison.OrdinalIgnoreCase))
            {
                var document = route.Id is { } sessionId ? hub.Get(sessionId).Messages.LastOrDefault(item =>
                    item is { Role: ChatRole.Tool, DisplayTitle: "make_activity_plan", IsPartial: false } && item.Text.StartsWith("## ", StringComparison.Ordinal)) : null;
                if (document is null) await reply("当前会话没有可发送的活动清单。", token).ConfigureAwait(false);
                else await sendFile(new("activity-plan.md", "text/markdown", Encoding.UTF8.GetBytes(document.Text)), token).ConfigureAwait(false);
                return;
            }
            if (text.Length == 0 && attachments.Count == 0)
            {
                await reply("没有可读取的文字或附件。", token).ConfigureAwait(false);
                return;
            }

            var id = route.Id ?? CreateSession(route, key, selection);
            var snapshot = hub.Get(id);
            var answered = snapshot.PendingQuestion;
            if (answered is not null && route.Work is not null)
            {
                if (text == "取消") hub.CancelQuestion(id, answered.Id);
                else
                {
                    if (!TryReadAnswers(answered, text, out var answers))
                    {
                        await reply("答案无法识别。\n" + FormatQuestion(answered), token).ConfigureAwait(false);
                        return;
                    }
                    var result = hub.Answer(id, answered.Id, answers);
                    if (!result.Accepted)
                    {
                        await reply(result.Error ?? "答案未被接受。", token).ConfigureAwait(false);
                        return;
                    }
                }
            }
            else if (snapshot.IsBusy)
            {
                await reply("上一条消息正在处理。", token).ConfigureAwait(false);
                return;
            }
            else
            {
                if (snapshot.Selection != selection) hub.TrySelectModel(id, selection);
                route.Work = hub.SendAsync(id, text, attachments, shutdown.Token);
            }

            var next = await WaitForCheckpoint(id, answered?.Id, route.Work!, token).ConfigureAwait(false);
            if (next.PendingQuestion is { } question)
            {
                await reply(FormatQuestion(question), token).ConfigureAwait(false);
                return;
            }

            route.Work = null;
            var answer = next.State switch
            {
                TurnState.Completed => next.Messages.LastOrDefault(item => item.Role == ChatRole.Assistant && !item.IsPartial)?.Text,
                TurnState.Failed => next.Error,
                TurnState.Stopped => "已停止生成。",
                _ => null
            };
            await reply(string.IsNullOrWhiteSpace(answer) ? "当前未生成可用回复。" : answer, token).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            await reply(ex.Message, token).ConfigureAwait(false);
        }
        finally { route.Gate.Release(); }
    }

    private Route CreateRoute(string key)
    {
        lock (saved) return new Route { Id = saved.TryGetValue(key, out var id) && hub.List().Any(item => item.Id == id) ? id : null };
    }

    private Guid CreateSession(Route route, string key, ModelSelection selection)
    {
        var id = hub.Create("wechat", selection);
        lock (saved)
        {
            var next = new Dictionary<string, Guid>(saved, StringComparer.Ordinal) { [key] = id };
            if (next.Count > 256) throw new InvalidOperationException("微信会话映射已达上限。");
            var stage = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using (var stream = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    JsonSerializer.Serialize(stream, next);
                File.Move(stage, path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException("无法保存微信会话映射。");
            }
            finally
            {
                try { File.Delete(stage); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            saved[key] = id;
        }
        route.Id = id;
        return id;
    }

    private async Task<ConversationSnapshot> WaitForCheckpoint(Guid id, Guid? previousQuestion, Task<ConversationSnapshot> work, CancellationToken token)
    {
        var checkpoint = new TaskCompletionSource<ConversationSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Observe(Guid changed)
        {
            if (changed != id) return;
            var current = hub.Get(id);
            if (current.PendingQuestion is { } question && question.Id != previousQuestion) checkpoint.TrySetResult(current);
        }
        hub.Changed += Observe;
        try
        {
            Observe(id);
            var first = await Task.WhenAny(work, checkpoint.Task).WaitAsync(token).ConfigureAwait(false);
            return await first.ConfigureAwait(false);
        }
        finally { hub.Changed -= Observe; }
    }

    private static string FormatQuestion(AskQuestion question)
    {
        var text = new StringBuilder(question.Question);
        for (var index = 0; index < question.Fields.Count; index++)
        {
            var field = question.Fields[index];
            text.Append("\n").Append(index + 1).Append(". ").Append(field.Label).Append(field.Required ? "（必填）" : "");
            for (var option = 0; option < field.Options.Count; option++)
                text.Append("\n   ").Append(option + 1).Append(". ").Append(field.Options[option].Label);
            if (field.Kind == AskKind.Multiple) text.Append("\n   多项以逗号分隔。");
            if (field.AllowCustom) text.Append("\n   可用「补充:文字」输入补充。");
        }
        text.Append(question.Fields.Count == 1 ? "\n直接回复答案，或回复「取消」。" : "\n按「题号=答案」逐行回复，或回复「取消」。");
        return text.ToString();
    }

    private static bool TryReadAnswers(AskQuestion question, string text, out Dictionary<string, AskAnswer> answers)
    {
        answers = new(StringComparer.Ordinal);
        var fields = question.Fields;
        if (fields.Count == 1 && !text.StartsWith("1=", StringComparison.Ordinal))
            return TryAdd(fields[0], text, answers);
        foreach (var line in text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split('=', 2, StringSplitOptions.TrimEntries);
            if (parts.Length != 2 || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var row) ||
                row < 1 || row > fields.Count || !TryAdd(fields[row - 1], parts[1], answers)) return false;
        }
        return answers.Count > 0;
    }

    private static bool TryAdd(AskField field, string input, Dictionary<string, AskAnswer> answers)
    {
        if (field.Kind == AskKind.Text) return answers.TryAdd(field.Id, new(Text: input));
        if (field.AllowCustom && (input.StartsWith("补充:", StringComparison.Ordinal) || input.StartsWith("补充：", StringComparison.Ordinal)))
            return answers.TryAdd(field.Id, new(Text: input[3..]));
        var values = new List<string>();
        foreach (var item in input.Split([',', '，'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var option = int.TryParse(item, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                ? index > 0 && index <= field.Options.Count ? field.Options[index - 1] : null
                : field.Options.FirstOrDefault(@option => @option.Id == item || @option.Label == item);
            if (option is null) return false;
            values.Add(option.Id);
        }
        return values.Count != 0 && answers.TryAdd(field.Id, new(values));
    }

    private static Dictionary<string, Guid> LoadRoutes(string file)
    {
        if (!File.Exists(file)) return new(StringComparer.Ordinal);
        using var stream = File.OpenRead(file);
        if (stream.Length > 64 * 1024) throw new InvalidOperationException("微信会话映射文件超出大小限制。");
        return JsonSerializer.Deserialize<Dictionary<string, Guid>>(stream) ?? throw new InvalidOperationException("微信会话映射文件无效。");
    }

    public void Dispose() => shutdown.Cancel();

    private sealed class Route
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public Guid? Id;
        public Task<ConversationSnapshot>? Work;
    }
}
