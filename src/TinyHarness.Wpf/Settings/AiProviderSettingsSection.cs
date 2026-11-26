using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using TinyHarness.Configuration;
using TinyHarness.Wpf.Localization;

namespace TinyHarness.Wpf.Settings;

/// <summary>管理服务商的展开、排序和默认选择，由配置库负责保存。</summary>
public partial class AiProviderSettingsSection : UserControl
{
    public event Action<string, bool>? SaveFeedback;
    public ObservableCollection<ProviderRow> Rows { get; } = [];
    public static readonly DependencyProperty DetailMaxHeightProperty = DependencyProperty.Register(
        nameof(DetailMaxHeight), typeof(double), typeof(AiProviderSettingsSection), new PropertyMetadata(360.0));
    public double DetailMaxHeight { get => (double)GetValue(DetailMaxHeightProperty); private set => SetValue(DetailMaxHeightProperty, value); }

    private ConfigurationService? configuration;
    private ProviderRow? expanded;
    private ScrollViewer? outerScroll;
    private readonly SettingsOrderDrag<ProviderRow> orderDrag;
    private bool changingToggle;
    private bool saveFailed;

    public AiProviderSettingsSection()
    {
        InitializeComponent();
        orderDrag = new(ProviderList, () => outerScroll, () => Rows.ToArray(), MoveProvider, "ProviderHeader");
        Loaded += Section_Loaded;
        Unloaded += (_, _) =>
        {
            CancelProviderDrag();
            if (outerScroll is not null) { outerScroll.SizeChanged -= Outer_SizeChanged; outerScroll.ScrollChanged -= Outer_ScrollChanged; }
            outerScroll = null;
        };
    }

    public void Configure(ConfigurationService services)
    {
        configuration = services;
        Rows.Clear();
        foreach (var profile in services.ListProviders()) Rows.Add(new ProviderRow(profile, services));
        RefreshSummary();
        AddProvider.IsEnabled = services.LoadError is null && services.Protocols.Count > 0;
        MaxConcurrentSessionsInput.Text = services.MaxConcurrentSessions.ToString(CultureInfo.InvariantCulture);
        MaxConcurrentSessionsInput.IsEnabled = services.LoadError is null;
        if (services.LoadError is { } error) ShowFeedback(error, true);
    }

    private void RefreshSummary()
    {
        if (configuration is null) return;
        foreach (var row in Rows) row.IsDefault = row.Profile.Draft.Id == configuration.DesktopDefault.ProviderId;
    }

    private void Section_Loaded(object sender, RoutedEventArgs e)
    {
        for (var parent = VisualTreeHelper.GetParent(this); parent is not null; parent = VisualTreeHelper.GetParent(parent))
            if (parent is ScrollViewer scroll) { outerScroll = scroll; break; }
        if (outerScroll is not null) { outerScroll.SizeChanged += Outer_SizeChanged; outerScroll.ScrollChanged += Outer_ScrollChanged; }
        UpdateHeight();
    }

    private void Outer_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateHeight();
    private void Outer_ScrollChanged(object sender, ScrollChangedEventArgs e) { if (e.ViewportHeightChange != 0) UpdateHeight(); }
    private void UpdateHeight() => DetailMaxHeight = Math.Max(120, (outerScroll?.ViewportHeight > 0 ? outerScroll.ViewportHeight : Window.GetWindow(this)?.ActualHeight ?? 520) - 100);

    public bool Flush()
    {
        if (configuration is null || configuration.LoadError is not null) return true;
        if (expanded?.Editor?.Flush() == false) return false;
        return SaveConcurrency();
    }

    public void CancelPendingOperations()
    {
        CancelProviderDrag();
        expanded?.Editor?.CancelPendingOperations();
    }

    private bool ToggleEditor(ProviderRow row)
    {
        if (configuration is null || configuration.LoadError is not null || !Flush()) return false;
        var closing = ReferenceEquals(expanded, row);
        if (expanded is { } previous)
        {
            previous.Editor?.CancelPendingOperations();
            previous.Editor = null;
            previous.IsExpanded = false;
            expanded = null;
        }
        if (closing) return true;
        var editor = new AiModelSettingsSection(configuration, row.Profile, () => row.DraftName);
        editor.UseEmbeddedPresentation();
        editor.Saved += updated => { row.Update(updated); RefreshSummary(); };
        editor.SaveFeedback += ShowFeedback;
        editor.ConfigurationStateChanged += row.StatusChanged;
        expanded = row;
        row.Editor = editor;
        row.IsExpanded = true;
        UpdateHeight();
        return true;
    }

