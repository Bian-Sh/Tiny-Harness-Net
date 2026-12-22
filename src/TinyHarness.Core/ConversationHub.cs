using System.Globalization;
using System.Text;
using System.Text.Json;

namespace TinyHarness.Core;

public sealed class ConversationHub
{
    private const int MaxModelSteps = 8;
    private const int MaxOutputChars = 512 * 1024;
    private readonly object gate = new();
    private readonly IConversationStore store;
    private readonly Func<ModelSelection, ModelBinding> resolve;
    private readonly Dictionary<string, ChatTool> tools;
    private readonly ToolDefinition[] definitions;
    private readonly ToolDefinition[] globalTools;
    private readonly ToolDefinition[] scopedTools;
    private readonly SkillCatalog? skills;
    private readonly Func<string, bool>? useSkillsForSource;
    private readonly string? instructions;
    private readonly Func<int>? maxConcurrentSessions;
    private readonly Dictionary<Guid, Session> sessions;

    public ConversationHub(IConversationStore store, Func<ModelSelection, ModelBinding> resolve,
        IEnumerable<ChatTool>? tools = null, string? instructions = null, Func<int>? maxConcurrentSessions = null)
        : this(store, resolve, tools, instructions, maxConcurrentSessions, null) { }

    public ConversationHub(IConversationStore store, Func<ModelSelection, ModelBinding> resolve,
        IEnumerable<ChatTool>? tools, string? instructions, Func<int>? maxConcurrentSessions, SkillCatalog? skills,
        Func<string, bool>? useSkillsForSource = null)
    {
        this.store = store;
        this.resolve = resolve;
        this.instructions = instructions;
        this.maxConcurrentSessions = maxConcurrentSessions;
        this.skills = skills;
        this.useSkillsForSource = useSkillsForSource;
        this.tools = (tools ?? []).ToDictionary(tool => tool.Definition.Name, StringComparer.Ordinal);
        if (this.tools.ContainsKey(AskQuestions.ToolName) || skills is not null && this.tools.ContainsKey(SkillTurn.LoadTool.Name) || this.tools.Count > 32)
            throw new ArgumentException("工具名 ask_user 及 Skill 模式下的 load_skill 保留；最多注册 32 个自定义工具。", nameof(tools));
        globalTools = [AskQuestions.Definition, .. this.tools.Values.Where(tool => !tool.RequiresSkill).Select(tool => tool.Definition)];
        scopedTools = this.tools.Values.Where(tool => tool.RequiresSkill).Select(tool => tool.Definition).ToArray();
        definitions = [.. globalTools, .. scopedTools];
        sessions = store.Load().Select(snapshot => new Session(snapshot with
        {
            State = snapshot.IsBusy ? TurnState.Stopped : snapshot.State,
            PendingQuestion = null
        })).ToDictionary(item => item.Snapshot.Id);
    }

    public event Action<Guid>? Changed;
    public IReadOnlyList<ToolDefinition> ListTools() => Array.AsReadOnly(globalTools);

    public IReadOnlyList<SkillInfo> ListSkills(Guid id)
    {
        var snapshot = Get(id);
        return skills is not null && AllowsSkills(snapshot.Source) ? new SkillTurn(skills, definitions).Available : [];
    }

    public IReadOnlyList<ConversationSnapshot> List()
    {
        lock (gate) return sessions.Values.Select(session => session.Snapshot).OrderByDescending(s => s.UpdatedAt).ToArray();
    }

    public ConversationSnapshot Get(Guid id)
    {
        lock (gate) return Find(id).Snapshot;
    }

    public string? TryGetStoragePath(Guid id)
    {
        lock (gate) return sessions.ContainsKey(id) && store is FileConversationStore file ? file.GetExistingPath(id) : null;
    }

    public bool TryDelete(Guid id)
    {
        lock (gate)
        {
            if (!sessions.TryGetValue(id, out var session) || session.Turn is not null ||
                store is not IEditableConversationStore editable || !editable.Delete(id)) return false;
            sessions.Remove(id);
        }
        Notify(id);
        return true;
    }

