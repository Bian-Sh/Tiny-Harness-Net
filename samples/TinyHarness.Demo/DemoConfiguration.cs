using System.IO;
using System.Text.Json;
using TinyHarness.Configuration;
using TinyHarness.OpenAI;
using TinyHarness.Wpf;
using TinyHarness.Wpf.Localization;

namespace TinyHarness.Demo;

internal static class DemoConfiguration
{
    internal const string ModelsFile = "ai-settings.json";
    internal const string ThemeFile = "appearance.json";
    internal const string LanguageFile = "language.json";

    internal static ConfigurationService Open(string directory) => new(Path.Combine(directory, ModelsFile),
        new DpapiSecretProtector(), [new OpenAiAdapter(), new OpenAiResponsesAdapter(), new AnthropicMessagesAdapter()], OfflineActivityModel.Binding());

    internal static LegacyImportResult? ImportFirstRun(string target, string source, ConfigurationService configuration)
    {
        VerifyOrdinaryPath(target);
        VerifyOrdinaryPath(source);
        LegacyImportResult? result = null;
        if (!File.Exists(Path.Combine(target, ModelsFile)))
        {
            var modelPath = ExistingFile(source, "ai", "model-settings.json");
            var wechatPath = ExistingFile(source, "ai", "wechat", "settings.dat");
            if (modelPath is not null || wechatPath is not null)
            {
                result = configuration.ImportLegacySettings(modelPath, wechatPath);
                var readback = Open(target);
                if (readback.LoadError is not null || readback.ListProviders().Count != configuration.ListProviders().Count ||
                    readback.DesktopDefault != configuration.DesktopDefault || readback.WechatDefault != configuration.WechatDefault ||
                    readback.MaxConcurrentSessions != configuration.MaxConcurrentSessions)
                    throw new InvalidOperationException("AI 配置迁入后未能校验目标文件。");
            }
        }

        var themeTarget = Path.Combine(target, ThemeFile);
        if (!File.Exists(themeTarget) && ExistingFile(source, ThemeFile) is { } themeSource)
        {
            var theme = JsonSerializer.Deserialize<ThemeOptions>(ReadPreference(themeSource)) ?? throw new InvalidOperationException("来源主题文件无效。");
            SaveNewPreference(themeTarget, theme.Normalize());
        }

        var languageTarget = Path.Combine(target, LanguageFile);
        if (!File.Exists(languageTarget) && ExistingFile(source, LanguageFile) is { } languageSource)
        {
            var preference = JsonSerializer.Deserialize<LanguagePreference>(ReadPreference(languageSource));
            if (preference is null || !LocalizationService.Languages.Any(item => item.Code == preference.Language))
                throw new InvalidOperationException("来源语言文件无效。");
            SaveNewPreference(languageTarget, preference);
        }
        return result;
    }

    private static byte[] ReadPreference(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is <= 0 or > 65536) throw new InvalidOperationException("来源偏好文件大小无效。");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static void SaveNewPreference<T>(string path, T value)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(value, new JsonSerializerOptions { WriteIndented = true });
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { stream.Write(data); stream.Flush(flushToDisk: true); }
            File.Move(temporary, path, overwrite: false);
            if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(data)) throw new InvalidOperationException("偏好迁入后未能校验目标文件。");
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static string? ExistingFile(string root, params string[] parts)
    {
        var path = Path.Combine([root, .. parts]);
        VerifyOrdinaryPath(path);
        return File.Exists(path) ? path : null;
    }

    internal static void VerifyOrdinaryPath(string path)
    {
        for (var current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("配置路径包含未经确认的重解析点。");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    private sealed record LanguagePreference(string Language);
}
