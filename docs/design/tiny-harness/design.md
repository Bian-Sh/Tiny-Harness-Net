# Tiny Harness 设计

## 模块边界

`Core` 管理会话与交互，不依赖 WPF、微信协议、配置文件或具体模型。`Wpf` 使用会话与模型目录呈现聊天、交互卡片和设置。`Configuration` 管理连接档案、模型引用、能力和凭据；`OpenAI` 提供 Chat Completions、Responses 和 Anthropic Messages 适配器。`WeChat` 负责绑定、轮询、媒体和消息交付。样例宿主组合这些模块；微信会话按绑定隔离，桌面可查看历史，不会自动转发消息。

## 共用契约

以下为 `TinyHarness.Core` 的公共类型与方法。详见实现的空值标注。

```csharp
record ModelSelection(string ProviderId, string Model, string? Thinking = null);
record ModelCapabilities(bool Images = false, bool Tools = false, IReadOnlyList<string>? ThinkingLevels = null, bool TextFiles = false);
record ModelOption(ModelSelection Selection, string Label, ModelCapabilities Capabilities);
record ModelBinding(ModelSelection Selection, IChatModel Client, ModelCapabilities Capabilities);
record ChatAttachment(string Name, string MediaType, byte[] Content);
enum ChatRole { User, Assistant, Tool }
record ChatMessage(ChatRole Role, string Text, IReadOnlyList<ChatAttachment>? Attachments = null,
    string? Thinking = null, IReadOnlyList<ToolCall>? ToolCalls = null, string? ToolCallId = null,
    string? DisplayTitle = null, bool IsPartial = false, Guid? TurnId = null);
record ToolDefinition(string Name, string Description, string InputSchemaJson);
record ToolCall(string Id, string Name, string ArgumentsJson);
record ChatTool(ToolDefinition Definition, Func<JsonElement, CancellationToken, Task<string>> Execute);
record ModelRequest(string Model, string? Thinking, IReadOnlyList<ChatMessage> Messages,
    IReadOnlyList<ToolDefinition> Tools, string? Instructions = null, Guid? ConversationId = null, Guid? TurnId = null);
interface IChatModel { IAsyncEnumerable<ModelEvent> StreamAsync(ModelRequest request, CancellationToken cancellationToken); }
abstract record ModelEvent;
record TextDelta(string Text) : ModelEvent;
record ThinkingDelta(string Text) : ModelEvent;
record ToolRequested(ToolCall Call) : ModelEvent;
enum TurnState { Idle, Running, AwaitingUser, Completed, Stopped, Failed }
record ConversationSnapshot(Guid Id, string Title, string Source, DateTimeOffset UpdatedAt, ModelSelection Selection,
    IReadOnlyList<ChatMessage> Messages, TurnState State, AskQuestion? PendingQuestion = null, string? Error = null, Guid? TurnId = null);
record AskQuestion(Guid Id, string Title, string Question, IReadOnlyList<AskField> Fields);
enum AskKind { Text, Single, Multiple }
record AskOption(string Id, string Label);
record AskField(string Id, string Label, AskKind Kind, bool Required, IReadOnlyList<AskOption> Options,
    bool AllowCustom = false, int MaxLength = 1000);
record AskAnswer(IReadOnlyList<string>? Selected = null, string? Text = null);
record AskSubmissionResult(bool Accepted, string? Error = null);
interface IConversationStore { IReadOnlyList<ConversationSnapshot> Load(); void Save(ConversationSnapshot conversation); }
```

`ConversationHub` 接受 `IConversationStore`、`Func<ModelSelection, ModelBinding>`、可选 `IEnumerable<ChatTool>` 和 `string? instructions`；发布 `event Action<Guid>? Changed`。调用面：`List()`、`Get(Guid id)`、`Create(string source, ModelSelection selection)`、`TrySelectModel(Guid id, ModelSelection selection)`、`SendAsync(Guid id, string text, IReadOnlyList<ChatAttachment>? attachments = null, CancellationToken cancellationToken = default)`、`Stop(Guid id)`、`Answer(Guid id, Guid questionId, IReadOnlyDictionary<string, AskAnswer> answers)` 和 `CancelQuestion(Guid id, Guid questionId)`。`SendAsync` 返回终态快照；等待状态通过 `Changed` 通知。`ConversationSnapshot.IsBusy` 对执行中或待答为真。来源值为 `desktop` 或 `wechat`；Core 不解析来源。

## 界面和故障约定

聊天面板包含标题、历史入口、消息区和底部输入区。主窗通过自绘标题栏进入设置和 Copilot；Copilot 可右侧停靠，也可用面板标题区的按钮浮出，两种布局共用当前会话与草稿。设置的常规、主题、AI 和微信四区使用同一滚动视图，导航负责定位分区。微信的模型选择独立于桌面默认。主题、语言和数据路径由宿主提供，所有窗口共用同一主题。

模型选择、会话历史、工具建议和设置编辑等非分层浮层沿用原系统适配。Windows 10 对原本无框的浮层使用 `1 DIP` 主题描边并回退实色；Windows 11 保留 DWM 原生外观，不额外绘制描边或阴影，磨砂不可用时按原规则回退。已设边框的下拉和菜单保留原样式。样例不提供计算器入口。

每个轮次只使用开始时解析的一份连接；停止与取消题卡分开，完成后不再接受旧回调。记录微信收到和发送的事实，未知不自动重发；真实通道和真实模型各需显式操作。配置缺失可离线，已选择的引用失效则提示重新选择。

附件只在明确提交的当前轮次中、且模型声明支持时进入请求。附件留在本地历史供预览，不随下一轮或切换后的模型后台上传；轮内工具回传可继续使用本轮附件。持久化会话和消息保留轮次标识。
