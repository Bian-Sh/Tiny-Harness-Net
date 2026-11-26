using System.Security.Cryptography;
using System.Text;

namespace TinyHarness.WeChat;

/// <summary>iLink CDN 固定使用 AES-128-ECB/PKCS7；不用于保护本地凭据。</summary>
internal static class WechatMediaCodec
{
    internal const int MaxMediaBytes = 20 * 1024 * 1024;

    internal static byte[] Encrypt(byte[] plain, byte[] key)
    {
        if (plain.Length is < 1 or > MaxMediaBytes) throw new InvalidDataException("微信媒体大小无效。");
        using var aes = Create(key);
        return aes.EncryptEcb(plain, PaddingMode.PKCS7);
    }

    internal static byte[] Decrypt(byte[] cipher, byte[] key)
    {
        if (cipher.Length is < 16 or > MaxMediaBytes + 16 || cipher.Length % 16 != 0)
            throw new InvalidDataException("微信媒体密文大小无效。");
        using var aes = Create(key);
        var plain = aes.DecryptEcb(cipher, PaddingMode.PKCS7);
        if (plain.Length is < 1 or > MaxMediaBytes) throw new InvalidDataException("微信媒体原件大小无效。");
        return plain;
    }

    private static Aes Create(byte[] key)
    {
        if (key.Length != 16) throw new InvalidDataException("微信媒体密钥长度无效。");
        var aes = Aes.Create();
        aes.Key = key;
        return aes;
    }

    internal static string Parameter(string value) => WechatInboundParser.IsSafeValue(value) ? Uri.EscapeDataString(value) :
        throw new InvalidDataException("微信 CDN 参数无效。");
}

internal static class WechatMediaRules
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly Dictionary<string, string> FileTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = "image/png", [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".webp"] = "image/webp",
        [".bmp"] = "image/bmp", [".gif"] = "image/gif", [".tif"] = "image/tiff", [".tiff"] = "image/tiff",
        [".heic"] = "image/heic", [".heif"] = "image/heif", [".avif"] = "image/avif", [".pdf"] = "application/pdf",
        [".txt"] = "text/plain", [".text"] = "text/plain", [".log"] = "text/plain",
        [".md"] = "text/markdown", [".markdown"] = "text/markdown", [".mdown"] = "text/markdown", [".mkd"] = "text/markdown",
        [".csv"] = "text/csv", [".tsv"] = "text/tab-separated-values", [".json"] = "application/json",
        [".jsonl"] = "application/x-ndjson", [".ndjson"] = "application/x-ndjson", [".xml"] = "application/xml",
        [".yaml"] = "application/yaml", [".yml"] = "application/yaml", [".toml"] = "application/toml", [".ini"] = "text/plain",
        [".cfg"] = "text/plain", [".conf"] = "text/plain", [".properties"] = "text/plain", [".rst"] = "text/plain",
        [".adoc"] = "text/plain", [".org"] = "text/plain", [".tex"] = "application/x-tex", [".sql"] = "application/sql",
        [".srt"] = "application/x-subrip", [".vtt"] = "text/vtt"
    };

    internal static string? FileType(string? name)
    {
        if (name is not { Length: > 0 and <= 200 } || name[^1] is '.' or ' ' ||
            name.Any(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c))) return null;
        var stem = name.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        if (stem.Length == 0 || stem is "AUX" or "CON" or "NUL" or "PRN" or "CONIN$" or "CONOUT$" ||
            stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
            "0123456789\u00B9\u00B2\u00B3".Contains(stem[3])) return null;
        return FileTypes.GetValueOrDefault(Path.GetExtension(name));
    }

    internal static bool AllowsTypeHint(string hint, string canonical) => hint.Length <= 100 && !hint.Any(char.IsControl) &&
        (hint.Length == 0 || hint.Equals(canonical, StringComparison.OrdinalIgnoreCase) ||
            hint.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase));

    internal static bool MatchesContent(byte[] bytes, string canonical)
    {
        if (bytes.Length is < 1 or > WechatMediaCodec.MaxMediaBytes) return false;
        if (canonical.StartsWith("image/", StringComparison.Ordinal)) return ImageType(bytes)?.Type == canonical;
        if (canonical == "application/pdf") return bytes.AsSpan().StartsWith("%PDF-"u8);
        if (bytes.AsSpan().Contains((byte)0)) return false;
        try { _ = StrictUtf8.GetCharCount(bytes); return true; }
        catch (DecoderFallbackException) { return false; }
    }

    internal static (string Type, string Extension)? ImageType(ReadOnlySpan<byte> data)
    {
        if (data.StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A })) return ("image/png", ".png");
        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF) return ("image/jpeg", ".jpg");
        if (data.StartsWith("GIF87a"u8) || data.StartsWith("GIF89a"u8)) return ("image/gif", ".gif");
        if (data.Length >= 12 && data.StartsWith("RIFF"u8) && data[8..].StartsWith("WEBP"u8)) return ("image/webp", ".webp");
        if (data.Length >= 14 && data.StartsWith("BM"u8)) return ("image/bmp", ".bmp");
        if (data.StartsWith("II\u002A\0"u8) || data.StartsWith("MM\0\u002A"u8)) return ("image/tiff", ".tiff");
        if (data.Length < 12 || !data[4..].StartsWith("ftyp"u8)) return null;
        var brand = data[8..12];
        if (brand.SequenceEqual("avif"u8) || brand.SequenceEqual("avis"u8)) return ("image/avif", ".avif");
        if (brand.SequenceEqual("heic"u8) || brand.SequenceEqual("heix"u8) || brand.SequenceEqual("hevc"u8) || brand.SequenceEqual("hevx"u8))
            return ("image/heic", ".heic");
        if (brand.SequenceEqual("mif1"u8) || brand.SequenceEqual("msf1"u8)) return ("image/heif", ".heif");
        return null;
    }
}
