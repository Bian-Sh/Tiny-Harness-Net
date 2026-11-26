using System.Collections.ObjectModel;
using TinyHarness.Core;

namespace TinyHarness.Configuration;

internal static class ProviderConfiguration
{
    internal const int MaxProviders = 32;
    internal const int MaxModels = 512;

    internal static ProviderDraft ValidateDraft(ProviderDraft draft, ModelCapabilities? allowed)
    {
        if (!ValidId(draft.Id, 80) || !ValidId(draft.Name, 80) || !ValidId(draft.Protocol, 80) ||
            draft.Models is null || draft.Models.Count > MaxModels)
            throw new InvalidOperationException("服务商名称、标识、协议或模型数量无效。");

        var (endpoint, modelsEndpoint) = Endpoints(draft);
        var options = ValidateOptions(draft.Options);
        var names = new HashSet<string>(StringComparer.Ordinal);
        var models = new List<ModelProfile>(draft.Models.Count);
        foreach (var model in draft.Models)
        {
            if (model is null || !ValidId(model.Model, 256) || !names.Add(model.Model) || model.Capabilities is null)
                throw new InvalidOperationException("模型标识无效或重复。");
            var capabilities = model.Capabilities;
            var levels = (capabilities.ThinkingLevels ?? []).ToArray();
            var mode = ThinkingCapabilities.GetControlMode(draft.Protocol, model);
            if (levels.Length > 16 || levels.Any(level => !ValidId(level, 40)) || levels.Distinct(StringComparer.Ordinal).Count() != levels.Length ||
                model.ThinkingMode is not (null or "budget" or "effort") ||
                model.DefaultThinking is { } selected && !levels.Contains(selected, StringComparer.Ordinal) ||
                draft.Protocol == "anthropic-messages" && levels.Any(level => !ThinkingCapabilities.GetCandidates(draft.Protocol, mode).Contains(level)) ||
                allowed is not null && (capabilities.Images && !allowed.Images || capabilities.Tools && !allowed.Tools ||
                    capabilities.TextFiles && !allowed.TextFiles || levels.Any(level => allowed.ThinkingLevels?.Contains(level) != true)))
                throw new InvalidOperationException("模型声明了该协议不支持的能力或思考档位。");
            models.Add(model with { Capabilities = capabilities with { ThinkingLevels = Array.AsReadOnly(levels) }, ThinkingMode = mode });
        }
        if (options.DefaultModel is { } preferred && !names.Contains(preferred))
            throw new InvalidOperationException("服务商的默认模型必须位于模型目录内。");
        return draft with { Endpoint = endpoint?.AbsoluteUri ?? "", ModelsEndpoint = modelsEndpoint?.AbsoluteUri, Models = models.AsReadOnly(), Options = options };
    }

    internal static ProviderOptions ValidateOptions(ProviderOptions? options)
    {
        if (options is null || options.Reconnect?.IsValid() != true)
            throw new InvalidOperationException("服务商的错误重连规则无效。");
        ModelClientIdentity.Validate(options);
        if (options.DormantThinkingProfiles is null || options.DormantThinkingProfiles.Count > MaxModels ||
            options.DormantThinkingProfiles.Any(pair => pair.Key.Length != 64 || !pair.Key.All(char.IsAsciiHexDigit) || !ValidThinkingProfile(pair.Value)))
            throw new InvalidOperationException("服务商的模型思考档案无效。");
        return options with
        {
            Proxy = NormalizeProxy(options.Proxy),
            CliIdentityVersions = new ReadOnlyDictionary<string, string>(new SortedDictionary<string, string>(
                options.CliIdentityVersions.ToDictionary(pair => pair.Key, pair => pair.Value), StringComparer.Ordinal)),
            Reconnect = options.Reconnect with
            {
                EnabledStatusCodes = Array.AsReadOnly(options.Reconnect.EnabledStatusCodes.ToArray()),
                CustomRules = Array.AsReadOnly(options.Reconnect.CustomRules.ToArray())
            },
            DormantThinkingProfiles = new ReadOnlyDictionary<string, ProviderThinkingProfile>(new SortedDictionary<string, ProviderThinkingProfile>(
                options.DormantThinkingProfiles.ToDictionary(pair => pair.Key, pair => pair.Value with
                {
                    SupportedLevels = pair.Value.SupportedLevels is { } levels ? Array.AsReadOnly(levels.ToArray()) : null
                }), StringComparer.Ordinal))
        };
    }

