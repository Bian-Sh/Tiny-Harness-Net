using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using TinyHarness.Core;
using TinyHarness.Wpf.Localization;

namespace TinyHarness.Wpf;

/// <summary>逐题输入卡使用同一个发送按钮提交，关闭只拒绝本次交互。</summary>
public sealed class AskUserCard : Border
{
    private readonly AskQuestion question;
    private readonly Func<IReadOnlyDictionary<string, AskAnswer>, AskSubmissionResult> answer;
    private readonly Func<bool> cancel;
    private readonly Dictionary<string, AskAnswer> draft = new(StringComparer.Ordinal);
    private readonly HashSet<int> viewed = [];
    private readonly string radioScope = Guid.NewGuid().ToString("N");
    private FrameworkElement? currentInput;
    private TextBlock error = null!;
    private int page;
    private int generation;
    private bool composing;
    private bool settled;

    public Guid QuestionId => question.Id;
    public bool CanSubmit => !settled && viewed.Count == question.Fields.Count && question.Fields.All(item => ErrorFor(item) is null);
    internal event Action? DraftChanged;

    public AskUserCard(AskQuestion question, Func<IReadOnlyDictionary<string, AskAnswer>, AskSubmissionResult> answer, Func<bool> cancel)
        : this(question, answer, cancel, null) { }

    internal AskUserCard(AskQuestion question, Func<IReadOnlyDictionary<string, AskAnswer>, AskSubmissionResult> answer, Func<bool> cancel, DraftState? previous)
    {
        if (question.Fields.Count == 0) throw new ArgumentException("题卡必须包含至少一个字段。", nameof(question));
        this.question = question;
        this.answer = answer;
        this.cancel = cancel;
        if (previous?.QuestionId == question.Id)
        {
            page = Math.Clamp(previous.Page, 0, question.Fields.Count - 1);
            viewed.UnionWith(previous.Viewed);
            foreach (var entry in previous.Answers) draft.Add(entry.Key, entry.Value);
            settled = previous.Settled;
            IsEnabled = !settled;
        }
        ThemeService.EnsureResources(this);
        SetResourceReference(BackgroundProperty, "TinyHarness.Surface");
        SetResourceReference(BorderBrushProperty, "TinyHarness.Border");
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(14);
        Padding = new Thickness(8, 6, 8, 6);
        MinWidth = 220;
        MaxHeight = 420;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        UiText.Bind(this, AutomationProperties.NameProperty, "Assistant.NeedsAnswer");
        Loaded += (_, _) => { Render(); FocusCurrentField(); };
        IsVisibleChanged += (_, args) => { if (args.NewValue is true && IsLoaded) MarkViewed(); };
        Unloaded += (_, _) => { generation++; composing = false; };
        Render();
    }

    internal DraftState CaptureDraft() => new(question.Id, page, viewed.ToArray(), new Dictionary<string, AskAnswer>(draft, StringComparer.Ordinal), settled);
    internal sealed record DraftState(Guid QuestionId, int Page, int[] Viewed, IReadOnlyDictionary<string, AskAnswer> Answers, bool Settled);

    public void Submit()
    {
        if (settled || viewed.Count != question.Fields.Count) return;
        for (var index = 0; index < question.Fields.Count; index++)
        {
            var field = question.Fields[index];
            if (ErrorFor(field) is not { } message) continue;
            if (page != index) { page = index; Render(); }
            ShowError(message);
            FocusCurrentField();
            return;
        }
        var result = answer(draft);
        if (result.Accepted) { settled = true; IsEnabled = false; DraftChanged?.Invoke(); }
        else ShowError(result.Error ?? UiText.Get("Assistant.AnswersIncomplete"));
    }

    private string? ErrorFor(AskField field)
    {
        var value = draft.GetValueOrDefault(field.Id);
        return field.Required && (value?.Selected?.Count ?? 0) == 0 && string.IsNullOrWhiteSpace(value?.Text)
            ? UiText.Get("Assistant.AnswersIncomplete") : null;
    }

    private void Navigate(bool next)
    {
        if (settled) return;
        var index = page + (next ? 1 : -1);
        if (index < 0 || index >= question.Fields.Count) return;
        page = index;
        Render();
        FocusCurrentField();
    }

    private void MarkViewed()
    {
        if (viewed.Add(page)) DraftChanged?.Invoke();
    }

    private async Task SelectNextAsync(int version, RadioButton choice)
    {
        await Task.Delay(180);
        // 延迟跳转不能污染已离开、切页、取消或提交的题卡。
        if (!settled && IsLoaded && version == generation && choice.IsChecked == true) Navigate(true);
    }

    public void FocusCurrentField()
    {
        if (Window.GetWindow(this)?.IsActive == true) currentInput?.Focus();
    }

