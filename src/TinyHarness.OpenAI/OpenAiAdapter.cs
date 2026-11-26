using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TinyHarness.Configuration;
using TinyHarness.Core;

namespace TinyHarness.OpenAI;

/// <summary>Chat Completions 适配器；无参构造按已捕获的代理配置创建传输。</summary>
public sealed partial class OpenAiAdapter : IProviderAdapter
{
    public const string ProtocolId = "openai-chat-completions";
    private const int MaxResponseChars = 2_000_000;
    private readonly HttpClient? http;
    private readonly string operation;
    private bool IsChat => Protocol.Id == ProtocolId;
    private bool IsAnthropic => Protocol.Id == AnthropicMessagesAdapter.ProtocolId;

    public OpenAiAdapter() : this(null, ProtocolId) { }

    /// <summary>固定传输由调用方管理；必须禁用自动重定向，不记录请求头，也不注入默认凭据。</summary>
    public OpenAiAdapter(HttpClient http) : this(http, ProtocolId) { }

    internal OpenAiAdapter(HttpClient? http, string protocol)
    {
        this.http = http;
        string label;
        (operation, label) = protocol switch
        {
            OpenAiResponsesAdapter.ProtocolId => ("responses", "OpenAI · Responses"),
            AnthropicMessagesAdapter.ProtocolId => ("messages", "Anthropic · Messages"),
            _ => ("chat/completions", "OpenAI 兼容 · Chat Completions")
        };
        Protocol = new(protocol, label, new(true, true, ThinkingCapabilities.GetCandidates(protocol, "effort")));
    }

    public ProviderProtocol Protocol { get; }

    public IChatModel CreateModel(ProviderConnection connection, ModelProfile model) => new BoundModel(this, connection, model);

    public async Task TestAsync(ProviderConnection connection, ModelProfile model, CancellationToken cancellationToken)
    {
        var prompt = new ModelRequest(model.Model, null, [new(ChatRole.User, "请仅回复 OK。")], []);
        await foreach (var _ in Stream(connection, model, prompt, TimeSpan.FromSeconds(45), null, null, cancellationToken).ConfigureAwait(false)) { }
    }

    public async Task<IReadOnlyList<string>> ListModelsAsync(ProviderConnection connection, CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        using var owned = http is null ? OwnClient(connection) : null;
        var client = http ?? owned!;
        var primary = connection.ModelsEndpoint ?? Endpoint(connection, "models");
        var fallback = connection.ModelsEndpoint is not null ? primary : new UriBuilder(primary)
        {
            Path = VersionRoot().Replace(primary.AbsolutePath[..^"/models".Length], "") + "/models"
        }.Uri;

        foreach (var endpoint in primary == fallback ? new[] { primary } : [primary, fallback])
        {
            using var request = Request(HttpMethod.Get, endpoint, connection);
            using var response = await Send(client, request, budget.Token, cancellationToken).ConfigureAwait(false);
            if (endpoint != fallback && response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.Gone or HttpStatusCode.NotImplemented) continue;
            EnsureSuccess(response);
            using var reader = await OpenReader(response, budget.Token, cancellationToken).ConfigureAwait(false);
            using var json = Parse(await ReadFull(reader, budget.Token, cancellationToken).ConfigureAwait(false));
            var root = json.RootElement;
            var entries = root.ValueKind == JsonValueKind.Array ? root : Property(root, "data");
            if (entries.ValueKind != JsonValueKind.Array) entries = Property(root, "models");
            if (entries.ValueKind != JsonValueKind.Array || HasValue(Property(root, "error"))) throw InvalidResponse();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var credentials = new CredentialGuard(connection);
            foreach (var entry in entries.EnumerateArray())
            {
                var model = entry.ValueKind == JsonValueKind.String ? entry.GetString() : new[] { "id", "name", "model", "slug" }
                    .Select(field => Property(entry, field)).FirstOrDefault(value => value.ValueKind == JsonValueKind.String).GetStringOrNull();
                if (model?.Trim() is { Length: > 0 and <= 256 } id && !id.Any(char.IsControl) && !credentials.Contains(id)) seen.Add(id);
                if (seen.Count > 512) throw InvalidResponse();
            }
            if (seen.Count == 0) throw InvalidResponse();
            return seen.Order(StringComparer.Ordinal).ToArray();
        }
        throw InvalidResponse();
    }