    internal static bool ValidThinkingProfile(ProviderThinkingProfile? profile) => profile is not null && profile.ControlMode is "budget" or "effort" &&
        (profile.SelectedLevel is null || ThinkingCapabilities.KnownLevels.Contains(profile.SelectedLevel)) &&
        (profile.SupportedLevels is null || profile.SupportedLevels.Count <= ThinkingCapabilities.KnownLevels.Count && profile.SupportedLevels.All(ThinkingCapabilities.KnownLevels.Contains));

    internal static bool ValidId(string? value, int maxLength) => !string.IsNullOrWhiteSpace(value) &&
        value.Length <= maxLength && !value.Any(char.IsControl) && value == value.Trim();

    internal static bool ValidSelection(ModelSelection? selection) => selection is null ||
        (ValidId(selection.ProviderId, 80) && ValidId(selection.Model, 256) && (selection.Thinking is null || ValidId(selection.Thinking, 40)));

    internal static void ValidateKey(string? apiKey)
    {
        if (apiKey is not null && (apiKey.Length > 8192 || apiKey.Any(character => character is < '!' or > '~')))
            throw new InvalidOperationException("密钥格式无效，请重新输入。");
    }

    internal static void ValidateProxyPassword(string? password)
    {
        if (password is { Length: > 8192 } || password?.Any(char.IsControl) == true)
            throw new InvalidOperationException("代理密码格式无效，请重新输入。");
    }

    internal static (Uri? Endpoint, Uri? ModelsEndpoint) Endpoints(ProviderDraft draft)
    {
        var endpoint = ValidateEndpoint(draft.Endpoint);
        var modelsEndpoint = ValidateEndpoint(draft.ModelsEndpoint);
        if (modelsEndpoint is not null && (endpoint is null || !SameOrigin(endpoint, modelsEndpoint)))
            throw new InvalidOperationException("模型列表地址必须与服务端点同源，避免泄露密钥。");
        return (endpoint, modelsEndpoint);
    }

    internal static bool SharesCredentialScope(ProviderDraft current, ProviderDraft old)
    {
        if (current.Protocol != old.Protocol) return false;
        var target = ValidateEndpoint(current.Endpoint);
        var prior = ValidateEndpoint(old.Endpoint);
        return target is null || prior is null ? target is null && prior is null : SameOrigin(target, prior);
    }

    internal static bool SameOrigin(Uri left, Uri right) => left.Scheme == right.Scheme &&
        left.IdnHost.Equals(right.IdnHost, StringComparison.OrdinalIgnoreCase) && left.Port == right.Port;

    internal static ProviderProxy NormalizeProxy(ProviderProxy? proxy)
    {
        if (proxy is null || proxy.Mode is not ("system" or "direct" or "custom"))
            throw new InvalidOperationException("代理模式无效。");
        if (proxy.Port is < 1 or > 65535) throw new InvalidOperationException("代理端口必须为 1–65535。");
        if (proxy.Username is null || proxy.Username.Length > 1024 || proxy.Username.Any(char.IsControl))
            throw new InvalidOperationException("代理用户名格式无效。");
        var host = string.IsNullOrWhiteSpace(proxy.Host) ? proxy.Mode == "custom" ? "127.0.0.1" : "" : proxy.Host;
        if (host.Length == 0) return proxy with { Host = "" };
        // 保留主机协议和 IPv6 方括号，端口只由独立字段决定。
        var address = new UriBuilder(ParseProxy(host)) { Port = -1 }.Uri;
        return proxy with { Host = address.GetLeftPart(UriPartial.Authority) };
    }

    internal static Uri ParseProxy(string value)
    {
        if (value.Length > 4096) throw new InvalidOperationException("代理主机无效。");
        var trimmed = value.Trim();
        if (!trimmed.Contains("://", StringComparison.Ordinal)) trimmed = "http://" + trimmed;
        var address = ValidateEndpoint(trimmed);
        if (address is null || address.AbsolutePath != "/" || trimmed.Contains('@'))
            throw new InvalidOperationException("代理主机必须是无凭据、路径、查询和片段的 HTTP(S) 地址。");
        return address;
    }

    internal static Uri ProxyAddress(ProviderProxy proxy) => new UriBuilder(ParseProxy(proxy.Host)) { Port = proxy.Port }.Uri;

    internal static bool SharesProxyCredentialScope(ProviderProxy current, ProviderProxy old) =>
        current.Host.Equals(old.Host, StringComparison.OrdinalIgnoreCase) && current.Port == old.Port && current.Username == old.Username;

    internal static Uri? ValidateEndpoint(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (value.Length > 4096 || value.Any(char.IsControl) || !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || string.IsNullOrEmpty(uri.Host) ||
            uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 || uri.Query.Length != 0)
            throw new InvalidOperationException("服务端点须为不含内嵌凭据、查询或片段的 HTTP(S) 地址。");
        return uri;
    }
}
