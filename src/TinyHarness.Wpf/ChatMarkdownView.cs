using TinyHarness.Wpf.Localization;
using TinyHarness.Wpf.Infrastructure;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using MdTable = Markdig.Extensions.Tables.Table;
using MdTableRow = Markdig.Extensions.Tables.TableRow;
using MdTableCell = Markdig.Extensions.Tables.TableCell;
using MdTableColumnAlign = Markdig.Extensions.Tables.TableColumnAlign;

namespace TinyHarness.Wpf;

/// <summary>
/// 助手正文 Markdown 视图（移植 DiskPilot-X CopilotMarkdownView）：
/// 将连续增量合并到短 UI 节奏，避免每个 token 都重建整段 Markdown。
/// </summary>
public sealed class ChatMarkdownView : FlowDocumentScrollViewer
{
    public static readonly DependencyProperty MarkdownProperty = DependencyProperty.Register(nameof(Markdown), typeof(string), typeof(ChatMarkdownView), new PropertyMetadata("", Changed));
    public static readonly DependencyProperty IsStreamingProperty = DependencyProperty.Register(nameof(IsStreaming), typeof(bool), typeof(ChatMarkdownView), new PropertyMetadata(false, Changed));
    public static readonly DependencyProperty LinkForegroundProperty = DependencyProperty.Register(nameof(LinkForeground), typeof(Brush), typeof(ChatMarkdownView), new PropertyMetadata(null, Changed));
    public static readonly DependencyProperty AllowHeadingLinksProperty = DependencyProperty.Register(nameof(AllowHeadingLinks), typeof(bool), typeof(ChatMarkdownView), new PropertyMetadata(false, Changed));
    public static readonly DependencyProperty AllowLinksProperty = DependencyProperty.Register(nameof(AllowLinks), typeof(bool), typeof(ChatMarkdownView), new PropertyMetadata(false, Changed));
    private static readonly DependencyProperty ThemeTextProperty = DependencyProperty.Register("ThemeText", typeof(Brush), typeof(ChatMarkdownView), new PropertyMetadata(null, Changed));
    private static readonly DependencyProperty ThemeSurfaceProperty = DependencyProperty.Register("ThemeSurface", typeof(Brush), typeof(ChatMarkdownView), new PropertyMetadata(null, Changed));
    public Brush? LinkForeground { get => (Brush?)GetValue(LinkForegroundProperty); set => SetValue(LinkForegroundProperty, value); }
    public bool AllowHeadingLinks { get => (bool)GetValue(AllowHeadingLinksProperty); set => SetValue(AllowHeadingLinksProperty, value); }
    public bool AllowLinks { get => (bool)GetValue(AllowLinksProperty); set => SetValue(AllowLinksProperty, value); }
    private readonly DispatcherTimer timer;
    private double renderedWidth = double.NaN;
    private string? renderedMarkdown;
    public string Markdown { get => (string)GetValue(MarkdownProperty); set => SetValue(MarkdownProperty, value); }
    public bool IsStreaming { get => (bool)GetValue(IsStreamingProperty); set => SetValue(IsStreamingProperty, value); }
    public ChatMarkdownView()
    {
        Background = Brushes.Transparent; BorderThickness = new Thickness(0); Padding = new Thickness(0);
        IsToolBarVisible = false; IsSelectionEnabled = true;
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled; HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(45) };
        timer.Tick += (_, _) => { timer.Stop(); if (IsVisible) RefreshDocument(false); };
        SizeChanged += (_, e) => { if(e.WidthChanged&&ActualWidth>0&&Math.Abs(ActualWidth-renderedWidth)>1&&!timer.IsEnabled)timer.Start(); };
        DataContextChanged += (_, _) => { renderedMarkdown = null; if (!timer.IsEnabled) timer.Start(); };
        Unloaded += (_, _) => { timer.Stop(); renderedMarkdown = null; };
        Loaded += (_, _) => timer.Start();
        IsVisibleChanged += (_, e) => { if (e.NewValue is true) timer.Start(); };
        SetResourceReference(ThemeTextProperty, "TinyHarness.Text");
        SetResourceReference(ThemeSurfaceProperty, "TinyHarness.Hover");
    }
    public void RefreshDocument() => RefreshDocument(true);
    private void RefreshDocument(bool force)
    {
        timer.Stop();
        var markdown = Markdown ?? "";
        if (!force && markdown == renderedMarkdown && Math.Abs(ActualWidth - renderedWidth) <= 1) return;
        renderedWidth = ActualWidth;
        renderedMarkdown = markdown;
        var document = new ErpMarkdownToFlowDocument(this, ActualWidth, LinkForeground, AllowHeadingLinks, AllowLinks).Convert(markdown);
        document.PagePadding = new Thickness(0);
        Document = document;
    }
    private static void Changed(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        var view = (ChatMarkdownView)sender;
        if (e.Property != MarkdownProperty) view.renderedMarkdown = null;
        if (e.Property == IsStreamingProperty && e.NewValue is false && view.timer is not null)
        {
            view.RefreshDocument(false);
            return;
        }
        if (view.timer is not null && !view.timer.IsEnabled) view.timer.Start();
    }
    protected override void OnPreviewMouseWheel(MouseWheelEventArgs e)
    {
        if (e.Handled) return;
        // 明细等内嵌滚动作用域先消费，方向边界再交回外层聊天。
        for (var source = e.OriginalSource as DependencyObject; source is not null && !ReferenceEquals(source, this);
             source = source is Visual ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source))
            if (ScrollWheelRouter.GetIsEnabled(source))
            {
                ScrollWheelRouter.Route(source, e);
                if (e.Handled) return;
                break;
            }
        // 已启用统一路由的作用域自行消费或穿透边界，不再由旧转发重复滚动。
        for (var parent = VisualTreeHelper.GetParent(this); parent is not null; parent = VisualTreeHelper.GetParent(parent))
            if (ScrollWheelRouter.GetIsEnabled(parent)) return;
        for (var parent = VisualTreeHelper.GetParent(this); parent is not null; parent = VisualTreeHelper.GetParent(parent))
            if (parent is ScrollViewer scroll) { scroll.ScrollToVerticalOffset(scroll.VerticalOffset - e.Delta); e.Handled = true; return; }
        base.OnPreviewMouseWheel(e);
    }
}

