using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using static TinyHarness.WeChat.WechatInboundParser;

namespace TinyHarness.WeChat;

/// <summary>iLink 扫码、长轮询和投递协议；构造实例不会连接网络。</summary>
public sealed partial class WechatILinkClient
{
    public const string DefaultBaseUrl = "https://ilinkai.weixin.qq.com";
    public const string DefaultCdnUrl = "https://novac2c.cdn.weixin.qq.com";
    private const int MaxJsonBytes = 1024 * 1024;
    private static readonly string[] GroupFields = ["group_id", "room_id", "chatroom_id"];
    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan PollBudget = TimeSpan.FromSeconds(40);
    private static readonly TimeSpan TypingBudget = TimeSpan.FromSeconds(3);
    private static readonly HttpClient ProductionHttp = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = Timeout.InfiniteTimeSpan };

    private readonly HttpClient http;
    private readonly Uri api;
    private readonly Uri cdn;

    public WechatILinkClient() : this(ProductionHttp) { }

    /// <summary>注入测试传输时，请关闭重定向，且不要添加默认认证头。</summary>
    public WechatILinkClient(HttpClient http, Uri? apiBaseUri = null, Uri? cdnBaseUri = null)
    {
        this.http = http ?? throw new ArgumentNullException(nameof(http));
        api = ValidateOrigin(apiBaseUri ?? new(DefaultBaseUrl), DefaultBaseUrl);
        cdn = ValidateOrigin(cdnBaseUri ?? (api.IsLoopback ? api : new(DefaultCdnUrl)), DefaultCdnUrl);
        if (api.IsLoopback != cdn.IsLoopback) throw new ArgumentException("微信协议和 CDN 必须同属正式环境或本机测试环境。");
    }

    public async Task<WechatQrCode> FetchQrCodeAsync(CancellationToken cancellationToken = default)
    {
        using var request = ApiRequest(HttpMethod.Get, "/ilink/bot/get_bot_qrcode?bot_type=3");
        var result = await SendJsonAsync(request, RequestBudget, cancellationToken).ConfigureAwait(false);
        RequireSuccess(result);
        var code = Text(result["qrcode"]);
        var image = Text(result["qrcode_img_content"]);
        return IsSafeValue(code) && IsSafeValue(image, 65536) ? new(code, image) : throw new WechatProtocolException();
    }

    public async Task<WechatQrStatus> PollQrStatusAsync(string code, CancellationToken cancellationToken = default)
    {
        if (!IsSafeValue(code)) throw new ArgumentException("微信二维码身份无效。", nameof(code));
        using var request = ApiRequest(HttpMethod.Get, "/ilink/bot/get_qrcode_status?qrcode=" + Uri.EscapeDataString(code));
        request.Headers.Add("iLink-App-ClientVersion", "1");
        try
        {
            var result = await SendJsonAsync(request, PollBudget, cancellationToken).ConfigureAwait(false);
            RequireSuccess(result);
            var status = Text(result["status"]) switch
            {
                "wait" => WechatBindStatus.Wait,
                "scaned" or "scanned" => WechatBindStatus.Scanned,
                "confirmed" => WechatBindStatus.Confirmed,
                "expired" => WechatBindStatus.Expired,
                _ => WechatBindStatus.Unknown
            };
            if (status != WechatBindStatus.Confirmed) return new(status, null);
            var binding = new WechatBinding(Guid.NewGuid(), Text(result["bot_token"]), Text(result["ilink_user_id"]),
                Text(result["ilink_bot_id"]), result.ContainsKey("baseurl") ? Text(result["baseurl"]) : api.AbsoluteUri,
                DateTimeOffset.UtcNow);
            try { EnsureBindingOrigin(binding); }
            catch (ArgumentException) { throw new WechatProtocolException(); }
            return new(status, binding);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(WechatBindStatus.Unknown, null);
        }
    }

    internal async Task<WechatUpdates> GetUpdatesAsync(WechatBindingLease lease, string cursor, CancellationToken token)
    {
        if (cursor.Length > WechatStateRules.MaxCursorLength) throw new ArgumentException("微信游标无效。", nameof(cursor));
        using var request = ApiRequest(HttpMethod.Post, "/ilink/bot/getupdates", new()
        {
            ["base_info"] = BaseInfo(), ["get_updates_buf"] = cursor
        }, lease.Binding);
        try
        {
            var result = await SendJsonAsync(request, PollBudget, token, lease).ConfigureAwait(false);
            RequireSuccess(result);
            // 历史服务可省略状态字段，但不接受空对象或未知形状。
            if (!result.ContainsKey("ret") && !result.ContainsKey("errcode") && !result.ContainsKey("get_updates_buf") && result["msgs"] is not JsonArray)
                throw new WechatProtocolException();
            if (result.ContainsKey("get_updates_buf"))
            {
                if (result["get_updates_buf"] is not JsonValue value || !value.TryGetValue<string>(out var next) ||
                    next.Length > WechatStateRules.MaxCursorLength) throw new WechatProtocolException();
                cursor = next;
            }
            var messages = new List<WechatInbound>();
            if (result["msgs"] is { } supplied)
            {
                if (supplied is not JsonArray rows) throw new WechatProtocolException();
                foreach (var row in rows)
                {
                    if (row is not JsonObject message) throw new WechatProtocolException();
                    if (IsAuthorizedInput(message, lease.Binding) && ParseMessage(message, IsCdnAddress) is { } input)
                        messages.Add(input);
                }
            }
            return new(cursor, messages.AsReadOnly());
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && !lease.Token.IsCancellationRequested)
        {
            return new(cursor, [], TimedOut: true);
        }
    }

    private static bool IsAuthorizedInput(JsonObject message, WechatBinding binding)
    {
        if (Text(message["from_user_id"]) != binding.PeerId || GroupFields.Any(field => message[field] is { } marked &&
            (marked is not JsonValue value || !value.TryGetValue<string>(out var group) || group.Length > 0))) return false;
        return message["to_user_id"] is not { } recipient || recipient is JsonValue id && id.TryGetValue<string>(out var target) &&
            (target.Length == 0 || binding.BotId.Length == 0 || string.Equals(target, binding.BotId, StringComparison.Ordinal));
    }

    internal Task<WechatDeliveryState> SendTextAsync(WechatBindingLease lease, string context, string text, CancellationToken token) =>
        SendItemAsync(lease, context, Guid.NewGuid().ToString("N"),
            new JsonObject { ["type"] = 1, ["text_item"] = new JsonObject { ["text"] = text } }, token);

    private async Task<WechatDeliveryState> SendItemAsync(WechatBindingLease lease, string context, string deliveryId, JsonObject item,
        CancellationToken token)
    {
        var submitted = false;
        try
        {
            token.ThrowIfCancellationRequested();
            if (!IsSafeValue(context)) return WechatDeliveryState.Failed;
            using var request = ApiRequest(HttpMethod.Post, "/ilink/bot/sendmessage", new()
            {
                ["base_info"] = BaseInfo(), ["msg"] = new JsonObject
                {
                    ["client_id"] = deliveryId, ["context_token"] = context,
                    ["from_user_id"] = "", ["to_user_id"] = lease.Binding.PeerId, ["message_state"] = 2, ["message_type"] = 2,
                    ["item_list"] = new JsonArray(item)
                }
            }, lease.Binding);
            var result = await SendJsonAsync(request, RequestBudget, token, lease, onSubmit: () => submitted = true).ConfigureAwait(false);
            return ParseSendReceipt(result);
        }
        catch (OperationCanceledException) when (!submitted && (token.IsCancellationRequested || lease.Token.IsCancellationRequested))
        {
            return WechatDeliveryState.Cancelled;
        }
        catch (Exception error) when (IsTransportError(error))
        {
            return submitted ? WechatDeliveryState.Unknown : WechatDeliveryState.Failed;
        }
    }

    private static WechatDeliveryState ParseSendReceipt(JsonObject result)
    {
        var hasRet = result.ContainsKey("ret");
        var hasError = result.ContainsKey("errcode");
        var ret = Number(result["ret"]);
        var error = Number(result["errcode"]);
        if (hasRet && ret is null || hasError && error is null || result.ContainsKey("errmsg") &&
            (result["errmsg"] is not JsonValue message || !message.TryGetValue<string>(out _))) return WechatDeliveryState.Unknown;
        if (ret is not null and not 0 || error is not null and not 0) return WechatDeliveryState.Failed;
        if (result.ContainsKey("message_id") && ReadIdentity(result["message_id"]).Length == 0) return WechatDeliveryState.Unknown;
        // 发送接口允许省略零值，只接受已知默认信封，不把任意 HTTP 成功视作已送达。
        var defaultEnvelope = result.All(property => property.Key is "ret" or "errcode" or "errmsg" or "message_id") &&
            Text(result["errmsg"]).Length == 0;
        return hasRet || hasError || defaultEnvelope ? WechatDeliveryState.Sent : WechatDeliveryState.Unknown;
    }

    internal Task<string?> GetTypingTicketAsync(WechatBindingLease lease, string context, CancellationToken token) =>
        RequestTypingAsync(lease, context, null, token);

    internal Task SendTypingAsync(WechatBindingLease lease, string ticket, bool active, CancellationToken token) =>
        RequestTypingAsync(lease, ticket, active, token);

    private async Task<string?> RequestTypingAsync(WechatBindingLease lease, string value, bool? active, CancellationToken token)
    {
        if (!IsSafeValue(value)) throw new ArgumentException("微信输入状态缺少有效的上下文或票据。", nameof(value));
        var isConfig = active is null;
        var body = new JsonObject { ["base_info"] = BaseInfo(), ["ilink_user_id"] = lease.Binding.PeerId };
        if (isConfig) body["context_token"] = value;
        else
        {
            body["typing_ticket"] = value;
            body["status"] = active == true ? 1 : 2;
        }
        using var request = ApiRequest(HttpMethod.Post, isConfig ? "/ilink/bot/getconfig" : "/ilink/bot/sendtyping", body, lease.Binding);
        var result = await SendJsonAsync(request, TypingBudget, token, lease, allowEmpty: !isConfig).ConfigureAwait(false);
        RequireSuccess(result);
        if (isConfig && Number(result["ret"]) != 0 || result.ContainsKey("errmsg") &&
            (result["errmsg"] is not JsonValue message || !message.TryGetValue<string>(out _))) throw new WechatProtocolException();
        if (!isConfig && (result.Any(field => field.Key is not ("ret" or "errcode" or "errmsg")) ||
            !result.ContainsKey("ret") && !result.ContainsKey("errcode") && Text(result["errmsg"]).Length > 0)) throw new WechatProtocolException();
        if (!isConfig || !result.ContainsKey("typing_ticket")) return null;
        if (result["typing_ticket"] is not JsonValue raw || !raw.TryGetValue<string>(out var ticket) ||
            ticket.Length > 0 && !IsSafeValue(ticket)) throw new WechatProtocolException();
        return ticket.Length == 0 ? null : ticket;
    }

    private HttpRequestMessage ApiRequest(HttpMethod method, string path, JsonObject? body = null, WechatBinding? binding = null)
    {
        if (binding is not null) EnsureBindingOrigin(binding);
        var request = new HttpRequestMessage(method, new Uri(api, path));
        if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        if (binding is null) return request;
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", binding.BotToken);
        request.Headers.Add("AuthorizationType", "ilink_bot_token");
        request.Headers.Add("X-WECHAT-UIN", Convert.ToBase64String(Encoding.UTF8.GetBytes(
            ((uint)Random.Shared.NextInt64(0, uint.MaxValue + 1L)).ToString(CultureInfo.InvariantCulture))));
        return request;
    }

    private async Task<JsonObject> SendJsonAsync(HttpRequestMessage request, TimeSpan timeout, CancellationToken token,
        WechatBindingLease? lease = null, bool allowEmpty = false, Action? onSubmit = null)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(timeout);
        var expected = request.RequestUri!;
        using var response = await StartAsync(request, budget.Token, lease, onSubmit).ConfigureAwait(false);
        CheckResponse(expected, response);
        var bytes = await ReadLimitedAsync(response.Content, MaxJsonBytes, budget.Token).ConfigureAwait(false);
        if (allowEmpty && bytes.Length == 0) return new JsonObject();
        try { return JsonNode.Parse(bytes) as JsonObject ?? throw new WechatProtocolException(); }
        catch (JsonException) { throw new WechatProtocolException(); }
    }

    private Task<HttpResponseMessage> StartAsync(HttpRequestMessage request, CancellationToken token, WechatBindingLease? lease,
        Action? onSubmit = null)
    {
        Task<HttpResponseMessage> Send()
        {
            token.ThrowIfCancellationRequested();
            onSubmit?.Invoke();
            return http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        }
        return lease is null ? Send() : lease.Start(Send);
    }

    private static async Task<byte[]> ReadLimitedAsync(HttpContent content, int limit, CancellationToken token)
    {
        if (content.Headers.ContentLength > limit) throw new WechatProtocolException();
        await using var stream = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int count;
        while ((count = await stream.ReadAsync(chunk, token).ConfigureAwait(false)) != 0)
        {
            if (buffer.Length + count > limit) throw new WechatProtocolException();
            buffer.Write(chunk, 0, count);
        }
        return buffer.ToArray();
    }

    private static void CheckResponse(Uri expected, HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode || response.RequestMessage?.RequestUri is { } actual && !actual.Equals(expected))
            throw new WechatProtocolException();
    }

    private static void RequireSuccess(JsonObject result)
    {
        if (result.ContainsKey("ret") && Number(result["ret"]) != 0) throw new WechatProtocolException(Number(result["ret"]));
        if (result.ContainsKey("errcode") && Number(result["errcode"]) != 0) throw new WechatProtocolException(Number(result["errcode"]));
    }

    private static JsonObject BaseInfo() => new() { ["channel_version"] = "1.0.0" };

    internal static bool IsTransportError(Exception error) => error is WechatProtocolException or HttpRequestException or IOException or
        OperationCanceledException or TimeoutException or InvalidDataException or ArgumentException or InvalidOperationException or FormatException;

    internal static void ValidateBinding(WechatBinding binding)
    {
        if (binding.Id == Guid.Empty || !IsSafeValue(binding.BotToken) || !IsSafeValue(binding.PeerId, 512) ||
            binding.BotId is not { Length: <= 512 } || binding.BotId.Any(char.IsControl) ||
            !Uri.TryCreate(binding.BaseUrl, UriKind.Absolute, out var url)) throw new ArgumentException("微信绑定身份或服务地址无效。");
        _ = ValidateOrigin(url, DefaultBaseUrl);
    }

    internal void EnsureBindingOrigin(WechatBinding binding)
    {
        ValidateBinding(binding);
        if (!SameOrigin(new Uri(binding.BaseUrl), api)) throw new ArgumentException("微信绑定不属于当前服务地址。");
    }

    private static Uri ValidateOrigin(Uri value, string officialAddress)
    {
        if (!value.IsAbsoluteUri || value.AbsolutePath != "/" || value.Query.Length != 0 || value.Fragment.Length != 0 || value.UserInfo.Length != 0 ||
            !(SameOrigin(value, new Uri(officialAddress)) || value.IsLoopback && value.Scheme is "http" or "https"))
            throw new ArgumentException("微信服务地址必须为正式 HTTPS 地址或显式本机测试地址。");
        return value;
    }

    private static bool SameOrigin(Uri left, Uri right) => left.Scheme == right.Scheme && left.Port == right.Port &&
        string.Equals(left.IdnHost, right.IdnHost, StringComparison.OrdinalIgnoreCase);
}
