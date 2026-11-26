using System.Text.Json;
using System.Text.Json.Nodes;
using TinyHarness.Configuration;
using TinyHarness.Core;
using static TinyHarness.OpenAI.NativeProtocolTools;
using static TinyHarness.OpenAI.OpenAiAdapter;

namespace TinyHarness.OpenAI;

/// <summary>读取 Responses 和 Messages 的原生事件；输出与工具只使用协议确认的成功终态。</summary>
internal sealed class NativeProtocolResponse(bool anthropic, IReadOnlyList<ToolDefinition> definitions, CredentialGuard credentials, bool legacyPlain)
{
    private sealed class Item(string kind)
    {
        internal readonly string Kind = kind;
        internal string? Id, Phase;
        internal bool Announced, Closed, PhaseSeen;
        internal JsonObject? Opaque;
    }

    private readonly SortedDictionary<int, Item> items = [];
    private readonly Dictionary<string, int> ids = new(StringComparer.Ordinal);
    private readonly ProtocolTextStream text = new(credentials.CreateRedactor(), false);
    private readonly ProtocolTextStream reasoning = new(credentials.CreateRedactor(), true);
    private readonly NativeProtocolTools tools = new(definitions, credentials);
    private bool completed, sawAnthropicStart;
    private string? anthropicStop;

    internal IReadOnlyList<ModelEvent> Read(JsonElement root, bool streaming)
    {
        CheckFailure(root);
        if (streaming)
        {
            var type = String(root, "type") ?? throw InvalidResponse();
            if (type == "ping") return [];
            if (completed) throw InvalidResponse();
            if (anthropic) ReadAnthropicEvent(type, root);
            else ReadResponseEvent(type, root);
        }
        else if (anthropic)
        {
            if (String(root, "type") is not (null or "message") || String(root, "role") is not (null or "assistant")) throw InvalidResponse();
            var blocks = Property(root, "content");
            if (blocks.ValueKind != JsonValueKind.Array || blocks.GetArrayLength() > 64) throw InvalidResponse();
            anthropicStop = String(root, "stop_reason");
            var legacy = legacyPlain && IsLegacyPlain(root) && blocks.EnumerateArray().All(block => LegacyText(block, "text"));
            if (anthropicStop is not ("end_turn" or "stop_sequence" or "tool_use") && !legacy) throw Incomplete();
            for (var i = 0; i < blocks.GetArrayLength(); i++) ReadAnthropicBlock(i, blocks[i], true);
            completed = true;
        }
        else
        {
            var output = Property(root, "output");
            var legacy = legacyPlain && IsLegacyPlain(root) && output.ValueKind == JsonValueKind.Array && output.EnumerateArray().All(item =>
                IsLegacyPlain(item) && String(item, "type") == "message" && Property(item, "content") is { ValueKind: JsonValueKind.Array } parts &&
                parts.EnumerateArray().All(part => LegacyText(part, "output_text")));
            if (String(root, "status") != "completed" && !legacy) throw Incomplete();
            ReadResponseFull(root, true);
            completed = true;
        }
        var events = new List<ModelEvent>();
        reasoning.Emit(events);
        text.Emit(events);
        return events;
    }

    internal IReadOnlyList<ModelEvent> Finish(ModelRequest request, ModelProfile model, ProtocolContinuation? continuation)
    {
        if (!completed || anthropic && (anthropicStop == "tool_use") != tools.HasCalls || !tools.HasCalls && !text.HasText)
            throw Incomplete();
        if (items.Values.Any(item => item.Announced && !item.Closed)) throw Incomplete();
        var calls = tools.Finish();
        if (continuation is not null && calls.Length > 0) Capture(request, model, continuation, calls);
        var events = new List<ModelEvent>();
        reasoning.Emit(events, true);
        text.Emit(events, true);
        events.AddRange(calls.Select(call => new ToolRequested(call)));
        return events;
    }

