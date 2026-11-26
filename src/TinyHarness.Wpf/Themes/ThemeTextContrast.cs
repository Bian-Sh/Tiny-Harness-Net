using System.Windows.Media;

namespace TinyHarness.Wpf.Theming;

/// <summary>只对明确的设计承载面求字色，不读取屏幕，也不修改背景。</summary>
internal static class ThemeTextContrast
{
    internal readonly record struct Result(Color Color, double MinimumContrast)
    {
        public bool MeetsTarget => MinimumContrast >= 4.5;
    }

    internal static Color Background(Color surface, Color designBackground, bool transparent)
    {
        if (!transparent) return Color.FromRgb(surface.R, surface.G, surface.B);
        if (designBackground.A != 255) throw new ArgumentException("设计底景必须为已知实色。", nameof(designBackground));
        return MaterialSurface.Composite(surface, designBackground);
    }

    internal static Result Solve(Color preferred, params Color[] backgrounds)
    {
        if (backgrounds.Length == 0 || backgrounds.Any(color => color.A != 255))
            throw new ArgumentException("字色求解需要至少一个已合成的实色承载面。", nameof(backgrounds));
        preferred = Color.FromRgb(preferred.R, preferred.G, preferred.B);
        double Minimum(Color color) => backgrounds.Min(background => ThemeService.ContrastRatio(color, background));
        var original = new Result(preferred, Minimum(preferred));
        if (original.MeetsTarget) return original;
        if (preferred == Colors.Black || preferred == Colors.White)
        {
            var monochrome = new[] { Colors.Black, Colors.White }.Select(color => new Result(color, Minimum(color)))
                .OrderByDescending(result => result.MinimumContrast).First();
            if (monochrome.MeetsTarget) return monochrome;
        }

        Result? nearest = null;
        var distance = double.PositiveInfinity;
        var best = original;
        // 在两个明暗方向检查实际8位候选，避免浮点达标而落盘颜色未达标；优先保留原色相。
        foreach (var target in new[] { Colors.Black, Colors.White })
        for (var step = 1; step <= 255; step++)
        {
            byte Channel(byte from, byte to) => (byte)Math.Round(from + (to - from) * step / 255d);
            var color = Color.FromRgb(Channel(preferred.R, target.R), Channel(preferred.G, target.G), Channel(preferred.B, target.B));
            var candidate = new Result(color, Minimum(color));
            if (candidate.MinimumContrast > best.MinimumContrast) best = candidate;
            if (!candidate.MeetsTarget) continue;
            var delta = Math.Pow(color.R - preferred.R, 2) + Math.Pow(color.G - preferred.G, 2) + Math.Pow(color.B - preferred.B, 2);
            if (delta >= distance) continue;
            nearest = candidate;
            distance = delta;
        }
        // 没有共同可行字色时保留真实最差值，不假报达标，也不加厚背景。
        return nearest ?? best;
    }
}