    private async IAsyncEnumerable<ModelEvent> Stream(ProviderConnection connection, ModelProfile model, ModelRequest input, TimeSpan timeout,
        RequestRetryBudget? retries, ProtocolContinuation? continuation,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(timeout);
        var payload = OpenAiPayload.Create(Protocol.Id, model, input,
            continuation is null ? null : (message, index) => continuation.Replay(input, message, index));
        using var owned = http is null ? OwnClient(connection) : null;
        var client = http ?? owned!;
        using var response = await SendModel(client, connection, payload, retries, continuation?.ClientSessionId ?? Guid.NewGuid(),
            budget.Token, cancellationToken).ConfigureAwait(false);
        using var reader = await OpenReader(response, budget.Token, cancellationToken).ConfigureAwait(false);
        var tools = model.Capabilities.Tools ? input.Tools : [];
        var credentials = new CredentialGuard(connection);
        var legacyPlain = continuation is not null && !input.Messages.Any(message => message.Role == ChatRole.Tool || message.ToolCalls?.Count > 0);
        var chat = IsChat ? new OpenAiResponse(tools, credentials, legacyPlain) : null;
        var native = IsChat ? null : new NativeProtocolResponse(IsAnthropic, tools, credentials, legacyPlain);
        IReadOnlyList<ModelEvent> Read(JsonElement root, bool streaming) => chat?.Read(root, streaming) ?? native!.Read(root, streaming);
        if (response.Content.Headers.ContentType?.MediaType?.Equals("text/event-stream", StringComparison.OrdinalIgnoreCase) == true)
        {
            await foreach (var frame in ReadFrames(reader, budget.Token, cancellationToken).ConfigureAwait(false))
            {
                if (frame == "[DONE]") break;
                using var json = Parse(frame);
                foreach (var part in Read(json.RootElement, streaming: true)) yield return part;
            }
        }
        else
        {
            using var json = Parse(await ReadFull(reader, budget.Token, cancellationToken).ConfigureAwait(false));
            foreach (var part in Read(json.RootElement, streaming: false)) yield return part;
        }
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var item in chat?.Finish() ?? native!.Finish(input, model, continuation)) yield return item;
    }

    private async Task<HttpResponseMessage> SendModel(HttpClient client, ProviderConnection connection, JsonObject payload, RequestRetryBudget? retries,
        Guid sessionId, CancellationToken token, CancellationToken caller)
    {
        var endpoint = Endpoint(connection, operation);
        while (true)
        {
            using var request = Request(HttpMethod.Post, endpoint, connection, payload, sessionId);
            var response = await Send(client, request, token, caller).ConfigureAwait(false);
            if (response.IsSuccessStatusCode) return response;
            using (response)
            {
                var wait = retries is not null && connection.Options.Reconnect.IsEnabled((int)response.StatusCode)
                    ? await RequestRetryBudget.ReadDelayAsync(response, token).ConfigureAwait(false) : null;
                if (wait is null || !retries!.TrySchedule(wait.Value, out var delay)) EnsureSuccess(response);
                else
                {
                    response.Dispose();
                    try { await Task.Delay(delay, token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (!caller.IsCancellationRequested) { throw new ProviderRequestException(ProviderRequestFailure.Timeout); }
                }
            }
        }
    }

    private static Uri Endpoint(ProviderConnection connection, string operation)
    {
        var root = connection.Endpoint;
        var path = root.AbsolutePath.TrimEnd('/');
        var operationSuffix = OperationSuffix().Match(path);
        if (operationSuffix.Success) path = path[..operationSuffix.Index];
        else if (!VersionRoot().IsMatch(path)) path += "/v1";
        return new UriBuilder(root) { Path = path + "/" + operation }.Uri;
    }

    [GeneratedRegex(@"/(chat/completions|responses|messages|models)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OperationSuffix();

    [GeneratedRegex(@"/v\d+(?:(?:alpha|beta)\d*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VersionRoot();

    private HttpRequestMessage Request(HttpMethod method, Uri endpoint, ProviderConnection connection, JsonObject? payload = null, Guid? sessionId = null)
    {
        var request = new HttpRequestMessage(method, endpoint);
        foreach (var (name, value) in ModelClientIdentity.BuildHeaders(connection.Options)) request.Headers.TryAddWithoutValidation(name, value);
        if (connection.Options.CliIdentity == "codex" && sessionId is { } id && payload is not null)
        {
            request.Headers.Add("session_id", id.ToString());
            request.Headers.Add("thread-id", id.ToString());
            request.Headers.Add("x-client-request-id", Guid.NewGuid().ToString());
            if (Protocol.Id == OpenAiResponsesAdapter.ProtocolId) payload["prompt_cache_key"] = id.ToString();
        }
        if (IsAnthropic)
        {
            request.Headers.Add("x-api-key", connection.ApiKey);
            if (!request.Headers.Contains("anthropic-version")) request.Headers.Add("anthropic-version", "2023-06-01");
        }
        else request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", connection.ApiKey);
        if (payload is not null) request.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
        return request;
    }

    private static HttpClient OwnClient(ProviderConnection connection) => new(connection.CreateHttpHandler()) { Timeout = Timeout.InfiniteTimeSpan };

    private static async Task<HttpResponseMessage> Send(HttpClient client, HttpRequestMessage request, CancellationToken token, CancellationToken caller)
    {
        if (client.DefaultRequestHeaders.Any(header => header.Key is not ("Accept" or "User-Agent")))
            throw new ProviderRequestException(ProviderRequestFailure.InvalidInput);
        try { return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested) { throw new ProviderRequestException(ProviderRequestFailure.Timeout); }
        catch (Exception exception) when (exception is HttpRequestException or IOException or InvalidOperationException)
        { throw new ProviderRequestException(ProviderRequestFailure.Network); }
    }

    private static void EnsureSuccess(HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode) throw new ProviderRequestException(ProviderRequestFailure.Http, (int)response.StatusCode);
    }

    private static async Task<StreamReader> OpenReader(HttpResponseMessage response, CancellationToken token, CancellationToken caller)
    {
        if (response.Content.Headers.ContentLength > MaxResponseChars * 4L) throw InvalidResponse();
        try { return new StreamReader(await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false), new UTF8Encoding(false, true)); }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested) { throw new ProviderRequestException(ProviderRequestFailure.Timeout); }
        catch (Exception exception) when (exception is HttpRequestException or IOException or InvalidOperationException) { throw InvalidResponse(); }
    }

    private static async ValueTask<int> ReadChunk(StreamReader reader, char[] buffer, CancellationToken token, CancellationToken caller)
    {
        try { return await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested) { throw new ProviderRequestException(ProviderRequestFailure.Timeout); }
        catch (Exception exception) when (exception is IOException or DecoderFallbackException or HttpRequestException) { throw InvalidResponse(); }
    }

    private static async Task<string> ReadFull(StreamReader reader, CancellationToken token, CancellationToken caller)
    {
        var text = new StringBuilder();
        var buffer = new char[4096];
        while (await ReadChunk(reader, buffer, token, caller).ConfigureAwait(false) is > 0 and var count)
        {
            if (text.Length + count > MaxResponseChars) throw InvalidResponse();
            text.Append(buffer, 0, count);
        }
        return text.ToString();
    }

    private static async IAsyncEnumerable<string> ReadFrames(StreamReader reader, CancellationToken token,
        [EnumeratorCancellation] CancellationToken caller)
    {
        int received = 0;
        var pending = new StringBuilder();
        var line = new StringBuilder();
        var buffer = new char[4096];
        while (await ReadChunk(reader, buffer, token, caller).ConfigureAwait(false) is > 0 and var count)
        {
            received += count;
            if (received > MaxResponseChars) throw InvalidResponse();
            for (var i = 0; i < count; i++)
            {
                if (buffer[i] != '\n') { line.Append(buffer[i]); continue; }
                var text = line.ToString().TrimEnd('\r');
                line.Clear();
                if (text.Length == 0 && pending.Length > 0)
                {
                    yield return pending.ToString().TrimEnd();
                    pending.Clear();
                }
                else if (text.StartsWith("data:", StringComparison.Ordinal))
                    pending.Append(text.AsSpan(5).TrimStart()).Append('\n');
            }
        }
        if (line.ToString().TrimEnd('\r') is { } tail && tail.StartsWith("data:", StringComparison.Ordinal))
            pending.Append(tail.AsSpan(5).TrimStart()).Append('\n');
        if (pending.Length > 0) yield return pending.ToString().TrimEnd();
    }

    private static JsonDocument Parse(string text)
    {
        try { return JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 64 }); }
        catch (JsonException) { throw InvalidResponse(); }
    }

    internal static JsonElement Property(JsonElement element, string name) => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;
    internal static bool HasValue(JsonElement value) => value.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null);
    internal static ProviderRequestException InvalidResponse() => new(ProviderRequestFailure.InvalidResponse);

    // 仅兼容不含正规终态字段、工具和错误的旧网关纯文本 JSON，不能据此确认连接或流成功。
    internal static bool IsLegacyPlain(JsonElement value) => value.ValueKind == JsonValueKind.Object &&
        value.EnumerateObject().All(field => field.Name is not ("status" or "finish_reason" or "stop_reason" or "tool_calls" or "function_call") &&
            (field.Name is not ("error" or "incomplete_details") || field.Value.ValueKind == JsonValueKind.Null));

    private sealed class BoundModel(OpenAiAdapter adapter, ProviderConnection connection, ModelProfile model) : IChatModel
    {
        private readonly RequestRetryBudget retries = new();
        private readonly ProtocolContinuation continuation = new();

        public async IAsyncEnumerable<ModelEvent> StreamAsync(ModelRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await using var events = adapter.Stream(connection, model, request, TimeSpan.FromMinutes(3), retries, continuation, cancellationToken).GetAsyncEnumerator();
            while (true)
            {
                bool next;
                try { next = await events.MoveNextAsync().ConfigureAwait(false); }
                catch (ProviderRequestException exception) { throw new ChatModelException(exception.Message); }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { throw new ChatModelException(new ProviderRequestException(ProviderRequestFailure.Timeout).Message); }
                catch (Exception exception) when (exception is JsonException or InvalidOperationException or ArgumentException or FormatException)
                { throw new ChatModelException(InvalidResponse().Message); }
                if (!next) yield break;
                yield return events.Current;
            }
        }
    }
}