    private void ReadAnthropicEvent(string type, JsonElement root)
    {
        var index = OptionalIndex(root, "index") ?? 0;
        if (index >= 64) throw InvalidResponse();
        switch (type)
        {
            case "message_start":
                if (sawAnthropicStart || String(Property(root, "message"), "role") is not (null or "assistant")) throw InvalidResponse();
                sawAnthropicStart = true;
                break;
            case "content_block_start":
                if (anthropicStop is not null || items.ContainsKey(index)) throw InvalidResponse();
                ReadAnthropicBlock(index, Property(root, "content_block"), false);
                break;
            case "content_block_delta":
                if (anthropicStop is not null) throw InvalidResponse();
                var delta = Property(root, "delta");
                var kind = String(delta, "type");
                if (kind == "text_delta")
                {
                    var block = Track(index, "text");
                    if (block.Closed) throw InvalidResponse();
                    text.Append(index, 0, RequiredString(delta, "text"));
                }
                else if (kind == "input_json_delta")
                {
                    RequireAnthropic(index, "tool_use");
                    tools.AnthropicArguments(index, delta);
                }
                else if (kind is "thinking_delta" or "signature_delta")
                {
                    var block = RequireAnthropic(index, "thinking");
                    var field = kind == "thinking_delta" ? "thinking" : "signature";
                    var value = RequiredString(delta, field);
                    var opaque = block.Opaque ?? throw InvalidResponse();
                    var combined = (opaque[field]?.GetValue<string>() ?? "") + value;
                    if (combined.Length > ProtocolContinuation.MaxPayload) throw InvalidResponse();
                    opaque[field] = combined;
                    if (field == "thinking") reasoning.Append(index, 0, value);
                }
                else throw InvalidResponse();
                break;
            case "content_block_stop":
                if (!items.TryGetValue(index, out var item) || item.Closed) throw InvalidResponse();
                item.Closed = true;
                if (item.Kind == "text") text.Close(index, 0);
                else if (item.Kind == "thinking") reasoning.Close(index, 0);
                else if (item.Kind == "tool_use") tools.CloseAnthropic(index);
                break;
            case "message_delta":
                var stop = String(Property(root, "delta"), "stop_reason");
                if (stop is not (null or "end_turn" or "stop_sequence" or "tool_use")) throw Incomplete();
                if (stop is not null)
                {
                    if (anthropicStop is not null) throw InvalidResponse();
                    anthropicStop = stop;
                }
                break;
            case "message_stop":
                completed = true;
                break;
        }
    }

    private void ReadAnthropicBlock(int index, JsonElement value, bool closed)
    {
        var kind = RequiredString(value, "type");
        var item = Track(index, kind);
        item.Announced = true;
        item.Closed = closed;
        switch (kind)
        {
            case "text": text.Snapshot(index, 0, RequiredString(value, "text"), closed); break;
            case "tool_use": tools.AnthropicBlock(value, index, closed); break;
            case "thinking":
                item.Opaque = Opaque(value);
                reasoning.Snapshot(index, 0, RequiredString(value, "thinking"), closed);
                break;
            case "redacted_thinking": item.Opaque = Opaque(value); break;
            default: throw InvalidResponse();
        }
    }

    private Item RequireAnthropic(int index, string kind) =>
        items.TryGetValue(index, out var item) && item.Kind == kind && !item.Closed ? item : throw InvalidResponse();

    private void ReadResponseEvent(string type, JsonElement root)
    {
        switch (type)
        {
            case "response.output_item.added":
            case "response.output_item.done":
                ReadResponseItem(OptionalIndex(root, "output_index") ?? throw InvalidResponse(), Property(root, "item"), type.EndsWith(".done", StringComparison.Ordinal));
                break;
            case "response.function_call_arguments.delta":
            case "response.function_call_arguments.done":
                tools.ResponsesArguments(root, type.EndsWith(".delta", StringComparison.Ordinal));
                break;
            case "response.output_text.delta":
            case "response.output_text.done":
            case "response.content_part.added":
            case "response.content_part.done":
            case "response.reasoning_summary_text.delta":
            case "response.reasoning_summary_text.done":
            case "response.reasoning_summary_part.added":
            case "response.reasoning_summary_part.done":
                ReadResponseText(type, root);
                break;
            case "response.completed":
                var full = Property(root, "response");
                if (HasValue(full))
                {
                    CheckFailure(full);
                    if (String(full, "status") != "completed") throw Incomplete();
                    ReadResponseFull(full, tools.HasCalls);
                }
                else if (tools.HasCalls) throw Incomplete();
                completed = true;
                break;
            case "response.refusal.delta":
            case "response.refusal.done":
                throw Incomplete();
        }
    }

