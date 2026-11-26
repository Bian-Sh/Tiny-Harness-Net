using System.Text;
using System.Text.Json;
using TinyHarness.Core;
using static TinyHarness.OpenAI.OpenAiAdapter;

namespace TinyHarness.OpenAI;

/// <summary>原生工具事件的索引、上游别名和调用 ID 必须一致。</summary>
internal sealed class NativeProtocolTools(IReadOnlyList<ToolDefinition> tools, CredentialGuard credentials)
{
    private readonly Dictionary<int, Pending> indices = [];
    private readonly Dictionary<string, Pending> aliases = new(StringComparer.Ordinal);
    private readonly List<Pending> calls = [];
    private const int MaxArguments = 32 * 1024;
    internal bool HasCalls => calls.Count > 0;

    private sealed class Pending
    {
        internal int? Index;
        internal string? Alias, Id, Name;
        internal readonly StringBuilder Arguments = new();
        internal bool HasDelta, Closed;
    }

    internal void ResponsesItem(JsonElement item, int index, bool complete)
    {
        var pending = Find(index, String(item, "id"), String(item, "call_id"), String(item, "name"));
        Snapshot(pending, String(item, "arguments"), complete);
    }

    internal void ResponsesArguments(JsonElement item, bool delta)
    {
        var pending = Find(OptionalIndex(item, "output_index"), String(item, "item_id"), null, String(item, "name"));
        if (delta) Append(pending, String(item, "delta"));
        else Snapshot(pending, String(item, "arguments"), true);
    }

    internal void AnthropicBlock(JsonElement block, int index, bool complete)
    {
        var pending = Find(index, null, String(block, "id"), String(block, "name"));
        var input = Property(block, "input");
        if (input.ValueKind != JsonValueKind.Object) throw InvalidResponse();
        Snapshot(pending, input.GetRawText(), complete);
    }

    internal void AnthropicArguments(int index, JsonElement delta)
    {
        if (!indices.TryGetValue(index, out var pending)) throw InvalidResponse();
        Append(pending, String(delta, "partial_json"));
    }

    internal void CloseAnthropic(int index)
    {
        if (!indices.TryGetValue(index, out var pending) || pending.Closed) throw InvalidResponse();
        pending.Closed = true;
    }

    internal ToolCall[] Finish()
    {
        var result = new List<ToolCall>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var call in calls.OrderBy(call => call.Index ?? int.MaxValue))
        {
            var arguments = call.Arguments.ToString();
            if (!call.Closed || call.Id is not { } id || call.Name is not { } name || !ids.Add(id) || !credentials.SafeArguments(arguments))
                throw InvalidResponse();
            result.Add(new(id, name, arguments));
        }
        return result.ToArray();
    }

    private Pending Find(int? index, string? alias, string? id, string? name)
    {
        if (tools.Count == 0 || index is < 0 or > 4095) throw InvalidResponse();
        Pending? call = null;
        if (index is { } i) indices.TryGetValue(i, out call);
        foreach (var key in new[] { alias, id })
        {
            if (key is null) continue;
            if (!OpenAiPayload.ValidId(key) || credentials.Contains(key)) throw InvalidResponse();
            if (!aliases.TryGetValue(key, out var known)) continue;
            if (call is not null && call != known) throw InvalidResponse();
            call = known;
        }
        if (call is null)
        {
            if (calls.Count >= 8 || index is null && alias is null && id is null) throw InvalidResponse();
            calls.Add(call = new());
        }
        if (index is { } numeric)
        {
            if (call.Index is { } previous && previous != numeric) throw InvalidResponse();
            call.Index = numeric;
            indices[numeric] = call;
        }
        if (alias is not null)
        {
            if (call.Alias is not null && call.Alias != alias) throw InvalidResponse();
            aliases[alias] = call;
            call.Alias = alias;
        }
        if (id is not null)
        {
            if (call.Id is not null && call.Id != id) throw InvalidResponse();
            aliases[id] = call;
            call.Id = id;
        }
        if (name is not null)
        {
            if (call.Name is not null && call.Name != name || !OpenAiPayload.ValidName(name) || credentials.Contains(name) || !tools.Any(tool => tool.Name == name))
                throw InvalidResponse();
            call.Name = name;
        }
        return call;
    }

    private static void Snapshot(Pending call, string? value, bool complete)
    {
        if (value is not null)
        {
            if (value.Length > MaxArguments || !value.StartsWith(call.Arguments.ToString(), StringComparison.Ordinal) ||
                call.Closed && value.Length != call.Arguments.Length) throw InvalidResponse();
            call.Arguments.Clear().Append(value);
        }
        call.Closed |= complete;
    }

    private static void Append(Pending call, string? value)
    {
        if (value is null || call.Closed) throw InvalidResponse();
        if (value.Length == 0) return;
        if (!call.HasDelta) { call.Arguments.Clear(); call.HasDelta = true; }
        if (call.Arguments.Length + value.Length > MaxArguments) throw InvalidResponse();
        call.Arguments.Append(value);
    }

    internal static string? String(JsonElement root, string name)
    {
        var value = Property(root, name);
        return !HasValue(value) ? null : value.GetStringOrNull() ?? throw InvalidResponse();
    }

    internal static int? OptionalIndex(JsonElement root, string name)
    {
        var field = Property(root, name);
        if (!HasValue(field)) return null;
        return field.ValueKind == JsonValueKind.Number && field.TryGetInt32(out var index) && index is >= 0 and <= 4095
            ? index : throw InvalidResponse();
    }
}
