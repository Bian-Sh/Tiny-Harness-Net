using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;

namespace TinyHarness.Wpf;

public enum IconKind
{
    None, ErrorCircle, Document, Settings, ArrowDownload, ChevronLeft, ChevronRight, Dismiss,
    Square, Add, ChevronDown, Delete, Copy, Checkmark, ArrowReset, Bot,
    Search, FullScreenMaximize, FullScreenMinimize, Home, Edit, Box, Person, VehicleTruck,
    Library, Calculator, Payment, Alert, Subtract, SquareMultiple, CalendarLtr, Options,
    Toolbox, ReOrderDotsVertical, Eye, EyeOff, SignIn, SignOut, Info, Warning, Camera, Wechat
}

/// <summary>使用 Fluent 矢量绘制图标，不依赖系统图标字体或网络。</summary>
public sealed class AppIcon : Control
{
    private static readonly Lazy<ResourceDictionary> Geometries = new(() => new ResourceDictionary
    {
        Source = new Uri("pack://application:,,,/TinyHarness.Wpf;component/Assets/Icons/Fluent.Regular.xaml")
    });

    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(nameof(Kind), typeof(IconKind), typeof(AppIcon),
        new FrameworkPropertyMetadata(IconKind.None, FrameworkPropertyMetadataOptions.AffectsRender), value => value is IconKind kind && Enum.IsDefined(kind));

    public IconKind Kind { get => (IconKind)GetValue(KindProperty); set => SetValue(KindProperty, value); }

    public static readonly DependencyProperty StrokeThicknessProperty = DependencyProperty.Register(
        nameof(StrokeThickness), typeof(double), typeof(AppIcon),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender),
        value => value is double thickness && double.IsFinite(thickness) && thickness >= 0);

    /// <summary>为小尺寸图标额外加粗笔画，单位为 DIP。</summary>
    public double StrokeThickness { get => (double)GetValue(StrokeThicknessProperty); set => SetValue(StrokeThicknessProperty, value); }

    static AppIcon()
    {
        FontSizeProperty.OverrideMetadata(typeof(AppIcon), new FrameworkPropertyMetadata(16.0,
            FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));
        ForegroundProperty.OverrideMetadata(typeof(AppIcon), new FrameworkPropertyMetadata(Brushes.Black,
            FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsRender));
        FocusableProperty.OverrideMetadata(typeof(AppIcon), new FrameworkPropertyMetadata(false));
        IsTabStopProperty.OverrideMetadata(typeof(AppIcon), new FrameworkPropertyMetadata(false));
        IsHitTestVisibleProperty.OverrideMetadata(typeof(AppIcon), new UIPropertyMetadata(false));
    }

    protected override Size MeasureOverride(Size constraint) => new(FontSize, FontSize);
    protected override AutomationPeer? OnCreateAutomationPeer() => null;

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        var size = Math.Min(ActualWidth, ActualHeight);
        if (size <= 0 || Kind == IconKind.None) return;
        var geometry = (Geometry)Geometries.Value[Kind.ToString()];
        if (geometry.CanFreeze && !geometry.IsFrozen) geometry.Freeze();
        var bounds = geometry.Bounds;
        var scale = size * 0.9 / Math.Max(bounds.Width, bounds.Height);
        drawingContext.PushTransform(new MatrixTransform(new Matrix(scale, 0, 0, scale,
            ActualWidth / 2 - (bounds.X + bounds.Width / 2) * scale, ActualHeight / 2 - (bounds.Y + bounds.Height / 2) * scale)));
        var pen = StrokeThickness > 0 ? new Pen(Foreground, StrokeThickness / scale) { LineJoin = PenLineJoin.Round } : null;
        drawingContext.DrawGeometry(Foreground, pen, geometry);
        drawingContext.Pop();
    }
}
