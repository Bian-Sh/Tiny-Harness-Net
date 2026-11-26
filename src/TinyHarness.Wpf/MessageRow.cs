using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Data;
using TinyHarness.Core;
using TinyHarness.Wpf.Localization;

namespace TinyHarness.Wpf;

internal sealed class MessageRow : INotifyPropertyChanged
{
    private ChatMessage? message;
    private ChatMessage[]? preceding;
    private TurnState state;
    private DateTimeOffset? startedAt, completedAt, activityStartedAt;
    private bool isUser;

    public string DisplayText => message?.Text ?? "";
    public string FinalMarkdown => IsUser ? "" : DisplayText;
    public bool IsUser => isUser;
    public string Role => IsUser ? "user" : "assistant";
    public bool HasText => DisplayText.Length > 0;
    public bool IsStreaming => !IsUser && state is TurnState.Running or TurnState.AwaitingUser;
    public bool CanCopy => !IsStreaming && HasText;
    public bool HasProcess => !IsUser && (IsStreaming || state != TurnState.Idle || ProcessEntries.Count > 0);
    public bool ShowModelActivity => IsStreaming;
    public bool ShowActivityAnimation => state == TurnState.Running;
    public string ActivityKey => state == TurnState.AwaitingUser ? "Chat.WaitingForAnswer" : HasText ? "Chat.ReceivingReply"
        : ProcessEntries.LastOrDefault() is { IsThinking: true, IsRunning: true } ? "Chat.ReceivingAnalysis"
        : ProcessEntries.LastOrDefault() is { IsTool: true, IsRunning: true } ? "Chat.RunningTool" : "Chat.WaitingForModel";
    public bool IsProcessExpanded { get; set; }
    public FrameworkElement? CustomCard { get; private set; }
    public IReadOnlyList<AttachmentView> Attachments { get; private set; } = [];
    public IReadOnlyList<AttachmentView> StandaloneImages { get; private set; } = [];
    public IReadOnlyList<AttachmentView> ConversationAttachments { get; private set; } = [];
    public bool HasStandaloneImages => StandaloneImages.Count > 0;
    public bool HasConversationAttachments => ConversationAttachments.Count > 0;
    public ObservableCollection<ChatSegment> ProcessEntries { get; } = [];
    public SegmentStatus ProcessStatus => state switch
    {
        TurnState.Running => SegmentStatus.Running,
        TurnState.AwaitingUser => SegmentStatus.WaitingForUser,
        TurnState.Failed => SegmentStatus.Failed,
        TurnState.Stopped => SegmentStatus.Cancelled,
        _ => SegmentStatus.Completed
    };
    public bool HasDuration => !IsUser && startedAt.HasValue;
    public string DurationText => HasDuration ? FormatDuration((completedAt ?? DateTimeOffset.UtcNow) - startedAt!.Value) : "";
    public string ActivityDurationText => activityStartedAt is { } start ? FormatDuration(DateTimeOffset.UtcNow - start) : "";
    public DateTimeOffset? Timestamp => IsUser ? startedAt : completedAt;
    public string DisplayTime => Timestamp?.ToLocalTime().ToString("HH:mm", UiText.Culture) ?? UiText.Get("Chat.TimeUnknown");
    public string FullTime => Timestamp?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", UiText.Culture) ?? UiText.Get("Chat.LegacyTimeUnknown");
    public event PropertyChangedEventHandler? PropertyChanged;

    internal void UpdateUser(ChatMessage item, DateTimeOffset? timestamp, Func<ChatMessage, FrameworkElement?>? renderer)
    {
        if (IsUser && ReferenceEquals(message, item) && startedAt == timestamp) return;
        if (!ReferenceEquals(message?.Attachments, item.Attachments))
        {
            Attachments = item.Attachments?.Select(value => new AttachmentView(value)).ToArray() ?? [];
            StandaloneImages = Attachments.Where(item => item.IsImage).ToArray();
            ConversationAttachments = Attachments.Where(item => !item.IsImage).ToArray();
        }
        isUser = true;
        startedAt = timestamp;
        message = item;
        RenderCard(renderer);
        NotifyAll();
    }

