using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using TinyHarness.Core;

namespace TinyHarness.Configuration;

internal sealed record StoredProvider(ProviderDraft Draft, string? ProtectedKey, string? ProtectedProxyPassword = null);
internal sealed record StoredConfiguration(int Version, long Revision, IReadOnlyList<StoredProvider> Providers,
    ModelSelection? Desktop, ModelSelection? Wechat,
    int? MaxConcurrentSessions = null, bool DesktopPreferenceSaved = false, bool WechatPreferenceSaved = false)
{
    internal const int CurrentVersion = 1;
    internal static readonly StoredConfiguration Empty = new(CurrentVersion, 0, [], null, null);
}

internal sealed class ModelSettingsStore(string path, ISecretProtector secrets, string offlineProviderId)
{
    internal string Pathname => path;
    internal byte[] UnprotectDocument(byte[] ciphertext)
    {
        try { return secrets.Unprotect(ciphertext); }
        catch (Exception) { throw new InvalidOperationException("微信模型设置无法解密，原文件未改动。"); }
    }

    internal const string LoadFailure = "模型配置读取失败或凭据无法解密，原文件未改动。";
    private const int MaxBytes = 2 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true
    };

    internal StoredConfiguration Read()
    {
        FileStream stream;
        try { stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete); }
        catch (FileNotFoundException) { return StoredConfiguration.Empty; }
        catch (DirectoryNotFoundException) { return StoredConfiguration.Empty; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new InvalidOperationException(LoadFailure); }

        try
        {
            using (stream)
            {
                if (stream.Length > MaxBytes) throw new InvalidOperationException();
                var data = JsonSerializer.Deserialize<StoredConfiguration>(stream, JsonOptions);
                if (data is null || data.Version != StoredConfiguration.CurrentVersion || data.Revision < 1 ||
                    data.Providers is null || data.Providers.Count > ProviderConfiguration.MaxProviders || data.MaxConcurrentSessions is < 2 ||
                    !ProviderConfiguration.ValidSelection(data.Desktop) || !ProviderConfiguration.ValidSelection(data.Wechat))
                    throw new InvalidOperationException();
                var ids = new HashSet<string>(StringComparer.Ordinal) { offlineProviderId };
                var providers = new List<StoredProvider>(data.Providers.Count);
                foreach (var provider in data.Providers)
                {
                    if (provider?.Draft is null || !ids.Add(provider.Draft.Id)) throw new InvalidOperationException();
                    var draft = ProviderConfiguration.ValidateDraft(provider.Draft, null);
                    if (provider.ProtectedKey is not null && ReadKey(provider.ProtectedKey).Length == 0) throw new InvalidOperationException();
                    if (provider.ProtectedProxyPassword is not null && ReadProxyPassword(provider.ProtectedProxyPassword).Length == 0) throw new InvalidOperationException();
                    providers.Add(provider with { Draft = draft });
                }
                return data with { Providers = providers.AsReadOnly() };
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            throw new InvalidOperationException(LoadFailure);
        }
    }

    internal void Write(StoredConfiguration state)
    {
        var staged = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var ownsStage = false;
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(state, JsonOptions);
            if (bytes.Length > MaxBytes) throw new InvalidOperationException("模型配置超过安全大小上限，原文件未改动。");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var stream = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsStage = true;
                stream.Write(bytes);
                stream.Flush(true);
            }
            File.Move(staged, path, true);
            ownsStage = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("模型配置保存失败，上一份有效配置未改动。请检查目录权限。");
        }
        finally
        {
            try { if (ownsStage) File.Delete(staged); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    internal string ReadKey(string protectedKey) => ReadSecret(protectedKey, ProviderConfiguration.ValidateKey);
    internal string ReadProxyPassword(string protectedKey) => ReadSecret(protectedKey, ProviderConfiguration.ValidateProxyPassword);

    private string ReadSecret(string protectedKey, Action<string?> validate)
    {
        try
        {
            if (protectedKey.Length > 64 * 1024) throw new InvalidOperationException();
            var plaintext = secrets.Unprotect(Convert.FromBase64String(protectedKey));
            try
            {
                var key = Utf8.GetString(plaintext);
                validate(key);
                return key;
            }
            finally { CryptographicOperations.ZeroMemory(plaintext); }
        }
        catch (Exception) { throw new InvalidOperationException(LoadFailure); }
    }

    internal string ProtectKey(string key)
    {
        var plaintext = Utf8.GetBytes(key);
        try
        {
            var protectedKey = secrets.Protect(plaintext);
            if (protectedKey.Length == 0 || protectedKey.Length > 48 * 1024) throw new InvalidOperationException();
            return Convert.ToBase64String(protectedKey);
        }
        catch (Exception) { throw new InvalidOperationException("凭据保护失败，上一份有效配置未改动。"); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }
}
