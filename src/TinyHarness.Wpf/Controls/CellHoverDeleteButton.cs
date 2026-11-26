using System.Windows.Controls;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace TinyHarness.Wpf.Controls;

/// <summary>列表单元格共用删除入口：鼠标悬停或键盘进入行内时显示，不改变行选择。</summary>
public sealed class CellHoverDeleteButton : Button
{
    public static readonly DependencyProperty RevealHostProperty = DependencyProperty.Register(
        nameof(RevealHost), typeof(FrameworkElement), typeof(CellHoverDeleteButton));
    public FrameworkElement? RevealHost { get => (FrameworkElement?)GetValue(RevealHostProperty); set => SetValue(RevealHostProperty, value); }

    public CellHoverDeleteButton()
    {
        SetResourceReference(StyleProperty, "TinyHarness.CellHoverDeleteButton");
        Loaded += (_, _) =>
        {
            if (RevealHost is not null || BindingOperations.IsDataBound(this, RevealHostProperty)) return;
            for (var parent = VisualTreeHelper.GetParent(this); parent is not null; parent = VisualTreeHelper.GetParent(parent))
                if (parent is ListBoxItem or DataGridRow) { SetCurrentValue(RevealHostProperty, parent); break; }
        };
    }
}
