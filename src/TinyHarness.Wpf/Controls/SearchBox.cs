using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace TinyHarness.Wpf.Controls;

public static class SearchBox
{
    public static readonly RoutedUICommand ClearCommand = new(nameof(ClearCommand), nameof(ClearCommand), typeof(SearchBox));

    public static readonly RoutedEvent ClearedEvent = EventManager.RegisterRoutedEvent("Cleared", RoutingStrategy.Bubble, typeof(RoutedEventHandler), typeof(SearchBox));
    public static void AddClearedHandler(DependencyObject value, RoutedEventHandler handler) => ((UIElement)value).AddHandler(ClearedEvent, handler);
    public static void RemoveClearedHandler(DependencyObject value, RoutedEventHandler handler) => ((UIElement)value).RemoveHandler(ClearedEvent, handler);

    static SearchBox()
    {
        CommandManager.RegisterClassCommandBinding(typeof(TextBox), new CommandBinding(ClearCommand, (_, e) =>
        {
            if (e.OriginalSource is not TextBox box) return;
            box.SetCurrentValue(TextBox.TextProperty, string.Empty);
            box.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            box.Focus();
            box.RaiseEvent(new RoutedEventArgs(ClearedEvent, box));
            e.Handled = true;
        }));
    }
}
