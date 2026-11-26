using System.Security.Cryptography;
using System.Text.Json;
using TinyHarness.Core;

namespace TinyHarness.Configuration;

public sealed record LegacyImportResult(int AddedProviders, int ExistingProviders, int ConflictingProviders,
    bool DesktopImported, bool WechatImported, bool ConcurrencyImported, IReadOnlyList<string> Warnings);

public sealed partial class ConfigurationService
{
    private static readonly Guid LegacyProviderId = new("00000000-0000-0000-0000-000000000001");
    private static readonly JsonSerializerOptions LegacyJson = new() { PropertyNameCaseInsensitive = true, MaxDepth = 40 };

    /// <summary>在同一用户下离线迁入经宿主确认的两个旧版设置文件；校验完成后一次提交，不覆盖已有目标配置。</summary>
    public LegacyImportResult ImportLegacySettings(string? modelSettingsPath, string? wechatSettingsPath = null)
    {
        var (source, desktop, concurrency, wechat, warnings) = ReadLegacySettings(modelSettingsPath, wechatSettingsPath);
        int added = 0, existing = 0, conflicts = 0;
        bool desktopImported = false, wechatImported = false, concurrencyImported = false;
        Change(current =>
        {
            var providers = current.Providers.ToList();
            var blocked = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in source)
            {
                var id = item.Draft.Id;
                var match = providers.FirstOrDefault(provider => Guid.TryParse(provider.Draft.Id, out var parsed) && parsed.ToString() == id);
                if (match is not null && SameLegacyProvider(match, item)) { existing++; continue; }
                if (match is not null || Guid.TryParse(offline.Selection.ProviderId, out var reserved) && reserved.ToString() == id)
                {
                    conflicts++;
                    blocked.Add(id);
                    continue;
                }
                if (providers.Count >= ProviderConfiguration.MaxProviders)
                    throw new InvalidOperationException("导入后将超过 32 套服务商，已有配置未改动。");
                providers.Add(new(item.Draft, ProtectEdit(item.ApiKey, null), ProtectEdit(item.ProxyPassword, null)));
                added++;
            }
            if (conflicts > 0) warnings.Add("有同标识但内容不同的服务商，保留目标档案，不按名称重绑模型。");

            var next = added == 0 ? current : current with { Providers = providers.AsReadOnly() };
            bool CanImport(ModelSelection selection)
            {
                if (blocked.Contains(selection.ProviderId)) return false;
                try { _ = FindModel(next, selection); return true; }
                catch (InvalidOperationException) { return false; }
            }
            if (desktop is not null && current.Desktop != desktop)
            {
                if (current.Desktop is not null || current.DesktopPreferenceSaved) warnings.Add("保留现有桌面默认模型。");
                else if (!CanImport(desktop)) warnings.Add("来源桌面默认模型不可用，未转接到其他服务商。");
                else { next = next with { Desktop = desktop, DesktopPreferenceSaved = true }; desktopImported = true; }
            }
            if (wechat is not null && current.Wechat != wechat)
            {
                if (current.Wechat is not null || current.WechatPreferenceSaved) warnings.Add("保留现有微信默认模型。");
                else if (!CanImport(wechat)) warnings.Add("来源微信模型引用不可用，未转接到其他服务商。");
                else { next = next with { Wechat = wechat, WechatPreferenceSaved = true }; wechatImported = true; }
            }
            if (concurrency is { } count && current.MaxConcurrentSessions is null)
            {
                next = next with { MaxConcurrentSessions = count };
                concurrencyImported = true;
            }
            else if (concurrency is not null && current.MaxConcurrentSessions != concurrency) warnings.Add("保留现有会话并发设置。");
            return next;
        });
        return new(added, existing, conflicts, desktopImported, wechatImported, concurrencyImported, warnings.AsReadOnly());
    }

    private (List<LegacyProvider> Providers, ModelSelection? Desktop, int? Concurrency, ModelSelection? Wechat, List<string> Warnings)
        ReadLegacySettings(string? modelPath, string? wechatPath)
    {
        var providers = new List<LegacyProvider>();
        var warnings = new List<string>();
        ModelSelection? desktop = null, wechat = null;
        int? concurrency = null;
        if (modelPath is not null)
        {
            var bytes = ReadLegacyFile(modelPath, "model-settings.json", 2 * 1024 * 1024);
            try
            {
                using var json = ParseLegacy(bytes);
                var root = json.RootElement;
                var isCollection = Member(root, "Providers").ValueKind != JsonValueKind.Undefined;
                LegacyCollection collection;
                if (isCollection) collection = root.Deserialize<LegacyCollection>(LegacyJson) ?? throw new JsonException();
                else
                {
                    if (bytes.Length > 65536 || !new[] { "ProviderName", "ProviderId", "Model", "BaseUrl", "ApiFormat" }
                        .Any(field => Member(root, field).ValueKind != JsonValueKind.Undefined)) throw new JsonException();
                    var legacy = root.Deserialize<LegacyProfile>(LegacyJson) ?? throw new JsonException();
                    if (legacy.ProviderId == Guid.Empty) legacy.ProviderId = LegacyProviderId;
                    collection = new() { Providers = [legacy], DefaultProviderId = legacy.ProviderId };
                }
                if (collection.Version != 1 || collection.Revision < 0 || collection.Providers is null ||
                    collection.Providers.Count > ProviderConfiguration.MaxProviders || collection.Providers.Any(item => item is null || item.ProviderId == Guid.Empty) ||
                    collection.Providers.Select(item => item.ProviderId).Distinct().Count() != collection.Providers.Count ||
                    collection.DefaultProviderId is { } id && !collection.Providers.Any(item => item.ProviderId == id)) throw new JsonException();
                foreach (var item in collection.Providers) providers.Add(MapLegacyProvider(item, warnings));
                if (collection.DefaultProviderId is { } defaultId)
                {
                    var selected = providers.Single(item => item.Draft.Id == defaultId.ToString()).Draft;
                    if (selected.Models.FirstOrDefault() is { } model) desktop = new(selected.Id, model.Model, model.DefaultThinking);
                    else warnings.Add("来源默认服务商没有模型，未迁入桌面默认选择。");
                }
                concurrency = collection.MaxConcurrentSessions.ValueKind == JsonValueKind.Number && collection.MaxConcurrentSessions.TryGetInt32(out var count) && count >= 2 ? count : 2;
                if (collection.MaxConcurrentSessions.ValueKind != JsonValueKind.Undefined && concurrency == 2 &&
                    !(collection.MaxConcurrentSessions.ValueKind == JsonValueKind.Number && collection.MaxConcurrentSessions.TryGetInt32(out var original) && original == 2))
                    warnings.Add("来源档案并发数无效，恢复为 2。");
            }
            catch (JsonException) { throw new InvalidOperationException("来源模型设置格式或版本无效，原文件未改动。"); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        if (wechatPath is not null)
        {
            var protectedBytes = ReadLegacyFile(wechatPath, "settings.dat", 1024 * 1024);
            var plain = store.UnprotectDocument(protectedBytes);
            try
            {
                if (plain.Length > 512 * 1024) throw new JsonException();
                using var json = ParseLegacy(plain);
                var version = Member(json.RootElement, "FormatVersion");
                var settings = Member(json.RootElement, "Settings");
                if (settings.ValueKind != JsonValueKind.Object || version.ValueKind != JsonValueKind.Undefined &&
                    (version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var format) || format is not (1 or 2))) throw new JsonException();
                // v2 档案将稳定引用保存为 Model；旧版完整连接不按模型名迁移。
                var selected = Member(settings, "ModelStableSelection");
                if (selected.ValueKind == JsonValueKind.Undefined && version.ValueKind == JsonValueKind.Number && version.GetInt32() == 2)
                    selected = Member(settings, "Model");
                if (selected.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                {
                    var reference = selected.Deserialize<LegacySelection>(LegacyJson) ?? throw new JsonException();
                    wechat = new(reference.ProviderId.ToString(), reference.Model, reference.ThinkingLevel);
                    if (reference.ProviderId == Guid.Empty || !ProviderConfiguration.ValidSelection(wechat) ||
                        reference.ThinkingLevel is { } level && !ThinkingCapabilities.KnownLevels.Contains(level)) throw new JsonException();
                }
                else if (version.ValueKind != JsonValueKind.Number || version.GetInt32() != 2)
                    warnings.Add("旧微信连接没有稳定模型引用，未迁入连接或权限。");
            }
            catch (JsonException) { throw new InvalidOperationException("来源微信模型引用格式或版本无效，原文件未改动。"); }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        return (providers, desktop, concurrency, wechat, warnings);
    }

    private LegacyProvider MapLegacyProvider(LegacyProfile source, List<string> warnings)
    {
        if (source.BaseUrl is null || source.DiscoveredModels is null || source.DiscoveredModels.Length > ProviderConfiguration.MaxModels ||
            source.DiscoveredModels.Any(item => !ProviderConfiguration.ValidId(item, 256)) ||
            source.Model is null || source.Model.Length > 0 && !ProviderConfiguration.ValidId(source.Model, 256)) throw new JsonException();
        var catalog = source.DiscoveredModels.Distinct(StringComparer.Ordinal).ToList();
        if (catalog.Count != source.DiscoveredModels.Length) warnings.Add("已合并来源目录内重复的同标识模型，保留首项顺序。");
        if (source.Model.Length > 0 && !catalog.Contains(source.Model, StringComparer.Ordinal)) catalog.Add(source.Model);
        var profiles = source.ModelThinkingConfigurations ?? new();
        var dormant = new Dictionary<string, ProviderThinkingProfile>(profiles.Where(pair => pair.Value is not null)
            .Select(pair => new KeyValuePair<string, ProviderThinkingProfile>(pair.Key, pair.Value!)), StringComparer.Ordinal);
        if (dormant.Values.Any(profile => !ProviderConfiguration.ValidThinkingProfile(profile))) throw new JsonException();
        var models = catalog.Select(id =>
        {
            var profileKey = ThinkingCapabilities.GetProfileKey(source.ApiFormat, source.BaseUrl, id);
            dormant.Remove(profileKey, out var profile);
            var mode = source.ApiFormat == "anthropic-messages" && profile?.ControlMode != "effort" ? "budget" : "effort";
            var allowed = ThinkingCapabilities.GetCandidates(source.ApiFormat, mode);
            var supported = profile?.SupportedLevels is { } declared ? allowed.Where(declared.Contains).ToArray() : allowed;
            if (supported.Count == 0) supported = ["default"];
            return new ModelProfile(id, new(source.SupportsVision, source.SupportsTools, supported))
            {
                ThinkingMode = mode,
                DefaultThinking = ThinkingCapabilities.MigrateSelection(source.ApiFormat, profile?.SelectedLevel, source.ThinkingLevel, supported)
            };
        }).ToArray();
        var proxy = new ProviderProxy(source.ProxyMode, source.ProxyHost, source.ProxyPort, source.ProxyUsername);
        if (!string.IsNullOrWhiteSpace(source.ProxyUrl))
        {
            var legacyAddress = ProviderConfiguration.ParseProxy(source.ProxyUrl);
            if (string.IsNullOrWhiteSpace(proxy.Host)) proxy = proxy with { Host = legacyAddress.GetLeftPart(UriPartial.Authority), Port = legacyAddress.Port };
        }
        if (source.ValidatedAt is not null || !string.IsNullOrWhiteSpace(source.ValidationFingerprint))
            if (!warnings.Contains("来源历史连接测试未迁入，目标连接初始为未测试。")) warnings.Add("来源历史连接测试未迁入，目标连接初始为未测试。");
        if (source.CliIdentityVersions?.Any(pair => !ModelClientIdentity.IsVersion(pair.Value)) == true)
            if (!warnings.Contains("未导入无效的 CLI 版本缓存，继续使用内置版本。")) warnings.Add("未导入无效的 CLI 版本缓存，继续使用内置版本。");
        var draft = new ProviderDraft(source.ProviderId.ToString(), source.ProviderName, source.ApiFormat, source.BaseUrl, models, source.ModelsUrl)
        {
            Options = new()
            {
                DefaultModel = source.Model.Length == 0 ? null : source.Model,
                Proxy = proxy,
                CliIdentity = source.CliIdentity,
                CliIdentityVersions = (source.CliIdentityVersions ?? new()).Where(pair => ModelClientIdentity.IsVersion(pair.Value))
                    .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal),
                Reconnect = source.Reconnect,
                DormantThinkingProfiles = dormant
            }
        };
        return new(ProviderConfiguration.ValidateDraft(draft, Adapter(draft.Protocol).Protocol.Capabilities),
            string.IsNullOrEmpty(source.EncryptedApiKey) ? null : store.ReadKey(source.EncryptedApiKey),
            string.IsNullOrEmpty(source.EncryptedProxyPassword) ? null : store.ReadProxyPassword(source.EncryptedProxyPassword));
    }

    private bool SameLegacyProvider(StoredProvider target, LegacyProvider source) =>
        target.Draft.Id == source.Draft.Id && JsonSerializer.Serialize(target.Draft) == JsonSerializer.Serialize(source.Draft) &&
        (target.ProtectedKey is { } key ? store.ReadKey(key) : null) == NullIfEmpty(source.ApiKey) &&
        (target.ProtectedProxyPassword is { } password ? store.ReadProxyPassword(password) : null) == NullIfEmpty(source.ProxyPassword);

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    private byte[] ReadLegacyFile(string path, string expectedName, int limit)
    {
        try
        {
            var fullPath = Path.GetFullPath(path);
            if (!Path.GetFileName(fullPath).Equals(expectedName, StringComparison.OrdinalIgnoreCase) ||
                fullPath.Equals(store.Pathname, StringComparison.OrdinalIgnoreCase) || fullPath.StartsWith("\\\\", StringComparison.Ordinal))
                throw new IOException();
            for (var candidate = fullPath; candidate is not null; candidate = Path.GetDirectoryName(candidate))
                if ((File.GetAttributes(candidate) & FileAttributes.ReparsePoint) != 0) throw new IOException();
            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length is <= 0 || stream.Length > limit) throw new IOException();
            var bytes = new byte[checked((int)stream.Length)];
            stream.ReadExactly(bytes);
            return bytes;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { throw new InvalidOperationException("来源设置来源不可读取、路径未验证或超过大小上限，原文件未改动。"); }
    }

    private static JsonDocument ParseLegacy(ReadOnlyMemory<byte> bytes) => JsonDocument.Parse(bytes.Span.StartsWith(new byte[] { 0xef, 0xbb, 0xbf }) ? bytes[3..] : bytes,
        new JsonDocumentOptions { MaxDepth = 40 });

    private static JsonElement Member(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new JsonException();
        JsonElement value = default;
        foreach (var property in root.EnumerateObject())
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                if (value.ValueKind != JsonValueKind.Undefined) throw new JsonException();
                value = property.Value;
            }
        return value;
    }

    [System.Diagnostics.DebuggerDisplay("旧版设置档案（受保护凭据）")]
    private sealed class LegacyProvider(ProviderDraft draft, string? apiKey, string? proxyPassword)
    {
        internal ProviderDraft Draft { get; } = draft;
        [System.Diagnostics.DebuggerBrowsable(System.Diagnostics.DebuggerBrowsableState.Never)]
        internal string? ApiKey { get; } = apiKey;
        [System.Diagnostics.DebuggerBrowsable(System.Diagnostics.DebuggerBrowsableState.Never)]
        internal string? ProxyPassword { get; } = proxyPassword;
    }
    private sealed record LegacySelection(Guid ProviderId, string Model, string? ThinkingLevel);

    private sealed class LegacyCollection
    {
        public int Version { get; set; } = 1;
        public long Revision { get; set; }
        public JsonElement MaxConcurrentSessions { get; set; }
        public Guid? DefaultProviderId { get; set; }
        public List<LegacyProfile> Providers { get; set; } = [];
    }

    private sealed class LegacyProfile
    {
        public Guid ProviderId { get; set; }
        public string ProviderName { get; set; } = "默认连接";
        public string ApiFormat { get; set; } = "openai-chat-completions";
        public string BaseUrl { get; set; } = "https://api.openai.com/v1";
        public string? ModelsUrl { get; set; }
        public string Model { get; set; } = "";
        public string? EncryptedApiKey { get; set; }
        public string CliIdentity { get; set; } = "none";
        public Dictionary<string, string>? CliIdentityVersions { get; set; }
        public string? ValidationFingerprint { get; set; }
        public DateTimeOffset? ValidatedAt { get; set; }
        public string ProxyMode { get; set; } = "system";
        public string? ProxyUrl { get; set; }
        public string ProxyHost { get; set; } = "";
        public int ProxyPort { get; set; } = 7890;
        public string ProxyUsername { get; set; } = "";
        public string? EncryptedProxyPassword { get; set; }
        public string[] DiscoveredModels { get; set; } = [];
        public string? ThinkingLevel { get; set; }
        public Dictionary<string, ProviderThinkingProfile?>? ModelThinkingConfigurations { get; set; }
        public bool SupportsVision { get; set; }
        public bool SupportsTools { get; set; }
        public ProviderReconnectPolicy Reconnect { get; set; } = new();
    }
}
