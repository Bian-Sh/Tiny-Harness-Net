using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TinyHarness.Configuration;

/// <summary>只提供显式选择的兼容请求标识，不读取 CLI 登录或授权状态。</summary>
public static class ModelClientIdentity
{
    public static string GetVersion(ProviderOptions options, string? identity = null)
    {
        identity ??= options.CliIdentity;
        if (identity is not ("claude-code" or "codex" or "grok")) return "";
        if (options.CliIdentityVersions.TryGetValue(identity, out var version) && IsVersion(version)) return version;
        return identity switch { "claude-code" => "2.1.88", "codex" => "0.151.0", _ => "1.0.6" };
    }

    public static string GetDisplayLabel(ProviderOptions options, string identity) => identity switch
    {
        "claude-code" => "Claude Code " + GetVersion(options, identity),
        "codex" => "Codex CLI " + GetVersion(options, identity),
        "grok" => "Grok CLI " + GetVersion(options, identity),
        _ => "无"
    };

    public static IReadOnlyDictionary<string, string> BuildHeaders(ProviderOptions options)
    {
        var version = GetVersion(options);
        return options.CliIdentity switch
        {
            "claude-code" => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["User-Agent"] = $"claude-cli/{version} (external, cli)", ["anthropic-version"] = "2023-06-01",
                ["x-stainless-lang"] = "js", ["x-stainless-os"] = "Linux", ["x-stainless-arch"] = "x64",
                ["x-stainless-runtime"] = "node", ["x-stainless-runtime-version"] = "22.14.0",
                ["x-stainless-package-version"] = version, ["x-stainless-timeout"] = "600000", ["x-stainless-retries"] = "2"
            },
            "codex" => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["User-Agent"] = "codex_cli_rs/" + version, ["originator"] = "codex_cli_rs", ["version"] = version
            },
            "grok" => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["User-Agent"] = $"grok-cli/{version} (external, cli)", ["x-grok-client-identifier"] = "grok-cli",
                ["x-grok-client-mode"] = "cli", ["X-XAI-Token-Auth"] = "true", ["x-authenticateresponse"] = "true",
                ["x-grok-client-version"] = version
            },
            _ => new Dictionary<string, string>()
        };
    }

    public static async Task<ProviderOptions?> RefreshVersionAsync(ProviderOptions options, string identity, CancellationToken cancellationToken = default)
    {
        using var http = new HttpClient(ProviderConnection.CreateHttpHandler(new ProviderProxy())) { Timeout = TimeSpan.FromSeconds(5) };
        return await RefreshVersionAsync(options, identity, http, cancellationToken).ConfigureAwait(false);
    }

    // 元数据传输不接受用户密钥、自定义代理凭据或默认鉴权。
    public static async Task<ProviderOptions?> RefreshVersionAsync(ProviderOptions options, string identity, HttpClient http, CancellationToken cancellationToken = default)
    {
        var url = identity switch
        {
            "claude-code" => "https://registry.npmjs.org/@anthropic-ai/claude-code/latest",
            "codex" => "https://api.github.com/repos/openai/codex/releases/latest",
            _ => null
        };
        if (url is null || http.DefaultRequestHeaders.Any(header => header.Key is not ("User-Agent" or "Accept"))) return null;
        const int limit = 65536;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("TinyHarness/1.0 cli-identity-fetch/1.0");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > limit) return null;
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var buffer = new byte[limit + 1];
            var count = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, timeout.Token).ConfigureAwait(false);
            if (count > limit) return null;
            using var document = JsonDocument.Parse(buffer.AsMemory(0, count));
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty(identity == "claude-code" ? "version" : "tag_name", out var field) ||
                field.ValueKind != JsonValueKind.String) return null;
            var raw = field.GetString()!;
            var version = identity == "codex" ? Regex.Match(raw, @"^(?:rust-v|v)?(\d+\.\d+\.\d+)$", RegexOptions.CultureInvariant).Groups[1].Value : raw;
            if (!IsVersion(version) || Version.Parse(version) < Version.Parse(GetVersion(options, identity))) return null;
            var versions = options.CliIdentityVersions.ToDictionary();
            versions[identity] = version;
            return options with { CliIdentityVersions = new ReadOnlyDictionary<string, string>(versions) };
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or InvalidOperationException or JsonException or IOException or ArgumentException)
        { return null; }
    }

    internal static void Validate(ProviderOptions options)
    {
        if (options.CliIdentity is not ("none" or "claude-code" or "codex" or "grok") ||
            options.CliIdentityVersions is null || options.CliIdentityVersions.Any(pair =>
                pair.Key is not ("claude-code" or "codex" or "grok") || !IsVersion(pair.Value)))
            throw new InvalidOperationException("客户端兼容标识或版本无效。");
    }

    internal static bool IsVersion(string? value) => value is { Length: > 0 and <= 64 } &&
        value.All(c => char.IsAsciiDigit(c) || c == '.') && Version.TryParse(value, out _);
}