/// <summary>将 Markdig 转为 FlowDocument，画刷使用 TinyHarness.* 资源。Markdown 视图参考 DiskPilot-X。</summary>
internal sealed class ErpMarkdownToFlowDocument
{
    private static readonly Markdig.MarkdownPipeline Pipeline = new Markdig.MarkdownPipelineBuilder().UsePipeTables(new Markdig.Extensions.Tables.PipeTableOptions{InferColumnWidthsFromSeparator=true}).UseAdvancedExtensions().UseCjkFriendlyEmphasis().UsePreciseSourceLocation().Build();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Brush> FallbackBrushes = new();
    private readonly double tableWidth;
    private readonly FrameworkElement owner;
    private readonly Brush? linkForeground;
    private readonly bool allowHeadingLinks;
    private readonly bool allowLinks;
    internal ErpMarkdownToFlowDocument(FrameworkElement owner, double availableWidth, Brush? linkForeground, bool allowHeadingLinks, bool allowLinks)
    {
        this.owner = owner;
        this.linkForeground=linkForeground;
        this.allowHeadingLinks=allowHeadingLinks;
        this.allowLinks=allowLinks;
        tableWidth=double.IsFinite(availableWidth)&&availableWidth>0?Math.Max(1,availableWidth-2):598;
    }

    private Brush FindBrush(string key, Color fallback)
        => owner.TryFindResource(key) as Brush
           ?? FallbackBrushes.GetOrAdd(key, _ => { var brush = new SolidColorBrush(fallback); brush.Freeze(); return brush; });

