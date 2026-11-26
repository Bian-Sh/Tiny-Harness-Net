using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using TinyHarness.Configuration;
using TinyHarness.Core;
using TinyHarness.Wpf.Localization;

namespace TinyHarness.Wpf.Settings;

public partial class WechatModelPicker : UserControl, INotifyPropertyChanged
{
    private ConfigurationService? configuration;
    private IReadOnlyList<ModelOption> catalog = [];
    private ModelSelection? selection;
    private ModelOption? resolved;
    private string? errorKey;
    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action<string, bool>? SaveFeedback;
    public event Action? OpenAiSettings;
    public bool HasError => errorKey is not null;
    public string ErrorText => errorKey is null ? "" : UiText.Get(errorKey);
    public string ModelDisplayName => resolved is not null ? ProviderLabel(resolved.Selection.ProviderId) + " · " + resolved.Selection.Model :
        selection is null ? UiText.Get("Assistant.NoModelConfigured") : UiText.Get("Provider.Unavailable") + " · " + selection.Model;
    public string ThinkingPickerLabel => ModelPickerContent.DescribeThinking(resolved is null ? null : selection?.Thinking ?? resolved.Selection.Thinking);

    public WechatModelPicker()
    {
        InitializeComponent();
        ModelPickerToggle.IsEnabled = false;
        SharedModelPicker.SelectionRequested += SaveSelection;
        SharedModelPicker.SettingsRequested += (_, _) => { ClosePopup(); OpenAiSettings?.Invoke(); };
        PropertyChangedEventManager.AddHandler(UiText.Current, (_, _) => Notify(), nameof(LocalizationService.CultureName));
    }

    public void Configure(ConfigurationService services)
    {
        configuration = services;
        ModelPickerToggle.IsEnabled = services.LoadError is null;
        Refresh();
    }

    public void Refresh(bool refreshPopup = true)
    {
        if (configuration is null) return;
        selection = configuration.WechatDefault;
        catalog = configuration.ListModels();
        resolved = catalog.FirstOrDefault(option => ModelPickerContent.CanRestore(option, selection));
        errorKey = resolved is null ? "Wechat.ModelUnavailable" : null;
        if (refreshPopup) SharedModelPicker.SetCatalog(catalog, selection, ProviderLabel);
        Notify();
    }

    private string ProviderLabel(string id) => configuration is null ? id : id == configuration.OfflineSelection.ProviderId
        ? UiText.Get("Assistant.OfflineProvider") : configuration.ListProviders().FirstOrDefault(item => item.Draft.Id == id)?.Draft.Name ?? id;

    private void SaveSelection(ModelSelection candidate)
    {
        if (configuration is null) return;
        var changedModel = selection is null || !ModelPickerContent.SameModel(selection, candidate);
        try
        {
            configuration.SetWechatDefault(candidate);
            Refresh(refreshPopup: false);
            if (changedModel) ClosePopup();
            SaveFeedback?.Invoke(UiText.Get("Shell.Saved"), false);
        }
        catch (InvalidOperationException)
        {
            Refresh();
            errorKey = "Wechat.ConfigurationFailed";
            Notify();
            SaveFeedback?.Invoke(ErrorText, true);
        }
    }

    internal void ClosePopup() => ModelPickerToggle.SetCurrentValue(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, false);
    private void Picker_Opened(object sender, RoutedEventArgs e) => Refresh();
    private void Notify() => PropertyChanged?.Invoke(this, new(null));
}
