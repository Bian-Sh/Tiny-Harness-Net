namespace TinyHarness.WeChat;

public enum WechatBindStatus { Unknown, Wait, Scanned, Confirmed, Expired }
public enum WechatConnection { Unbound, Ready, Polling, Faulted }
public enum WechatDeliveryState { Sent, Failed, Unknown, Cancelled }
public enum WechatMediaKind { Image, File }

public sealed record WechatBinding(Guid Id, string BotToken, string PeerId, string BotId, string BaseUrl, DateTimeOffset BoundAt)
{
    public override string ToString() => "微信绑定（受保护凭据）";
}

public sealed record WechatQrCode(string Code, string ImageContent)
{
    public override string ToString() => "微信绑定二维码";
}

public sealed record WechatQrStatus(WechatBindStatus Status, WechatBinding? Binding);

public sealed record WechatBotStatus(WechatConnection Connection, string? PeerId = null,
    WechatDeliveryState? LastDelivery = null, string? Error = null);

public sealed record WechatMessage(Guid BindingId, string MessageId, string PeerId, string Text,
    IReadOnlyList<WechatAttachment> Attachments);

public sealed record WechatAttachment(WechatMediaKind Kind, string FileName, string MediaType, byte[]? Content, string? Error = null);

/// <summary>只允许回复此条入站消息，不提供主动向其它对端发送的权限。</summary>
public interface IWechatReply
{
    Task<WechatDeliveryState> SendTextAsync(string text, CancellationToken cancellationToken = default);

    Task<WechatDeliveryState> SendMediaAsync(WechatMediaKind kind, string fileName, string mediaType, byte[] content,
        CancellationToken cancellationToken = default);
}

public sealed record WechatState(WechatBinding? Binding, string Cursor, IReadOnlyList<string> SeenMessageIds)
{
    public static WechatState Empty { get; } = new(null, "", []);

    public override string ToString() => "微信接收状态（受保护凭据）";
}

/// <summary>宿主负责选择存储位置、保密方式，以及只让一个工作者写入同一份状态。</summary>
public interface IWechatStateStore
{
    Task<WechatState> LoadAsync(CancellationToken cancellationToken);
    Task SaveAsync(WechatState state, CancellationToken cancellationToken);
}

public sealed class WechatProtocolException(int? code = null) : Exception("微信服务未返回合法的成功响应。")
{
    public int? Code { get; } = code;
}