    private void InputKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Enter || composing || settled || sender is not TextBox box) return;
        var control = args.KeyboardDevice.Modifiers.HasFlag(ModifierKeys.Control);
        if (box.AcceptsReturn ? !control : control) return;
        args.Handled = true;
        if (page < question.Fields.Count - 1) Navigate(true);
        else Submit();
    }

    private void Render()
    {
        var field = question.Fields[page];
        var existing = draft.GetValueOrDefault(field.Id) ?? new AskAnswer();
        var currentPage = page;
        var version = ++generation;
        composing = false;
        currentInput = null;
        var grid = new Grid();
        grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        Child = grid;

        var header = new Grid { Margin = new Thickness(8, 5, 3, 8) };
        header.ColumnDefinitions.Add(new());
        header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        grid.Children.Add(header);
        var title = AiUi.SelectableText(question.Title, 15);
        title.FontWeight = FontWeights.SemiBold;
        title.Margin = new Thickness(0, 0, 8, 0);
        header.Children.Add(title);
        var close = new Button { Name = "CancelQuestionButton", Content = new AppIcon { Kind = IconKind.Dismiss, Width = 12, Height = 12 },
            Width = 22, Height = 22, MinWidth = 22, MinHeight = 22, Padding = new Thickness(0), Margin = new Thickness(0), BorderThickness = new Thickness(0) };
        close.Click += (_, _) =>
        {
            if (settled) return;
            if (cancel()) { settled = true; IsEnabled = false; DraftChanged?.Invoke(); }
            else ShowError(UiText.Get("Assistant.AnswersIncomplete"));
        };
        close.SetResourceReference(StyleProperty, "TinyHarness.CircleDangerButton");
        UiText.Bind(close, ToolTipProperty, "Assistant.Cancel");
        UiText.Bind(close, AutomationProperties.NameProperty, "Assistant.CancelAnswer");
        Grid.SetColumn(close, 1);
        header.Children.Add(close);

        var content = new StackPanel();
        var questionBody = new StackPanel();
        questionBody.Children.Add(AiUi.SelectableText(question.Question));
        questionBody.Children.Add(AiUi.SectionKey("Assistant.AnswerDisclaimer"));
        var label = AiUi.SelectableLabel(() => field.Label + UiText.Get(field.Required ? "Assistant.RequiredSuffix" : "Assistant.OptionalSuffix"));
        label.FontWeight = FontWeights.SemiBold;
        label.Margin = new Thickness(0, 4, 0, 8);
        questionBody.Children.Add(label);
        var questionBorder = new Border { BorderThickness = new Thickness(2, 0, 0, 0), Padding = new Thickness(10, 0, 0, 0), Margin = new Thickness(0, 0, 0, 8), Child = questionBody };
        questionBorder.SetResourceReference(BorderBrushProperty, "TinyHarness.Accent");
        content.Children.Add(questionBorder);
        var fieldPanel = new StackPanel { Name = "FieldContent" };
        content.Children.Add(fieldPanel);
        error = AiUi.Text("", 12);
        error.Visibility = Visibility.Collapsed;
        error.Margin = new Thickness(0, 6, 0, 2);
        error.SetResourceReference(TextBlock.ForegroundProperty, "TinyHarness.Danger");
        AutomationProperties.SetLiveSetting(error, AutomationLiveSetting.Assertive);
        content.Children.Add(error);

        bool IsLive() => !settled && page == currentPage && version == generation;
        void Update(string? text, IReadOnlyList<string>? selected)
        {
            if (!IsLive()) return;
            draft[field.Id] = new AskAnswer(selected, text);
            error.Visibility = Visibility.Collapsed;
            MarkViewed();
            DraftChanged?.Invoke();
        }

        if (field.Kind == AskKind.Text)
        {
            var box = Input(field, "AskField_", field.Label, existing.Text, multiline: false);
            box.TextChanged += (_, _) => Update(box.Text, null);
            box.MaxHeight = 150;
            fieldPanel.Children.Add(box);
            currentInput = box;
        }
        else
        {
            fieldPanel.Children.Add(AiUi.SectionKey("Assistant.SuggestedOptionsDisclaimer"));
            var optionSurface = new StackPanel();
            fieldPanel.Children.Add(optionSurface);
            var options = new List<ToggleButton>();
            foreach (var option in field.Options)
            {
                ToggleButton toggle = field.Kind == AskKind.Single
                    ? field.AllowCustom ? new OptionalChoiceRadioButton() : new RadioButton()
                    : new CheckBox();
                if (toggle is RadioButton radio) radio.GroupName = $"Ask_{radioScope}_{version}";
                toggle.Name = "AskOption_" + ForName(option.Id);
                toggle.Content = new StackPanel { Children = { AiUi.Text(option.Label) } };
                toggle.Tag = option.Id;
                toggle.MinHeight = 34;
                toggle.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                AiUi.BindLabel(toggle, AutomationProperties.NameProperty, () => UiText.Format("Assistant.LabelValue", field.Label, option.Label));
                toggle.IsChecked = existing.Selected?.Contains(option.Id) == true;
                toggle.SetResourceReference(StyleProperty, toggle is RadioButton ? "TinyHarness.FeedbackRadioButton" : "TinyHarness.FeedbackCheckBox");
                toggle.SetResourceReference(Control.ForegroundProperty, "TinyHarness.Text");
                options.Add(toggle);

                void SyncSelection() => Update(draft.GetValueOrDefault(field.Id)?.Text,
                    options.Where(item => item.IsChecked == true).Select(item => (string)item.Tag).ToArray());

                toggle.Checked += (_, _) => SyncSelection();
                toggle.Unchecked += (_, _) => SyncSelection();
                if (toggle is RadioButton simple && !field.AllowCustom && page < question.Fields.Count - 1)
                    simple.Checked += async (_, _) => await SelectNextAsync(version, simple);
                optionSurface.Children.Add(new Border { Child = toggle, Margin = new Thickness(0, 0, 0, 6) });
                currentInput ??= toggle;
            }
            if (field.AllowCustom)
            {
                fieldPanel.Children.Add(AiUi.SelectableLabel(() => UiText.Get("Assistant.CustomAnswer"), 12));
                var box = Input(field, "AskCustom_", UiText.Get("Assistant.CustomAnswer"), existing.Text, multiline: true);
                UiText.Bind(box, AutomationProperties.NameProperty, "Assistant.CustomAnswer");
                UiText.Bind(box, AutomationProperties.HelpTextProperty, "Assistant.CustomAnswer");
                box.MinHeight = 56;
                box.TextChanged += (_, _) => Update(box.Text, draft.GetValueOrDefault(field.Id)?.Selected);
                fieldPanel.Children.Add(box);
                currentInput ??= box;
            }
        }

        var scroll = new ScrollViewer { Content = content, Margin = new Thickness(8, 0, 8, 0), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        Grid.SetRow(scroll, 1);
        grid.Children.Add(scroll);

        var footer = new Grid { Margin = new Thickness(2, 12, 2, 3), Height = 28 };
        Grid.SetRow(footer, 2);
        grid.Children.Add(footer);
        var pages = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(32, 0, 32, 0) };
        footer.Children.Add(pages);
        var previous = Button("PreviousQuestionButton", "Assistant.PreviousQuestion", (_, _) => Navigate(false));
        previous.IsEnabled = page > 0;
        pages.Children.Add(previous);
        var count = AiUi.Text($"{page + 1} / {question.Fields.Count}", 11);
        count.Name = "QuestionStepText";
        count.Margin = new Thickness(6, 0, 6, 0);
        count.VerticalAlignment = VerticalAlignment.Center;
        pages.Children.Add(count);
        var next = Button("NextQuestionButton", "Assistant.NextQuestion", (_, _) => Navigate(true));
        next.IsEnabled = page < question.Fields.Count - 1;
        pages.Children.Add(next);
        if (IsLoaded && IsVisible) MarkViewed();
        DraftChanged?.Invoke();
    }

    private TextBox Input(AskField field, string prefix, string label, string? text, bool multiline)
    {
        var box = AiUi.Input(label);
        box.Name = prefix + ForName(field.Id);
        box.Text = text ?? "";
        box.MaxLength = field.MaxLength;
        box.AcceptsReturn = multiline;
        box.TextWrapping = TextWrapping.Wrap;
        box.MaxHeight = 120;
        box.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        box.LostKeyboardFocus += (_, _) => composing = false;
        TextCompositionManager.AddPreviewTextInputStartHandler(box, (_, _) => composing = true);
        TextCompositionManager.AddPreviewTextInputHandler(box, (_, _) => composing = false);
        box.PreviewKeyDown += InputKeyDown;
        return box;
    }

    private void ShowError(string message)
    {
        error.Text = message;
        error.Visibility = Visibility.Visible;
        error.BringIntoView();
    }

    private static Button Button(string name, string key, RoutedEventHandler clicked)
    {
        var button = new Button { Name = name, MinWidth = 52, Height = 28, MinHeight = 28, Padding = new Thickness(6, 0, 6, 0), Margin = new Thickness(0), Cursor = Cursors.Hand };
        button.SetResourceReference(StyleProperty, "TinyHarness.FeedbackButton");
        UiText.Bind(button, ContentControl.ContentProperty, key);
        UiText.Bind(button, AutomationProperties.NameProperty, key);
        button.Click += clicked;
        return button;
    }

    private static string ForName(string id) => id.Replace('-', '_');

    private sealed class OptionalChoiceRadioButton : RadioButton
    {
        // 可选单选允许清除选择，仍保留原生互斥组和键盘行为。
        protected override void OnToggle() { if (IsChecked == true) SetCurrentValue(IsCheckedProperty, false); else base.OnToggle(); }
    }
}
