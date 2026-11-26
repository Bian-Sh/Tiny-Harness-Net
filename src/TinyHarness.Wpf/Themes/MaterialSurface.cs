using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace TinyHarness.Wpf.Theming;

/// <summary>标记共用宿主表面的材质作用域，并提供只读叠层诊断；不向文字注入背景。</summary>
public static class MaterialSurface
{
    public static readonly DependencyProperty IsScopeProperty = DependencyProperty.RegisterAttached(
        "IsScope", typeof(bool), typeof(MaterialSurface), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));
    public static void SetIsScope(DependencyObject target, bool value) => target.SetValue(IsScopeProperty, value);
    public static bool GetIsScope(DependencyObject target) => (bool)target.GetValue(IsScopeProperty);
    /// <summary>保留alpha的真实叠层计算；透明祖先和控件Opacity不能当成实色。</summary>
    public static Color Composite(Color top, Color bottom)
    {
        var a = top.A / 255d;
        var b = bottom.A / 255d * (1 - a);
        var total = a + b;
        if (total == 0) return Colors.Transparent;
        byte Channel(byte x, byte y) => (byte)Math.Clamp(Math.Round((x * a + y * b) / total), 0, 255);
        return Color.FromArgb((byte)Math.Round(total * 255), Channel(top.R, bottom.R), Channel(top.G, bottom.G), Channel(top.B, bottom.B));
    }

    private static Color Fade(Color color, double opacity) => Color.FromArgb((byte)Math.Clamp(Math.Round(color.A * opacity), 0, 255), color.R, color.G, color.B);
    private static Color Fill(DependencyObject element, bool leaf) => element switch
    {
        Border border when border.Background is SolidColorBrush brush => Fade(brush.Color, brush.Opacity),
        Panel panel when panel.Background is SolidColorBrush brush => Fade(brush.Color, brush.Opacity),
        Control control when (leaf || control is Window) && control.Background is SolidColorBrush brush => Fade(brush.Color, brush.Opacity),
        TextBlock text when text.Background is SolidColorBrush brush => Fade(brush.Color, brush.Opacity),
        _ => Colors.Transparent
    };

    public static DependencyObject? Parent(DependencyObject target) => target is Visual ? VisualTreeHelper.GetParent(target) : LogicalTreeHelper.GetParent(target);

    /// <summary>正文像素和承载像素分别沿祖先分组合成，再测黑白外部底景的最差对比度。</summary>
    public static double WorstContrast(FrameworkElement element, Color ink)
    {
        var (foreground, background) = ScopedPixels(element, ink);
        return new[] { Colors.Black, Colors.White }.Min(back => ThemeService.ContrastRatio(Composite(foreground, back), Composite(background, back)));
    }

    /// <summary>仅对调用方明确给出的设计底景检查；不把结果冒充原生材质实测或未知底景保证。</summary>
    public static double DesignContrast(FrameworkElement element, Color ink, Color designBackground)
    {
        if (designBackground.A != 255) throw new ArgumentException("设计底景必须为已知实色。", nameof(designBackground));
        var (foreground, background) = ScopedPixels(element, ink);
        return ThemeService.ContrastRatio(Composite(foreground, designBackground), Composite(background, designBackground));
    }

    private static Color SiblingFill(Panel panel, DependencyObject? branch, FrameworkElement element)
    {
        if (branch is not UIElement child || element.RenderSize.Width <= 0 || element.RenderSize.Height <= 0) return Colors.Transparent;
        var index = panel.Children.IndexOf(child);
        if (index < 0) return Colors.Transparent;
        var bounds = element.TransformToAncestor(panel).TransformBounds(new Rect(element.RenderSize));
        var fill = Colors.Transparent;
        // 仅累计文字后方、完整覆盖文字布局的已知背景层；不采屏幕像素，不把旁边控件算作底色。
        foreach (var sibling in panel.Children.Cast<UIElement>().Select((visual, order) => (visual, order))
            .Where(item => Panel.GetZIndex(item.visual) < Panel.GetZIndex(child) || Panel.GetZIndex(item.visual) == Panel.GetZIndex(child) && item.order < index)
            .OrderBy(item => Panel.GetZIndex(item.visual)).ThenBy(item => item.order).Select(item => item.visual))
        {
            if (sibling.Visibility != Visibility.Visible || sibling is not Border and not Panel) continue;
            var color = Fill(sibling, false);
            if (color.A == 0) continue;
            var surfaceBounds = sibling.TransformToAncestor(panel).TransformBounds(new Rect(sibling.RenderSize));
            if (surfaceBounds.Contains(bounds)) fill = Composite(Fade(color, sibling.Opacity), fill);
        }
        return fill;
    }

    private static (Color Foreground, Color Background) ScopedPixels(FrameworkElement element, Color ink)
    {
        // 原生编辑器的文字由模板内部绘制；从PART_ContentHost读取实际底面，而不是Control.Background属性。
        if (element is Control editor && element is TextBoxBase or PasswordBox && editor.Template?.FindName("PART_ContentHost", editor) is FrameworkElement host)
            element = host;
        var background = Colors.Transparent;
        var foreground = ink;
        var withinScope = true;
        DependencyObject? branch = null;
        for (DependencyObject? node = element; node is not null; node = Parent(node))
        {
            // Control的背景通常由模板Border绘制；不能把属性和实际绘制面算两遍。
            var fill = withinScope ? Fill(node, ReferenceEquals(node, element)) : Colors.Transparent;
            if (withinScope && node is Panel panel) fill = Composite(SiblingFill(panel, branch, element), fill);
            background = Composite(background, fill);
            foreground = Composite(foreground, fill);
            if (node is UIElement visual)
            {
                background = Fade(background, visual.Opacity);
                foreground = Fade(foreground, visual.Opacity);
            }
            // Scope外可有同级页面、图片或图形覆盖宿主底色；不能把宿主实色误当成局部真实承载。
            // 继续累计外层Opacity，但Scope外背景按未知黑白极值处理。
            if (node.ReadLocalValue(IsScopeProperty) is true) withinScope = false;
            branch = node;
        }
        return (foreground, background);
    }

}
