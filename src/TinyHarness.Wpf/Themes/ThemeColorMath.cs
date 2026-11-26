using System.Windows.Media;

namespace TinyHarness.Wpf.Theming;

/// <summary>适配 DiskPilot-X 的背景层次与互补强调色算法。</summary>
internal static class ThemeColorMath
{
    public static string Hex(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";
    public static Color BackgroundAlt(Color background)
    {
        ColorToHSL(background, out var hue, out var saturation, out var lightness);
        return HSLToColor(hue, saturation, lightness > 0.5 ? Math.Min(1, lightness + 0.05) : Math.Max(0, lightness + 0.06));
    }
    public static Color Accent(Color background)
    {
        ColorToHSL(background, out var hue, out var saturation, out var lightness);
        return HSLToColor((hue + 200) % 360, Math.Max(saturation, 0.5), lightness > 0.5 ? 0.45 : 0.55);
    }
    private static void ColorToHSL(Color c, out double h, out double s, out double l)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b));
        double min = Math.Min(r, Math.Min(g, b));
        double delta = max - min;

        h = 0;
        if (delta > 0)
        {
            if (max == r) h = 60 * (((g - b) / delta) % 6);
            else if (max == g) h = 60 * ((b - r) / delta + 2);
            else h = 60 * ((r - g) / delta + 4);
        }
        if (h < 0) h += 360;

        l = (max + min) / 2;
        s = delta > 0 ? delta / (1 - Math.Abs(2 * l - 1)) : 0;
    }

    private static Color HSLToColor(double h, double s, double l)
    {
        double c = (1 - Math.Abs(2 * l - 1)) * s;
        double x = c * (1 - Math.Abs((h / 60) % 2 - 1));
        double m = l - c / 2;

        double r, g, b;
        if (h < 60) { r = c; g = x; b = 0; }
        else if (h < 120) { r = x; g = c; b = 0; }
        else if (h < 180) { r = 0; g = c; b = x; }
        else if (h < 240) { r = 0; g = x; b = c; }
        else if (h < 300) { r = x; g = 0; b = c; }
        else { r = c; g = 0; b = x; }

        return Color.FromArgb(255,
            (byte)Math.Clamp((r + m) * 255, 0, 255),
            (byte)Math.Clamp((g + m) * 255, 0, 255),
            (byte)Math.Clamp((b + m) * 255, 0, 255));
    }

}