    private void ReadResponseText(string type, JsonElement root)
    {
        var summary = type.StartsWith("response.reasoning_", StringComparison.Ordinal);
        var id = String(root, "item_id");
        var index = OptionalIndex(root, "output_index") ?? (id is not null && ids.TryGetValue(id, out var known) ? known : 0);
        var item = Track(index, summary ? "reasoning" : "message", id);
        var part = OptionalIndex(root, summary ? "summary_index" : "content_index") ?? 0;
        var stream = summary ? reasoning : text;
        var delta = type.EndsWith(".delta", StringComparison.Ordinal);
        var closed = type.EndsWith(".done", StringComparison.Ordinal);
        if (item.Closed && delta) throw InvalidResponse();
        if (type.Contains("_part.", StringComparison.Ordinal))
        {
            var value = Property(root, "part");
            if (String(value, "type") != (summary ? "summary_text" : "output_text")) throw InvalidResponse();
            stream.Snapshot(index, part, RequiredString(value, "text"), closed);
        }
        else if (delta) stream.Append(index, part, RequiredString(root, "delta"));
        else stream.Snapshot(index, part, RequiredString(root, "text"), true);
    }

    private void ReadResponseFull(JsonElement root, bool requireOutput)
    {
        var output = Property(root, "output");
        if (output.ValueKind == JsonValueKind.Undefined && !requireOutput) return;
        if (output.ValueKind != JsonValueKind.Array || output.GetArrayLength() > 192 || items.Keys.Any(index => index >= output.GetArrayLength()))
            throw InvalidResponse();
        for (var i = 0; i < output.GetArrayLength(); i++) ReadResponseItem(i, output[i], true);
    }

    private void ReadResponseItem(int index, JsonElement value, bool closed)
    {
        var kind = RequiredString(value, "type");
        var item = Track(index, kind, String(value, "id"));
        if (item.Closed && !closed) throw InvalidResponse();
        if (closed && String(value, "status") is not (null or "completed")) throw Incomplete();
        item.Announced = true;
        if (kind == "function_call") tools.ResponsesItem(value, index, closed);
        else if (kind is "message" or "reasoning")
        {
            if (kind == "message")
            {
                if (String(value, "role") is not (null or "assistant")) throw InvalidResponse();
                if (Property(value, "phase").ValueKind != JsonValueKind.Undefined)
                {
                    var phase = String(value, "phase");
                    if (phase is not (null or "commentary" or "final_answer") || item.PhaseSeen && item.Phase != phase) throw InvalidResponse();
                    item.PhaseSeen = true;
                    item.Phase = phase;
                }
                ReadResponseParts(value, index, "content", "output_text", text, closed);
            }
            else
            {
                ReadResponseParts(value, index, "summary", "summary_text", reasoning, closed);
                if (closed) item.Opaque = Opaque(value);
            }
        }
        else throw InvalidResponse();
        item.Closed |= closed;
    }

    private static void ReadResponseParts(JsonElement item, int index, string field, string type, ProtocolTextStream stream, bool closed)
    {
        var parts = Property(item, field);
        if (!HasValue(parts))
        {
            if (closed && stream.Parts(index).Length > 0) throw InvalidResponse();
            return;
        }
        if (parts.ValueKind != JsonValueKind.Array || parts.GetArrayLength() > 64 || closed && stream.Parts(index).Any(part => part.Key >= parts.GetArrayLength()))
            throw InvalidResponse();
        for (var i = 0; i < parts.GetArrayLength(); i++)
        {
            var part = parts[i];
            if (String(part, "type") != type) throw InvalidResponse();
            stream.Snapshot(index, i, RequiredString(part, "text"), closed);
        }
    }

    private Item Track(int index, string kind, string? id = null)
    {
        if (!items.TryGetValue(index, out var item))
        {
            if (items.Count >= 192) throw InvalidResponse();
            items.Add(index, item = new(kind));
        }
        if (item.Kind != kind) throw InvalidResponse();
        if (id is not null)
        {
            if (!OpenAiPayload.ValidId(id) || item.Id is not null && item.Id != id || ids.TryGetValue(id, out var previous) && index != previous)
                throw InvalidResponse();
            ids[id] = index;
            item.Id = id;
        }
        return item;
    }

