using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using TinyHarness.Wpf.Localization;
using TinyHarness.Core;

namespace TinyHarness.Wpf;

/// <summary>对话和设置共用的模型菜单，按服务商和模型的稳定标识保存选择。</summary>
public partial class ModelPickerContent : UserControl
{
    private bool restoring;
    private string?[] levels = [null];
    private EventHandler? settingsRequested;

    public event Action<ModelSelection>? SelectionRequested;
    public event EventHandler? SettingsRequested
    {
        add { settingsRequested += value; SettingsButton.Visibility = Visibility.Visible; }
        remove { settingsRequested -= value; if (settingsRequested is null) SettingsButton.Visibility = Visibility.Collapsed; }
    }

    public ListBox ModelListControl => ModelList;
    public Slider ThinkingSliderControl => ThinkingSlider;
    public TextBlock EmptyText => ModelListEmpty;
    public ModelPickerContent()
    {
        InitializeComponent();
        ThemeService.EnsureResources(this);
        AiUi.BindLabel(ThinkingLabel, TextBlock.TextProperty, () => DescribeThinking(levels[(int)ThinkingSlider.Value]));
    }

    public void SetCatalog(IReadOnlyList<ModelOption> models, ModelSelection selection, Func<string, string>? providerLabel = null)
    {
        restoring = true;
        try
        {
            var rows = models.Select(model =>
            {
                var id = model.Selection.ProviderId;
                return new PickerRow(model, id, providerLabel?.Invoke(id) ?? id, model.Selection.Model);
            }).ToList();
            var view = new ListCollectionView(rows);
            view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(PickerRow.ProviderId)));
            ModelList.ItemsSource = view;
            ModelList.SelectedItem = rows.FirstOrDefault(row => CanRestore(row.Option, selection));
            ModelListEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            ShowThinking((ModelList.SelectedItem as PickerRow)?.Option, selection.Thinking);
        }
        finally { restoring = false; }
    }

    internal static bool SameModel(ModelSelection left, ModelSelection right) => left.ProviderId == right.ProviderId && left.Model == right.Model;

    internal static bool CanRestore(ModelOption option, ModelSelection selection) => SameModel(option.Selection, selection)
        && (selection.Thinking is null || option.Capabilities.ThinkingLevels?.Contains(selection.Thinking) == true);

    public static string DescribeThinking(string? level) => level switch
    {
        null or "default" => UiText.Get("Assistant.ThinkingDefault"),
        "off" => UiText.Get("Assistant.ThinkingOff"),
        "minimal" => UiText.Get("Assistant.ThinkingMinimal"),
        "low" => UiText.Get("Assistant.ThinkingLow"),
        "medium" => UiText.Get("Assistant.ThinkingMedium"),
        "high" => UiText.Get("Assistant.ThinkingHigh"),
        "xhigh" => UiText.Get("Assistant.ThinkingExtraHigh"),
        "max" => UiText.Get("Assistant.ThinkingMax"),
        _ => level
    };

    private void ShowThinking(ModelOption? model, string? selected)
    {
        var supported = model?.Capabilities.ThinkingLevels ?? [];
        // 模型有显式档位时，不能加一个声明之外的“默认”。无显式档位的宿主仍可省略参数。
        levels = supported.Count > 0 && (supported.Contains("default") || model?.Selection.Thinking is not null)
            ? [.. supported] : [null, .. supported];
        ThinkingSlider.IsEnabled = levels.Length > 1;
        ThinkingSlider.Maximum = levels.Length - 1;
        ThinkingSlider.Value = Math.Max(0, Array.IndexOf(levels, selected ?? model?.Selection.Thinking ??
            (supported.Contains("default") ? "default" : null)));
        RefreshThinkingLabel();
    }

    private void ModelList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (restoring || e.AddedItems.Count == 0 || e.AddedItems[0] is not PickerRow row) return;
        restoring = true;
        try { ShowThinking(row.Option, row.Option.Selection.Thinking); }
        finally { restoring = false; }
        SelectionRequested?.Invoke(row.Option.Selection);
    }

    private void ThinkingSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (restoring || ModelList.SelectedItem is not PickerRow row || levels.Length < 2) return;
        var level = levels[Math.Clamp((int)Math.Round(e.NewValue), 0, levels.Length - 1)];
        RefreshThinkingLabel();
        SelectionRequested?.Invoke(row.Option.Selection with { Thinking = level });
    }

    private void RefreshThinkingLabel() => BindingOperations.GetBindingExpression(ThinkingLabel, TextBlock.TextProperty)?.UpdateTarget();

    private void SettingsButton_Click(object sender, RoutedEventArgs e) => settingsRequested?.Invoke(this, EventArgs.Empty);

    private void ProviderModelHeader_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Space or Key.Return) || sender is not ToggleButton header) return;
        // 键盘展开不使用鼠标捕获，避免关闭 Popup。
        if (!e.IsRepeat) header.SetCurrentValue(ToggleButton.IsCheckedProperty, header.IsChecked != true);
        e.Handled = true;
    }

    private sealed record PickerRow(ModelOption Option, string ProviderId, string ProviderName, string Model)
    {
        public override string ToString() => Model;
    }
}
