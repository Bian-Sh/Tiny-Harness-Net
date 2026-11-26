using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Data;
using System.Windows.Markup;
using TinyHarness.Wpf.Theming;

namespace TinyHarness.Wpf.Localization;

public sealed record LanguageOption(string Code, string Name)
{
    public override string ToString() => Name;
}

public sealed class LocalizationService(string? settingsPath = null) : INotifyPropertyChanged
{
    public const string DefaultLanguage = "zh-CN";
    public static IReadOnlyList<LanguageOption> Languages { get; } = Array.AsReadOnly<LanguageOption>(
        [new("zh-CN", "简体中文"), new("zh-TW", "繁體中文"), new("en-US", "English")]);

    private static readonly IReadOnlyDictionary<string, Dictionary<string, string>> Catalogs = LoadCatalogs();
    private string cultureName = DefaultLanguage;
    public string CultureName => cultureName;
    public CultureInfo Culture => CultureInfo.GetCultureInfo(CultureName);
    public string? LoadWarning { get; private set; }

    public string this[string key]
    {
        get
        {
            if (Catalogs[CultureName].TryGetValue(key, out var value)) return value;
            return Catalogs[DefaultLanguage].TryGetValue(key, out value) ? value : key;
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public void Initialize(string? overridePath = null)
    {
        if (overridePath is not null) settingsPath = Path.GetFullPath(overridePath);
        LoadWarning = null;
        var language = DefaultLanguage;
        try
        {
            if (settingsPath is not null && File.Exists(settingsPath))
            {
                var saved = JsonSerializer.Deserialize<LanguagePreference>(File.ReadAllText(settingsPath));
                language = Normalize(saved?.Language) ?? DefaultLanguage;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            LoadWarning = "Shell.LanguageReadFailed";
        }
        Apply(language);
    }

    public void SetLanguage(string language)
    {
        var next = Normalize(language) ?? throw new ArgumentOutOfRangeException(nameof(language));
        if (next == CultureName) return;
        if (settingsPath is not null) PreferenceFile.Save(settingsPath, JsonSerializer.Serialize(new LanguagePreference(next)));
        Apply(next);
    }

    private void Apply(string language)
    {
        if (language == CultureName) return;
        cultureName = language;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CultureName)));
    }

    private static string? Normalize(string? language) => Languages
        .FirstOrDefault(item => string.Equals(item.Code, language, StringComparison.OrdinalIgnoreCase))?.Code;

    private static IReadOnlyDictionary<string, Dictionary<string, string>> LoadCatalogs()
    {
        var assembly = typeof(LocalizationService).Assembly;
        var names = assembly.GetManifestResourceNames();
        return Languages.ToDictionary(item => item.Code, item =>
        {
            var catalog = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var name in names.Where(name => name.StartsWith("TinyHarness.Wpf.Localization.Resources.", StringComparison.Ordinal)
                && name.EndsWith($".{item.Code}.json", StringComparison.Ordinal)))
            {
                using var stream = assembly.GetManifestResourceStream(name)!;
                foreach (var entry in JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!)
                    catalog.Add(entry.Key, entry.Value);
            }
            return catalog;
        });
    }

    private sealed record LanguagePreference(string Language);
}

public static class UiText
{
    public static LocalizationService Current { get; } = new();
    public static CultureInfo Culture => Current.Culture;

    public static void Initialize(string? settingsPath = null)
    {
        Current.Initialize(settingsPath);
        IsInitialized = true;
        CultureInfo.CurrentUICulture = Culture;
    }
    internal static bool IsInitialized { get; private set; }

    public static void SetLanguage(string language)
    {
        Current.SetLanguage(language);
        CultureInfo.CurrentUICulture = Culture;
    }

    public static string Get(string key) => Current[key];
    public static string Format(string key, params object?[] arguments) => string.Format(Culture, Get(key), arguments);

    public static void Bind(DependencyObject target, DependencyProperty property, string key) =>
        BindingOperations.SetBinding(target, property, CreateBinding(key));

    internal static Binding CreateBinding(string key) => new($"[{key}]") { Source = Current, Mode = BindingMode.OneWay };
}

[MarkupExtensionReturnType(typeof(object))]
public sealed class TextExtension(string key) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider) => UiText.CreateBinding(key).ProvideValue(serviceProvider);
}