    private void EditProvider_Toggled(object sender, RoutedEventArgs e)
    {
        if (changingToggle || sender is not ToggleButton { DataContext: ProviderRow row } toggle || (toggle.IsChecked == true) == row.IsExpanded) return;
        changingToggle = true;
        try { ToggleEditor(row); toggle.SetCurrentValue(ToggleButton.IsCheckedProperty, row.IsExpanded); }
        finally { changingToggle = false; }
    }

    private void NameInput_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (expanded?.Editor?.IsConnectionAction(e.NewFocus) != true) Flush();
    }
    private void NameInput_PreviewKeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) { Flush(); e.Handled = true; } }
    private void NameInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (saveFailed && sender is TextBox { DataContext: ProviderRow row } input && input.Text.Trim() == row.Name) ShowFeedback("", false);
    }

    private void AddProvider_Click(object sender, RoutedEventArgs e)
    {
        if (configuration is null || !Flush() || configuration.Protocols.FirstOrDefault() is not { } protocol) return;
        var names = Rows.Select(item => item.Name).ToHashSet(StringComparer.Ordinal);
        var stem = UiText.Get("Provider.NewName");
        var name = stem;
        for (var n = 2; names.Contains(name); n++) name = UiText.Format("Provider.NumberedName", stem, n);
        var draft = new ProviderDraft(Guid.NewGuid().ToString("D"), name, protocol.Id, "", []);
        try
        {
            configuration.SaveProvider(draft);
            AddAndOpen(configuration.ListProviders().Single(item => item.Draft.Id == draft.Id));
        }
        catch (InvalidOperationException error) { ShowFeedback(error.Message, true); }
    }

    private void DuplicateProvider_Click(object sender, RoutedEventArgs e)
    {
        if (configuration is null || sender is not FrameworkElement { DataContext: ProviderRow row } || !Flush()) return;
        try { AddAndOpen(configuration.DuplicateProvider(row.Profile.Draft.Id)); }
        catch (InvalidOperationException error) { ShowFeedback(error.Message, true); }
    }

    private void AddAndOpen(ProviderProfile profile)
    {
        var row = new ProviderRow(profile, configuration!);
        Rows.Add(row);
        RefreshSummary();
        ToggleEditor(row);
        Report("Provider.Saved", false);
    }

    private void DefaultProvider_Click(object sender, RoutedEventArgs e)
    {
        if (configuration is null || sender is not FrameworkElement { DataContext: ProviderRow row } || !Flush()) return;
        var model = row.Profile.Draft.Models.FirstOrDefault(item => item.Model == row.Profile.Draft.Options.DefaultModel) ?? row.Profile.Draft.Models.FirstOrDefault();
        if (model is null) { Report("Provider.Incomplete", true); return; }
        try
        {
            configuration.SetDesktopDefault(new(row.Profile.Draft.Id, model.Model, model.DefaultThinking));
            RefreshSummary();
            Report("Provider.DefaultSaved", false);
        }
        catch (InvalidOperationException error) { ShowFeedback(error.Message, true); }
    }

    private async void DeleteProvider_Click(object sender, RoutedEventArgs e)
    {
        if (configuration is null || sender is not FrameworkElement { DataContext: ProviderRow row } || !Flush()) return;
        if (!await SettingsConfirmation.ShowAsync(this, UiText.Get("Provider.Delete"), UiText.Get("Provider.DeleteConfirm"), UiText.Get("Shell.Delete")) || !Flush()) return;
        try
        {
            configuration.DeleteProvider(row.Profile.Draft.Id);
            if (ReferenceEquals(expanded, row)) { row.Editor?.CancelPendingOperations(); expanded = null; }
            Rows.Remove(row);
            RefreshSummary();
            Report("Provider.Deleted", false);
        }
        catch (InvalidOperationException error) { ShowFeedback(error.Message, true); }
    }

    private bool SaveConcurrency()
    {
        if (configuration is null) return true;
        if (!int.TryParse(MaxConcurrentSessionsInput.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var count) || count < 2)
        { Report("Provider.ConcurrentSessionsInvalid", true); return false; }
        if (count == configuration.MaxConcurrentSessions) return true;
        try { configuration.SetMaxConcurrentSessions(count); Report("Provider.Saved", false); return true; }
        catch (InvalidOperationException error) { ShowFeedback(error.Message, true); return false; }
    }

    private void ConcurrencyInput_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => Flush();
    private void ConcurrencyInput_PreviewKeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) { Flush(); e.Handled = true; } }
    private void Report(string key, bool error) => ShowFeedback(UiText.Get(key), error);

    private bool MoveProvider(ProviderRow row, int target)
    {
        var source = Rows.IndexOf(row);
        if (configuration is null || source < 0 || source == target || target < 0 || target >= Rows.Count || !Flush()) return false;
        try
        {
            configuration.MoveProvider(row.Profile.Draft.Id, target);
            Rows.Move(source, target);
            Report("Provider.OrderSaved", false);
            return true;
        }
        catch (InvalidOperationException) { Report("Provider.OrderSaveFailed", true); return false; }
    }

    private void CancelProviderDrag() => orderDrag.Cancel();
    private void ProviderSection_PreviewKeyDown(object sender, KeyEventArgs e) => orderDrag.HandleEscape(e);
    private void ProviderHandle_DragStarted(object sender, DragStartedEventArgs e) => orderDrag.Start(sender, e);
    private void ProviderHandle_DragDelta(object sender, DragDeltaEventArgs e) => orderDrag.Delta(e);
    private void ProviderHandle_DragCompleted(object sender, DragCompletedEventArgs e) => orderDrag.Complete(e);
    private void ProviderHandle_PreviewKeyDown(object sender, KeyEventArgs e) => orderDrag.HandleKey(sender, e);

    private void ShowFeedback(string message, bool error)
    {
        saveFailed = error;
        Feedback.Text = error ? message : "";
        Feedback.Visibility = error && message.Length != 0 ? Visibility.Visible : Visibility.Collapsed;
        SaveFeedback?.Invoke(message, error);
    }

    public sealed class ProviderRow : INotifyPropertyChanged
    {
        private readonly ConfigurationService configuration;
        private bool isDefault;
        private bool isExpanded;
        private AiModelSettingsSection? editor;
        private ConnectionTestState status;

        internal ProviderRow(ProviderProfile profile, ConfigurationService configuration)
        {
            this.configuration = configuration;
            Profile = profile;
            DraftName = profile.Draft.Name;
            status = configuration.GetTestResult(profile.Draft, null, profile.Draft.Models.FirstOrDefault()?.Model).State;
        }

        public ProviderProfile Profile { get; private set; }
        public string Name => Profile.Draft.Name;
        public string DraftName { get; set; }
        public bool IsDefault { get => isDefault; set { if (isDefault != value) { isDefault = value; Notify(); } } }
        public bool IsExpanded { get => isExpanded; set { if (isExpanded != value) { isExpanded = value; Notify(); } } }
        public AiModelSettingsSection? Editor { get => editor; set { editor = value; Notify(); } }
        public bool IsIncomplete => !Profile.HasApiKey || Profile.Draft.Endpoint.Length == 0 || Profile.Draft.Models.Count == 0;
        public string StatusText => UiText.Get(status == ConnectionTestState.Failed ? "Provider.StatusFailed" : IsIncomplete ? "Provider.Incomplete" :
            status == ConnectionTestState.Success ? "Provider.StatusValid" : "Provider.StatusUntested");
        public Brush StatusBrush => new SolidColorBrush(status == ConnectionTestState.Failed ? Color.FromRgb(239, 68, 68) :
            status == ConnectionTestState.Success ? Color.FromRgb(34, 197, 94) : Color.FromRgb(234, 180, 3));

        internal void Update(ProviderProfile profile)
        {
            Profile = profile;
            DraftName = profile.Draft.Name;
            Notify(nameof(Name)); Notify(nameof(DraftName)); Notify(nameof(IsIncomplete));
            StatusChanged(configuration.GetTestResult(profile.Draft, null, profile.Draft.Models.FirstOrDefault()?.Model).State);
        }

        internal void StatusChanged(ConnectionTestState state) { status = state; Notify(nameof(StatusBrush)); Notify(nameof(StatusText)); }
        public event PropertyChangedEventHandler? PropertyChanged;
        private void Notify([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
    }
}
