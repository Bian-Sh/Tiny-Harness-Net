using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using TinyHarness.Core;

namespace TinyHarness.Configuration;

public sealed partial class ConfigurationService
{
    private static readonly object WriteGate = new();
    private static readonly ConnectionTestResult Untested = new(ConnectionTestState.Untested, "未测试");
    private readonly ConcurrentDictionary<string, TestEntry> tests = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IProviderAdapter> adapters;
    private readonly ModelSettingsStore store;
    private readonly ModelBinding offline;
    private StoredConfiguration state = StoredConfiguration.Empty;

    public ConfigurationService(string path, ISecretProtector secrets, IEnumerable<IProviderAdapter> adapters, ModelBinding offline)
    {
        this.offline = offline;
        this.adapters = adapters.ToDictionary(adapter => adapter.Protocol.Id, StringComparer.Ordinal);
        Protocols = Array.AsReadOnly(this.adapters.Values.Select(adapter => adapter.Protocol).ToArray());
        store = new ModelSettingsStore(Path.GetFullPath(path), secrets, offline.Selection.ProviderId);
        try { state = store.Read(); }
        catch (InvalidOperationException) { LoadError = ModelSettingsStore.LoadFailure; }
    }

    private StoredConfiguration State => Volatile.Read(ref state);
    public IReadOnlyList<ProviderProtocol> Protocols { get; }
    public string? LoadError { get; }
    public ModelSelection OfflineSelection => offline.Selection;
    public ModelSelection DesktopDefault => State.Desktop ?? offline.Selection;
    public ModelSelection WechatDefault => State.Wechat ?? offline.Selection;
    public int MaxConcurrentSessions => State.MaxConcurrentSessions ?? 2;
    public event Action? Changed;

    public IReadOnlyList<ProviderProfile> ListProviders() => State.Providers
        .Select(Profile).ToArray();

    public IReadOnlyList<ModelOption> ListModels()
    {
        var options = new List<ModelOption> { new(offline.Selection, "离线模型", offline.Capabilities) };
        foreach (var provider in State.Providers)
        {
            var draft = provider.Draft;
            if (provider.ProtectedKey is null || draft.Endpoint.Length == 0 || !adapters.TryGetValue(draft.Protocol, out var adapter)) continue;
            foreach (var model in draft.Models)
            {
                var effective = Effective(model, adapter);
                options.Add(new(new(draft.Id, model.Model, effective.DefaultThinking), $"{draft.Name} / {model.Model}", effective.Capabilities));
            }
        }
        return options.AsReadOnly();
    }

    public ModelBinding Resolve(ModelSelection selection)
    {
        if (!ProviderConfiguration.ValidSelection(selection)) throw SelectionFailure();
        if (selection.ProviderId == offline.Selection.ProviderId)
        {
            if (selection.Model != offline.Selection.Model || !SupportsThinking(offline.Capabilities, selection.Thinking)) throw SelectionFailure();
            return offline with { Selection = selection };
        }
        var snapshot = State;
        var (provider, adapter, model) = FindModel(snapshot, selection);
        var (_, connection) = Capture(snapshot, provider.Draft, null, null);
        IChatModel client;
        try { client = adapter.CreateModel(connection, model); }
        catch (Exception) { throw new InvalidOperationException("模型连接无法初始化，请检查配置并重新选择。"); }
        return new(selection, client, model.Capabilities);
    }

    public void SaveProvider(ProviderDraft draft, string? apiKey = null) => SaveProvider(draft, apiKey, null);

