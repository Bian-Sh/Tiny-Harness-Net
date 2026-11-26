using System.Windows.Media;

namespace TinyHarness.Wpf.Theming;

/// <summary>确定性的多色与可读性规则；同一身份不因排序或重绘换色。</summary>
internal static class ChartPalette
{
    private static readonly string[] Light = ["#387BD2", "#159B83", "#DB705E", "#CC9827", "#916ACF", "#D65A98", "#5D9C58", "#199AB1"];
    private static readonly string[] Dark = ["#73A9EE", "#52C5A9", "#EE9A87", "#E5BE62", "#B69BE9", "#E994BF", "#99C785", "#6DC8D8"];
    public static Color[] ForTheme(Color background) =>
        (Luminance(background) < .18 ? Dark : Light).Select(text => Readable((Color)ColorConverter.ConvertFromString(text), background, 3)).ToArray();
    public static int Index(string identity, string role)
    {
        var roles = new[] { "blue", "teal", "coral", "amber", "violet", "rose", "green", "cyan" };
        var explicitIndex = Array.IndexOf(roles, role);
        if (explicitIndex >= 0) return explicitIndex;
        uint hash = 2166136261; foreach (var c in identity) hash = unchecked((hash ^ c) * 16777619);
        return (int)(hash % 8);
    }
    public static Color Mix(Color first, Color second, double amount) => Color.FromRgb(
        (byte)Math.Round(first.R * (1 - amount) + second.R * amount),
        (byte)Math.Round(first.G * (1 - amount) + second.G * amount),
        (byte)Math.Round(first.B * (1 - amount) + second.B * amount));
    public static Color Readable(Color color, Color background, double contrast)
    {
        var target = Luminance(background) < .18 ? Colors.White : Colors.Black;
        for (var step = 0; step <= 20; step++)
        {
            var candidate = Mix(color, target, step / 20d);
            if (Contrast(candidate, background) >= contrast) return candidate;
        }
        return target;
    }
    public static double Contrast(Color a, Color b) => (Math.Max(Luminance(a), Luminance(b)) + .05) / (Math.Min(Luminance(a), Luminance(b)) + .05);
    private static double Luminance(Color color)
    {
        static double Linear(byte v) { var n = v / 255d; return n <= .04045 ? n / 12.92 : Math.Pow((n + .055) / 1.055, 2.4); }
        return .2126 * Linear(color.R) + .7152 * Linear(color.G) + .0722 * Linear(color.B);
    }
}
