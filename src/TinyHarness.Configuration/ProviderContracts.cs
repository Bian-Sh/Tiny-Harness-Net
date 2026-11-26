using System.Net;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using TinyHarness.Core;

namespace TinyHarness.Configuration;

public sealed record ProviderProtocol(string Id, string Label, ModelCapabilities Capabilities);
public sealed record ModelProfile(string Model, ModelCapabilities Capabilities)
{
    public string? ThinkingMode { get; init; }
    public string? DefaultThinking { get; init; }
}

public sealed record ProviderDraft(string Id, string Name, string Protocol, string Endpoint, IReadOnlyList<ModelProfile> Models, string? ModelsEndpoint = null)
{
    public ProviderOptions Options { get; init; } = new();
}

public sealed record ProviderProfile(ProviderDraft Draft, bool HasApiKey)
{
    public bool HasProxyPassword { get; init; }
}

public sealed record ProviderOptions
{
    public string? DefaultModel { get; init; }
    public ProviderProxy Proxy { get; init; } = new();
    public string CliIdentity { get; init; } = "none";
    public IReadOnlyDictionary<string, string> CliIdentityVersions { get; init; } = new Dictionary<string, string>();
    public ProviderReconnectPolicy Reconnect { get; init; } = new();
    public IReadOnlyDictionary<string, ProviderThinkingProfile> DormantThinkingProfiles { get; init; } = new Dictionary<string, ProviderThinkingProfile>();
}

public sealed record ProviderProxy(string Mode = "system", string Host = "", int Port = 7890, string Username = "");

public sealed record ProviderThinkingProfile(string ControlMode = "budget", IReadOnlyList<string>? SupportedLevels = null, string? SelectedLevel = null);

public sealed record ProviderReconnectRule(int StatusCode, string Note, bool Enabled = true);

/// <summary>配置可重试状态；必须修复请求、凭据或端点的永久错误不允许重试。</summary>
public sealed record ProviderReconnectPolicy
{
    public static IReadOnlyList<int> BuiltInStatusCodes { get; } = Array.AsReadOnly(new[] { 500, 502, 503, 504, 529, 408, 429, 520, 521, 522, 523, 524 });
    public IReadOnlyList<int> EnabledStatusCodes { get; init; } = Array.AsReadOnly(new[] { 500, 502, 503, 504, 529 });
    public IReadOnlyList<ProviderReconnectRule> CustomRules { get; init; } = Array.Empty<ProviderReconnectRule>();

    public static bool AllowsCustomStatus(int status) => status is >= 400 and <= 599
        and not (400 or 401 or 402 or 403 or 404 or 405 or 406 or 407 or 409 or 410 or 411 or 412 or 414
            or 415 or 416 or 417 or 422 or 426 or 428 or 431 or 451
            or 501 or 505 or 506 or 508 or 510 or 511 or 526) && !BuiltInStatusCodes.Contains(status);

    public bool IsEnabled(int status) => BuiltInStatusCodes.Contains(status) && EnabledStatusCodes.Contains(status)
        || AllowsCustomStatus(status) && CustomRules.Any(rule => rule.Enabled && rule.StatusCode == status);

    public bool IsValid() => EnabledStatusCodes is not null && EnabledStatusCodes.All(BuiltInStatusCodes.Contains)
        && EnabledStatusCodes.Distinct().Count() == EnabledStatusCodes.Count && CustomRules is { Count: <= 200 }
        && CustomRules.All(rule => rule is not null && AllowsCustomStatus(rule.StatusCode)
            && rule.Note is { Length: <= 80 } note && !note.Any(char.IsControl))
        && CustomRules.Select(rule => rule.StatusCode).Distinct().Count() == CustomRules.Count;
}

public enum ConnectionTestState { Untested, Success, Failed }
public sealed record ConnectionTestResult(ConnectionTestState State, string Message);

public sealed class ProviderConnection
{
    public ProviderConnection(Uri endpoint, Uri? modelsEndpoint, string apiKey)
        : this(endpoint, modelsEndpoint, apiKey, new ProviderOptions()) { }

