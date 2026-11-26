using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using TinyHarness.Wpf.Localization;

namespace TinyHarness.Wpf;

internal static class AiUi
{
    internal static TextBlock Text(string text, double size = 13)
    {
        var block = new TextBlock { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 3) };
        block.SetResourceReference(TextBlock.ForegroundProperty, "TinyHarness.Text");
        return block;
    }

    internal static TextBlock SectionKey(string key)
    {
        var block = Text("", 12);
        block.Margin = new Thickness(0, 8, 0, 2);
        block.SetResourceReference(TextBlock.ForegroundProperty, "TinyHarness.Muted");
        UiText.Bind(block, TextBlock.TextProperty, key);
        return block;
    }

    internal static TextBox SelectableText(string text, double size = 13)
    {
        var box = new TextBox { Text = text, FontSize = size, IsReadOnly = true, IsTabStop = false, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 3, 0, 3), Padding = new Thickness(0), BorderThickness = new Thickness(0), Background = Brushes.Transparent, Cursor = Cursors.IBeam };
        box.SetResourceReference(Control.ForegroundProperty, "TinyHarness.Text");
        return box;
    }

    internal static TextBox SelectableLabel(Func<string> label, double size = 13)
    {
        var box = SelectableText("", size);
        BindLabel(box, TextBox.TextProperty, label);
        return box;
    }

    internal static TextBox Input(string label)
    {
        var box = new TextBox { Padding = new Thickness(8, 7, 8, 7), Margin = new Thickness(0, 3, 0, 3), FontSize = 13, MinHeight = 32 };
        AutomationProperties.SetName(box, label);
        AutomationProperties.SetHelpText(box, label);
        box.SetResourceReference(Control.ForegroundProperty, "TinyHarness.Text");
        box.SetResourceReference(Control.BackgroundProperty, "TinyHarness.Surface");
        box.SetResourceReference(Control.BorderBrushProperty, "TinyHarness.Border");
        return box;
    }

    internal static void BindLabel(DependencyObject target, DependencyProperty property, Func<string> label) =>
        BindingOperations.SetBinding(target, property, new Binding(nameof(LocalizationService.CultureName))
        {
            Source = UiText.Current, Mode = BindingMode.OneWay, Converter = new LabelConverter(label)
        });

    private sealed class LabelConverter(Func<string> label) : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => label();
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }
}