    private void Capture(ModelRequest request, ModelProfile model, ProtocolContinuation continuation, ToolCall[] calls)
    {
        var replay = new JsonArray();
        var textBlocks = new List<string>();
        var remaining = new Queue<ToolCall>(calls);
        var opaqueCount = 0;
        foreach (var (index, item) in items)
        {
            switch (item.Kind)
            {
                case "function_call":
                case "tool_use":
                    if (!remaining.TryDequeue(out var call)) throw InvalidResponse();
                    replay.Add(anthropic ? OpenAiPayload.AnthropicTool(call) : OpenAiPayload.ResponseTool(call));
                    break;
                case "text":
                    var visible = text.Part(index, 0);
                    textBlocks.Add(visible);
                    if (visible.Length > 0) replay.Add(new JsonObject { ["type"] = "text", ["text"] = visible });
                    break;
                case "message":
                    var content = new JsonArray();
                    foreach (var (_, part) in text.Parts(index))
                    {
                        textBlocks.Add(part);
                        content.Add(new JsonObject { ["type"] = "output_text", ["text"] = part });
                    }
                    if (content.Count == 0) break;
                    var message = new JsonObject { ["type"] = "message", ["role"] = "assistant", ["content"] = content };
                    if (item.Phase is not null) message["phase"] = item.Phase;
                    if (item.Id is not null) message["id"] = item.Id;
                    replay.Add(message);
                    break;
                case "thinking":
                case "redacted_thinking":
                case "reasoning":
                    var opaque = item.Opaque ?? throw InvalidResponse();
                    ValidateOpaque(item.Kind, opaque);
                    replay.Add(opaque.DeepClone());
                    opaqueCount++;
                    break;
            }
        }
        var thinking = request.Thinking ?? model.DefaultThinking ?? "default";
        if (remaining.Count != 0 || anthropic && opaqueCount == 0 && thinking is not ("default" or "off")) throw InvalidResponse();
        var raw = replay.ToJsonString();
        using var json = JsonDocument.Parse(raw);
        if (credentials.Contains(string.Concat(textBlocks)) || credentials.Contains(json.RootElement))
        {
            // 带签名的块不能改写；普通文本可只重放宿主已脱敏的副本。
            if (opaqueCount > 0) throw InvalidResponse();
            return;
        }
        if (raw.Length > ProtocolContinuation.MaxPayload) throw InvalidResponse();
        continuation.Issue(request, calls, string.Concat(textBlocks), raw);
    }

    private static void ValidateOpaque(string kind, JsonObject value)
    {
        var allowed = kind switch
        {
            "thinking" => new[] { "type", "thinking", "signature" },
            "redacted_thinking" => ["type", "data"],
            _ => ["type", "id", "summary", "encrypted_content", "status", "content"]
        };
        var proof = kind switch { "thinking" => "signature", "redacted_thinking" => "data", _ => "encrypted_content" };
        if (value.Any(pair => !allowed.Contains(pair.Key, StringComparer.Ordinal)) || value[proof] is not JsonValue field ||
            !field.TryGetValue<string>(out var text) || string.IsNullOrWhiteSpace(text)) throw InvalidResponse();
        if (kind != "reasoning") return;
        if (value["id"] is not JsonValue id || !id.TryGetValue<string>(out var identity) || !OpenAiPayload.ValidId(identity) ||
            value["summary"] is not JsonArray summary || !ValidParts(summary, "summary_text") ||
            value["content"] is { } content && (content is not JsonArray parts || !ValidParts(parts, "reasoning_text"))) throw InvalidResponse();
    }

    private static bool ValidParts(JsonArray parts, string type) => parts.Count <= 64 && parts.All(part => part is JsonObject obj &&
        obj.Count == 2 && obj["type"] is JsonValue kind && kind.TryGetValue<string>(out var name) && name == type &&
        obj["text"] is JsonValue text && text.TryGetValue<string>(out var value) && value.Length <= ProtocolContinuation.MaxPayload);

    private static JsonObject Opaque(JsonElement value)
    {
        var raw = value.GetRawText();
        if (raw.Length > ProtocolContinuation.MaxPayload) throw InvalidResponse();
        try { return JsonNode.Parse(raw) as JsonObject ?? throw InvalidResponse(); }
        catch (JsonException) { throw InvalidResponse(); }
    }

    private static void CheckFailure(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || HasValue(Property(root, "error")) || String(root, "type") == "error") throw InvalidResponse();
        if (String(root, "type") is "response.failed" or "response.incomplete" || String(root, "status") is "failed" or "incomplete") throw Incomplete();
    }

    private static string RequiredString(JsonElement root, string name) => String(root, name) ?? throw InvalidResponse();
    private static bool LegacyText(JsonElement part, string type) => IsLegacyPlain(part) && String(part, "type") == type &&
        Property(part, "text").ValueKind == JsonValueKind.String;
    private static ProviderRequestException Incomplete() => new(ProviderRequestFailure.Incomplete);
}
