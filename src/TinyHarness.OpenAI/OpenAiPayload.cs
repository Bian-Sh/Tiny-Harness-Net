using System.Text.Json;
using System.Text.Json.Nodes;
using TinyHarness.Configuration;
using TinyHarness.Core;

namespace TinyHarness.OpenAI;

internal static class OpenAiPayload
{
    internal static JsonObject Create(string format, ModelProfile model, ModelRequest request,
        Func<ChatMessage, int, JsonArray?>? continuation = null)
    {
        if (request.Model != model.Model || request.Thinking is { } level && model.Capabilities.ThinkingLevels?.Contains(level) != true)
            throw InvalidInput();

        var chat = format == OpenAiAdapter.ProtocolId;
        var responses = format == OpenAiResponsesAdapter.ProtocolId;
        var anthropic = format == AnthropicMessagesAdapter.ProtocolId;
        var messages = new JsonArray();
        if (chat && !string.IsNullOrWhiteSpace(request.Instructions)) messages.Add(Message("system", request.Instructions));
        var pending = new HashSet<string>(StringComparer.Ordinal);
        var seenCalls = new HashSet<string>(StringComparer.Ordinal);
        long imageBytes = 0;
        for (var index = 0; index < request.Messages.Count; index++)
        {
            var message = request.Messages[index];
            if (message.IsPartial) continue;
            if (message.Role == ChatRole.Tool)
            {
                if (!model.Capabilities.Tools) continue;
                if (message.ToolCallId is null || !pending.Remove(message.ToolCallId) || message.ToolCalls?.Count > 0 || message.Attachments?.Count > 0)
                    throw InvalidInput();
                // 按协议构造工具输出；Anthropic 要求相邻结果处在同一条 user 消息。
                if (responses) messages.Add(new JsonObject { ["type"] = "function_call_output", ["call_id"] = message.ToolCallId, ["output"] = message.Text });
                else if (anthropic)
                {
                    var block = new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = message.ToolCallId, ["content"] = message.Text };
                    if (messages.LastOrDefault() is JsonObject previous && previous["role"]?.GetValue<string>() == "user" &&
                        previous["content"] is JsonArray prior && prior.FirstOrDefault()?["type"]?.GetValue<string>() == "tool_result") prior.Add(block);
                    else messages.Add(new JsonObject { ["role"] = "user", ["content"] = new JsonArray(block) });
                }
                else
                {
                    var tool = Message("tool", message.Text);
                    tool["tool_call_id"] = message.ToolCallId;
                    messages.Add(tool);
                }
                continue;
            }
            if (pending.Count > 0 || message.ToolCallId is not null) throw InvalidInput();
            if (message.Role is not (ChatRole.User or ChatRole.Assistant)) throw InvalidInput();
            var user = message.Role == ChatRole.User;
            var entry = Message(user ? "user" : "assistant", message.Text);
            var content = new JsonArray();
            if (!anthropic || message.Text.Length > 0)
                content.Add(new JsonObject { ["type"] = responses ? user ? "input_text" : "output_text" : "text", ["text"] = message.Text });
            if (message.Attachments is { Count: > 0 } attachments)
            {
                if (!model.Capabilities.Images || !user || attachments.Count > ChatAttachment.MaxCountPerMessage)
                    throw InvalidInput();
                foreach (var attachment in attachments)
                {
                    imageBytes += attachment.Content.Length;
                    if (attachment.MediaType is not ("image/png" or "image/jpeg" or "image/webp" or "image/gif") ||
                        attachment.Content.Length == 0 || imageBytes > 50_000_000) throw InvalidInput();
                    var encoded = Convert.ToBase64String(attachment.Content);
                    if (anthropic) content.Add(new JsonObject { ["type"] = "image", ["source"] = new JsonObject
                    {
                        ["type"] = "base64", ["media_type"] = attachment.MediaType, ["data"] = encoded
                    } });
                    else
                    {
                        var data = $"data:{attachment.MediaType};base64,{encoded}";
                        content.Add(responses ? new JsonObject { ["type"] = "input_image", ["image_url"] = data }
                            : new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = data } });
                    }
                }
            }
            if (!chat || message.Attachments?.Count > 0) entry["content"] = content;

            var toolCalls = new JsonArray();
            if (message.ToolCalls is { Count: > 0 } calls)
            {
                if (user || calls.Count > 8) throw InvalidInput();
                if (model.Capabilities.Tools)
                {
                    foreach (var call in calls)
                    {
                        if (!ValidId(call.Id) || !ValidName(call.Name) || !IsObject(call.ArgumentsJson) || !seenCalls.Add(call.Id)) throw InvalidInput();
                        pending.Add(call.Id);
                        if (anthropic) content.Add(AnthropicTool(call));
                        else if (responses) toolCalls.Add(ResponseTool(call));
                        else toolCalls.Add(new JsonObject { ["id"] = call.Id, ["type"] = "function", ["function"] = new JsonObject
                        {
                            ["name"] = call.Name, ["arguments"] = call.ArgumentsJson
                        } });
                    }
                    if (continuation?.Invoke(message, index) is { } replay)
                    {
                        if (anthropic) messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = replay });
                        else if (responses) foreach (var block in replay) messages.Add(block?.DeepClone());
                        continue;
                    }
                    if (chat) entry["tool_calls"] = toolCalls;
                }
                else if (string.IsNullOrEmpty(message.Text)) continue;
            }
            if (!responses || toolCalls.Count == 0 || message.Text.Length > 0) messages.Add(entry);
            if (responses) foreach (var call in toolCalls) messages.Add(call?.DeepClone());
        }
        if (pending.Count != 0) throw InvalidInput();
        var payload = new JsonObject { ["model"] = model.Model, ["stream"] = true, [responses ? "input" : "messages"] = messages };
        if (chat) payload["stream_options"] = new JsonObject { ["include_usage"] = true };
        if (anthropic) { payload["system"] = request.Instructions ?? ""; payload["max_tokens"] = 32768; }
        if (responses) { payload["instructions"] = request.Instructions ?? ""; payload["store"] = false; }
        var thinking = request.Thinking ?? model.DefaultThinking ?? "default";
        if (anthropic)
        {
            var mode = ThinkingCapabilities.GetControlMode(format, model);
            if (!ThinkingCapabilities.GetCandidates(format, mode).Contains(thinking)) throw InvalidInput();
            if (thinking == "off") payload["thinking"] = new JsonObject { ["type"] = "disabled" };
            else if (thinking != "default" && mode == "effort")
            {
                payload["thinking"] = new JsonObject { ["type"] = "adaptive" };
                payload["output_config"] = new JsonObject { ["effort"] = thinking };
            }
            else if (thinking != "default") payload["thinking"] = new JsonObject { ["type"] = "enabled",
                ["budget_tokens"] = thinking switch { "low" => 2048, "medium" => 8192, _ => 16384 } };
        }
        else if (responses)
        {
            var reasoning = new JsonObject();
            if (thinking != "default") reasoning["effort"] = thinking == "off" ? "none" : thinking;
            if (thinking != "off") reasoning["summary"] = "auto";
            payload["reasoning"] = reasoning;
        }
        else if (thinking != "default") payload["reasoning_effort"] = thinking == "off" ? "none" : thinking;
        if (model.Capabilities.Tools && request.Tools.Count > 0)
        {
            var tools = new JsonArray();
            var names = new HashSet<string>(StringComparer.Ordinal);
            if (request.Tools.Count > 64) throw InvalidInput();
            foreach (var definition in request.Tools)
            {
                if (!ValidName(definition.Name) || !names.Add(definition.Name) || !IsObject(definition.InputSchemaJson)) throw InvalidInput();
                var schema = new JsonObject
                {
                    ["name"] = definition.Name, ["description"] = definition.Description,
                    [anthropic ? "input_schema" : "parameters"] = JsonNode.Parse(definition.InputSchemaJson)
                };
                if (responses) { schema["type"] = "function"; schema["strict"] = false; }
                tools.Add(chat ? new JsonObject { ["type"] = "function", ["function"] = schema } : schema);
            }
            payload["tools"] = tools;
            if (responses) payload["include"] = new JsonArray("reasoning.encrypted_content");
        }
        return payload;
    }

    internal static JsonObject ResponseTool(ToolCall call) => new()
    { ["type"] = "function_call", ["call_id"] = call.Id, ["name"] = call.Name, ["arguments"] = call.ArgumentsJson };

    internal static JsonObject AnthropicTool(ToolCall call) => new()
    { ["type"] = "tool_use", ["id"] = call.Id, ["name"] = call.Name, ["input"] = JsonNode.Parse(call.ArgumentsJson) };

    private static JsonObject Message(string role, string text) => new() { ["role"] = role, ["content"] = text };
    internal static bool ValidId(string value) => value.Length is > 0 and <= 128 && !value.Any(character => char.IsControl(character) || char.IsWhiteSpace(character));
    internal static bool ValidName(string value) => value.Length is > 0 and <= 64 && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');
    internal static bool IsObject(string value)
    {
        if (value.Length is 0 or > 32 * 1024) return false;
        try { using var document = JsonDocument.Parse(value); return document.RootElement.ValueKind == JsonValueKind.Object; }
        catch (JsonException) { return false; }
    }
    private static ProviderRequestException InvalidInput() => new(ProviderRequestFailure.InvalidInput);
}
