using System.Text;
using System.Text.Json;

namespace TinyHarness.Core;

internal static class AskQuestions
{
    internal const string ToolName = "ask_user";
    internal const string Cancelled = "{\"status\":\"cancelled\",\"reason\":\"user_cancelled\"}";

    internal static readonly ToolDefinition Definition = new(ToolName, "向用户提问并等待确认。仅在缺失信息会影响结果时使用。",
        """
        {"type":"object","required":["title","question","fields"],"additionalProperties":false,"properties":{
          "title":{"type":"string"},"question":{"type":"string"},"fields":{"type":"array","minItems":1,"maxItems":8,"items":{
            "type":"object","required":["id","label","type"],"additionalProperties":false,"properties":{
              "id":{"type":"string"},"label":{"type":"string"},"type":{"enum":["text","single","multiple"]},
              "required":{"type":"boolean"},"allow_custom":{"type":"boolean"},"max_length":{"type":"integer","minimum":1,"maximum":4000},
              "options":{"type":"array","maxItems":20,"items":{"type":"object","required":["id","label"],"additionalProperties":false,
                "properties":{"id":{"type":"string"},"label":{"type":"string"}}}}
            }}}
        }}
        """);

    internal static AskQuestion Parse(JsonElement root)
    {
        var fieldNodes = ReadArray(root.GetProperty("fields"), 1, 8);
        var fields = fieldNodes.Select(field =>
        {
            var kind = ReadString(field, "type", 20) switch
            {
                "text" => AskKind.Text,
                "single" => AskKind.Single,
                "multiple" => AskKind.Multiple,
                _ => throw new FormatException()
            };
            var options = field.TryGetProperty("options", out var optionNode)
                ? ReadArray(optionNode, 0, 20).Select(option => new AskOption(ReadId(option), ReadString(option, "label", 250))).ToArray()
                : [];
            var custom = ReadFlag(field, "allow_custom");
            var maxLength = field.TryGetProperty("max_length", out var limit) ? limit.GetInt32() : 1000;
            if (kind == AskKind.Text ? options.Length != 0 || custom : options.Length == 0) throw new FormatException();
            if (maxLength is < 1 or > 4000 || options.Select(x => x.Id).Distinct(StringComparer.Ordinal).Count() != options.Length)
                throw new FormatException();
            return new AskField(ReadId(field), ReadString(field, "label", 250), kind, ReadFlag(field, "required"), options, custom, maxLength);
        }).ToArray();
        if (fields.Select(x => x.Id).Distinct(StringComparer.Ordinal).Count() != fields.Length) throw new FormatException();
        return new(Guid.NewGuid(), ReadString(root, "title", 150), ReadString(root, "question", 1000), fields);
    }

    internal static AskSubmissionResult Validate(AskQuestion question, IReadOnlyDictionary<string, AskAnswer> answers, out string result)
    {
        result = "";
        if (answers.Count > question.Fields.Count || answers.Keys.Any(key => !question.Fields.Any(field => field.Id == key)))
            return new(false, "答案包含不存在的题目。");
        var values = new Dictionary<string, object>();
        var customAnswers = new Dictionary<string, string>();
        foreach (var field in question.Fields)
        {
            answers.TryGetValue(field.Id, out var answer);
            var selected = answer?.Selected ?? [];
            var text = answer?.Text?.Trim();
            var hasText = !string.IsNullOrEmpty(text);
            if (text?.Length > field.MaxLength) return new(false, $"{field.Label}的文字过长。");
            if (field.Kind == AskKind.Text)
            {
                if (selected.Count != 0) return new(false, $"{field.Label}只接受文字。");
                if (hasText) values[field.Id] = text!;
            }
            else
            {
                if ((hasText && !field.AllowCustom) || selected.Count > field.Options.Count ||
                    (field.Kind == AskKind.Single && selected.Count > 1) ||
                    selected.Distinct(StringComparer.Ordinal).Count() != selected.Count ||
                    selected.Any(id => !field.Options.Any(option => option.Id == id)))
                    return new(false, $"{field.Label}包含无效的选项或补充。");
                if (selected.Count != 0) values[field.Id] = field.Kind == AskKind.Single ? selected[0] : selected.ToArray();
                if (hasText) customAnswers[field.Id] = text!;
            }
            if (field.Required && selected.Count == 0 && !hasText) return new(false, $"请填写{field.Label}。");
        }

        result = JsonSerializer.Serialize(new { status = "submitted", values, customAnswers },
            new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        return Encoding.UTF8.GetByteCount(result) <= 16 * 1024 ? new(true) : new(false, "答案总长度超限。");
    }

    private static JsonElement.ArrayEnumerator ReadArray(JsonElement node, int min, int max)
        => node.ValueKind == JsonValueKind.Array && node.GetArrayLength() >= min && node.GetArrayLength() <= max
            ? node.EnumerateArray() : throw new FormatException();

    private static bool ReadFlag(JsonElement node, string key) => node.TryGetProperty(key, out var value) && value.GetBoolean();

    private static string ReadId(JsonElement node)
    {
        var id = ReadString(node, "id", 64);
        return id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_') ? id : throw new FormatException();
    }

    private static string ReadString(JsonElement node, string key, int max)
        => node.GetProperty(key).GetString() is { } value && !string.IsNullOrWhiteSpace(value) && value.Length <= max
            ? value : throw new FormatException();
}
