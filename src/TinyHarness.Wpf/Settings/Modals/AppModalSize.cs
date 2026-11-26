using System.Windows;

namespace TinyHarness.Wpf.Settings;

/// <summary>公共模态的首选尺寸与约束；实际尺寸仍受宿主可用范围限制。</summary>
public sealed record AppModalSize
{
    public double? Width { get; init; } = 460;
    public double? Height { get; init; }
    public double MinWidth { get; init; }
    public double? MinHeight { get; init; }
    public double MaxWidth { get; init; } = double.PositiveInfinity;
    public double MaxHeight { get; init; } = 700;
    public static AppModalSize Default { get; } = new();

    public void Validate()
    {
        static bool Preferred(double? value) => value is null || double.IsFinite(value.Value) && value > 0;
        static bool Minimum(double value) => double.IsFinite(value) && value >= 0;
        static bool Maximum(double value) => !double.IsNaN(value) && value > 0;
        if (!Preferred(Width)) throw new ArgumentOutOfRangeException(nameof(Width));
        if (!Preferred(Height)) throw new ArgumentOutOfRangeException(nameof(Height));
        if (!Minimum(MinWidth)) throw new ArgumentOutOfRangeException(nameof(MinWidth));
        if (MinHeight is { } minHeight && !Minimum(minHeight)) throw new ArgumentOutOfRangeException(nameof(MinHeight));
        if (!Maximum(MaxWidth)) throw new ArgumentOutOfRangeException(nameof(MaxWidth));
        if (!Maximum(MaxHeight)) throw new ArgumentOutOfRangeException(nameof(MaxHeight));
        if (MinWidth > MaxWidth || MinHeight > MaxHeight) throw new ArgumentException("模态最小尺寸不能超过最大尺寸。");
    }

    internal void ValidateContent(FrameworkElement content, double hardWidth, double hardHeight)
    {
        if (content is not AppMessageView message) return;
        var minimumWidth = message.MinimumOperationWidth() + 2;
        if (Math.Min(MaxWidth, hardWidth) < minimumWidth || Math.Min(MaxHeight, hardHeight) < message.MinimumOperationHeight(MessageWidth(minimumWidth, hardWidth) - 2) + 2)
            throw new ArgumentException("模态最大尺寸不足以容纳标题、正文和操作按钮。");
    }

    private double MessageWidth(double minimumWidth, double hardWidth)
    {
        var maximum = Math.Max(minimumWidth, Math.Min(MaxWidth, hardWidth));
        var minimum = Math.Max(minimumWidth, Math.Min(MinWidth, maximum));
        return Math.Clamp(Width ?? maximum, minimum, maximum);
    }

    internal void Apply(FrameworkElement card, double availableWidth, double availableHeight, bool isMessage, FrameworkElement? content = null,
        double hardWidth = double.PositiveInfinity, double hardHeight = double.PositiveInfinity)
    {
        var maxWidth = Math.Max(1, Math.Min(Math.Min(MaxWidth, hardWidth), availableWidth));
        var maxHeight = Math.Max(1, Math.Min(Math.Min(MaxHeight, hardHeight), availableHeight));
        var operationWidth = content is AppMessageView messageView ? messageView.MinimumOperationWidth() + 2 : 0;
        maxWidth = Math.Max(maxWidth, operationWidth);
        // 先解除上一帧的下限，避免窄宿主缩小时最小值临时覆盖新的上限。
        card.MinWidth = card.MinHeight = 0;
        card.MaxWidth = maxWidth;
        card.MaxHeight = maxHeight;
        card.MinWidth = Math.Max(operationWidth, Math.Min(MinWidth, maxWidth));
        card.Width = Width is { } width ? Math.Clamp(width, card.MinWidth, maxWidth) : double.NaN;
        var minimum = MinHeight ?? (isMessage && Height is null && Width is not null ? card.Width * 180 / 386 : 0);
        if (content is AppMessageView message)
        {
            var operationHeight = message.MinimumOperationHeight((double.IsNaN(card.Width) ? maxWidth : card.Width) - 2) + 2;
            if (operationHeight > Math.Min(MaxHeight, hardHeight))
            {
                // Owner 缩小时回退到已校验的消息宽度，不在 SizeChanged 中抛出异常。
                card.MaxWidth = maxWidth = Math.Max(maxWidth, MessageWidth(operationWidth, hardWidth));
                card.Width = maxWidth;
                operationHeight = message.MinimumOperationHeight(maxWidth - 2) + 2;
            }
            maxHeight = Math.Max(maxHeight, operationHeight);
            card.MaxHeight = maxHeight;
            minimum = Math.Max(minimum, operationHeight);
        }
        card.MinHeight = Math.Min(minimum, maxHeight);
        card.Height = Height is { } height ? Math.Clamp(height, card.MinHeight, maxHeight) : double.NaN;
    }
}