    internal FlowDocument Convert(string markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return new FlowDocument();
        if (markdown.Length > 131072) return PlainFallback(markdown, "Assistant.MarkdownTooLong");
        return Parse(markdown);
    }

    private FlowDocument Parse(string markdown)
    {
        var document = new FlowDocument
        {
            FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI"),
            FontSize = 13,
            TextAlignment = TextAlignment.Left,
            IsHyphenationEnabled = false,
            Foreground = FindBrush("TinyHarness.Text", Color.FromRgb(0x20, 0x24, 0x2C)),
        };
        try
        {
            var md = Markdig.Markdown.Parse(markdown, Pipeline);
            if (!WithinBudget(md)) return PlainFallback(markdown, "Assistant.MarkdownBudget");
            var currentParagraph = new Paragraph();
            foreach (var block in md)
            {
                switch (block)
                {
                    case Markdig.Syntax.HeadingBlock heading:
                        if (currentParagraph.Inlines.Count > 0) { document.Blocks.Add(currentParagraph); currentParagraph = new Paragraph(); }
                        document.Blocks.Add(CreateHeading(heading));
                        break;
                    case Markdig.Syntax.ParagraphBlock para:
                        if (currentParagraph.Inlines.Count > 0) { document.Blocks.Add(currentParagraph); currentParagraph = new Paragraph(); }
                        currentParagraph = CreateParagraph(para);
                        document.Blocks.Add(currentParagraph);
                        currentParagraph = new Paragraph();
                        break;
                    case Markdig.Syntax.ListBlock list:
                        if (currentParagraph.Inlines.Count > 0) { document.Blocks.Add(currentParagraph); currentParagraph = new Paragraph(); }
                        document.Blocks.Add(CreateList(list));
                        break;
                    case Markdig.Syntax.FencedCodeBlock codeBlock:
                        if (currentParagraph.Inlines.Count > 0) { document.Blocks.Add(currentParagraph); currentParagraph = new Paragraph(); }
                        document.Blocks.Add(CreateCodeBlock(codeBlock));
                        break;
                    case Markdig.Syntax.ThematicBreakBlock:
                        if (currentParagraph.Inlines.Count > 0) { document.Blocks.Add(currentParagraph); currentParagraph = new Paragraph(); }
                        document.Blocks.Add(new BlockUIContainer(new Separator { Margin = new Thickness(0, 8, 0, 8), Background = FindBrush("TinyHarness.Border", Color.FromRgb(0xE2, 0xE7, 0xEE)) }));
                        break;
                    case Markdig.Syntax.QuoteBlock quote:
                        if (currentParagraph.Inlines.Count > 0) { document.Blocks.Add(currentParagraph); currentParagraph = new Paragraph(); }
                        document.Blocks.Add(CreateQuote(quote));
                        break;
                    case MdTable table:
                        if (currentParagraph.Inlines.Count > 0) { document.Blocks.Add(currentParagraph); currentParagraph = new Paragraph(); }
                        document.Blocks.Add(CreateTable(table));
                        break;
                }
            }
            if (currentParagraph.Inlines.Count > 0) document.Blocks.Add(currentParagraph);
        }
        catch
        {
            return PlainFallback(markdown, "Assistant.MarkdownFailed");
        }
        return document;
    }

    private FlowDocument PlainFallback(string text, string reasonKey)
    {
        var reason = new Run();
        UiText.Bind(reason, Run.TextProperty, reasonKey);
        var paragraph = new Paragraph(reason);
        paragraph.Inlines.Add(new LineBreak());
        paragraph.Inlines.Add(new Run(ChatTextTypography.Preview(text, 16000)));
        return new FlowDocument(paragraph)
        {
            FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI"), FontSize = 13,
            Foreground = FindBrush("TinyHarness.Text", Color.FromRgb(0x20, 0x24, 0x2C)),
        };
    }