    public bool CanDelete(Guid id)
    {
        lock (gate) return store is IEditableConversationStore && sessions.TryGetValue(id, out var session) && session.Turn is null;
    }

    public Guid Create(string source, ModelSelection selection)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentNullException.ThrowIfNull(selection);
        var snapshot = new ConversationSnapshot(Guid.NewGuid(), "新会话", source, DateTimeOffset.UtcNow, selection, [], TurnState.Idle);
        lock (gate)
        {
            store.Save(snapshot);
            sessions.Add(snapshot.Id, new Session(snapshot));
        }
        Notify(snapshot.Id);
        return snapshot.Id;
    }

    public bool TrySelectModel(Guid id, ModelSelection selection)
    {
        lock (gate)
        {
            var session = Find(id);
            if (session.Turn is not null) return false;
            _ = resolve(selection);
            var next = session.Snapshot with { Selection = selection };
            store.Save(next);
            session.Snapshot = next;
        }
        Notify(id);
        return true;
    }

    public Task<ConversationSnapshot> SendAsync(Guid id, string text, IReadOnlyList<ChatAttachment>? attachments = null,
        CancellationToken cancellationToken = default)
        => SendWithSkillsAsync(id, text, [], attachments, cancellationToken);

    public async Task<ConversationSnapshot> SendWithSkillsAsync(Guid id, string text, IReadOnlyList<SkillReference> references,
        IReadOnlyList<ChatAttachment>? attachments = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(references);
        text = text?.Trim() ?? "";
        if (text.Length > 32 * 1024) throw new InvalidOperationException("消息文字超过长度上限。");
        var media = Capture(attachments);
        if (text.Length == 0 && media.Length == 0) throw new InvalidOperationException("请先输入文字或添加附件。");

        Session session;
        Turn turn;
        List<ChatMessage> messages;
        ModelBinding binding;
        SkillTurn? skillTurn = null;
        lock (gate)
        {
            session = Find(id);
            if (session.Turn is not null) throw new InvalidOperationException("这个会话仍在处理上一条消息。");
            if (maxConcurrentSessions is not null && sessions.Values.Count(item => item.Turn is not null) >= Math.Max(1, maxConcurrentSessions()))
                throw new InvalidOperationException("并行会话数已达上限，请等待其它会话结束或在 AI 设置中提高额度。");
            binding = resolve(session.Snapshot.Selection);
            if (text.Length == 0 && !media.Any(item => Supports(binding.Capabilities, item)))
                throw new InvalidOperationException("当前模型不支持直接读取这些附件。请添加说明文字或切换模型。");
            if (skills is not null && binding.Capabilities.Tools && AllowsSkills(session.Snapshot.Source))
            {
                skillTurn = new SkillTurn(skills, definitions);
                skillTurn.LoadInitial(references);
            }
            else if (references.Count != 0) throw new SkillReferenceException("当前模型或通道不支持 Skill。");
            turn = new Turn(CancellationTokenSource.CreateLinkedTokenSource(cancellationToken), session.Snapshot.Messages.Count);
            messages = [.. session.Snapshot.Messages, new(ChatRole.User, text, media, TurnId: turn.Id)];
            session.Turn = turn;
            session.Snapshot = session.Snapshot with
            {
                Title = messages.Count == 1 ? Title(text) : session.Snapshot.Title,
                Messages = messages.ToArray(), State = TurnState.Running, PendingQuestion = null, Error = null,
                UpdatedAt = DateTimeOffset.UtcNow, TurnId = turn.Id
            };
        }
        Notify(id);

        TurnState state;
        string? error = null;
        try
        {
            await RunModelAsync(session, turn, binding, messages, skillTurn).ConfigureAwait(false);
            state = TurnState.Completed;
        }
        catch (OperationCanceledException) when (turn.Cancellation.IsCancellationRequested) { state = TurnState.Stopped; }
        catch (ChatModelException ex) { state = TurnState.Failed; error = ex.Message; }
        catch (Exception) { state = TurnState.Failed; error = "模型回复失败。请检查 AI 配置或重试。"; }

        ConversationSnapshot final;
        lock (gate)
        {
            if (turn.Cancellation.IsCancellationRequested) { state = TurnState.Stopped; error = null; }
            if (state != TurnState.Completed)
                for (var index = turn.FirstMessage + 1; index < messages.Count; index++)
                    messages[index] = messages[index] with { IsPartial = true };

            final = session.Snapshot with
            {
                Messages = messages.ToArray(), State = state, Error = error, PendingQuestion = null, UpdatedAt = DateTimeOffset.UtcNow
            };
            try { store.Save(final); }
            catch (Exception) { final = final with { Error = "无法保存会话历史。回复仅保留在当前窗口。" }; }
            session.Snapshot = final;
            session.Turn = null;
        }
        _ = DisposeCancellationAsync(turn);
        Notify(id);
        return final;
    }

    public bool Stop(Guid id)
    {
        lock (gate)
        {
            if (Find(id).Turn is not { } turn || turn.Cancellation.IsCancellationRequested) return false;
            turn.StopTask = turn.Cancellation.CancelAsync();
            return true;
        }
    }

    public AskSubmissionResult Answer(Guid id, Guid questionId, IReadOnlyDictionary<string, AskAnswer> answers)
    {
        lock (gate)
        {
            var session = Find(id);
            if (session.Turn is not { } turn || turn.Cancellation.IsCancellationRequested ||
                session.Snapshot.PendingQuestion is not { } pending || pending.Id != questionId ||
                turn.Answer is not { Task.IsCompleted: false } waiter)
                return new(false, "这张题卡已结束。");
            var check = AskQuestions.Validate(pending, answers, out var result);
            if (check.Accepted) waiter.SetResult(result);
            return check;
        }
    }

    public bool CancelQuestion(Guid id, Guid questionId)
    {
        lock (gate)
        {
            var session = Find(id);
            return session.Turn is { } turn && !turn.Cancellation.IsCancellationRequested &&
                session.Snapshot.PendingQuestion?.Id == questionId && turn.Answer?.TrySetResult(AskQuestions.Cancelled) == true;
        }
    }

    private bool AllowsSkills(string source) => useSkillsForSource?.Invoke(source) != false;

    private async Task RunModelAsync(Session session, Turn turn, ModelBinding binding, List<ChatMessage> messages, SkillTurn? skillTurn)
    {
        var token = turn.Cancellation.Token;
        var knownCallIds = messages.Where(item => !item.IsPartial).SelectMany(item => item.ToolCalls ?? [])
            .Select(call => call.Id).ToHashSet(StringComparer.Ordinal);
        for (var step = 0; step < MaxModelSteps; step++)
        {
            token.ThrowIfCancellationRequested();
            skillTurn?.RequireCurrent();
            // 同一步的调用只能使用这一步已展示的工具，加载 Skill 不追溯扩大权限。
            IReadOnlyList<ToolDefinition> allowedTools = binding.Capabilities.Tools ? skillTurn?.Tools(globalTools, scopedTools) ?? globalTools : [];
            var allowedNames = allowedTools.Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal);
            var history = messages.Where(item => !item.IsPartial);
            if (!binding.Capabilities.Tools)
                history = history.Where(item => item.Role != ChatRole.Tool && (item.Role != ChatRole.Assistant || item.Text.Length != 0));
            var request = new ModelRequest(binding.Selection.Model, binding.Selection.Thinking,
                history.Select(item => item with
                {
                    Thinking = null,
                    ToolCalls = binding.Capabilities.Tools ? item.ToolCalls : null,
                    Attachments = item.TurnId == turn.Id ? item.Attachments?.Where(media => Supports(binding.Capabilities, media)).ToArray() : null,
                    Text = item.TurnId != turn.Id && item is { Role: ChatRole.User, Text.Length: 0, Attachments.Count: > 0 }
                        ? "（历史附件未再次发送）" : item.Text
                }).ToArray(), allowedTools, skillTurn?.Instructions(instructions) ?? instructions, session.Snapshot.Id, turn.Id);
            var text = new StringBuilder();
            var thinking = new StringBuilder();
            var calls = new List<ToolCall>();
            var messageIndex = messages.Count;
            await ReadStreamAsync(binding.Client.StreamAsync(request, token), element =>
            {
                token.ThrowIfCancellationRequested();
                switch (element)
                {
                    case TextDelta { Text.Length: > 0 } delta: text.Append(delta.Text); break;
                    case ThinkingDelta { Text.Length: > 0 } delta: thinking.Append(delta.Text); break;
                    case ToolRequested requested:
                        var call = requested.Call;
                        if (!binding.Capabilities.Tools || calls.Count >= 8 || call.Id.Length is 0 or > 128 ||
                            call.Id.Any(char.IsControl) || !knownCallIds.Add(call.Id) || call.Name.Length is 0 or > 128 ||
                            call.Name.Any(char.IsControl) || call.ArgumentsJson.Length > 32 * 1024)
                            throw new ChatModelException("模型返回了无效的工具请求。");
                        calls.Add(call);
                        return;
                    default: return;
                }
                if (text.Length + thinking.Length > MaxOutputChars) throw new ChatModelException("模型输出超过本轮长度上限。");
                WriteAssistant(partial: true);
                Publish(session, turn, messages, TurnState.Running);
            }, token).ConfigureAwait(false);

            token.ThrowIfCancellationRequested();
            skillTurn?.RequireCurrent();
            if (text.Length == 0 && calls.Count == 0) throw new ChatModelException("模型没有返回可用的回复。");
            WriteAssistant(partial: false);
            if (calls.Count == 0) return;

            foreach (var call in calls)
            {
                token.ThrowIfCancellationRequested();
                skillTurn?.RequireCurrent();
                var result = allowedNames.Contains(call.Name)
                    ? await ExecuteToolAsync(session, turn, messages, call, skillTurn).ConfigureAwait(false)
                    : tools.ContainsKey(call.Name) ? "{\"status\":\"error\",\"reason\":\"skill_required\"}" : "{\"status\":\"error\",\"reason\":\"unknown_tool\"}";
                skillTurn?.RequireCurrent();
                token.ThrowIfCancellationRequested();
                messages.Add(new(ChatRole.Tool, result, ToolCallId: call.Id, DisplayTitle: call.Name, TurnId: turn.Id));
                Publish(session, turn, messages, TurnState.Running);
            }

            void WriteAssistant(bool partial)
            {
                var item = new ChatMessage(ChatRole.Assistant, text.ToString(), Thinking: thinking.Length == 0 ? null : thinking.ToString(),
                    ToolCalls: partial || calls.Count == 0 ? null : calls.ToArray(), IsPartial: partial, TurnId: turn.Id);
                if (messages.Count == messageIndex) messages.Add(item);
                else messages[messageIndex] = item;
            }
        }
        throw new ChatModelException("本轮工具调用次数已达上限。请缩小问题范围后重试。");
    }

    private async Task<string> ExecuteToolAsync(Session session, Turn turn, List<ChatMessage> messages, ToolCall call, SkillTurn? skillTurn)
    {
        var token = turn.Cancellation.Token;
        string result;
        try
        {
            using var json = JsonDocument.Parse(call.ArgumentsJson);
            if (json.RootElement.ValueKind != JsonValueKind.Object) throw new FormatException();
            result = skillTurn is not null && call.Name == SkillTurn.LoadTool.Name ? skillTurn.LoadFromModel(json.RootElement) : call.Name == AskQuestions.ToolName
                ? await WaitForAnswerAsync(session, turn, messages, AskQuestions.Parse(json.RootElement)).ConfigureAwait(false)
                : await tools[call.Name].Execute(json.RootElement.Clone(), token).WaitAsync(token).ConfigureAwait(false);
            if (result.Length > 32 * 1024) return "{\"status\":\"error\",\"reason\":\"result_too_large\"}";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception) { return "{\"status\":\"error\",\"reason\":\"tool_failed\"}"; }
        return result;
    }

    private async Task<string> WaitForAnswerAsync(Session session, Turn turn, List<ChatMessage> messages, AskQuestion question)
    {
        var waiter = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate) turn.Answer = waiter;
        Publish(session, turn, messages, TurnState.AwaitingUser, question);
        try { return await waiter.Task.WaitAsync(turn.Cancellation.Token).ConfigureAwait(false); }
        finally { lock (gate) turn.Answer = null; }
    }

    private void Publish(Session session, Turn turn, List<ChatMessage> messages, TurnState state, AskQuestion? question = null)
    {
        Guid id;
        lock (gate)
        {
            turn.Cancellation.Token.ThrowIfCancellationRequested();
            session.Snapshot = session.Snapshot with { Messages = messages.ToArray(), State = state, PendingQuestion = question };
            id = session.Snapshot.Id;
        }
        Notify(id);
    }

    private Session Find(Guid id) => sessions.TryGetValue(id, out var session) ? session : throw new KeyNotFoundException("会话不存在。");

    private void Notify(Guid id)
    {
        foreach (var listener in Changed?.GetInvocationList() ?? [])
        {
            try { ((Action<Guid>)listener)(id); }
            catch (Exception) { }
        }
    }

    private static ChatAttachment[] Capture(IReadOnlyList<ChatAttachment>? attachments)
    {
        if (attachments is null || attachments.Count == 0) return [];
        if (attachments.Count > ChatAttachment.MaxCountPerMessage || attachments.Sum(item => (long)item.Content.Length) > ChatAttachment.MaxBytesPerMessage ||
            attachments.Any(item => item.Content.Length == 0 || string.IsNullOrWhiteSpace(item.Name) || item.Name.Length > 255 ||
                item.Name.IndexOfAny(['/', '\\', ':']) >= 0 || item.Name.Any(char.IsControl) || string.IsNullOrWhiteSpace(item.MediaType)))
            throw new InvalidOperationException("附件名称、数量或大小无效。");
        return attachments.Select(item => item with { Content = item.Content.ToArray() }).ToArray();
    }

    private static bool Supports(ModelCapabilities capabilities, ChatAttachment item)
        => (capabilities.Images && ChatAttachment.IsImage(item.MediaType)) || (capabilities.TextFiles && ChatAttachment.IsText(item.MediaType));

    private static string Title(string text)
    {
        var label = text.Split(['\r', '\n'], 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (string.IsNullOrWhiteSpace(label)) return "附件会话";
        var stringInfo = new StringInfo(label);
        return stringInfo.LengthInTextElements <= 36 ? label : stringInfo.SubstringByTextElements(0, 36) + "…";
    }

    private static async Task ReadStreamAsync(IAsyncEnumerable<ModelEvent> stream, Action<ModelEvent> receive, CancellationToken token)
    {
        var reader = stream.GetAsyncEnumerator(token);
        Task<bool>? pending = null;
        try
        {
            while (true)
            {
                pending = reader.MoveNextAsync().AsTask();
                if (!await pending.WaitAsync(token).ConfigureAwait(false)) break;
                pending = null;
                receive(reader.Current);
            }
        }
        finally
        {
            // 取消不等待忽略令牌的适配器；迟到结果只负责清理，不交给会话。
            var cleanup = DisposeReaderAsync(reader, pending);
            if (!token.IsCancellationRequested) await cleanup.WaitAsync(token).ConfigureAwait(false);
        }
    }

    private static async Task DisposeReaderAsync(IAsyncEnumerator<ModelEvent> reader, Task<bool>? pending)
    {
        try { if (pending is not null) await pending.ConfigureAwait(false); }
        catch (Exception) { }
        try { await reader.DisposeAsync().ConfigureAwait(false); }
        catch (Exception) { }
    }

    private static async Task DisposeCancellationAsync(Turn turn)
    {
        try { if (turn.StopTask is not null) await turn.StopTask.ConfigureAwait(false); }
        catch (Exception) { }
        finally { turn.Cancellation.Dispose(); }
    }

    private sealed class Session(ConversationSnapshot snapshot)
    {
        public ConversationSnapshot Snapshot = snapshot;
        public Turn? Turn;
    }

    private sealed class Turn(CancellationTokenSource cancellation, int firstMessage)
    {
        public Guid Id { get; } = Guid.NewGuid();
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public int FirstMessage { get; } = firstMessage;
        public TaskCompletionSource<string>? Answer;
        public Task? StopTask;
    }
}
