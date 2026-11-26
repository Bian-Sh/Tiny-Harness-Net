using System.Security.Cryptography;
using System.Text.RegularExpressions;
using static TinyHarness.WeChat.WechatDeliveryState;

namespace TinyHarness.WeChat;

/// <summary>仅在宿主主动扫码或启动已绑定轮询时访问传输层。</summary>
public sealed class WechatBot(WechatILinkClient client, IWechatStateStore store,
    Func<WechatMessage, IWechatReply, CancellationToken, Task> onMessage)
{
    private const int MaxAttachments = 10;
    private const string UnknownDelivery = "微信投递结果未知，未自动重发。";
    private const string FailedDelivery = "微信消息未送达。";
    private readonly WechatILinkClient transport = client ?? throw new ArgumentNullException(nameof(client));
    private readonly IWechatStateStore storage = store ?? throw new ArgumentNullException(nameof(store));
    private readonly Func<WechatMessage, IWechatReply, CancellationToken, Task> messageHandler = onMessage ?? throw new ArgumentNullException(nameof(onMessage));
    private readonly SemaphoreSlim stateGate = new(1);
    private readonly SemaphoreSlim pollGate = new(1);
    private readonly object statusGate = new();
    private readonly HashSet<string> seen = new(StringComparer.Ordinal);
    private WechatState state = WechatState.Empty;
    private WechatBotStatus status = new(WechatConnection.Unbound);
    private WechatBindingLease? binding;
    private bool initialized;
    private long pairingAttempt;
    private string? pendingCode;
    private int running;

    public WechatBotStatus Status => Volatile.Read(ref status);
    public Guid? BindingId => Volatile.Read(ref binding)?.Binding.Id;
    public event Action<WechatBotStatus>? StatusChanged;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        WechatBotStatus? changed = null;
        await stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (initialized) return;
            var loaded = WechatStateRules.Snapshot(await storage.LoadAsync(cancellationToken).ConfigureAwait(false));
            if (loaded.Binding is { } current) transport.EnsureBindingOrigin(current);
            changed = InstallState(loaded);
            initialized = true;
        }
        finally { stateGate.Release(); }
        Notify(changed);
    }

    public async Task<WechatQrCode> FetchQrCodeAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        long attempt;
        await stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            attempt = ++pairingAttempt;
            pendingCode = null;
        }
        finally { stateGate.Release(); }
        var qr = await transport.FetchQrCodeAsync(cancellationToken).ConfigureAwait(false);
        await stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (attempt != pairingAttempt) throw new InvalidOperationException("这次微信扫码已被替换或取消。");
            pendingCode = qr.Code;
            return qr;
        }
        finally { stateGate.Release(); }
    }

    /// <summary>只有当前这次扫码得到确认，且持久化成功后，才替换原绑定。</summary>
    public async Task<WechatQrStatus> PollQrStatusAsync(string code, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        long attempt;
        await stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            RequirePendingCode(code);
            attempt = pairingAttempt;
        }
        finally { stateGate.Release(); }
        var result = await transport.PollQrStatusAsync(code, cancellationToken).ConfigureAwait(false);
        WechatBotStatus? changed = null;
        await stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (attempt != pairingAttempt) throw new InvalidOperationException("这次微信扫码已被替换或取消。");
            RequirePendingCode(code);
            if (result.Binding is { } confirmed)
            {
                var next = new WechatState(confirmed, "", []);
                await storage.SaveAsync(next, cancellationToken).ConfigureAwait(false);
                changed = InstallState(next);
            }
            if (result.Status is WechatBindStatus.Confirmed or WechatBindStatus.Expired)
            {
                pendingCode = null;
                pairingAttempt++;
            }
        }
        finally { stateGate.Release(); }
        Notify(changed);
        return result;
    }

    public async Task UnbindAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        WechatBotStatus changed;
        await stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await storage.SaveAsync(WechatState.Empty, cancellationToken).ConfigureAwait(false);
            pendingCode = null;
            pairingAttempt++;
            changed = InstallState(WechatState.Empty);
        }
        finally { stateGate.Release(); }
        Notify(changed);
    }

    /// <summary>运行单个轮询工作者；未绑定时返回。宿主通过令牌停止。</summary>
    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref running, 1) != 0) throw new InvalidOperationException("微信轮询已在运行。");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            await InitializeAsync(lifetime.Token).ConfigureAwait(false);
            while (Volatile.Read(ref binding) is not null)
            {
                await PollOnceAsync(lifetime.Token).ConfigureAwait(false);
                await Task.Delay(Status.Connection == WechatConnection.Faulted ? 2000 : 200, lifetime.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        finally
        {
            try { await lifetime.CancelAsync().ConfigureAwait(false); }
            catch (AggregateException) { }
            if (Volatile.Read(ref binding) is { } current)
                UpdateStatus(current, value => value.Connection == WechatConnection.Polling ? value with { Connection = WechatConnection.Ready } : value);
            Volatile.Write(ref running, 0);
        }
    }

    /// <summary>执行一次绑定隔离的长轮询，适用于自定调度和本机测试。</summary>
    public async Task PollOnceAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await pollGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            WechatBindingLease? current;
            string cursor;
            await stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try { current = binding; cursor = state.Cursor; }
            finally { stateGate.Release(); }
            if (current is null) return;
            using var work = CancellationTokenSource.CreateLinkedTokenSource(current.Token, cancellationToken);
            var token = work.Token;
            UpdateStatus(current, value => value with { Connection = WechatConnection.Polling, Error = DeliveryError(value.LastDelivery) });
            try
            {
                var batch = await transport.GetUpdatesAsync(current, cursor, token).ConfigureAwait(false);
                var handlerFailed = false;
                foreach (var input in batch.Messages)
                {
                    if (!await RememberAsync(current, input.MessageId, token).ConfigureAwait(false)) continue;
                    using var typingDone = CancellationTokenSource.CreateLinkedTokenSource(token);
                    var typing = MaintainTypingAsync(current, input.ContextToken, token, typingDone.Token);
                    try
                    {
                        var attachments = await PrepareAttachmentsAsync(current, input.Attachments, token).ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                        await messageHandler(new(current.Binding.Id, input.MessageId, current.Binding.PeerId, input.Text, attachments),
                            new Reply(this, current, input.ContextToken, cancellationToken), token).ConfigureAwait(false);
                    }
                    catch (Exception) when (!token.IsCancellationRequested) { handlerFailed = true; }
                    finally
                    {
                        typingDone.Cancel();
                        await typing.ConfigureAwait(false);
                    }
                }
                if (!batch.TimedOut) await RememberCursorAsync(current, batch.Cursor, token).ConfigureAwait(false);
                UpdateStatus(current, value => handlerFailed
                    ? value with { Connection = WechatConnection.Faulted, Error = "微信消息处理失败，未重复执行。" }
                    : value with
                    {
                        Connection = Volatile.Read(ref running) == 0 ? WechatConnection.Ready : WechatConnection.Polling,
                        Error = DeliveryError(value.LastDelivery)
                    });
            }
            catch (OperationCanceledException) when (current.Token.IsCancellationRequested && !cancellationToken.IsCancellationRequested) { }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                UpdateStatus(current, value => value with { Connection = WechatConnection.Ready });
                throw;
            }
            catch (Exception error) when (WechatILinkClient.IsTransportError(error) || error is CryptographicException or UnauthorizedAccessException)
            {
                UpdateStatus(current, value => value with
                {
                    Connection = WechatConnection.Faulted,
                    Error = error is WechatProtocolException { Code: -14 } ? "微信登录可能已过期，请重新绑定。" : "微信接收未完成，请检查连接或本地状态。"
                });
            }
        }
        finally { pollGate.Release(); }
    }

    private void RequirePendingCode(string code)
    {
        if (pendingCode is null || !string.Equals(code, pendingCode, StringComparison.Ordinal))
            throw new InvalidOperationException("这次微信扫码已被替换或取消。");
    }

    private WechatBotStatus InstallState(WechatState next)
    {
        state = next;
        seen.Clear();
        seen.UnionWith(next.SeenMessageIds);
        lock (statusGate)
        {
            binding?.Retire();
            Volatile.Write(ref binding, next.Binding is null ? null : new WechatBindingLease(next.Binding));
            var value = next.Binding is null ? new WechatBotStatus(WechatConnection.Unbound) :
                new WechatBotStatus(WechatConnection.Ready, next.Binding.PeerId);
            Volatile.Write(ref status, value);
            return value;
        }
    }

    private void UpdateStatus(WechatBindingLease expected, Func<WechatBotStatus, WechatBotStatus> update)
    {
        WechatBotStatus next;
        lock (statusGate)
        {
            if (!ReferenceEquals(binding, expected)) return;
            next = update(status);
            if (next == status) return;
            Volatile.Write(ref status, next);
        }
        Notify(next);
    }

    private void Notify(WechatBotStatus? value)
    {
        if (value is null || !ReferenceEquals(value, Status) || StatusChanged is not { } handlers) return;
        foreach (Action<WechatBotStatus> handler in handlers.GetInvocationList())
        {
            try { handler(value); }
            catch (Exception) { }
        }
    }

    private async Task<bool> RememberAsync(WechatBindingLease current, string id, CancellationToken token)
    {
        await stateGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!ReferenceEquals(binding, current) || seen.Contains(id)) return false;
            if (seen.Count >= WechatStateRules.MaxSeen) throw new InvalidDataException("微信去重记录已达到上限。");
            // 先持久化 ID，再交给宿主执行；崩溃后宁可不重跑已经受理的消息。
            var next = state with { SeenMessageIds = Array.AsReadOnly([.. state.SeenMessageIds, id]) };
            await storage.SaveAsync(next, token).ConfigureAwait(false);
            state = next;
            seen.Add(id);
            return true;
        }
        finally { stateGate.Release(); }
    }

    private async Task RememberCursorAsync(WechatBindingLease current, string cursor, CancellationToken token)
    {
        await stateGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!ReferenceEquals(binding, current) || cursor == state.Cursor) return;
            var next = state with { Cursor = cursor };
            await storage.SaveAsync(next, token).ConfigureAwait(false);
            state = next;
        }
        finally { stateGate.Release(); }
    }

    private async Task<IReadOnlyList<WechatAttachment>> PrepareAttachmentsAsync(WechatBindingLease current,
        IReadOnlyList<WechatInboundAttachment> declarations, CancellationToken token)
    {
        if (declarations.Count == 0) return [];
        var attachments = new List<WechatAttachment>(declarations.Count);
        var remaining = WechatMediaCodec.MaxMediaBytes;
        for (var index = 0; index < declarations.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            var declaration = declarations[index];
            var name = declaration.Name;
            var type = declaration.MediaType;
            string error;
            if (declaration.Media is not { } media) error = "微信附件的来源、文件名、类型或大小无效。";
            else if (index >= MaxAttachments || remaining == 0 || declaration.Kind == WechatMediaKind.File && media.Size > remaining)
                error = "微信附件超过本条消息的数量或总大小上限。";
            else
            {
                byte[]? content = null;
                try
                {
                    content = await transport.DownloadMediaAsync(current, media, remaining, token).ConfigureAwait(false);
                    remaining -= content.Length;
                    token.ThrowIfCancellationRequested();
                    if (declaration.Kind == WechatMediaKind.Image)
                    {
                        if (WechatMediaRules.ImageType(content) is not { } detected) throw new InvalidDataException();
                        name += detected.Extension;
                        type = detected.Type;
                    }
                    else if (media.Size is { } length && length != content.Length || !WechatMediaRules.MatchesContent(content, type))
                        throw new InvalidDataException();
                    attachments.Add(new(declaration.Kind, name, type, content));
                    content = null;
                    continue;
                }
                catch (Exception failure) when (!token.IsCancellationRequested &&
                    (WechatILinkClient.IsTransportError(failure) || failure is CryptographicException))
                {
                    error = "微信附件无法读取，或实际内容与声明不符。";
                }
                finally { if (content is not null) CryptographicOperations.ZeroMemory(content); }
            }
            attachments.Add(new(declaration.Kind, name, type, null, error));
        }
        return attachments.AsReadOnly();
    }

    private async Task MaintainTypingAsync(WechatBindingLease current, string context, CancellationToken token, CancellationToken done)
    {
        string? ticket = null;
        var attempted = false;
        try
        {
            ticket = await transport.GetTypingTicketAsync(current, context, token).ConfigureAwait(false);
            if (ticket is null) return;
            token.ThrowIfCancellationRequested();
            attempted = true;
            await transport.SendTypingAsync(current, ticket, true, token).ConfigureAwait(false);
            while (!done.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), done).ConfigureAwait(false);
                await transport.SendTypingAsync(current, ticket, true, done).ConfigureAwait(false);
            }
        }
        catch (Exception error) when (WechatILinkClient.IsTransportError(error)) { }
        finally
        {
            if (attempted && !current.Token.IsCancellationRequested)
            {
                // 普通停止只做一次短暂清除；换绑时禁止旧请求。
                using var clear = CancellationTokenSource.CreateLinkedTokenSource(current.Token);
                clear.CancelAfter(TimeSpan.FromSeconds(1));
                try { await transport.SendTypingAsync(current, ticket!, false, clear.Token).ConfigureAwait(false); }
                catch (Exception error) when (WechatILinkClient.IsTransportError(error)) { }
            }
        }
    }

    private static string? DeliveryError(WechatDeliveryState? delivery) => delivery switch
    {
        Unknown => UnknownDelivery,
        Failed => FailedDelivery,
        _ => null
    };

    private sealed class Reply(WechatBot owner, WechatBindingLease binding, string context, CancellationToken lifetime) : IWechatReply
    {
        private readonly SemaphoreSlim ordering = new(1);

        public Task<WechatDeliveryState> SendTextAsync(string text, CancellationToken cancellationToken = default) => DeliverAsync(async token =>
        {
            var result = Failed;
            foreach (var chunk in WechatMessageFormatter.TextChunks(text))
            {
                result = await owner.transport.SendTextAsync(binding, context, chunk, token).ConfigureAwait(false);
                if (result != Sent) break;
            }
            return result;
        }, cancellationToken);

        public Task<WechatDeliveryState> SendMediaAsync(WechatMediaKind kind, string fileName, string mediaType, byte[] content,
            CancellationToken cancellationToken = default) => DeliverAsync(token =>
            owner.transport.SendMediaAsync(binding, context, kind, fileName, mediaType, content, token), cancellationToken);

        private async Task<WechatDeliveryState> DeliverAsync(Func<CancellationToken, Task<WechatDeliveryState>> send, CancellationToken token)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(binding.Token, lifetime, token);
            WechatDeliveryState result;
            try
            {
                await ordering.WaitAsync(linked.Token).ConfigureAwait(false);
                try { result = await send(linked.Token).ConfigureAwait(false); }
                finally { ordering.Release(); }
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested) { result = Cancelled; }
            catch (Exception error) when (error is ArgumentException or InvalidDataException or RegexMatchTimeoutException) { result = Failed; }
            if (result != Cancelled) owner.UpdateStatus(binding, value => value with { LastDelivery = result, Error = DeliveryError(result) });
            return result;
        }
    }
}