    // 在构建 WPF 对象前限制 AST 规模、递归深度及表格尺寸，避免不可信内容放大 UI 成本。
    private static bool WithinBudget(MarkdownDocument markdown)
    {
        var pending = new Stack<(MarkdownObject Node, int Depth)>();
        pending.Push((markdown, 0));
        var count = 0;
        while (pending.TryPop(out var next))
        {
            if (++count > 8192 || next.Depth > 32) return false;
            if (next.Node is MdTable table && (table.Count > 65 || table.OfType<MdTableRow>().Any(row => row.Count > 16))) return false;
            if (next.Node is ContainerBlock blocks)
                foreach (var child in blocks) pending.Push((child, next.Depth + 1));
            if (next.Node is LeafBlock { Inline: { } inline }) pending.Push((inline, next.Depth + 1));
            if (next.Node is ContainerInline inlines)
                foreach (var child in inlines) pending.Push((child, next.Depth + 1));
        }
        return true;
    }

    private Paragraph CreateHeading(Markdig.Syntax.HeadingBlock heading)
    {
        var paragraph = new Paragraph { Margin = new Thickness(0, 12, 0, 4) };
        var inline = new Span();
        AddInlines(inline, heading.Inline, allowHeadingLinks || allowLinks);
        switch (heading.Level)
        {
            case 1: paragraph.FontSize = 20; paragraph.FontWeight = FontWeights.Bold; break;
            case 2: paragraph.FontSize = 17; paragraph.FontWeight = FontWeights.Bold; break;
            case 3: paragraph.FontSize = 15; paragraph.FontWeight = FontWeights.SemiBold; break;
            case 4: paragraph.FontSize = 14; paragraph.FontWeight = FontWeights.SemiBold; break;
            default: paragraph.FontSize = 13; paragraph.FontWeight = FontWeights.SemiBold; break;
        }
        paragraph.Inlines.Add(inline);
        return paragraph;
    }

    private Paragraph CreateParagraph(Markdig.Syntax.ParagraphBlock paraBlock)
    {
        var paragraph = new Paragraph { Margin = new Thickness(0, 4, 0, 4) };
        if (paraBlock.Inline != null) AddInlinesToParagraph(paragraph, paraBlock.Inline);
        return paragraph;
    }