    internal void UpdateAssistant(ChatMessage[] turn, TurnState turnState, DateTimeOffset? start, DateTimeOffset? end,
        Func<ChatMessage, FrameworkElement?>? renderer)
    {
        if (!IsUser && state == turnState && startedAt == start && completedAt == end && preceding is not null &&
            preceding.SequenceEqual(turn, ReferenceEqualityComparer.Instance)) return;
        var wasStreaming = IsStreaming;
        var oldActivity = ActivityKey;
        state = turnState;
        isUser = false;
        startedAt = start;
        completedAt = end;
        preceding = turn;
        var final = turn.LastOrDefault() is { Role: ChatRole.Assistant, ToolCalls: null or { Count: 0 } } reply ? reply : null;
        var parts = new List<SegmentData>();
        var results = turn.Where(item => item.Role == ChatRole.Tool && item.ToolCallId is not null)
            .ToLookup(item => item.ToolCallId, StringComparer.Ordinal);
        foreach (var item in turn.Where(item => item.Role == ChatRole.Assistant))
        {
            var streaming = IsStreaming && item.IsPartial;
            if (item.Thinking is { Length: > 0 } thinking)
                parts.Add(new(SegmentKind.Thinking, thinking, streaming ? SegmentStatus.Running : item.IsPartial ? ProcessStatus : SegmentStatus.Completed));
            if (!ReferenceEquals(item, final) && item.Text.Length > 0)
                parts.Add(new(SegmentKind.Text, item.Text, streaming ? SegmentStatus.Running : SegmentStatus.Completed));
            foreach (var call in item.ToolCalls ?? [])
            {
                var result = results[call.Id].LastOrDefault();
                parts.Add(new(SegmentKind.Tool, "", ToolStatus(call, result), call, result));
            }
        }
        for (var index = 0; index < parts.Count; index++)
        {
            if (index == ProcessEntries.Count) ProcessEntries.Add(new());
            ProcessEntries[index].Update(parts[index], renderer);
        }
        while (ProcessEntries.Count > parts.Count) ProcessEntries.RemoveAt(ProcessEntries.Count - 1);
        if (!ReferenceEquals(message, final) || IsStreaming != wasStreaming)
        {
            message = final;
            RenderCard(renderer);
        }
        if (IsStreaming && (!wasStreaming || oldActivity != ActivityKey)) activityStartedAt = DateTimeOffset.UtcNow;
        if (!wasStreaming && IsStreaming) IsProcessExpanded = true;
        if (wasStreaming && state == TurnState.Completed)
        {
            IsProcessExpanded = false;
            foreach (var part in ProcessEntries) part.IsExpanded = false;
        }
        NotifyAll();
    }

    private SegmentStatus ToolStatus(ToolCall call, ChatMessage? result)
    {
        if (result is null) return state switch
        {
            TurnState.AwaitingUser when call.Name == "ask_user" => SegmentStatus.WaitingForUser,
            TurnState.Running => SegmentStatus.Running,
            TurnState.Stopped => SegmentStatus.Cancelled,
            TurnState.Failed => SegmentStatus.Failed,
            _ => SegmentStatus.NotExecuted
        };
        try
        {
            using var document = JsonDocument.Parse(result.Text);
            if (document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String)
                return status.GetString() switch { "cancelled" => SegmentStatus.Cancelled, "error" => SegmentStatus.Failed, _ => SegmentStatus.Completed };
        }
        catch (JsonException) { }
        return SegmentStatus.Completed;
    }

    internal void RenderCard(Func<ChatMessage, FrameworkElement?>? renderer)
    {
        CustomCard = IsStreaming || message is null ? null : Render(message, renderer);
        PropertyChanged?.Invoke(this, new(nameof(CustomCard)));
    }

    internal static FrameworkElement? Render(ChatMessage item, Func<ChatMessage, FrameworkElement?>? renderer)
    {
        try { return renderer?.Invoke(item); }
        catch (Exception) { return null; }
    }

    internal void RefreshElapsed()
    {
        PropertyChanged?.Invoke(this, new(nameof(DurationText)));
        PropertyChanged?.Invoke(this, new(nameof(ActivityDurationText)));
    }

    internal void NotifyAll() => PropertyChanged?.Invoke(this, new(null));

    private static string FormatDuration(TimeSpan duration) => duration.TotalHours >= 1 ? $"{(int)duration.TotalHours}h{duration.Minutes:00}m"
        : duration.TotalMinutes >= 1 ? $"{(int)duration.TotalMinutes}m{duration.Seconds:00}s" : $"{Math.Max(0, (int)duration.TotalSeconds)}s";
}

public enum SegmentStatus { Running, WaitingForUser, Completed, Failed, Cancelled, NotExecuted }
internal enum SegmentKind { Text, Thinking, Tool }
internal sealed record SegmentData(SegmentKind Kind, string Text, SegmentStatus Status, ToolCall? Call = null, ChatMessage? Result = null);
internal sealed record ChatAskAnswer(string Label, string Value, string? ResourceKey = null);

