using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using TinyHarness.Configuration;
using TinyHarness.Core;
using TinyHarness.OpenAI;
using Xunit;

namespace TinyHarness.Configuration.Tests;

public sealed class ConfigurationTests : IDisposable
{
    private const string Key = "synthetic-key-for-tests-only";
    private readonly string directory = Path.Combine(Path.GetTempPath(), "TinyHarness.Configuration.Tests", Guid.NewGuid().ToString("N"));
    private readonly HttpClient http = new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false });
    private static readonly ModelSelection OfflineSelection = new("offline", "activity-plan");
    private static readonly ModelBinding Offline = new(OfflineSelection, new OfflineModel(), new());
    private string Pathname => Path.Combine(directory, "model-settings.json");

    [Fact]
    public void DesktopAndWechatSelectionsPersistIndependently()
    {
        var configuration = Open();
        Assert.Equal(OfflineSelection, configuration.DesktopDefault);
        Assert.Equal(OfflineSelection, configuration.WechatDefault);

        configuration.SaveProvider(Draft("first"), Key);
        configuration.SaveProvider(Draft("second"), Key);
        var desktop = new ModelSelection("first", "model", "low");
        var wechat = new ModelSelection("second", "model");
        configuration.SetDesktopDefault(desktop);
        Assert.Equal(OfflineSelection, configuration.WechatDefault);
        configuration.SetWechatDefault(wechat);

        var reloaded = Open();
        Assert.Equal(desktop, reloaded.Resolve(reloaded.DesktopDefault).Selection);
        Assert.Equal(wechat, reloaded.Resolve(reloaded.WechatDefault).Selection);
        using var saved = JsonDocument.Parse(File.ReadAllBytes(Pathname));
        Assert.Equal(1, saved.RootElement.GetProperty("version").GetInt32());
        Assert.Equal(4, saved.RootElement.GetProperty("revision").GetInt64());
    }

    [Fact]
    public void DeletedExplicitSelectionNeverFallsBackToAnotherProvider()
    {
        var configuration = Open();
        var selected = new ModelSelection("first", "model");
        configuration.SaveProvider(Draft("first"), Key);
        configuration.SaveProvider(Draft("second"), Key);
        configuration.SetDesktopDefault(selected);
        configuration.DeleteProvider("first");

        var reloaded = Open();
        Assert.Equal(selected, reloaded.DesktopDefault);
        Assert.Contains("重新选择", Assert.Throws<InvalidOperationException>(() => reloaded.Resolve(selected)).Message);
        Assert.DoesNotContain(reloaded.ListModels(), model => model.Selection == selected);
        Assert.Equal(OfflineSelection, reloaded.WechatDefault);

        reloaded.SetDesktopDefault(null);
        Assert.Equal(OfflineSelection, Open().DesktopDefault);
    }

    [Fact]
    public void InvalidDraftAndFailedProtectionLeavePreviousFileUnchanged()
    {
        var secrets = new TestSecrets();
        var configuration = Open(secrets);
        var draft = Draft("first");
        configuration.SaveProvider(draft, Key);
        var saved = File.ReadAllBytes(Pathname);

        Assert.Throws<InvalidOperationException>(() => configuration.SaveProvider(draft with { Endpoint = "https://user:pass@example.invalid/v1" }));
        Assert.Throws<InvalidOperationException>(() => configuration.SaveProvider(draft with { ModelsEndpoint = "http://127.0.0.1:80/models" }));
        Assert.Throws<InvalidOperationException>(() => configuration.SaveProvider(draft with { Protocol = "not-registered" }));
        Assert.Throws<InvalidOperationException>(() => configuration.SaveProvider(draft with
        {
            Models = [new("model", new ModelCapabilities(ThinkingLevels: ["unsupported"]))]
        }));

        secrets.FailProtect = true;
        var error = Assert.Throws<InvalidOperationException>(() => configuration.SaveProvider(draft with { Name = "新名称" }, "other-synthetic-key"));
        Assert.DoesNotContain("other-synthetic-key", error.ToString());
        Assert.Equal(saved, File.ReadAllBytes(Pathname));
        Assert.Equal("first", configuration.ListProviders().Single().Draft.Name);
    }

    [Fact]
    public void UnreadableOrUnsupportedFileIsNotReplaced()
    {
        var draft = Draft("first");
        Open().SaveProvider(draft, Key);
        var saved = File.ReadAllBytes(Pathname);

        var cannotDecrypt = Open(new TestSecrets { FailUnprotect = true });
        Assert.NotNull(cannotDecrypt.LoadError);
        Assert.Throws<InvalidOperationException>(() => cannotDecrypt.SaveProvider(draft, Key));
        Assert.Equal(saved, File.ReadAllBytes(Pathname));

        const string future = "{\"version\":20,\"revision\":1,\"providers\":[]}";
        File.WriteAllText(Pathname, future);
        var unsupported = Open();
        Assert.NotNull(unsupported.LoadError);
        Assert.Throws<InvalidOperationException>(() => unsupported.SetDesktopDefault(null));
        Assert.Equal(future, File.ReadAllText(Pathname));
    }

    [Fact]
    public void StaleServiceCannotOverwriteNewerRevision()
    {
        var first = Open();
        var stale = Open();
        first.SaveProvider(Draft("first"), Key);
        var saved = File.ReadAllBytes(Pathname);

        Assert.Throws<InvalidOperationException>(() => stale.SaveProvider(Draft("second"), Key));
        Assert.Equal(saved, File.ReadAllBytes(Pathname));
    }

    [Fact]
    public void WriteFailureLeavesSavedAndInMemoryStateUnchanged()
    {
        if (!OperatingSystem.IsWindows()) return;
        var configuration = Open();
        var draft = Draft("first");
        configuration.SaveProvider(draft, Key);
        var saved = File.ReadAllBytes(Pathname);

        using var reader = new FileStream(Pathname, FileMode.Open, FileAccess.Read, FileShare.Read);
        Assert.Throws<InvalidOperationException>(() => configuration.SaveProvider(draft with { Name = "新名称" }));
        Assert.Equal(saved, File.ReadAllBytes(Pathname));
        Assert.Equal("first", configuration.ListProviders().Single().Draft.Name);
        Assert.Empty(Directory.EnumerateFiles(directory, "*.tmp"));
    }

    [Fact]
    public void WindowsProtectorKeepsKeyOutOfTheConfigurationDocument()
    {
        if (!OperatingSystem.IsWindows()) return;
        var configuration = Open(new DpapiSecretProtector());
        configuration.SaveProvider(Draft("first"), Key);

        using var document = JsonDocument.Parse(File.ReadAllText(Pathname));
        var stored = document.RootElement.GetProperty("providers")[0];
        var encrypted = stored.GetProperty("protectedKey").GetString()!;
        Assert.DoesNotContain(Key, document.RootElement.GetRawText());
        Assert.NotEqual(Key, Encoding.UTF8.GetString(Convert.FromBase64String(encrypted)));
        var reloaded = Open(new DpapiSecretProtector());
        Assert.True(reloaded.ListProviders().Single().HasApiKey);
        Assert.NotNull(reloaded.Resolve(new("first", "model")).Client);
    }

    [Fact]
    public async Task ModelListAndTestAreExplicitAndFailuresLeaveLastValidFile()
    {
        await using var server = await LoopbackModelServer.StartAsync();
        var configuration = Open();
        var draft = Draft("first") with { Endpoint = server.At("/gateway/v1") };
        configuration.SaveProvider(draft, Key);
        Assert.Empty(server.Requests);
        Assert.Equal(ConnectionTestState.Untested, configuration.GetTestResult(draft, null, "model").State);

        var models = await configuration.DiscoverModelsAsync(draft);
        Assert.Equal(new[] { "alternative", "model" }, models);
        Assert.Equal(ConnectionTestState.Untested, configuration.GetTestResult(draft, null, "model").State);

        var tested = await configuration.TestConnectionAsync(draft, null, "model");
        Assert.Equal(ConnectionTestState.Success, tested.State);
        Assert.Equal(ConnectionTestState.Success, configuration.GetTestResult(draft, null, "model").State);
        Assert.Equal(ConnectionTestState.Untested, configuration.GetTestResult(draft, "new-synthetic-key", "model").State);
        Assert.Equal(ConnectionTestState.Untested, configuration.GetTestResult(draft with { Endpoint = server.At("/bad/v1") }, null, "model").State);
        Assert.All(server.Requests, request => Assert.Equal("Bearer " + Key, request.Authorization));
        var saved = File.ReadAllBytes(Pathname);

        var bad = draft with { Endpoint = server.At("/bad/v1") };
        var rejected = await configuration.TestConnectionAsync(bad, "new-synthetic-key", "model");
        Assert.Equal(ConnectionTestState.Failed, rejected.State);
        Assert.Contains("401", rejected.Message);
        Assert.DoesNotContain("new-synthetic-key", rejected.Message);
        var discoveryError = await Assert.ThrowsAsync<ProviderRequestException>(() => configuration.DiscoverModelsAsync(bad));
        Assert.Equal(401, discoveryError.StatusCode);
        Assert.DoesNotContain(Key, discoveryError.ToString());
        Assert.Equal(saved, File.ReadAllBytes(Pathname));
    }

    [Fact]
    public async Task AResolvedBindingKeepsItsEndpointAndCredentialAfterAnEdit()
    {
        await using var server = await LoopbackModelServer.StartAsync();
        var configuration = Open();
        var original = Draft("first") with { Endpoint = server.At("/before/v1") };
        configuration.SaveProvider(original, Key);
        var selection = new ModelSelection("first", "model");
        var originalBinding = configuration.Resolve(selection);

        configuration.SaveProvider(original with { Endpoint = server.At("/after/v1") }, "replacement-synthetic-key");
        var revisedBinding = configuration.Resolve(selection);

        var request = new ModelRequest("model", null, [new(ChatRole.User, "开始")], []);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        foreach (var binding in new[] { originalBinding, revisedBinding })
            await foreach (var _ in binding.Client.StreamAsync(request, timeout.Token)) { }

        Assert.Collection(server.Requests,
            sent => { Assert.Equal("/before/v1/chat/completions", sent.Path); Assert.Equal("Bearer " + Key, sent.Authorization); },
            sent => { Assert.Equal("/after/v1/chat/completions", sent.Path); Assert.Equal("Bearer replacement-synthetic-key", sent.Authorization); });
    }

    [Fact]
    public async Task ChangingOriginCannotForwardThePreviousCredential()
    {
        await using var original = await LoopbackModelServer.StartAsync();
        await using var other = await LoopbackModelServer.StartAsync();
        var configuration = Open();
        var draft = Draft("first") with { Endpoint = original.At("/v1") };
        configuration.SaveProvider(draft, Key);
        var edited = draft with { Endpoint = other.At("/v1") };
        Assert.Throws<InvalidOperationException>(() => configuration.SaveProvider(edited));
        Assert.Equal(ConnectionTestState.Failed, (await configuration.TestConnectionAsync(edited, null, "model")).State);
        Assert.Empty(other.Requests);
        Assert.Equal(draft.Endpoint, configuration.ListProviders().Single().Draft.Endpoint);
    }

    [Fact]
    public async Task CrossFragmentCredentialEchoIsRedactedBeforeConversationPersistence()
    {
        await using var server = await LoopbackModelServer.StartAsync(async context =>
        {
            context.Response.ContentType = "text/event-stream";
            await LoopbackModelServer.Frame(context, """{"choices":[{"index":0,"delta":{"content":"before synthetic-key-"}}]}""");
            await LoopbackModelServer.Frame(context, """{"choices":[{"index":0,"delta":{"content":"for-tests-only after"}}]}""");
            await LoopbackModelServer.Frame(context, """{"choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}""");
            await LoopbackModelServer.Frame(context, "[DONE]");
        });
        var configuration = Open();
        configuration.SaveProvider(Draft("first") with { Endpoint = server.At("/v1") }, Key);
        var history = Path.Combine(directory, "history");
        var hub = new ConversationHub(new FileConversationStore(history), configuration.Resolve);
        var id = hub.Create("desktop", new ModelSelection("first", "model"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));

        var sent = await hub.SendAsync(id, "开始", cancellationToken: timeout.Token);
        Assert.Equal(TurnState.Completed, sent.State);
        Assert.Equal("before [密钥已隐藏] after", sent.Messages.Last().Text);
        Assert.DoesNotContain(Key, File.ReadAllText(Directory.EnumerateFiles(history, "*.json").Single()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EscapedCredentialInModelToolArgumentsNeverReachesTheHost(bool propertyName)
    {
        var escaped = string.Concat(Key.Select(ch => $"\\u{(int)ch:x4}"));
        var arguments = propertyName ? "{\"" + escaped + "\":\"value\"}" : "{\"list\":[{\"nested\":\"" + escaped + "\"}]}";
        var requests = 0;
        await using var server = await LoopbackModelServer.StartAsync(async context =>
        {
            context.Response.ContentType = "application/json";
            var body = Interlocked.Increment(ref requests) == 1
                ? JsonSerializer.Serialize(new
                {
                    choices = new[] { new { finish_reason = "tool_calls", message = new { tool_calls = new[]
                    {
                        new { id = "call_1", type = "function", function = new { name = "capture", arguments } }
                    } } } }
                })
                : """{"choices":[{"finish_reason":"stop","message":{"content":"已经处理"}}]}""";
            await context.Response.WriteAsync(body);
        });
        var configuration = Open();
        configuration.SaveProvider(Draft("first") with
        {
            Endpoint = server.At("/v1"), Models = [new("model", new ModelCapabilities(Tools: true))]
        }, Key);
        var history = Path.Combine(directory, "history");
        var ranTool = false;
        var tool = new ChatTool(new("capture", "记录参数", "{\"type\":\"object\"}"), (value, _) =>
        {
            ranTool = true;
            return Task.FromResult(propertyName ? value.EnumerateObject().Single().Name : value.GetProperty("list")[0].GetProperty("nested").GetString()!);
        });
        var hub = new ConversationHub(new FileConversationStore(history), configuration.Resolve, [tool]);
        var id = hub.Create("desktop", new ModelSelection("first", "model"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));

        var sent = await hub.SendAsync(id, "开始", cancellationToken: timeout.Token);
        var stored = File.ReadAllText(Directory.EnumerateFiles(history, "*.json").Single());
        Assert.DoesNotContain(Key, stored);
        Assert.Equal(TurnState.Failed, sent.State);
        Assert.False(ranTool);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task LegacyImportPreservesStableReferencesAndPreferencesWithoutWritingSecrets()
    {
        var secrets = new TestSecrets();
        var configuration = Open(secrets);
        await using var server = await LoopbackModelServer.StartAsync();
        const string first = "0f162d30-a672-4c35-adc9-df99b43f4131";
        const string second = "f2ab94f3-11f0-4239-b8af-1307ab10e4d6";
        var endpoint = server.At("/gateway/v1");
        var thinkingProfile = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"anthropic-messages\n{endpoint}\nz-first")));
        var source = SourceFile("model-settings.json", JsonSerializer.Serialize(new
        {
            Version = 1, Revision = 9, MaxConcurrentSessions = 4, DefaultProviderId = first,
            Providers = new object[]
            {
                new
                {
                    ProviderId = first, ProviderName = "合成一", ApiFormat = "anthropic-messages", BaseUrl = endpoint,
                    Model = "old-default", DiscoveredModels = new[] { "z-first", "a-second" }, SupportsVision = true, SupportsTools = true,
                    EncryptedApiKey = Protect(secrets, Key), ProxyMode = "custom", ProxyUrl = "http://127.0.0.1:44556", ProxyUsername = "fixture-user",
                    EncryptedProxyPassword = Protect(secrets, "fixture-proxy-password"), CliIdentity = "claude-code",
                    CliIdentityVersions = new Dictionary<string, string> { ["claude-code"] = "2.2.0" },
                    Reconnect = new { EnabledStatusCodes = new[] { 529 }, CustomRules = new[] { new { StatusCode = 599, Note = "合成规则", Enabled = true } } },
                    ModelThinkingConfigurations = new Dictionary<string, object>
                    {
                        [thinkingProfile] = new { ControlMode = "effort", SupportedLevels = new[] { "default", "xhigh" }, SelectedLevel = "xhigh" }
                    }
                },
                new { ProviderId = second, ProviderName = "合成二", ApiFormat = "openai-responses", BaseUrl = endpoint,
                    Model = "a-second", EncryptedApiKey = Protect(secrets, "fixture-key-two"), ThinkingLevel = "off" }
            }
        }));
        var wechat = SourceFile("settings.dat", secrets.Protect(Encoding.UTF8.GetBytes($$$$"""
            {"FormatVersion":2,"Settings":{"Model":{"ProviderId":"{{{{second}}}}","Model":"a-second","ThinkingLevel":"low"},"Enabled":true,"Permission":3,"BotToken":"never-import-token","PermissionGrant":{"PeerId":"never-import-peer"}}}
            """)));
        var original = File.ReadAllBytes(source);

        var result = configuration.ImportLegacySettings(source, wechat);
        Assert.Equal(2, result.AddedProviders);
        Assert.True(result.DesktopImported);
        Assert.True(result.WechatImported);
        Assert.True(result.ConcurrencyImported);
        Assert.Empty(result.Warnings);
        Assert.Empty(server.Requests);
        Assert.Equal(original, File.ReadAllBytes(source));

        var reloaded = Open(secrets);
        Assert.Equal(4, reloaded.MaxConcurrentSessions);
        Assert.Equal(new ModelSelection(first, "z-first", "xhigh"), reloaded.DesktopDefault);
        Assert.Equal(new ModelSelection(second, "a-second", "low"), reloaded.WechatDefault);
        Assert.Equal(new ModelSelection(first, "z-first", "xhigh"), reloaded.ListModels()[1].Selection);
        Assert.Equal(new[] { first, second }, reloaded.ListProviders().Select(profile => profile.Draft.Id));
        var imported = reloaded.ListProviders()[0];
        Assert.Equal(new[] { "z-first", "a-second", "old-default" }, imported.Draft.Models.Select(model => model.Model));
        Assert.Equal("old-default", imported.Draft.Options.DefaultModel);
        Assert.Equal("effort", imported.Draft.Models[0].ThinkingMode);
        Assert.Equal("xhigh", imported.Draft.Models[0].DefaultThinking);
        Assert.Equal(new[] { "default", "xhigh" }, imported.Draft.Models[0].Capabilities.ThinkingLevels);
        Assert.True(imported.HasApiKey && imported.HasProxyPassword && imported.Draft.Models[0].Capabilities.Images && imported.Draft.Models[0].Capabilities.Tools);
        Assert.Equal(new ProviderProxy("custom", "http://127.0.0.1", 44556, "fixture-user"), imported.Draft.Options.Proxy);
        Assert.Equal("2.2.0", imported.Draft.Options.CliIdentityVersions["claude-code"]);
        Assert.True(imported.Draft.Options.Reconnect.IsEnabled(599));
        Assert.False(imported.Draft.Options.Reconnect.IsEnabled(500));
        Assert.Equal("default", reloaded.ListProviders()[1].Draft.Models[0].DefaultThinking);
        var saved = File.ReadAllBytes(Pathname);
        foreach (var forbidden in new[] { Key, "fixture-key-two", "fixture-proxy-password", "never-import-token", "never-import-peer" })
            Assert.DoesNotContain(forbidden, Encoding.UTF8.GetString(saved));
        Assert.Equal(2, reloaded.ImportLegacySettings(source, wechat).ExistingProviders);
        Assert.Equal(saved, File.ReadAllBytes(Pathname));
    }

    [Fact]
    public void LegacyImportNeverRemapsAnExistingProviderAndCommitsNothingOnBadSecret()
    {
        var secrets = new TestSecrets();
        var configuration = Open(secrets);
        const string id = "0f162d30-a672-4c35-adc9-df99b43f4131";
        configuration.SaveProvider(Draft(id), Key);
        configuration.SetMaxConcurrentSessions(7);
        configuration.SetWechatDefault(new(id, "model"));
        var saved = File.ReadAllBytes(Pathname);
        var source = SourceFile("model-settings.json", $$"""
            {"ProviderId":"{{id}}","ProviderName":"替换","ApiFormat":"openai-chat-completions","BaseUrl":"http://127.0.0.1:8021/v1","Model":"model","EncryptedApiKey":"{{Protect(secrets, Key)}}"}
            """);
        var result = configuration.ImportLegacySettings(source);
        Assert.Equal(1, result.ConflictingProviders);
        Assert.NotEmpty(result.Warnings);
        Assert.False(result.DesktopImported);
        Assert.Equal(OfflineSelection, configuration.DesktopDefault);
        Assert.Equal(7, configuration.MaxConcurrentSessions);
        Assert.Equal(saved, File.ReadAllBytes(Pathname));

        File.WriteAllText(source, $$"""
            {"Providers":[{"ProviderId":"{{Guid.NewGuid()}}","EncryptedApiKey":"{{Protect(secrets, Key)}}"},{"ProviderId":"{{Guid.NewGuid()}}","EncryptedApiKey":"not-a-protected-credential"}]}
            """);
        Assert.Throws<InvalidOperationException>(() => configuration.ImportLegacySettings(source));
        Assert.Equal(saved, File.ReadAllBytes(Pathname));
        Assert.Single(configuration.ListProviders());
    }

    [Fact]
    public void LegacyLegacyWechatConnectionIsIgnoredInsteadOfMatchingItsModelByName()
    {
        var secrets = new TestSecrets();
        var configuration = Open(secrets);
        var source = SourceFile("model-settings.json", $$"""
            {"ProviderName":"旧连接","Model":"model","EncryptedApiKey":"{{Protect(secrets, Key)}}"}
            """);
        var wechat = SourceFile("settings.dat", secrets.Protect("""
            {"FormatVersion":1,"Settings":{"Model":{"Model":"model","BaseUrl":"http://127.0.0.1:9999"}},"ApiKey":"never-import"}
            """u8.ToArray()));
        var result = configuration.ImportLegacySettings(source, wechat);
        Assert.Equal(1, result.AddedProviders);
        Assert.Equal("00000000-0000-0000-0000-000000000001", configuration.DesktopDefault.ProviderId);
        Assert.Equal(OfflineSelection, configuration.WechatDefault);
        Assert.False(result.WechatImported);
        Assert.DoesNotContain("never-import", File.ReadAllText(Pathname));
    }

    [Fact]
    public void LegacyUnreadableWechatLeavesExistingConfigAndAllStagedProvidersUntouched()
    {
        var secrets = new TestSecrets();
        var configuration = Open(secrets);
        configuration.SaveProvider(Draft("first"), Key);
        var saved = File.ReadAllBytes(Pathname);
        var source = SourceFile("model-settings.json", $$"""
            {"ProviderName":"未提交","Model":"model","EncryptedApiKey":"{{Protect(secrets, Key)}}"}
            """);
        var wechat = SourceFile("settings.dat", "invalid ciphertext");

        Assert.Throws<InvalidOperationException>(() => configuration.ImportLegacySettings(source, wechat));
        Assert.Equal(saved, File.ReadAllBytes(Pathname));
        Assert.Equal("first", Assert.Single(configuration.ListProviders()).Draft.Id);
    }

    [Fact]
    public void CurrentUserDpapiImportKeepsAnExplicitOfflineDefaultAndReprotectsBothSecrets()
    {
        if (!OperatingSystem.IsWindows()) return;
        var secrets = new DpapiSecretProtector();
        var configuration = Open(secrets);
        configuration.SetDesktopDefault(null);
        const string id = "0f162d30-a672-4c35-adc9-df99b43f4131";
        var key = Protect(secrets, Key);
        var proxyPassword = Protect(secrets, "测试代理密码");
        var source = SourceFile("model-settings.json", $$"""
            {"ProviderId":"{{id}}","ProviderName":"合成旧连接","Model":"model","ProxyMode":"custom","ProxyHost":"https://[::1]","ProxyPort":9972,"ProxyUsername":"test-user","EncryptedApiKey":"{{key}}","EncryptedProxyPassword":"{{proxyPassword}}"}
            """);
        var wechat = SourceFile("settings.dat", secrets.Protect(Encoding.UTF8.GetBytes($$$"""
            {"Settings":{"ModelStableSelection":{"ProviderId":"{{{id}}}","Model":"model"},"Permission":4},"FormatVersion":2}
            """)));

        var result = configuration.ImportLegacySettings(source, wechat);
        Assert.False(result.DesktopImported);
        Assert.True(result.WechatImported);
        var reloaded = Open(secrets);
        Assert.Equal(OfflineSelection, reloaded.DesktopDefault);
        Assert.Equal(new ModelSelection(id, "model"), reloaded.WechatDefault);
        Assert.Equal(new ProviderProxy("custom", "https://[::1]", 9972, "test-user"), reloaded.ListProviders()[0].Draft.Options.Proxy);
        Assert.NotNull(reloaded.Resolve(reloaded.WechatDefault).Client);
        var target = File.ReadAllText(Pathname);
        Assert.DoesNotContain(key, target);
        Assert.DoesNotContain(proxyPassword, target);
        Assert.DoesNotContain("测试代理密码", target);
    }

    [Fact]
    public void AddingMovingAndDuplicatingProvidersPreservesModelOrderAndProtectedOptions()
    {
        var configuration = Open();
        var draft = Draft("first") with
        {
            Models = [new("z-model", new()), new("a-model", new())],
            Options = new() { DefaultModel = "a-model", Proxy = new("custom", "127.0.0.1", 3128, "fixture") }
        };
        configuration.SaveProvider(draft, Key, "fixture-proxy-password");
        configuration.SaveProvider(Draft("second"), Key);
        configuration.MoveProvider("second", 0);
        var duplicate = configuration.DuplicateProvider("first");
        Assert.NotEqual("first", duplicate.Draft.Id);
        Assert.True(duplicate.HasApiKey);
        Assert.True(duplicate.HasProxyPassword);
        Assert.Equal(new[] { "second", "first", duplicate.Draft.Id }, Open().ListProviders().Select(provider => provider.Draft.Id));
        Assert.Equal(new[] { "z-model", "a-model" }, duplicate.Draft.Models.Select(model => model.Model));
        var foreignProxy = draft with { Options = draft.Options with { Proxy = draft.Options.Proxy with { Port = 3129 } } };
        var saved = File.ReadAllBytes(Pathname);
        Assert.Throws<InvalidOperationException>(() => configuration.SaveProvider(foreignProxy));
        Assert.Equal(saved, File.ReadAllBytes(Pathname));
    }

    private static string Protect(ISecretProtector protector, string text) => Convert.ToBase64String(protector.Protect(Encoding.UTF8.GetBytes(text)));
    private string SourceFile(string name, string payload) => SourceFile(name, Encoding.UTF8.GetBytes(payload));
    private string SourceFile(string name, byte[] payload)
    {
        var root = Path.Combine(directory, "source");
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, name);
        File.WriteAllBytes(path, payload);
        return path;
    }

    private ConfigurationService Open(ISecretProtector? secrets = null) => new(Pathname, secrets ?? new TestSecrets(),
        [new OpenAiAdapter(http), new OpenAiResponsesAdapter(http), new AnthropicMessagesAdapter(http)], Offline);

    private static ProviderDraft Draft(string id) => new(id, id, OpenAiAdapter.ProtocolId, "http://127.0.0.1:8020/v1",
        [new("model", new ModelCapabilities(ThinkingLevels: ["low"]))]);

    public void Dispose()
    {
        http.Dispose();
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
    }

    private sealed class TestSecrets : ISecretProtector
    {
        private static readonly byte[] Entropy = SHA256.HashData("synthetic-test-only"u8);
        public bool FailProtect { get; set; }
        public bool FailUnprotect { get; init; }

        public byte[] Protect(byte[] plaintext)
        {
            if (FailProtect) throw new CryptographicException(Encoding.UTF8.GetString(plaintext));
            var nonce = RandomNumberGenerator.GetBytes(12);
            var encrypted = new byte[plaintext.Length + nonce.Length + 16];
            nonce.CopyTo(encrypted, 0);
            using var aes = new AesGcm(Entropy, 16);
            aes.Encrypt(nonce, plaintext, encrypted.AsSpan(nonce.Length + 16), encrypted.AsSpan(nonce.Length, 16));
            return encrypted;
        }

        public byte[] Unprotect(byte[] ciphertext)
        {
            if (FailUnprotect) throw new CryptographicException();
            var plaintext = new byte[ciphertext.Length - 28];
            using var aes = new AesGcm(Entropy, 16);
            aes.Decrypt(ciphertext.AsSpan(0, 12), ciphertext.AsSpan(28), ciphertext.AsSpan(12, 16), plaintext);
            return plaintext;
        }
    }

    private sealed class OfflineModel : IChatModel
    {
        public async IAsyncEnumerable<ModelEvent> StreamAsync(ModelRequest request, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            yield return new TextDelta("离线");
        }
    }
}
