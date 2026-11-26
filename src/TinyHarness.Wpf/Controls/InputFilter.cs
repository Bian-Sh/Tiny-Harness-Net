using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Threading;
using TinyHarness.Wpf.Localization;
using TinyHarness.Wpf.Theming;

namespace TinyHarness.Wpf.Controls;

public sealed record InputFilterItem(string Key, string Label, string? Hint = null, bool IsSelectable = true);
public sealed record InputFilterResult(IReadOnlyList<InputFilterItem> Items, bool HasMore,
    Func<IReadOnlyList<string>, bool> Apply);
public sealed class InputFilterOptions
{
    public required Func<string> Title { get; init; }
    public required Func<InputFilterResult> Read { get; init; }
    public required Func<string?, IReadOnlyList<string>, CancellationToken, Task<InputFilterResult?>> Query { get; init; }
    public required Func<IReadOnlyList<string>> SelectedKeys { get; init; }
    public required Func<string> SearchText { get; init; }
    public required Func<bool> IsCurrent { get; init; }
    public bool Multiple { get; init; }
    public int MaxSelections { get; init; } = int.MaxValue;
    /// <summary>后端是否支持关键词查询；否则仍保留输入框，在已查询候选中筛选。</summary>
    public bool SearchEnabled { get; init; } = true;
    public Action? Closed { get; init; }
}