/// <summary>OpenAI Responses 适配器；注入固定客户端时不得自动重定向或附加默认凭据。</summary>
public sealed class OpenAiResponsesAdapter(HttpClient? http = null) : IProviderAdapter
{
    public const string ProtocolId = "openai-responses";
    private readonly OpenAiAdapter adapter = new(http, ProtocolId);
    public ProviderProtocol Protocol => adapter.Protocol;
    public IChatModel CreateModel(ProviderConnection connection, ModelProfile model) => adapter.CreateModel(connection, model);
    public Task<IReadOnlyList<string>> ListModelsAsync(ProviderConnection connection, CancellationToken cancellationToken) => adapter.ListModelsAsync(connection, cancellationToken);
    public Task TestAsync(ProviderConnection connection, ModelProfile model, CancellationToken cancellationToken) => adapter.TestAsync(connection, model, cancellationToken);
}

/// <summary>Anthropic Messages 适配器；注入固定客户端时不得自动重定向或附加默认凭据。</summary>
public sealed class AnthropicMessagesAdapter(HttpClient? http = null) : IProviderAdapter
{
    public const string ProtocolId = "anthropic-messages";
    private readonly OpenAiAdapter adapter = new(http, ProtocolId);
    public ProviderProtocol Protocol => adapter.Protocol;
    public IChatModel CreateModel(ProviderConnection connection, ModelProfile model) => adapter.CreateModel(connection, model);
    public Task<IReadOnlyList<string>> ListModelsAsync(ProviderConnection connection, CancellationToken cancellationToken) => adapter.ListModelsAsync(connection, cancellationToken);
    public Task TestAsync(ProviderConnection connection, ModelProfile model, CancellationToken cancellationToken) => adapter.TestAsync(connection, model, cancellationToken);
}

internal static class JsonExtensions
{
    internal static string? GetStringOrNull(this JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