    private void AddInlinesToParagraph(Paragraph paragraph, ContainerInline container)
    {
        if (container == null) return;
        foreach (var inline in container)
        {
            switch (inline)
            {
                case LiteralInline literal: foreach (var run in ChatTextTypography.CreateRuns(literal.Content.ToString())) paragraph.Inlines.Add(run); break;
                case EmphasisInline emphasis:
                    var span = new Span();
                    if (emphasis.DelimiterCount == 2) span.FontWeight = FontWeights.Bold;
                    else if (delimiterCountIsOne(emphasis)) span.FontStyle = FontStyles.Italic;
                    AddInlines(span, emphasis, allowLinks);
                    paragraph.Inlines.Add(span);
                    break;
                case CodeInline code: paragraph.Inlines.Add(CreateCodeInline(code)); break;
                case LinkInline { IsImage: true } image: paragraph.Inlines.Add(CreateImageInline(image)); break;
                case LinkInline link:
                    Span linkSpan = allowLinks && Uri.TryCreate(link.Url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0
                        ? new Hyperlink { NavigateUri = uri } : new Span();
                    linkSpan.Foreground = linkForeground ?? FindBrush("TinyHarness.Accent", Color.FromRgb(0x25, 0x63, 0xEB));
                    linkSpan.TextDecorations = TextDecorations.Underline;
                    linkSpan.Cursor = Cursors.Hand;
                    AddInlines(linkSpan, link, allowLinks);
                    paragraph.Inlines.Add(linkSpan);
                    break;
                case LineBreakInline: paragraph.Inlines.Add(new LineBreak()); break;
                case ContainerInline containerInline: AddInlinesToParagraph(paragraph, containerInline); break;
            }
        }
    }

    private static Run CreateImageInline(LinkInline _)
    {
        // Markdown URL 没有登记的附件身份，不读取网络、磁盘或数据 URI。
        var unavailable = new Run();
        UiText.Bind(unavailable, Run.TextProperty, "Assistant.ImageReferenceUnavailable");
        return unavailable;
    }

    private static bool delimiterCountIsOne(EmphasisInline emphasis) => emphasis.DelimiterCount == 1;

    private void AddInlines(Span parent, ContainerInline? container, bool allowNavigation = false)
    {
        if (container == null) return;
        foreach (var inline in container)
        {
            switch (inline)
            {
                case LiteralInline literal: foreach (var run in ChatTextTypography.CreateRuns(literal.Content.ToString())) parent.Inlines.Add(run); break;
                case EmphasisInline emphasis:
                    var span = new Span();
                    if (emphasis.DelimiterCount == 2) span.FontWeight = FontWeights.Bold;
                    else if (delimiterCountIsOne(emphasis)) span.FontStyle = FontStyles.Italic;
                    AddInlines(span, emphasis, allowNavigation);
                    parent.Inlines.Add(span);
                    break;
                case CodeInline code: parent.Inlines.Add(CreateCodeInline(code)); break;
                case LinkInline { IsImage: true } image: parent.Inlines.Add(CreateImageInline(image)); break;
                case LinkInline link:
                    Span linkSpan = allowNavigation && Uri.TryCreate(link.Url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0
                        ? new Hyperlink { NavigateUri = uri } : new Span();
                    linkSpan.Foreground = linkForeground ?? FindBrush("TinyHarness.Accent", Color.FromRgb(0x25, 0x63, 0xEB));
                    linkSpan.TextDecorations = TextDecorations.Underline;
                    linkSpan.Cursor = Cursors.Hand;
                    AddInlines(linkSpan, link, allowNavigation);
                    parent.Inlines.Add(linkSpan);
                    break;
                case LineBreakInline: parent.Inlines.Add(new LineBreak()); break;
                case ContainerInline containerInline: AddInlines(parent, containerInline, allowNavigation); break;
            }
        }
    }

    private Span CreateCodeInline(CodeInline code)
    {
        var span = new Span
        {
            FontFamily = new FontFamily("Cascadia Code, Consolas, Microsoft YaHei UI"),
            FontSize = 12,
            BaselineAlignment = BaselineAlignment.Baseline,
            Background = FindBrush("TinyHarness.Hover", Color.FromRgb(0xEE, 0xF2, 0xF7)),
        };
        foreach (var run in ChatTextTypography.CreateRuns(code.Content)) span.Inlines.Add(run);
        return span;
    }

    private Section CreateCodeBlock(Markdig.Syntax.FencedCodeBlock codeBlock)
    {
        var code = string.Join(Environment.NewLine, codeBlock.Lines);
        var section = new Section { Margin = new Thickness(0, 8, 0, 8) };
        var paragraph = new Paragraph
        {
            FontFamily = new FontFamily("Cascadia Code, Consolas, Microsoft YaHei UI"),
            FontSize = 12.5, Padding = new Thickness(12, 8, 12, 8),
            Background = FindBrush("TinyHarness.SurfaceAlt", Colors.White),
            BorderBrush = FindBrush("TinyHarness.Border", Color.FromRgb(0xE2, 0xE7, 0xEE)),
            BorderThickness = new Thickness(1),
        };
        foreach (var run in ChatTextTypography.CreateRuns(code)) paragraph.Inlines.Add(run);
        section.Blocks.Add(paragraph);
        return section;
    }

    private System.Windows.Documents.Table CreateTable(MdTable mdTable)
    {
        var borderBrush = FindBrush("TinyHarness.Border", Color.FromRgb(0xE2, 0xE7, 0xEE));
        var headerBrush = FindBrush("TinyHarness.Hover", Color.FromRgb(0xEE, 0xF2, 0xF7));
        var columnCount = mdTable.OfType<MdTableRow>().Select(r => r.Count).DefaultIfEmpty(mdTable.ColumnDefinitions.Count).Max();
        var table = new System.Windows.Documents.Table { CellSpacing = 0, Margin = new Thickness(0, 6, 0, 10) };
        foreach(var width in TableColumnWidths(mdTable,columnCount))table.Columns.Add(new TableColumn{Width=new GridLength(width)});
        var headerGroup = new TableRowGroup();
        var bodyGroup = new TableRowGroup();
        foreach (var rowBlock in mdTable)
        {
            if (rowBlock is not MdTableRow mdRow) continue;
            var row = new TableRow();
            for (var i = 0; i < mdRow.Count; i++)
            {
                if (mdRow[i] is not MdTableCell mdCell) continue;
                var cell = new TableCell { BorderBrush = borderBrush, BorderThickness = new Thickness(1), Padding = new Thickness(8, 4, 8, 4) };
                if (mdRow.IsHeader) cell.Background = headerBrush;
                var alignment = i < mdTable.ColumnDefinitions.Count ? mdTable.ColumnDefinitions[i].Alignment : null;
                cell.TextAlignment = alignment switch
                {
                    MdTableColumnAlign.Center => TextAlignment.Center,
                    MdTableColumnAlign.Right => TextAlignment.Right,
                    _ => TextAlignment.Left,
                };
                var hasContent = false;
                foreach (var cellBlock in mdCell)
                {
                    if (cellBlock is not Markdig.Syntax.ParagraphBlock para) continue;
                    if (!hasContent && cell.Blocks.FirstBlock is Paragraph empty && empty.Inlines.Count == 0) cell.Blocks.Remove(empty);
                    var paragraph = new Paragraph { Margin = new Thickness(0) };
                    if (mdRow.IsHeader) paragraph.FontWeight = FontWeights.SemiBold;
                    if (para.Inline != null) AddInlinesToParagraph(paragraph, para.Inline);
                    cell.Blocks.Add(paragraph);
                    hasContent = true;
                }
                row.Cells.Add(cell);
            }
            (mdRow.IsHeader ? headerGroup : bodyGroup).Rows.Add(row);
        }
        if (headerGroup.Rows.Count > 0) table.RowGroups.Add(headerGroup);
        if (bodyGroup.Rows.Count > 0) table.RowGroups.Add(bodyGroup);
        return table;
    }

    private double[] TableColumnWidths(MdTable table,int count)
    {
        if(count==0)return [];
        var hints=Enumerable.Range(0,count).Select(i=>i<table.ColumnDefinitions.Count?(double)table.ColumnDefinitions[i].Width:0).ToArray();
        // 优先使用 Markdig 的非等比例提示；常见全 --- 并没有表达列宽意图。
        if(hints.All(x=>double.IsFinite(x)&&x>0)&&hints.Max()-hints.Min()>0.01)
            return hints.Select(x=>tableWidth*x/hints.Sum()).ToArray();
        var preferred=new double[count];var imageColumns=new bool[count];
        foreach(var row in table.OfType<MdTableRow>())
        for(var i=0;i<Math.Min(count,row.Count);i++)
        {
            if(row[i] is not MdTableCell cell)continue;
            var text=string.Concat(cell.Descendants<Markdig.Syntax.Inlines.Inline>().Select(x=>x switch{LiteralInline literal=>literal.Content.ToString(),CodeInline code=>code.Content,LineBreakInline=>"\n",_=>""}));
            var natural=text.Split('\n').Select(line=>MeasureTableText(line,row.IsHeader)).DefaultIfEmpty(0).Max()+18;
            if(cell.Descendants<LinkInline>().Any(x=>x.IsImage)){imageColumns[i]=true;natural=Math.Max(natural,150);}
            preferred[i]=Math.Max(preferred[i],Math.Clamp(natural,32,512));
        }
        for(var i=0;i<count;i++)preferred[i]=Math.Max(32,preferred[i]);
        var widths=preferred.ToArray();var flexible=Enumerable.Range(0,count).Where(i=>!imageColumns[i]&&preferred[i]>72).ToArray();
        var remaining=tableWidth-Enumerable.Range(0,count).Except(flexible).Sum(i=>preferred[i]);
        // 短列与图片先占必要空间，剩余空间按文字需求分配，不按标题硬编码序号列。
        if(flexible.Length>0&&remaining>=40*flexible.Length)
        {
            var weight=flexible.Sum(i=>preferred[i]);foreach(var i in flexible)widths[i]=remaining*preferred[i]/weight;
        }
        var total=widths.Sum();if(total>tableWidth)for(var i=0;i<count;i++)widths[i]*=tableWidth/total;
        return widths;
    }
    private static double MeasureTableText(string text,bool header)
    {
        if(text.Length>256)text=text[..256];
        var face=new Typeface(new FontFamily("Segoe UI, Microsoft YaHei UI"),FontStyles.Normal,header?FontWeights.SemiBold:FontWeights.Normal,FontStretches.Normal);
        return new FormattedText(text,CultureInfo.CurrentUICulture,FlowDirection.LeftToRight,face,13,Brushes.Black,1).WidthIncludingTrailingWhitespace;
    }

    private System.Windows.Documents.List CreateList(Markdig.Syntax.ListBlock list)
    {
        var result = new System.Windows.Documents.List
        {
            Margin = new Thickness(0, 4, 0, 4),
            Padding = new Thickness(22, 0, 0, 0),
            MarkerOffset = 6,
            MarkerStyle = list.IsOrdered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc,
            StartIndex = int.TryParse(list.OrderedStart, out var start) && start > 0 ? start : 1,
        };
        foreach (var listItem in list.OfType<Markdig.Syntax.ListItemBlock>())
        {
            var item = new ListItem();
            foreach (var block in listItem)
            {
                switch (block)
                {
                    case Markdig.Syntax.ParagraphBlock paragraph:
                        var content = CreateParagraph(paragraph);
                        content.Margin = new Thickness(0, 2, 0, 2);
                        item.Blocks.Add(content);
                        break;
                    case Markdig.Syntax.ListBlock nested: item.Blocks.Add(CreateList(nested)); break;
                    case Markdig.Syntax.QuoteBlock quote: item.Blocks.Add(CreateQuote(quote)); break;
                    case Markdig.Syntax.FencedCodeBlock code: item.Blocks.Add(CreateCodeBlock(code)); break;
                }
            }
            result.ListItems.Add(item);
        }
        return result;
    }

    private Section CreateQuote(Markdig.Syntax.QuoteBlock quote)
    {
        var section = new Section
        {
            Margin = new Thickness(12, 8, 0, 8),
            Padding = new Thickness(12, 0, 0, 0),
            BorderThickness = new Thickness(3, 0, 0, 0),
            BorderBrush = FindBrush("TinyHarness.Accent", Color.FromRgb(0x25, 0x63, 0xEB)),
        };
        foreach (var block in quote)
        {
            switch (block)
            {
                case Markdig.Syntax.ParagraphBlock para:
                    var paragraph = new Paragraph { Foreground = FindBrush("TinyHarness.Muted", Color.FromRgb(0x64, 0x70, 0x84)), FontStyle = FontStyles.Italic };
                    if (para.Inline != null) AddInlinesToParagraph(paragraph, para.Inline);
                    section.Blocks.Add(paragraph);
                    break;
                case Markdig.Syntax.FencedCodeBlock code:
                    section.Blocks.Add(CreateCodeBlock(code));
                    break;
                case Markdig.Syntax.QuoteBlock nested: section.Blocks.Add(CreateQuote(nested)); break;
                case Markdig.Syntax.ListBlock list: section.Blocks.Add(CreateList(list)); break;
                case MdTable table: section.Blocks.Add(CreateTable(table)); break;
                case Markdig.Syntax.HeadingBlock heading: section.Blocks.Add(CreateHeading(heading)); break;
            }
        }
        return section;
    }
}
