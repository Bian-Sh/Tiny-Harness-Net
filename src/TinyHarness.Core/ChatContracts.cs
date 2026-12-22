using System.Text.Json;
using System.Text.Json.Serialization;

namespace TinyHarness.Core;

public sealed record ModelSelection(string ProviderId, string Model, string? Thinking = null);
public sealed record ModelCapabilities(bool Images = false, bool Tools = false, IReadOnlyList<string>? ThinkingLevels = null, bool TextFiles = false);
public sealed record ModelOption(ModelSelection Selection, string Label, ModelCapabilities Capabilities);
public sealed record ModelBinding(ModelSelection Selection, IChatModel Client, ModelCapabilities Capabilities);

public sealed record ChatAttachment(string Name, string MediaType, byte[] Content)
{
    public const int MaxBytesPerMessage = 12 * 1024 * 1024;
    public const int MaxCountPerMessage = 6;

    public static bool IsImage(string mediaType) => mediaType is "image/png" or "image/jpeg" or "image/gif" or "image/webp" or "image/bmp";
    public static bool IsText(string mediaType) => mediaType is "text/plain" or "text/markdown" or "text/csv" or "application/json";
}

public enum ChatRole { User, Assistant, Tool }

public sealed record ChatMessage(ChatRole Role, string Text, IReadOnlyList<ChatAttachment>? Attachments = null,
    string? Thinking = null, IReadOnlyList<ToolCall>? ToolCalls = null, string? ToolCallId = null,
    string? DisplayTitle = null, bool IsPartial = false, Guid? TurnId = null);

public sealed record ToolDefinition(string Name, string Description, string InputSchemaJson);
public sealed record ToolCall(string Id, string Name, string ArgumentsJson);
public sealed record ChatTool(ToolDefinition Definition, Func<JsonElement, CancellationToken, Task<string>> Execute)
{
    public bool RequiresSkill { get; init; }
}

public sealed record ModelRequest(string Model, string? Thinking, IReadOnlyList<ChatMessage> Messages,
    IReadOnlyList<ToolDefinition> Tools, string? Instructions = null, Guid? ConversationId = null, Guid? TurnId = null);

public interface IChatModel
{
    IAsyncEnumerable<ModelEvent> StreamAsync(ModelRequest request, CancellationToken cancellationToken);
}

/// <summary>仅用于允许呈现给用户的错误；适配器不得传入服务端响应、凭据或原始异常消息。</summary>
public sealed class ChatModelException(string safeMessage) : Exception(safeMessage);

public abstract record ModelEvent;
public sealed record TextDelta(string Text) : ModelEvent;
public sealed record ThinkingDelta(string Text) : ModelEvent;
public sealed record ToolRequested(ToolCall Call) : ModelEvent;

public enum TurnState { Idle, Running, AwaitingUser, Completed, Stopped, Failed }

public sealed record ConversationSnapshot(Guid Id, string Title, string Source, DateTimeOffset UpdatedAt, ModelSelection Selection,
    IReadOnlyList<ChatMessage> Messages, TurnState State, AskQuestion? PendingQuestion = null, string? Error = null, Guid? TurnId = null)
{
    [JsonIgnore]
    public bool IsBusy => State is TurnState.Running or TurnState.AwaitingUser;
}

public sealed record AskQuestion(Guid Id, string Title, string Question, IReadOnlyList<AskField> Fields);
public enum AskKind { Text, Single, Multiple }
public sealed record AskOption(string Id, string Label);
public sealed record AskField(string Id, string Label, AskKind Kind, bool Required, IReadOnlyList<AskOption> Options,
    bool AllowCustom = false, int MaxLength = 1000);
public sealed record AskAnswer(IReadOnlyList<string>? Selected = null, string? Text = null);
public sealed record AskSubmissionResult(bool Accepted, string? Error = null);

public interface IConversationStore
{
    IReadOnlyList<ConversationSnapshot> Load();
    void Save(ConversationSnapshot conversation);
}

public interface IEditableConversationStore : IConversationStore
{
    bool Delete(Guid id);
}
