using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using TinyHarness.Configuration;
using TinyHarness.Wpf.Localization;

namespace TinyHarness.Wpf.Settings;

/// <summary>显示微信通道设置；扫码与轮询由宿主提供。</summary>
public partial class WechatSettingsView : UserControl
{
    private bool updating;
    private bool bound;
    private bool pairing;
    public event Action? PairingRequested;
    public event Action? UnbindRequested;
    public event Action<bool>? ConnectionRequested;
    public event Action<string, bool>? SaveFeedback;
    public event Action? OpenAiSettings;

    public WechatSettingsView()
    {
        InitializeComponent();
        ThemeService.EnsureResources(this);
        EnabledToggle.IsEnabled = BindButton.IsEnabled = false;
        WechatModelSelector.OpenAiSettings += () => OpenAiSettings?.Invoke();
        WechatModelSelector.SaveFeedback += (text, error) => SaveFeedback?.Invoke(text, error);
        Unloaded += (_, _) => WechatModelSelector.ClosePopup();
    }

    public void Configure(ConfigurationService services) => WechatModelSelector.Configure(services);
    public void RefreshModels() => WechatModelSelector.Refresh();

    public void SetConnection(string? status, bool ready, bool bound, bool enabled, bool pairing, ImageSource? image = null)
    {
        updating = true;
        try
        {
            this.bound = bound;
            this.pairing = pairing;
            EnabledToggle.IsEnabled = ready && !pairing;
            EnabledToggle.IsChecked = enabled;
            BindButton.IsEnabled = ready;
            var key = pairing ? "Settings.Common.Cancel" : bound ? "Wechat.Unbind" : "Wechat.Bind";
            ((AppIcon)BindButton.Content).Kind = pairing ? IconKind.Dismiss : bound ? IconKind.SignOut : IconKind.Camera;
            UiText.Bind(BindButton, ToolTipProperty, bound && !pairing ? "Wechat.Unbind.Hint" : key);
            UiText.Bind(BindButton, AutomationProperties.NameProperty, key);
            StatusText.Text = status;
            StatusText.Visibility = string.IsNullOrEmpty(status) ? Visibility.Collapsed : Visibility.Visible;
            QrImage.Source = image;
            QrImage.Visibility = image is null ? Visibility.Collapsed : Visibility.Visible;
        }
        finally { updating = false; }
    }

    private void Enabled_Changed(object sender, RoutedEventArgs e)
    {
        if (!updating) ConnectionRequested?.Invoke(EnabledToggle.IsChecked == true);
    }

    private async void Binding_Click(object sender, RoutedEventArgs e)
    {
        if (!bound || pairing) PairingRequested?.Invoke();
        else if (await SettingsConfirmation.ShowAsync(this, UiText.Get("Wechat.UnbindTitle"), UiText.Get("Wechat.UnbindConfirm"), UiText.Get("Wechat.Unbind")))
            UnbindRequested?.Invoke();
    }
}
