using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;
using TinyHarness.Wpf.Theming;
namespace TinyHarness.Wpf.Controls;

/// <summary>交互叠色远离文字亮度，避免浅色文字按钮在按下时反而失去对比度。</summary>
public sealed class ContrastShadeConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is Color color && ThemeService.Luminance(color) < 0.179 ? Brushes.White : Brushes.Black;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