    public void SaveProvider(ProviderDraft draft, string? apiKey, string? proxyPassword)
    {
        draft = ProviderConfiguration.ValidateDraft(draft, Adapter(draft.Protocol).Protocol.Capabilities);
        ProviderConfiguration.ValidateKey(apiKey);
        ProviderConfiguration.ValidateProxyPassword(proxyPassword);
        if (draft.Id == offline.Selection.ProviderId) throw new InvalidOperationException("离线模型由宿主管理。");
        Change(current =>
        {
            var providers = current.Providers.ToList();
            var index = providers.FindIndex(provider => provider.Draft.Id == draft.Id);
            var previous = index >= 0 ? providers[index] : null;
            if (previous is null && providers.Count >= ProviderConfiguration.MaxProviders)
                throw new InvalidOperationException("最多可保存 32 套服务商配置。");
            if (apiKey is null && previous?.ProtectedKey is not null && !ProviderConfiguration.SharesCredentialScope(draft, previous.Draft))
                throw new InvalidOperationException("更换端点来源或协议后，请重新输入密钥。");
            if (proxyPassword is null && previous?.ProtectedProxyPassword is not null &&
                !ProviderConfiguration.SharesProxyCredentialScope(draft.Options.Proxy, previous.Draft.Options.Proxy))
                throw new InvalidOperationException("更换代理地址或用户名后，请重新输入代理密码。");
            var provider = new StoredProvider(draft, ProtectEdit(apiKey, previous?.ProtectedKey), ProtectEdit(proxyPassword, previous?.ProtectedProxyPassword));
            if (index < 0) providers.Add(provider);
            else providers[index] = provider;
            return current with { Providers = providers.AsReadOnly() };
        });
    }

    public void MoveProvider(string id, int targetIndex) => Change(current =>
    {
        var providers = current.Providers.ToList();
        var index = providers.FindIndex(item => item.Draft.Id == id);
        if (index < 0 || targetIndex < 0 || targetIndex >= providers.Count) throw new InvalidOperationException("服务商不存在或排序位置无效。");
        if (index == targetIndex) return current;
        var provider = providers[index];
        providers.RemoveAt(index);
        providers.Insert(targetIndex, provider);
        return current with { Providers = providers.AsReadOnly() };
    });

    public ProviderProfile DuplicateProvider(string id)
    {
        StoredProvider? duplicate = null;
        Change(current =>
        {
            var source = current.Providers.FirstOrDefault(item => item.Draft.Id == id) ?? throw new InvalidOperationException("服务商已不存在。");
            if (current.Providers.Count >= ProviderConfiguration.MaxProviders) throw new InvalidOperationException("最多可保存 32 套服务商配置。");
            var stem = source.Draft.Name.Length > 65 ? source.Draft.Name[..65] : source.Draft.Name;
            var names = current.Providers.Select(item => item.Draft.Name).ToHashSet(StringComparer.Ordinal);
            var name = stem + " 副本";
            for (var suffix = 2; names.Contains(name); suffix++) name = stem + " 副本 " + suffix;
            duplicate = source with { Draft = source.Draft with { Id = Guid.NewGuid().ToString(), Name = name } };
            return current with { Providers = Array.AsReadOnly(current.Providers.Append(duplicate).ToArray()) };
        });
        return Profile(duplicate!);
    }

    public void DeleteProvider(string id)
    {
        Change(current =>
        {
            if (!current.Providers.Any(item => item.Draft.Id == id)) throw new InvalidOperationException("服务商已不存在。");
            return current with { Providers = Array.AsReadOnly(current.Providers.Where(item => item.Draft.Id != id).ToArray()) };
        });
        tests.TryRemove(id, out _);
    }

    public void SetDesktopDefault(ModelSelection? selection) => SetDefault(selection, true);
    public void SetWechatDefault(ModelSelection? selection) => SetDefault(selection, false);
    public void SetMaxConcurrentSessions(int count)
    {
        if (count < 2) throw new InvalidOperationException("最大并行会话数必须为至少 2 的整数。");
        Change(current => current.MaxConcurrentSessions == count ? current : current with { MaxConcurrentSessions = count });
    }

    public ConnectionTestResult GetTestResult(ProviderDraft draft, string? apiKey, string? model) => GetTestResult(draft, apiKey, model, null);

    public ConnectionTestResult GetTestResult(ProviderDraft draft, string? apiKey, string? model, string? proxyPassword)
    {
        if (model is null || !tests.TryGetValue(draft.Id, out var entry)) return Untested;
        try
        {
            var (adapter, connection) = Capture(State, draft, apiKey, proxyPassword);
            var profile = draft.Models.FirstOrDefault(item => item.Model == model);
            return profile is not null && entry.Fingerprint == Fingerprint(draft.Protocol, connection, Effective(profile, adapter)) ? entry.Result : Untested;
        }
        catch (InvalidOperationException) { return Untested; }
    }

