using System.Windows.Controls;
using TinyHarness.Configuration;

namespace TinyHarness.Wpf.Settings;

/// <summary>供其它宿主单独嵌入的服务商与桌面模型设置。</summary>
public sealed class AiSettingsView : UserControl
{
    public AiSettingsView(ConfigurationService configuration)
    {
        ThemeService.EnsureResources(this);
        var providers = new AiProviderSettingsSection();
        providers.Configure(configuration);
        Content = new ScrollViewer
        {
            Content = providers, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
    }
}