/// <summary>原生输入框的附加查询入口；候选与回填由调用方提供，不持有业务查询逻辑。</summary>
public static class InputFilter
{
    public static readonly DependencyProperty OptionsProperty = DependencyProperty.RegisterAttached(
        "Options", typeof(InputFilterOptions), typeof(InputFilter), new PropertyMetadata(null, OptionsChanged));
    private static readonly DependencyProperty StateProperty = DependencyProperty.RegisterAttached("State", typeof(State), typeof(InputFilter));
    private static readonly DependencyPropertyKey ActionPropertyKey = DependencyProperty.RegisterAttachedReadOnly(
        "Action", typeof(Button), typeof(InputFilter), new PropertyMetadata(null));
    public static readonly DependencyProperty ActionProperty = ActionPropertyKey.DependencyProperty;
    public static void SetOptions(DependencyObject target, InputFilterOptions? value) => target.SetValue(OptionsProperty, value);
    public static InputFilterOptions? GetOptions(DependencyObject target) => (InputFilterOptions?)target.GetValue(OptionsProperty);
    public static Button? GetAction(DependencyObject target) => (Button?)target.GetValue(ActionProperty);
    public static bool IsOpen(TextBox box) => box.GetValue(StateProperty) is State state && state.Popup.IsOpen;
    public static void Close(TextBox box) { if (box.GetValue(StateProperty) is State state) state.Close(); }
    private static void OptionsChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not TextBox box) return;
        if (box.GetValue(StateProperty) is State previous) previous.Detach();
        box.ClearValue(StateProperty); box.ClearValue(ActionPropertyKey);
        if (args.NewValue is InputFilterOptions options)
        {
            var state = new State(box, options); box.SetValue(StateProperty, state); box.SetValue(ActionPropertyKey, state.Button);
        }
    }

    private sealed class State
    {
        private readonly TextBox owner;
        private readonly InputFilterOptions options;
        internal readonly Button Button;
        internal readonly Popup Popup;
        private readonly TextBox search = new() { Name = "InputFilterSearch", Height = 30, MaxLength = 100, Margin = new Thickness(0, 0, 6, 8) };
        private readonly StackPanel items = new();
        private readonly TextBlock status = new() { Name = "InputFilterStatus", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0), FontSize = 12 };
        private readonly Button queryButton;
        private readonly Button submit;
        private readonly ScrollViewer scroll;
        private readonly DispatcherTimer debounce = new() { Interval = TimeSpan.FromMilliseconds(350) };
        private readonly HashSet<string> selected = new(StringComparer.Ordinal);
        private readonly Dictionary<string,InputFilterItem> basket = new(StringComparer.Ordinal);
        private InputFilterResult? result;
        private CancellationTokenSource? request;
        private Window? window;
        private bool settingSearch, busy;
        internal State(TextBox owner, InputFilterOptions options)
        {
            this.owner = owner; this.options = options;
            Button = Icon(IconKind.Search, options.Title); Button.Name = "InputFilterButton";
            Button.Margin = new Thickness(0, 2, 2, 2); Button.Click += (_, _) => { if (Popup!.IsOpen) Close(); else Open(); };
            var panel = new Border { Name = "InputFilterPanel", Padding = new Thickness(14) };
            panel.SetResourceReference(Border.BackgroundProperty, "TinyHarness.PopupSurface");
            panel.SetResourceReference(TextElement.ForegroundProperty, "TinyHarness.Text");
            PopupMaterialSupport.SetReadingSurface(panel, true);
            KeyboardNavigation.SetTabNavigation(panel, KeyboardNavigationMode.Cycle);
            var grid = new Grid(); panel.Child = grid;
            grid.RowDefinitions.Add(new() { Height = GridLength.Auto }); grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) }); grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            var header = new DockPanel { Margin = new Thickness(0, 0, 0, 8) }; grid.Children.Add(header);
            var close = Icon(IconKind.Dismiss, () => UiText.Get("InputFilter.Close")); close.Click += (_, _) => Close(true);
            DockPanel.SetDock(close, Dock.Right); header.Children.Add(close);
            var title = new TextBlock { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            BindText(title, TextBlock.TextProperty, options.Title); header.Children.Add(title);
            var queryBar = new DockPanel(); Grid.SetRow(queryBar, 1); grid.Children.Add(queryBar);
            queryButton = Icon(IconKind.Search, () => UiText.Get("InputFilter.Search")); queryButton.Name = "InputFilterSearchButton";
            queryButton.Click += async (_, _) => await Query(options.SearchEnabled); DockPanel.SetDock(queryButton, Dock.Right); queryBar.Children.Add(queryButton);
            UiText.Bind(search, AutomationProperties.NameProperty, "InputFilter.Search"); UiText.Bind(search, FrameworkElement.ToolTipProperty, "InputFilter.Search");
            queryBar.Children.Add(search);
            scroll = new ScrollViewer { Content = items, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
            Grid.SetRow(scroll, 2); grid.Children.Add(scroll);
            var footer = new StackPanel(); Grid.SetRow(footer, 3); grid.Children.Add(footer);
            status.SetResourceReference(TextBlock.ForegroundProperty, "TinyHarness.Muted"); AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite); footer.Children.Add(status);
            submit = new Button { Name = "InputFilterApply", Margin = new Thickness(0, 8, 0, 0), MinHeight = 32, Visibility = options.Multiple ? Visibility.Visible : Visibility.Collapsed };
            submit.SetResourceReference(FrameworkElement.StyleProperty,"TinyHarness.FeedbackButton");
            UiText.Bind(submit, ContentControl.ContentProperty, "InputFilter.Apply"); UiText.Bind(submit, AutomationProperties.NameProperty, "InputFilter.Apply");
            submit.Click += (_, _) => Apply(); footer.Children.Add(submit);
            Popup = new Popup { Child = panel, PlacementTarget = owner, Placement = PlacementMode.Right, StaysOpen = false, AllowsTransparency = false };
            PopupMaterialSupport.SetEnabled(Popup, true);
            Popup.Opened += (_, _) => search.Focus();
            Popup.Closed += (_, _) => { debounce.Stop(); CancelQuery(); UnhookWindow(); options.Closed?.Invoke(); };
            panel.PreviewKeyDown += async (_, args) =>
            {
                if (args.Key == Key.Escape) { Close(true); args.Handled = true; }
                else if (args.Key == Key.Enter && search.IsKeyboardFocused) { args.Handled = true; await Query(options.SearchEnabled); }
                else if (args.Key == Key.Down && search.IsKeyboardFocused && items.Children.Count > 0)
                { items.Children[0].MoveFocus(new TraversalRequest(FocusNavigationDirection.First)); args.Handled = true; }
            };
            debounce.Tick += async (_, _) => { debounce.Stop(); await Query(options.SearchEnabled); };
            search.TextChanged += (_, _) =>
            {
                if (settingSearch || !Popup.IsOpen) return;
                if(!options.SearchEnabled){Render();return;}
                CancelQuery(); busy = true; Render(); debounce.Stop(); debounce.Start();
            };
            owner.Unloaded += Unloaded; owner.IsVisibleChanged += VisibleChanged; owner.PreviewKeyDown += OwnerKey;
        }
        private static Button Icon(IconKind icon, Func<string> label)
        {
            var button = new Button { Content = new AppIcon { Kind = icon, Width = 16, Height = 16 }, Width = 28, Height = 28, Padding = new Thickness(0), Background = System.Windows.Media.Brushes.Transparent, BorderThickness = new Thickness(0) };
            button.MinHeight=28;button.SetResourceReference(FrameworkElement.StyleProperty,"TinyHarness.FeedbackButton");
            BindText(button, FrameworkElement.ToolTipProperty, label); BindText(button, AutomationProperties.NameProperty, label); return button;
        }
        private static void BindText(DependencyObject target, DependencyProperty property, Func<string> text) =>
            System.Windows.Data.BindingOperations.SetBinding(target, property, new System.Windows.Data.Binding(nameof(UiText.Current.CultureName))
            { Source = UiText.Current, Converter = new LabelConverter(text) });
        private sealed class LabelConverter(Func<string> text) : System.Windows.Data.IValueConverter
        {
            public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) => text();
            public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) => throw new NotSupportedException();
        }
        private void Open()
        {
            if (!options.IsCurrent()) return;
            selected.Clear(); selected.UnionWith(options.SelectedKeys()); result = options.Read();basket.Clear();
            foreach(var item in result.Items.Where(item=>selected.Contains(item.Key)))basket[item.Key]=item;
            settingSearch = true; search.Text = options.SearchText(); settingSearch = false;
            // 直接沿用出货标签地址选择器的尺寸，不随输入框宽度拉伸。
            ((FrameworkElement)Popup.Child).Width = 352;
            ((FrameworkElement)Popup.Child).Height = Math.Max(180, Math.Min(440, (Window.GetWindow(owner)?.ActualHeight ?? 520) - 80));
            Render(); window = Window.GetWindow(owner); if (window is not null) { window.Deactivated += Deactivated; window.LocationChanged += Moved; window.SizeChanged += Resized; }
            Popup.IsOpen = true;
            // 输入框内未确认的文字就是本次检索词，打开时直接查询，不冒充已选记录。
            _ = Query(options.SearchEnabled);
        }
        private async Task Query(bool useSearch)
        {
            debounce.Stop(); if (!Popup.IsOpen || !options.IsCurrent()) return;
            CancelQuery(); var pending = request = new CancellationTokenSource(); busy = true; Render();
            try
            {
                var next = await options.Query(useSearch ? search.Text : null, selected.ToArray(), pending.Token);
                if (pending.IsCancellationRequested || !ReferenceEquals(request, pending) || !Popup.IsOpen || !options.IsCurrent()) return;
                if (next is null) { result = null; UiText.Bind(status, TextBlock.TextProperty, "InputFilter.Failed"); }
                else
                {
                    result = next;
                    foreach(var item in next.Items.Where(item=>selected.Contains(item.Key)))
                    {if(item.IsSelectable)basket[item.Key]=item;else{selected.Remove(item.Key);basket.Remove(item.Key);}}
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception) { if (ReferenceEquals(request, pending)) result = null; }
            finally
            {
                if (ReferenceEquals(request, pending)) { request = null; busy = false; if (Popup.IsOpen) Render(); }
                pending.Dispose();
            }
        }
        private void Render()
        {
            items.Children.Clear(); queryButton.IsEnabled = !busy; submit.IsEnabled = !busy && result is not null;
            if (busy) { UiText.Bind(status, TextBlock.TextProperty, "InputFilter.Loading"); return; }
            if (result is null) { UiText.Bind(status, TextBlock.TextProperty, "InputFilter.Failed"); return; }
            var terms=search.Text.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries);
            var visible=options.SearchEnabled?result.Items:result.Items.Where(item=>terms.All(term=>(item.Label+" "+item.Hint).Contains(term,StringComparison.CurrentCultureIgnoreCase))).ToArray();
            BindText(status, TextBlock.TextProperty, () => !options.SearchEnabled?UiText.Format("InputFilter.LocalCount",visible.Count,result.Items.Count):result.Items.Count == 0 ? UiText.Get("InputFilter.Empty") : UiText.Format(result.HasMore ? "InputFilter.More" : "InputFilter.Count", result.Items.Count));
            var retained=options.Multiple?basket.Values.Where(item=>selected.Contains(item.Key)&&!visible.Any(current=>current.Key==item.Key)).ToArray():[];
            if(retained.Length>0){var heading=new TextBlock{Margin=new Thickness(8,4,8,4),FontWeight=FontWeights.SemiBold};UiText.Bind(heading,TextBlock.TextProperty,"InputFilter.Selected");items.Children.Add(heading);}
            foreach (var item in retained.Concat(visible))
            {
                var body = new StackPanel(); body.Children.Add(new TextBlock { Text = item.Label, TextWrapping = TextWrapping.Wrap });
                if (!string.IsNullOrWhiteSpace(item.Hint)) { var hint = new TextBlock { Text = item.Hint, FontSize = 12, TextWrapping = TextWrapping.Wrap }; hint.SetResourceReference(TextBlock.ForegroundProperty, "TinyHarness.Muted"); body.Children.Add(hint); }
                ButtonBase row;
                if (options.Multiple)
                {
                    var check = new CheckBox { Content = body, IsChecked = selected.Contains(item.Key) };
                    check.SetResourceReference(FrameworkElement.StyleProperty,"TinyHarness.FeedbackCheckBox");
                    check.Checked += (_, _) =>
                    {
                        if(!selected.Contains(item.Key)&&selected.Count>=options.MaxSelections)
                        {check.IsChecked=false;BindText(status,TextBlock.TextProperty,()=>UiText.Format("InputFilter.SelectionLimit",options.MaxSelections));return;}
                        selected.Add(item.Key);basket[item.Key]=item;
                    };
                    check.Unchecked += (_, _) => {selected.Remove(item.Key);basket.Remove(item.Key);}; row = check;
                }
                else { var button = new Button { Content = body, Background = System.Windows.Media.Brushes.Transparent, BorderThickness = new Thickness(0) };button.SetResourceReference(FrameworkElement.StyleProperty,"TinyHarness.FeedbackButton"); button.Click += (_, _) => { selected.Clear(); selected.Add(item.Key); Apply(); }; row = button; }
                row.Name = "InputFilterChoice"; row.Tag = item.Key; row.IsEnabled = item.IsSelectable; row.MinHeight = 36; row.Padding = new Thickness(8, 6, 8, 6); row.Margin = new Thickness(0, 2, 0, 2); row.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                AutomationProperties.SetName(row, item.Label + (string.IsNullOrWhiteSpace(item.Hint) ? "" : ", " + item.Hint)); items.Children.Add(row);
            }
            scroll.ScrollToTop();
        }
        private void Apply()
        {
            if (busy || result is null || !options.IsCurrent()) return;
            var keys = options.Multiple ? selected.ToArray() : result.Items.Where(item => selected.Contains(item.Key) && item.IsSelectable).Select(item => item.Key).ToArray();
            if (result.Apply(keys)) Close(true); else { UiText.Bind(status, TextBlock.TextProperty, "InputFilter.Failed"); }
        }
        internal void Close(bool focus = false) { Popup.IsOpen = false; if (focus && owner.IsLoaded) owner.Focus(); }
        private void CancelQuery() { request?.Cancel(); request = null; busy = false; }
        private void UnhookWindow() { if (window is null) return; window.Deactivated -= Deactivated; window.LocationChanged -= Moved; window.SizeChanged -= Resized; window = null; }
        private void Deactivated(object? sender, EventArgs args) => Close();
        private void Moved(object? sender, EventArgs args) => Close();
        private void Resized(object sender, SizeChangedEventArgs args) => Close();
        private void Unloaded(object sender, RoutedEventArgs args) => Close();
        private void VisibleChanged(object sender, DependencyPropertyChangedEventArgs args) { if (args.NewValue is false) Close(); }
        private void OwnerKey(object sender, KeyEventArgs args) { if (args.Key == Key.F4 || (args.Key == Key.Down && Keyboard.Modifiers.HasFlag(ModifierKeys.Alt))) { Open(); args.Handled = true; } }
        internal void Detach() { Close(); debounce.Stop(); CancelQuery(); UnhookWindow(); owner.Unloaded -= Unloaded; owner.IsVisibleChanged -= VisibleChanged; owner.PreviewKeyDown -= OwnerKey; }
    }
}
