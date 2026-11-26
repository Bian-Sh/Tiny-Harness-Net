using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using TinyHarness.Configuration;
using TinyHarness.Core;

namespace TinyHarness.OpenAI;

/// <summary>原生续传仅限签发客户端和当前工具轮。密文、签名不进入公开事件或会话历史。</summary>
internal sealed class ProtocolContinuation
{
    internal const int MaxPayload = 262_144;
    private sealed record ReplayEntry(Guid? Conversation, Guid? Turn, string? Thinking, string Prefix, ToolCall[] Calls, string Text, string Wire);
    private readonly ConditionalWeakTable<ToolCall, ReplayEntry> issued = new();
    private readonly HashSet<(Guid? Conversation, Guid? Turn, string CallId)> required = [];
    internal Guid ClientSessionId { get; } = Guid.NewGuid();

    internal void Issue(ModelRequest request, ToolCall[] calls, string text, string wire)
    {
        var entry = new ReplayEntry(request.ConversationId, request.TurnId, request.Thinking, Fingerprint(request, request.Messages.Count), calls, text, wire);
        lock (required)
        {
            if (required.Count + calls.Length > 64 || calls.Any(call => required.Contains((entry.Conversation, entry.Turn, call.Id))))
                throw OpenAiAdapter.InvalidResponse();
            issued.Add(calls[0], entry);
            foreach (var call in calls) required.Add((entry.Conversation, entry.Turn, call.Id));
        }
    }

    internal JsonArray? Replay(ModelRequest request, ChatMessage message, int index)
    {
        if (message.ToolCalls is not { Count: > 0 } calls) return null;
        if (!issued.TryGetValue(calls[0], out var entry))
        {
            lock (required)
                if (calls.Any(call => required.Contains((request.ConversationId, request.TurnId, call.Id)))) throw Invalid();
            return null;
        }
        if (entry.Conversation != request.ConversationId || entry.Turn != request.TurnId) return null;
        if (entry.Thinking != request.Thinking || entry.Prefix != Fingerprint(request, index) || entry.Text != message.Text || entry.Calls.Length != calls.Count ||
            entry.Calls.Where((call, position) => !ReferenceEquals(call, calls[position])).Any()) throw Invalid();
        return JsonNode.Parse(entry.Wire) as JsonArray ?? throw Invalid();
    }

    private static string Fingerprint(ModelRequest request, int count)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            request.Model, request.Instructions, request.Tools,
            Messages = request.Messages.Take(count).Where(message => !message.IsPartial)
        });
        try { return Convert.ToHexString(SHA256.HashData(bytes)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static ProviderRequestException Invalid() => new(ProviderRequestFailure.InvalidInput);
}