public sealed class ChatSegment : INotifyPropertyChanged
{
    private SegmentData? data;
    private bool isExpanded;
    public string Text => data?.Text ?? "";
    public string DisplayText => Text;
    public SegmentStatus Status => data?.Status ?? SegmentStatus.NotExecuted;
    public bool HasText => Text.Length > 0;
    public bool IsText => data?.Kind == SegmentKind.Text;
    public bool IsThinking => data?.Kind == SegmentKind.Thinking;
    public bool IsTool => data?.Kind == SegmentKind.Tool;
    public bool IsRunning => Status == SegmentStatus.Running;
    public bool IsAskUser => ToolName == "ask_user";
    public string ToolName => data?.Call?.Name ?? "";
    public string DisplayDetail => data?.Result?.Text ?? "";
    public bool HasDetail => DisplayDetail.Length > 0;
    public bool HasAskTranscript => AskAnswers.Count > 0;
    public IReadOnlyList<object> AskAnswers { get; private set; } = [];
    public FrameworkElement? CustomCard { get; private set; }
    public bool IsExpanded
    {
        get => isExpanded;
        set { if (isExpanded != value) { isExpanded = value; PropertyChanged?.Invoke(this, new(nameof(IsExpanded))); } }
    }
    public event PropertyChangedEventHandler? PropertyChanged;

    internal void Update(SegmentData next, Func<ChatMessage, FrameworkElement?>? renderer)
    {
        if (data == next) return;
        var previous = data;
        data = next;
        if (!ReferenceEquals(previous?.Result, next.Result))
        {
            AskAnswers = IsAskUser ? AskTranscript(next.Call!, next.Result) : [];
            RenderCard(renderer);
        }
        if (Text != previous?.Text) PropertyChanged?.Invoke(this, new(nameof(Text)));
        if (Status != previous?.Status) PropertyChanged?.Invoke(this, new(nameof(Status)));
        PropertyChanged?.Invoke(this, new(null));
    }

    internal void RenderCard(Func<ChatMessage, FrameworkElement?>? renderer)
    {
        CustomCard = data?.Result is { } result ? MessageRow.Render(result, renderer) : null;
        PropertyChanged?.Invoke(this, new(nameof(CustomCard)));
    }

    private static IReadOnlyList<ChatAskAnswer> AskTranscript(ToolCall call, ChatMessage? result)
    {
        if (result is null) return [];
        try
        {
            using var request = JsonDocument.Parse(call.ArgumentsJson);
            using var answer = JsonDocument.Parse(result.Text);
            var response = answer.RootElement;
            var question = request.RootElement.GetProperty("question").GetString() ?? "";
            if (response.GetProperty("status").GetString() == "cancelled") return [new(question, "", "Assistant.ToolCancelled")];
            var values = response.GetProperty("values");
            var extras = response.GetProperty("customAnswers");
            var rows = new List<ChatAskAnswer>();
            foreach (var field in request.RootElement.GetProperty("fields").EnumerateArray())
            {
                var id = field.GetProperty("id").GetString()!;
                var label = field.GetProperty("label").GetString() ?? "";
                if (values.TryGetProperty(id, out var value))
                {
                    string ResolveLabel(string key) => field.TryGetProperty("options", out var options)
                        ? options.EnumerateArray().FirstOrDefault(o => o.GetProperty("id").GetString() == key) is { ValueKind: JsonValueKind.Object } option
                            ? option.GetProperty("label").GetString() ?? key : key
                        : key;
                    var display = value.ValueKind == JsonValueKind.Array
                        ? string.Join("、", value.EnumerateArray().Select(item => ResolveLabel(item.GetString() ?? "")))
                        : ResolveLabel(value.GetString() ?? "");
                    rows.Add(new(label, display));
                }
                if (extras.TryGetProperty(id, out var custom)) rows.Add(new(label, custom.GetString() ?? ""));
            }
            return rows;
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException or ArgumentException)
        {
            return [];
        }
    }
}

public sealed class ProcessLabelConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) => values.FirstOrDefault() switch
    {
        ChatAskAnswer item => item.ResourceKey is { } key ? UiText.Get(key) : item.Value,
        "ask_user" => UiText.Get("Assistant.ToolAskUser"),
        SegmentStatus status => UiText.Get(parameter switch
        {
            "process" => "Assistant.Process" + (status switch
            {
                SegmentStatus.Running => "Running",
                SegmentStatus.Completed => "Complete",
                SegmentStatus.Failed => "Failed",
                SegmentStatus.Cancelled => "Stopped",
                _ => "Waiting"
            }),
            _ => "Assistant.Tool" + (status switch
            {
                SegmentStatus.Running => "Running",
                SegmentStatus.WaitingForUser => "Waiting",
                SegmentStatus.Completed => "Complete",
                _ => status.ToString()
            })
        }),
        string text when parameter is "activity" => UiText.Get(text),
        string text => text,
        _ => ""
    };

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is true ? Visibility.Collapsed : Visibility.Visible;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class NullToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is null ? Visibility.Collapsed : Visibility.Visible;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
