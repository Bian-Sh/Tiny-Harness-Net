using System.Text;
using System.Text.Json;
using TinyHarness.Configuration;

namespace TinyHarness.OpenAI;

internal sealed class CredentialGuard(ProviderConnection connection)
{
    private readonly string[] secrets = new[] { connection.ApiKey, connection.ProxyPassword }.Where(value => value.Length > 0)
        .Distinct(StringComparer.Ordinal).OrderByDescending(value => value.Length).ToArray();

    internal bool Contains(string text) => secrets.Any(secret => text.Contains(secret, StringComparison.Ordinal));

    // 工具参数会被 JSON 解码。必须同时检查序列化文本、对象键和解码后的值。
    internal bool Contains(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => value.EnumerateObject().Any(property => Contains(property.Name) || Contains(property.Value)),
        JsonValueKind.Array => value.EnumerateArray().Any(Contains),
        JsonValueKind.String => Contains(value.GetString()!),
        _ => Contains(value.GetRawText())
    };

    internal bool SafeArguments(string json)
    {
        if (json.Length is 0 or > 32 * 1024 || Contains(json)) return false;
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object && !Contains(document.RootElement);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException) { return false; }
    }

    internal Redactor CreateRedactor()
    {
        const string label = "密钥已隐藏";
        if (!Contains(label) && !secrets.Any(secret => secret.Contains('[') || secret.Contains(']'))) return new(secrets, $"[{label}]");
        // 替换标记与原文相邻时也不能拼出另一组凭据；两端用不会出现在任何凭据中的字元。
        var padding = '\u25a0';
        while (secrets.Any(secret => secret.Contains(padding))) padding++;
        return new(secrets, Contains(label) ? padding.ToString() : $"{padding}{label}{padding}");
    }

    internal sealed class Redactor(string[] secrets, string replacement)
    {
        private string pending = "";

        internal string Push(string text)
        {
            if (text.Length == 0) return "";
            var input = pending + text;
            var output = new StringBuilder();
            var offset = 0;
            while (offset < input.Length)
            {
                var first = input.Length;
                var length = 0;
                foreach (var secret in secrets)
                {
                    var index = input.IndexOf(secret, offset, StringComparison.Ordinal);
                    if (index < 0 || index >= first) continue;
                    first = index;
                    length = secret.Length;
                }
                if (length == 0) break;
                output.Append(input, offset, first - offset).Append(replacement);
                offset = first + length;
            }
            // 只保留尚未匹配的末尾前缀。先消化完整匹配，以免两个凭据的重叠破坏屏蔽。
            var tail = 0;
            foreach (var secret in secrets)
                for (var size = Math.Min(secret.Length - 1, input.Length - offset); size > tail; size--)
                    if (secret.AsSpan().StartsWith(input.AsSpan(input.Length - size), StringComparison.Ordinal)) { tail = size; break; }
            output.Append(input, offset, input.Length - offset - tail);
            pending = tail == 0 ? "" : input[^tail..];
            return output.ToString();
        }

        internal string Flush() => pending;
    }
}
