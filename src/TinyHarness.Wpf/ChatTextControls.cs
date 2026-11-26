using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace TinyHarness.Wpf;

public sealed class PlaceholderTextBox : TextBox
{
    public static readonly DependencyProperty PlaceholderTextProperty = DependencyProperty.RegisterAttached(
        nameof(PlaceholderText), typeof(string), typeof(PlaceholderTextBox), new PropertyMetadata(string.Empty));

    public static string GetPlaceholderText(DependencyObject target) => (string)target.GetValue(PlaceholderTextProperty);
    public static void SetPlaceholderText(DependencyObject target, string value) => target.SetValue(PlaceholderTextProperty, value);

    public string PlaceholderText { get => (string)GetValue(PlaceholderTextProperty); set => SetValue(PlaceholderTextProperty, value); }
}

/// <summary>会话来源标记紧跟显示标题，给原生省略保留剩余宽度。</summary>
public sealed class InlineTitlePanel : Panel
{
    protected override Size MeasureOverride(Size availableSize)
    {
        if (InternalChildren.Count == 0) return new();
        var tailWidth = 0d;
        var height = 0d;
        foreach (UIElement child in InternalChildren.Cast<UIElement>().Skip(1))
        {
            child.Measure(new Size(double.PositiveInfinity, availableSize.Height));
            tailWidth += child.DesiredSize.Width;
            height = Math.Max(height, child.DesiredSize.Height);
        }
        var title = InternalChildren[0];
        title.Measure(new Size(Math.Max(0, availableSize.Width - tailWidth), availableSize.Height));
        return new(title.DesiredSize.Width + tailWidth, Math.Max(height, title.DesiredSize.Height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var tailWidth = InternalChildren.Cast<UIElement>().Skip(1).Sum(child => child.DesiredSize.Width);
        var x = 0d;
        for (var index = 0; index < InternalChildren.Count; index++)
        {
            var child = InternalChildren[index];
            var width = index == 0 ? Math.Min(child.DesiredSize.Width, Math.Max(0, finalSize.Width - tailWidth)) : child.DesiredSize.Width;
            child.Arrange(new Rect(x, 0, width, finalSize.Height));
            x += width;
        }
        return finalSize;
    }
}

/// <summary>原生只读气泡允许选中、复制用户文字，不把它当作 Markdown 执行。</summary>
public sealed class ChatRichTextView : RichTextBox
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(ChatRichTextView), new PropertyMetadata(null, OnTextChanged));

    public ChatRichTextView()
    {
        IsReadOnly = true;
        IsTabStop = false;
        BorderThickness = new Thickness(0);
        Padding = new Thickness(0);
        Background = Brushes.Transparent;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
    }

    public string? Text { get => (string?)GetValue(TextProperty); set => SetValue(TextProperty, value); }

    private static void OnTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var view = (ChatRichTextView)d;
        var paragraph = new Paragraph { Margin = new Thickness(0) };
        foreach (var run in ChatTextTypography.CreateRuns(e.NewValue as string ?? "")) paragraph.Inlines.Add(run);
        view.Document = new FlowDocument(paragraph) { PagePadding = new Thickness(0) };
        view.InvalidateMeasure();
    }
}
