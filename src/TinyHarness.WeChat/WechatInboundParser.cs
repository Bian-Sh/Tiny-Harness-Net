using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TinyHarness.WeChat;

internal sealed record WechatMediaDeclaration(string Query, string KeyHex, int? Size, string? FullUrl, bool Encrypted);
internal sealed record WechatInboundAttachment(WechatMediaKind Kind, string Name, string MediaType, WechatMediaDeclaration? Media);
internal sealed record WechatInbound(string MessageId, string PeerId, string ContextToken, string Text, IReadOnlyList<WechatInboundAttachment> Attachments);
internal sealed record WechatUpdates(string Cursor, IReadOnlyList<WechatInbound> Messages, bool TimedOut = false);

/// <summary>只认当前消息中的条目，不从时间和正文猜消息身份，也不递归读取引用中的媒体。</summary>
internal static class WechatInboundParser
{
    private static readonly string[] ReferenceFields = ["ref_msg", "ref_item", "quote_item", "reference_item", "reply_item", "quoted"];
    private static readonly string[] ItemFields = ["text_item", "image_item", "file_item"];

    internal static WechatInbound? ParseMessage(JsonObject message, Func<string, bool> isCdnAddress)
    {
        if (Number(message["message_type"]) != 1 || message.ContainsKey("message_state") && Number(message["message_state"]) != 2 ||
            HasReference(message) || message["item_list"] is not JsonArray { Count: >= 1 and <= 100 } items) return null;
        var id = ReadIdentity(message["message_id"]);
        var peer = Text(message["from_user_id"]);
        var context = Text(message["context_token"]);
        if (id.Length == 0 || !IsSafeValue(peer, 512) || !IsSafeValue(context)) return null;
        if (message["create_time_ms"] is { } timestamp && (timestamp is not JsonValue time ||
            !time.TryGetValue<long>(out var milliseconds) || milliseconds is < -62135596800000 or > 253402300799999)) return null;

        var text = new StringBuilder();
        var attachments = new List<WechatInboundAttachment>();
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i] is not JsonObject item || HasReference(item) || item.ContainsKey("item_list") ||
                item.ContainsKey("msg_id") && ReadIdentity(item["msg_id"]).Length == 0 ||
                item.ContainsKey("is_completed") && (item["is_completed"] is not JsonValue completed ||
                    !completed.TryGetValue<bool>(out var flag) || !flag)) return null;
            var kind = item.ContainsKey("type") ? Number(item["type"]) : item.ContainsKey("file_item") ? 4 : item.ContainsKey("image_item") ? 2 : 1;
            var field = kind switch { 1 => "text_item", 2 => "image_item", 4 => "file_item", _ => "" };
            if (field.Length == 0 || ItemFields.Any(name => name != field && item.ContainsKey(name)) ||
                item.Any(property => property.Key.EndsWith("_item", StringComparison.Ordinal) && !ItemFields.Contains(property.Key))) return null;
            if (kind == 1)
            {
                if (item[field] is not JsonObject body || HasReference(body) || body["text"] is not JsonValue scalar ||
                    !scalar.TryGetValue<string>(out var content) || text.Length + content.Length > WechatMessageFormatter.MaxTextLength) return null;
                text.Append(content);
            }
            else if (kind == 2)
            {
                var name = "image-" + (i + 1).ToString(CultureInfo.InvariantCulture);
                var media = item[field] is JsonObject image ? ParseMedia(image, true, isCdnAddress) : null;
                attachments.Add(new(WechatMediaKind.Image, name, "", media));
            }
            else
            {
                var file = item[field] as JsonObject;
                var name = Text(file?["file_name"]);
                var mime = Text(file?["mime_type"]);
                var canonical = WechatMediaRules.FileType(name);
                var media = file is not null && canonical is not null && (!file.ContainsKey("mime_type") ||
                    file["mime_type"] is JsonValue hint && hint.TryGetValue<string>(out _) &&
                    WechatMediaRules.AllowsTypeHint(mime, canonical)) ? ParseMedia(file, false, isCdnAddress) : null;
                attachments.Add(new(WechatMediaKind.File, canonical is null ? "微信文件" : name, canonical ?? "", media));
            }
        }
        var joined = text.ToString();
        return string.IsNullOrWhiteSpace(joined) && attachments.Count == 0 ? null : new(id, peer, context, joined, attachments.AsReadOnly());
    }

    private static WechatMediaDeclaration? ParseMedia(JsonObject body, bool image, Func<string, bool> isCdnAddress)
    {
        if (HasReference(body) || body["media"] is not JsonObject media || HasReference(media)) return null;
        var query = Text(media["encrypt_query_param"]);
        var address = media.ContainsKey("full_url") ? Text(media["full_url"]) : null;
        var encryptType = Number(media["encrypt_type"]);
        if (media.ContainsKey("encrypt_query_param") && !IsSafeValue(query) ||
            address is not null && (!IsSafeValue(address) || !isCdnAddress(address)) ||
            query.Length == 0 && address is null || media.ContainsKey("encrypt_type") && encryptType is not (0 or 1)) return null;

        var sizeField = image ? "mid_size" : "len";
        var size = Number(body[sizeField]);
        if (!image && size is null && int.TryParse(Text(body[sizeField]), NumberStyles.None, CultureInfo.InvariantCulture, out var length)) size = length;
        if (body.ContainsKey(sizeField) && (size is null or <= 0 || size > WechatMediaCodec.MaxMediaBytes + (image ? 16 : 0))) return null;

        var plainHex = image && body.ContainsKey("aeskey") ? Text(body["aeskey"]) : null;
        var encodedHex = media.ContainsKey("aes_key") ? FromBase64Key(Text(media["aes_key"])) : null;
        if (plainHex is not null && (plainHex.Length != 32 || !plainHex.All(char.IsAsciiHexDigit)) ||
            media.ContainsKey("aes_key") && encodedHex is null ||
            plainHex is not null && encodedHex is not null && !string.Equals(plainHex, encodedHex, StringComparison.OrdinalIgnoreCase)) return null;
        var hex = plainHex ?? encodedHex;
        if (hex is null) return image && encryptType == 0 ? new(query, "", size, address, false) : null;
        return encryptType == 0 ? null : new(query, hex, size, address, true);
    }

    private static string? FromBase64Key(string value)
    {
        if (!IsSafeValue(value, 64)) return null;
        byte[] bytes;
        try { bytes = Convert.FromBase64String(value); }
        catch (FormatException) { return null; }
        try
        {
            return bytes.Length switch
            {
                16 => Convert.ToHexString(bytes),
                32 when bytes.All(value => char.IsAsciiHexDigit((char)value)) => Encoding.ASCII.GetString(bytes),
                _ => null
            };
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal static bool IsSafeValue(string? value, int limit = 8192) => value is not null && value.Length <= limit &&
        !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);

    internal static bool ValidIdentity(string? value) => IsSafeValue(value, 256);

    internal static string ReadIdentity(JsonNode? value)
    {
        if (value is not JsonValue scalar) return "";
        if (scalar.TryGetValue<string>(out var text)) return ValidIdentity(text) ? text : "";
        if (scalar.GetValueKind() != JsonValueKind.Number) return "";
        // 保留无符号 64 位 ID 的原始词法，不经浮点数或有符号整数转换。
        var raw = scalar.ToJsonString();
        return ulong.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0 ? raw : "";
    }

    internal static int? Number(JsonNode? value) => value is JsonValue number && number.TryGetValue<int>(out var result) ? result : null;

    internal static string Text(JsonNode? value) => value is JsonValue text && text.TryGetValue<string>(out var result) ? result ?? "" : "";

    private static bool HasReference(JsonObject value) => ReferenceFields.Any(field => value[field] is not null);
}
