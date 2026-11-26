using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace TinyHarness.Wpf.Controls;

public static class DataGridRowSelection
{
    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(DataGridRowSelection), new PropertyMetadata(false, (d, e) =>
        {
            if (d is not DataGridRow row) return;
            if ((bool)e.NewValue) row.PreviewMouseLeftButtonDown += SelectFromBlank;
            else row.PreviewMouseLeftButtonDown -= SelectFromBlank;
        }));
    public static void SetIsEnabled(DependencyObject value, bool enabled) => value.SetValue(IsEnabledProperty, enabled);
    public static bool GetIsEnabled(DependencyObject value) => (bool)value.GetValue(IsEnabledProperty);

    private static void SelectFromBlank(object sender, MouseButtonEventArgs e)
    {
        var row = (DataGridRow)sender;
        var grid = ItemsControl.ItemsControlFromItemContainer(row) as DataGrid;
        if (e.Handled || grid == null || grid.SelectionUnit != DataGridSelectionUnit.FullRow) return;
        for (var source = e.OriginalSource as DependencyObject; source != null && source != row; source = source is Visual ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source))
        {
            if (source is DataGridCell { Column: not null } or ButtonBase or TextBoxBase or Selector or Thumb or DataGridRowHeader) return;
        }
        // 列后的占位区域不走 DataGridCell 的默认选中逻辑，转交真实单元格，保留 Ctrl/Shift 原生语义。
        var presenter = FindChild<DataGridCellsPresenter>(row);
        DataGridCell? cell = null;
        for (var i = 0; i < grid.Columns.Count && cell == null; i++)
            cell = presenter?.ItemContainerGenerator.ContainerFromIndex(i) as DataGridCell;
        if (cell == null) return;
        cell.RaiseEvent(new MouseButtonEventArgs(e.MouseDevice, e.Timestamp, e.ChangedButton)
        {
            RoutedEvent = Mouse.MouseDownEvent
        });
        e.Handled = true;
    }

    private static T? FindChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T found) return found;
            if (FindChild<T>(child) is T nested) return nested;
        }
        return null;
    }
}