    public ProviderConnection(Uri endpoint, Uri? modelsEndpoint, string apiKey, ProviderOptions options, string? proxyPassword = null)
    {
        Endpoint = ProviderConfiguration.ValidateEndpoint(endpoint.OriginalString) ?? throw new InvalidOperationException("请填写服务端点。");
        ModelsEndpoint = ProviderConfiguration.ValidateEndpoint(modelsEndpoint?.OriginalString);
        if (ModelsEndpoint is not null && !ProviderConfiguration.SameOrigin(Endpoint, ModelsEndpoint))
            throw new InvalidOperationException("模型列表地址必须与服务端点同源，避免泄露密钥。");
        ProviderConfiguration.ValidateKey(apiKey);
        if (string.IsNullOrEmpty(apiKey)) throw new InvalidOperationException("请输入当前连接的密钥。");
        ApiKey = apiKey;
        Options = ProviderConfiguration.ValidateOptions(options);
        ProviderConfiguration.ValidateProxyPassword(proxyPassword);
        ProxyPassword = proxyPassword ?? "";
    }

    public Uri Endpoint { get; }
    public Uri? ModelsEndpoint { get; }
    [JsonIgnore]
    [System.Diagnostics.DebuggerBrowsable(System.Diagnostics.DebuggerBrowsableState.Never)]
    public string ApiKey { get; }
    public ProviderOptions Options { get; }
    [JsonIgnore]
    [System.Diagnostics.DebuggerBrowsable(System.Diagnostics.DebuggerBrowsableState.Never)]
    public string ProxyPassword { get; }

    public HttpClientHandler CreateHttpHandler() => CreateHttpHandler(Options.Proxy, ProxyPassword);

    // 禁用自动重定向，避免自定义鉴权头跨源转发。
    public static HttpClientHandler CreateHttpHandler(ProviderProxy proxy, string? proxyPassword = null)
    {
        proxy = ProviderConfiguration.NormalizeProxy(proxy);
        ProviderConfiguration.ValidateProxyPassword(proxyPassword);
        var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseDefaultCredentials = false };
        if (proxy.Mode == "direct") handler.UseProxy = false;
        if (proxy.Mode == "custom")
        {
            var route = new WebProxy(ProviderConfiguration.ProxyAddress(proxy)) { BypassProxyOnLocal = false };
            if (proxy.Username.Length > 0) route.Credentials = new NetworkCredential(proxy.Username, proxyPassword ?? "");
            handler.Proxy = route;
        }
        return handler;
    }
}

public interface IProviderAdapter
{
    ProviderProtocol Protocol { get; }
    IChatModel CreateModel(ProviderConnection connection, ModelProfile model);
    Task<IReadOnlyList<string>> ListModelsAsync(ProviderConnection connection, CancellationToken cancellationToken);
    Task TestAsync(ProviderConnection connection, ModelProfile model, CancellationToken cancellationToken);
}

public enum ProviderRequestFailure { Network, Timeout, Http, InvalidResponse, Incomplete, InvalidInput }

public sealed class ProviderRequestException : InvalidOperationException
{
    public ProviderRequestException(ProviderRequestFailure failure, int? statusCode = null) : base(MessageFor(failure, statusCode))
    {
        Failure = failure;
        StatusCode = statusCode;
    }

    public ProviderRequestFailure Failure { get; }
    public int? StatusCode { get; }

    private static string MessageFor(ProviderRequestFailure failure, int? statusCode) => failure switch
    {
        ProviderRequestFailure.Network => "模型连接失败，请检查端点与网络。",
        ProviderRequestFailure.Timeout => "模型请求超时，请检查端点与网络。",
        ProviderRequestFailure.Http when statusCode is >= 100 and <= 599 => $"模型 HTTP 请求失败（{statusCode}）。",
        ProviderRequestFailure.Incomplete => "模型提前断流、输出被截断或未正常完成。",
        ProviderRequestFailure.InvalidInput => "模型请求包含不支持的附件、工具或思考档位。",
        _ => "模型未返回有效响应，请检查端点和协议。"
    };
}

public interface ISecretProtector
{
    byte[] Protect(byte[] plaintext);
    byte[] Unprotect(byte[] ciphertext);
}

[SupportedOSPlatform("windows")]
public sealed class DpapiSecretProtector : ISecretProtector
{
    public byte[] Protect(byte[] plaintext) => ProtectedData.Protect(plaintext, null, DataProtectionScope.CurrentUser);
    public byte[] Unprotect(byte[] ciphertext) => ProtectedData.Unprotect(ciphertext, null, DataProtectionScope.CurrentUser);
}
