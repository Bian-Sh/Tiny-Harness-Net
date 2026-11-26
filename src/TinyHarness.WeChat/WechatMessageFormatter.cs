using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace TinyHarness.WeChat;

public sealed record WechatFormattedMessage(string Text, IReadOnlyList<string> ImageResourceKeys);

/// <summary>按正文位置替换宿主提供的图片引用，保留其它 Markdown 源码。</summary>
public static class WechatMessageFormatter
{
    internal const int MaxTextLength = 60000;
    private const int ChunkByteLimit = 16 * 1024;
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().UseAdvancedExtensions().Build();
    private static readonly TimeSpan PatternLimit = TimeSpan.FromSeconds(1);
    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;
    private static readonly Regex MarkdownLink = new(@"!?\[(?<label>[^\]\r\n]*)\]\((?<url>[^\s)]+)(?:\s+[^)]*)?\)", Options, PatternLimit);
    private static readonly Regex Url = new(@"\b[a-z][a-z0-9+.-]*://[^\s<>\]\)]+", Options, PatternLimit);
    private static readonly Regex LocalPath = new("(?<![a-z0-9])(?:[a-z]:[\\\\/]|\\\\\\\\|\\.{1,2}[\\\\/])[^\\s<>\\)\"']+", Options, PatternLimit);
    private static readonly IReadOnlyDictionary<string, string> NoResources = new Dictionary<string, string>();

    public static WechatFormattedMessage Format(string markdown, IReadOnlyDictionary<string, string> resources,
        Func<int, string> figureText, string missingText)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        ArgumentNullException.ThrowIfNull(resources);
        ArgumentNullException.ThrowIfNull(figureText);
        ArgumentException.ThrowIfNullOrWhiteSpace(missingText);
        if (markdown.Length > MaxTextLength) throw new ArgumentException("微信正文超过安全上限。", nameof(markdown));
        var document = Markdown.Parse(markdown, Pipeline);
        var replacements = document.Descendants<LinkInline>()
            .Where(node => node.IsImage && node.Url?.StartsWith("wechat-media:", StringComparison.OrdinalIgnoreCase) == true)
            .Select(node => (node.Span.Start, End: node.Span.End + 1, Key: resources.GetValueOrDefault(node.Url!)))
            .OrderBy(node => node.Start);
        var images = new List<string>();
        var output = new StringBuilder(markdown.Length);
        var offset = 0;
        foreach (var replacement in replacements)
        {
            if (replacement.Start < offset || replacement.End > markdown.Length || replacement.End <= replacement.Start)
                throw new InvalidDataException("图片节点的正文范围无效。");
            var label = missingText;
            if (replacement.Key is { } key)
            {
                if (key.Length is < 1 or > 64 || !key.All(char.IsAsciiHexDigit)) throw new InvalidDataException("受控图片身份无效。");
                var index = images.IndexOf(key);
                if (index < 0) { index = images.Count; images.Add(key); }
                label = figureText(index + 1);
                if (!WechatInboundParser.IsSafeValue(label, 256)) throw new InvalidDataException("图片编号文字无效。");
            }
            output.Append(markdown, offset, replacement.Start - offset).Append(label);
            offset = replacement.End;
        }
        output.Append(markdown, offset, markdown.Length - offset);
        if (output.Length > MaxTextLength) throw new ArgumentException("微信正文超过安全上限。", nameof(markdown));
        return new(output.ToString(), images.AsReadOnly());
    }

    internal static IEnumerable<string> TextChunks(string markdown)
    {
        var text = Format(markdown, NoResources, number => $"图{number}", "图片不可用").Text;
        text = MarkdownLink.Replace(text, match => IsPublicUrl(match.Groups["url"].Value) ? match.Value : match.Groups["label"].Value);
        text = Url.Replace(text, match => IsPublicUrl(match.Value) ? match.Value : "");
        text = LocalPath.Replace(text, "").Trim();
        var start = 0;
        var offset = 0;
        var size = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (size + rune.Utf8SequenceLength > ChunkByteLimit)
            {
                yield return text[start..offset];
                start = offset;
                size = 0;
            }
            size += rune.Utf8SequenceLength;
            offset += rune.Utf16SequenceLength;
        }
        if (start < text.Length) yield return text[start..];
    }

    private static bool IsPublicUrl(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0 ||
            uri.IsLoopback || uri.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)) return false;
        if (!IPAddress.TryParse(uri.Host, out var address)) return uri.Host.Contains('.');
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var bytes = address.GetAddressBytes();
        return bytes.Length == 4 ? bytes[0] is not (0 or 10 or 127) && bytes[0] < 224 &&
            !(bytes[0] == 172 && bytes[1] is >= 16 and <= 31) && !(bytes[0] == 192 && bytes[1] == 168) &&
            !(bytes[0] == 169 && bytes[1] == 254) : !address.IsIPv6LinkLocal && !address.IsIPv6SiteLocal &&
            bytes[0] is not (0 or 0xFC or 0xFD or 0xFF);
    }
}
