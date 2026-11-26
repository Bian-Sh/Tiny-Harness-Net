using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using static TinyHarness.WeChat.WechatInboundParser;

namespace TinyHarness.WeChat;

public sealed partial class WechatILinkClient
{
    private bool IsCdnAddress(string value) => TryCdnAddress(value, out _);

    private bool TryCdnAddress(string value, out Uri? target)
    {
        target = null;
        if (!WechatInboundParser.IsSafeValue(value) || !Uri.TryCreate(value, UriKind.Absolute, out var address) ||
            !SameOrigin(address, cdn) || address.UserInfo.Length != 0 || address.Fragment.Length != 0) return false;
        target = address;
        return true;
    }

    internal async Task<byte[]> DownloadMediaAsync(WechatBindingLease lease, WechatMediaDeclaration media, int limit, CancellationToken token)
    {
        Uri? address;
        if (media.FullUrl is { } fullUrl)
        {
            if (!TryCdnAddress(fullUrl, out address)) throw new InvalidDataException("微信原件只能使用固定 CDN 地址。");
        }
        else address = new(cdn, "/c2c/download?encrypted_query_param=" + WechatMediaCodec.Parameter(media.Query));
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(40));
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        using var response = await StartAsync(request, budget.Token, lease).ConfigureAwait(false);
        CheckResponse(address!, response);
        var data = await ReadLimitedAsync(response.Content, limit + (media.Encrypted ? 16 : 0), budget.Token).ConfigureAwait(false);
        // 入站图片的 mid_size 不一定等于完整密文长度，以实际字节及填充校验为准。
        byte[] plain;
        if (media.Encrypted)
        {
            var key = Convert.FromHexString(media.KeyHex);
            try { plain = WechatMediaCodec.Decrypt(data, key); }
            finally { CryptographicOperations.ZeroMemory(key); CryptographicOperations.ZeroMemory(data); }
        }
        else plain = data;
        if (plain.Length is 0 || plain.Length > limit)
        {
            CryptographicOperations.ZeroMemory(plain);
            throw new InvalidDataException("微信原件大小超出允许范围。");
        }
        return plain;
    }

    internal async Task<WechatDeliveryState> SendMediaAsync(WechatBindingLease lease, string context, WechatMediaKind kind,
        string name, string mediaType, byte[] content, CancellationToken token)
    {
        byte[]? key = null, cipher = null, bytes = null;
        try
        {
            token.ThrowIfCancellationRequested();
            var canonical = WechatMediaRules.FileType(name);
            var isImage = kind == WechatMediaKind.Image;
            if (kind is not (WechatMediaKind.Image or WechatMediaKind.File) || !WechatInboundParser.IsSafeValue(context) ||
                canonical is null || isImage && !canonical.StartsWith("image/", StringComparison.Ordinal) ||
                mediaType is null || !WechatMediaRules.AllowsTypeHint(mediaType, canonical) ||
                content is not { Length: >= 1 and <= WechatMediaCodec.MaxMediaBytes }) return WechatDeliveryState.Failed;
            bytes = content.ToArray();
            if (!WechatMediaRules.MatchesContent(bytes, canonical)) return WechatDeliveryState.Failed;
            key = RandomNumberGenerator.GetBytes(16);
            cipher = WechatMediaCodec.Encrypt(bytes, key);
            var keyHex = Convert.ToHexStringLower(key);
            var fileKey = Guid.NewGuid().ToString("N");
            using var uploadRequest = ApiRequest(HttpMethod.Post, "/ilink/bot/getuploadurl", new()
            {
                ["base_info"] = BaseInfo(), ["filekey"] = fileKey, ["media_type"] = isImage ? 1 : 3, ["to_user_id"] = lease.Binding.PeerId,
                ["rawsize"] = bytes.Length, ["rawfilemd5"] = Convert.ToHexStringLower(MD5.HashData(bytes)), ["filesize"] = cipher.Length,
                ["no_need_thumb"] = true, ["aeskey"] = keyHex
            }, lease.Binding);
            var target = await SendJsonAsync(uploadRequest, RequestBudget, token, lease).ConfigureAwait(false);
            RequireSuccess(target);
            Uri? uploadUri;
            if (Text(target["upload_full_url"]) is { Length: > 0 } full)
            {
                if (!TryCdnAddress(full, out uploadUri) || uploadUri?.AbsolutePath != "/c2c/upload") throw new WechatProtocolException();
            }
            else uploadUri = new(cdn, "/c2c/upload?encrypted_query_param=" + WechatMediaCodec.Parameter(Text(target["upload_param"])) + "&filekey=" + fileKey);
            using var upload = new HttpRequestMessage(HttpMethod.Post, uploadUri) { Content = new ByteArrayContent(cipher) };
            upload.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(TimeSpan.FromSeconds(40));
            using var uploaded = await StartAsync(upload, budget.Token, lease).ConfigureAwait(false);
            CheckResponse(uploadUri!, uploaded);
            if (!uploaded.Headers.TryGetValues("x-encrypted-param", out var parameters) ||
                parameters.SingleOrDefault() is not { } download || !WechatInboundParser.IsSafeValue(download)) throw new WechatProtocolException();

            var payload = new JsonObject
            {
                ["media"] = new JsonObject
                {
                    ["encrypt_query_param"] = download, ["aes_key"] = Convert.ToBase64String(Encoding.ASCII.GetBytes(keyHex)), ["encrypt_type"] = 1
                }
            };
            if (isImage) payload["mid_size"] = cipher.Length;
            else
            {
                payload["file_name"] = name;
                payload["len"] = bytes.Length.ToString(CultureInfo.InvariantCulture);
            }
            return await SendItemAsync(lease, context, fileKey,
                new JsonObject { ["type"] = isImage ? 2 : 4, [isImage ? "image_item" : "file_item"] = payload }, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || lease.Token.IsCancellationRequested)
        {
            return WechatDeliveryState.Cancelled;
        }
        catch (Exception error) when (IsTransportError(error) || error is CryptographicException)
        {
            return WechatDeliveryState.Failed;
        }
        finally
        {
            if (key is not null) CryptographicOperations.ZeroMemory(key);
            if (cipher is not null) CryptographicOperations.ZeroMemory(cipher);
            if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
        }
    }
}