    public Task<ConnectionTestResult> TestConnectionAsync(ProviderDraft draft, string? apiKey, string? model, CancellationToken cancellationToken = default) =>
        TestConnectionAsync(draft, apiKey, model, null, cancellationToken);

    public async Task<ConnectionTestResult> TestConnectionAsync(ProviderDraft draft, string? apiKey, string? model, string? proxyPassword, CancellationToken cancellationToken = default)
    {
        TestEntry? entry = null;
        ConnectionTestResult result;
        try
        {
            var (adapter, connection) = Capture(State, draft, apiKey, proxyPassword);
            var profile = draft.Models.FirstOrDefault(item => item.Model == model)
                ?? throw new InvalidOperationException("请先选择用于测试的模型。");
            var effective = Effective(profile, adapter);
            entry = new TestEntry(Fingerprint(draft.Protocol, connection, effective), Untested);
            tests[draft.Id] = entry;
            try { await adapter.TestAsync(connection, effective, cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (ProviderRequestException) { throw; }
            catch (Exception) { throw new ProviderRequestException(ProviderRequestFailure.Network); }
            result = new(ConnectionTestState.Success, "连接测试成功");
        }
        catch (InvalidOperationException exception) { result = new(ConnectionTestState.Failed, exception.Message); }
        if (entry is not null) tests.TryUpdate(draft.Id, new TestEntry(entry.Fingerprint, result), entry);
        return result;
    }

    public Task<IReadOnlyList<string>> DiscoverModelsAsync(ProviderDraft draft, string? apiKey = null, CancellationToken cancellationToken = default) =>
        DiscoverModelsAsync(draft, apiKey, null, cancellationToken);

    public async Task<IReadOnlyList<string>> DiscoverModelsAsync(ProviderDraft draft, string? apiKey, string? proxyPassword, CancellationToken cancellationToken = default)
    {
        var (adapter, connection) = Capture(State, draft, apiKey, proxyPassword);
        try
        {
            var models = (await adapter.ListModelsAsync(connection, cancellationToken).ConfigureAwait(false))
                .Where(item => ProviderConfiguration.ValidId(item, 256)).Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal).Take(ProviderConfiguration.MaxModels + 1).ToArray();
            if (models.Length is 0 or > ProviderConfiguration.MaxModels) throw new ProviderRequestException(ProviderRequestFailure.InvalidResponse);
            return models;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (ProviderRequestException) { throw; }
        catch (Exception) { throw new ProviderRequestException(ProviderRequestFailure.Network); }
    }

    private void SetDefault(ModelSelection? selection, bool desktop) => Change(current =>
    {
        if (selection is not null)
        {
            if (selection.ProviderId == offline.Selection.ProviderId)
            {
                if (selection.Model != offline.Selection.Model || !SupportsThinking(offline.Capabilities, selection.Thinking)) throw SelectionFailure();
            }
            else _ = FindModel(current, selection);
        }
        return desktop ? current with { Desktop = selection, DesktopPreferenceSaved = true }
            : current with { Wechat = selection, WechatPreferenceSaved = true };
    });

    private void Change(Func<StoredConfiguration, StoredConfiguration> update)
    {
        lock (WriteGate)
        {
            if (LoadError is { } loadError) throw new InvalidOperationException(loadError);
            var current = State;
            if (current.Revision != store.Read().Revision)
                throw new InvalidOperationException("配置已被其他实例更新，请重新打开后编辑。原文件未改动。");
            var updated = update(current);
            if (ReferenceEquals(updated, current)) return;
            updated = updated with { Revision = checked(current.Revision + 1) };
            store.Write(updated);
            Volatile.Write(ref state, updated);
        }
        Changed?.Invoke();
    }

    private (StoredProvider Provider, IProviderAdapter Adapter, ModelProfile Model) FindModel(StoredConfiguration current, ModelSelection selection)
    {
        if (!ProviderConfiguration.ValidSelection(selection)) throw SelectionFailure();
        var provider = current.Providers.FirstOrDefault(item => item.Draft.Id == selection.ProviderId);
        var profile = provider?.Draft.Models.FirstOrDefault(item => item.Model == selection.Model);
        if (profile is null || provider?.ProtectedKey is null || provider.Draft.Endpoint.Length == 0 ||
            !adapters.TryGetValue(provider.Draft.Protocol, out var adapter)) throw SelectionFailure();
        var effective = Effective(profile, adapter);
        if (!SupportsThinking(effective.Capabilities, selection.Thinking)) throw SelectionFailure();
        return (provider, adapter, effective);
    }

    private (IProviderAdapter Adapter, ProviderConnection Connection) Capture(StoredConfiguration current, ProviderDraft draft, string? apiKey, string? proxyPassword)
    {
        if (LoadError is { } error) throw new InvalidOperationException(error);
        var adapter = Adapter(draft.Protocol);
        var options = ProviderConfiguration.ValidateOptions(draft.Options);
        var (endpoint, modelsEndpoint) = ProviderConfiguration.Endpoints(draft);
        if (endpoint is null) throw new InvalidOperationException("请填写服务端点。");
        var old = current.Providers.FirstOrDefault(provider => provider.Draft.Id == draft.Id);
        if (apiKey is null && old?.ProtectedKey is { } protectedKey && ProviderConfiguration.SharesCredentialScope(draft, old.Draft))
            apiKey = store.ReadKey(protectedKey);
        if (string.IsNullOrEmpty(apiKey)) throw new InvalidOperationException("请输入当前连接的密钥。");
        if (proxyPassword is null && options.Proxy.Mode == "custom" && old?.ProtectedProxyPassword is { } protectedProxy)
        {
            if (!ProviderConfiguration.SharesProxyCredentialScope(options.Proxy, old.Draft.Options.Proxy))
                throw new InvalidOperationException("更换代理地址或用户名后，请重新输入代理密码。");
            proxyPassword = store.ReadProxyPassword(protectedProxy);
        }
        return (adapter, new ProviderConnection(endpoint, modelsEndpoint, apiKey, options, options.Proxy.Mode == "custom" ? proxyPassword : null));
    }

    private IProviderAdapter Adapter(string? id) => id is not null && adapters.TryGetValue(id, out var adapter)
        ? adapter : throw new InvalidOperationException("服务商使用的协议未注册。");

    private static ModelProfile Effective(ModelProfile model, IProviderAdapter adapter)
    {
        var declared = model.Capabilities;
        var allowed = adapter.Protocol.Capabilities;
        var levels = (declared.ThinkingLevels ?? []).Where(level => allowed.ThinkingLevels?.Contains(level) == true).ToArray();
        return model with
        {
            Capabilities = new ModelCapabilities(declared.Images && allowed.Images, declared.Tools && allowed.Tools, Array.AsReadOnly(levels),
                declared.TextFiles && allowed.TextFiles),
            ThinkingMode = ThinkingCapabilities.GetControlMode(adapter.Protocol.Id, model),
            DefaultThinking = levels.Contains(model.DefaultThinking) ? model.DefaultThinking : null
        };
    }

    private static bool SupportsThinking(ModelCapabilities capabilities, string? level) => level is null || capabilities.ThinkingLevels?.Contains(level) == true;
    private static InvalidOperationException SelectionFailure() => new("所选服务商、模型或思考档位已不可用，请重新选择。");

    private string? ProtectEdit(string? input, string? existing) => input switch { null => existing, "" => null, _ => store.ProtectKey(input) };

    private static ProviderProfile Profile(StoredProvider provider) => new(provider.Draft, provider.ProtectedKey is not null)
        { HasProxyPassword = provider.ProtectedProxyPassword is not null };

    private static string Fingerprint(string protocol, ProviderConnection connection, ModelProfile model)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            protocol, connection.Endpoint, connection.ModelsEndpoint, model, connection.ApiKey, connection.ProxyPassword,
            connection.Options.Proxy, connection.Options.CliIdentity, CliVersion = ModelClientIdentity.GetVersion(connection.Options)
        });
        try { return Convert.ToHexString(SHA256.HashData(bytes)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private sealed class TestEntry(string fingerprint, ConnectionTestResult result)
    {
        internal string Fingerprint { get; } = fingerprint;
        internal ConnectionTestResult Result { get; } = result;
    }
}
