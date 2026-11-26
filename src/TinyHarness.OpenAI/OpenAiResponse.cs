using System.Text;
using System.Text.Json;
using TinyHarness.Configuration;
using TinyHarness.Core;
using static TinyHarness.OpenAI.OpenAiAdapter;

namespace TinyHarness.OpenAI;

internal sealed class OpenAiResponse(IReadOnlyList<ToolDefinition> tools, CredentialGuard credentials, bool legacyPlain)
{
    private readonly SortedDictionary<int, ToolParts> calls = [];
    private readonly TextChannel text = new(credentials.CreateRedactor());
    private readonly TextChannel thinking = new(credentials.CreateRedactor());
    private string? terminal;

    internal IReadOnlyList<ModelEvent> Read(JsonElement root, bool streaming)
    {
        if (root.ValueKind != JsonValueKind.Object || HasValue(Property(root, "error"))) throw InvalidResponse();
        var choices = Property(root, "choices");
        if (choices.ValueKind != JsonValueKind.Array) throw InvalidResponse();
        if (choices.GetArrayLength() == 0) return [];
        var choice = choices[0];
        if (choice.ValueKind != JsonValueKind.Object || terminal is not null) throw InvalidResponse();
        var end = String(choice, "finish_reason");
        if (end is not (null or "stop" or "tool_calls")) throw new ProviderRequestException(ProviderRequestFailure.Incomplete);
        var delta = Property(choice, "delta");
        var snapshot = Property(choice, "message");
        if (!streaming && end is null && legacyPlain && IsLegacyPlain(root) && choices.EnumerateArray().All(item =>
            IsLegacyPlain(item) && LegacyMessage(Property(item, "message")))) end = "stop";
        var events = new List<ModelEvent>(2);
        if (streaming && HasValue(delta)) ReadBody(delta, false, events);
        if (HasValue(snapshot)) ReadBody(snapshot, true, events);
        terminal = end;
        return events;
    }

    private void ReadBody(JsonElement body, bool snapshot, List<ModelEvent> events)
    {
        if (body.ValueKind != JsonValueKind.Object || String(body, "role") is not (null or "assistant") ||
            !string.IsNullOrEmpty(String(body, "refusal"))) throw InvalidResponse();
        var primaryThinking = String(body, "reasoning_content");
        var secondaryThinking = String(body, "reasoning");
        if (!string.IsNullOrEmpty(primaryThinking) && !string.IsNullOrEmpty(secondaryThinking) && primaryThinking != secondaryThinking)
            throw InvalidResponse();
        if (thinking.Add(primaryThinking ?? secondaryThinking, snapshot) is { Length: > 0 } reasoning) events.Add(new ThinkingDelta(reasoning));
        if (text.Add(String(body, "content"), snapshot) is { Length: > 0 } content) events.Add(new TextDelta(content));

        var list = Property(body, "tool_calls");
        if (!HasValue(list)) return;
        if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > 8) throw InvalidResponse();
        for (var position = 0; position < list.GetArrayLength(); position++)
        {
            if (tools.Count == 0) throw InvalidResponse();
            var call = list[position];
            var index = Property(call, "index");
            var number = index.ValueKind == JsonValueKind.Number && index.TryGetInt32(out var parsed) ? parsed : snapshot ? position : -1;
            if (number is < 0 or > 7 || String(call, "type") is not (null or "function")) throw InvalidResponse();
            if (!calls.TryGetValue(number, out var parts)) calls[number] = parts = new ToolParts();
            var id = String(call, "id");
            if (!string.IsNullOrEmpty(id))
            {
                if (parts.Id is not null && parts.Id != id || !OpenAiPayload.ValidId(id)) throw InvalidResponse();
                parts.Id = id;
            }
            var function = Property(call, "function");
            Append(parts.Name, String(function, "name"), 64, snapshot);
            Append(parts.Arguments, String(function, "arguments"), 32 * 1024, snapshot);
        }
    }

    private static bool LegacyMessage(JsonElement value) => IsLegacyPlain(value) && String(value, "role") is null or "assistant" &&
        String(value, "reasoning_content") is null && String(value, "reasoning") is null && Property(value, "content").ValueKind == JsonValueKind.String;

    internal IReadOnlyList<ModelEvent> Finish()
    {
        if (terminal is null || (terminal == "tool_calls") != (calls.Count > 0) || calls.Count == 0 && !text.HasText)
            throw new ProviderRequestException(ProviderRequestFailure.Incomplete);
        var items = new List<ModelEvent>();
        if (thinking.Flush() is { Length: > 0 } reasoning) items.Add(new ThinkingDelta(reasoning));
        if (text.Flush() is { Length: > 0 } content) items.Add(new TextDelta(content));
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var call in calls.Values)
        {
            var name = call.Name.ToString();
            var json = call.Arguments.ToString();
            if (call.Id is not { } id || !ids.Add(id) || !tools.Any(tool => tool.Name == name) ||
                credentials.Contains(id) || credentials.Contains(name) || !credentials.SafeArguments(json))
                throw InvalidResponse();
            items.Add(new ToolRequested(new ToolCall(id, name, json)));
        }
        return items;
    }

    private static void Append(StringBuilder target, string? value, int max, bool snapshot)
    {
        if (string.IsNullOrEmpty(value)) return;
        if (snapshot)
        {
            var previous = target.ToString();
            if (!value.StartsWith(previous, StringComparison.Ordinal)) throw InvalidResponse();
            value = value[previous.Length..];
        }
        if (target.Length + value.Length > max) throw InvalidResponse();
        target.Append(value);
    }

    private static string? String(JsonElement node, string name)
    {
        var value = Property(node, name);
        return !HasValue(value) ? null : value.GetStringOrNull() ?? throw InvalidResponse();
    }

    private sealed class ToolParts
    {
        internal string? Id { get; set; }
        internal StringBuilder Name { get; } = new();
        internal StringBuilder Arguments { get; } = new();
    }

    private sealed class TextChannel(CredentialGuard.Redactor redactor)
    {
        private readonly StringBuilder raw = new();
        internal bool HasText { get; private set; }

        internal string Add(string? value, bool snapshot)
        {
            if (string.IsNullOrEmpty(value)) return "";
            var previousLength = raw.Length;
            Append(raw, value, 2_000_000, snapshot);
            var delta = snapshot ? value[previousLength..] : value;
            HasText |= !string.IsNullOrWhiteSpace(delta);
            return redactor.Push(delta);
        }

        internal string Flush() => redactor.Flush();
    }
}
