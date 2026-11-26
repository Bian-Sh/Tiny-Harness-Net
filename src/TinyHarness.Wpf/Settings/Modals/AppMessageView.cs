using TinyHarness.Wpf.Localization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;

namespace TinyHarness.Wpf.Settings;

/// <summary>提示与确认唯一的消息布局；承载、等待及 Owner 生命周期由公共模态管理。</summary>
public sealed class AppMessageView : Grid
{
    private const double BodyIconSize = 34;
    private const double BodyIconGap = 12;
    private readonly Border titleSurface;
    private readonly WrapPanel buttonsPanel;
    private readonly double minimumBodyHeight;
    public Button? DefaultButton { get; }
    public FrameworkElement DefaultFocusTarget => DefaultButton ?? (FrameworkElement)this;
    public MessageBoxResult CloseResult { get; }

    public AppMessageView(string title, string content, ModalMessageType messageType, MessageBoxButton buttons,
        Action<MessageBoxResult> complete, MessageBoxResult defaultResult = MessageBoxResult.None,
        string? positiveText = null, TextAlignment contentTextAlignment = TextAlignment.Center,
        ModalMessageType? contentIconType = null, bool isDestructive = false, bool squareOuterCorners = true,
        FlowDirection flowDirection = FlowDirection.LeftToRight)
    {
        if (!Enum.IsDefined(buttons)) throw new ArgumentOutOfRangeException(nameof(buttons));
        if (!Enum.IsDefined(defaultResult)) throw new ArgumentOutOfRangeException(nameof(defaultResult));
        ThemeService.EnsureResources(this);
        Tag = title;
        FlowDirection = flowDirection;
        CloseResult = buttons switch
        {
            MessageBoxButton.OK => MessageBoxResult.OK,
            MessageBoxButton.YesNo => MessageBoxResult.No,
            _ => MessageBoxResult.Cancel
        };
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var hasCancel = buttons is MessageBoxButton.OKCancel or MessageBoxButton.YesNoCancel;
        var choices = GetButtons(buttons);
        var hasClose = hasCancel && !choices.Any(choice => choice.Result == MessageBoxResult.No);

        var titleBlock = new TextBlock
        {
            Text = title, FontSize = 20, FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center,
            LineHeight = 24, LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            VerticalAlignment = VerticalAlignment.Center
        };
        titleBlock.SetResourceReference(TextBlock.ForegroundProperty, "TinyHarness.ModalHeaderText");
        var titleBg = new Border
        {
            CornerRadius = squareOuterCorners ? new CornerRadius(0) : new CornerRadius(22, 22, 0, 0),
            Padding = new Thickness(hasClose ? 46 : 28, 12, hasClose ? 46 : 28, 12), Child = titleBlock
        };
        titleSurface = titleBg;
        titleBg.SetResourceReference(Border.BackgroundProperty, "TinyHarness.ModalNormalHeader");
        Children.Add(titleBg);

        var bodyText = new TextBlock
        {
            Name = "ModalBodyText", Text = content, FontSize = 14,
            TextWrapping = TextWrapping.Wrap, LineHeight = 24,
            // 补齐默认正文字体行盒上侧的空白，让可见字形也参与垂直居中。
            Padding = new Thickness(0, 4, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            FlowDirection = flowDirection,
            VerticalAlignment = VerticalAlignment.Center, TextAlignment = contentTextAlignment,
            Margin = new Thickness(28, 16, 28, 16)
        };
        bodyText.SetResourceReference(TextBlock.ForegroundProperty, "TinyHarness.Muted");
        minimumBodyHeight = Math.Max(bodyText.LineHeight + bodyText.Padding.Top + bodyText.Padding.Bottom,
            contentIconType is not null ? BodyIconSize : 0) + bodyText.Margin.Top + bodyText.Margin.Bottom;
        var bodyPanel = new Grid();
        if (contentIconType is { } iconType)
        {
            var bodyGroup = new MessageBodyGrid(bodyText, contentTextAlignment == TextAlignment.Center)
            {
                Name = "ModalBodyContent", Margin = bodyText.Margin,
                HorizontalAlignment = contentTextAlignment == TextAlignment.Center ? HorizontalAlignment.Center : HorizontalAlignment.Stretch,
                FlowDirection = contentTextAlignment == TextAlignment.Center ? FlowDirection.LeftToRight : flowDirection,
                VerticalAlignment = VerticalAlignment.Center
            };
            bodyGroup.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            bodyGroup.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            bodyText.Margin = new Thickness(0);
            SetColumn(bodyText, 1);
            var iconContainer = new Border
            {
                Name = "ModalBodyIconContainer", Width = BodyIconSize, Margin = new Thickness(0, 0, BodyIconGap, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            // 短文保留等宽空位；触边后仅释放间距宽度，正文右侧仍保留协调留白。
            if (contentTextAlignment == TextAlignment.Center)
                bodyGroup.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(iconContainer.Width + iconContainer.Margin.Right) });
            // 对齐容器跟随正文；图标独立居中，避免单行正文裁掉固定大小的圆环。
            iconContainer.SetBinding(HeightProperty, new Binding(nameof(TextBlock.ActualHeight)) { Source = bodyText });
            bodyGroup.Children.Add(iconContainer);
            var icon = CreateContentIcon(iconType);
            icon.Margin = iconContainer.Margin;
            bodyGroup.Children.Add(icon);
            bodyGroup.Children.Add(bodyText);
            bodyPanel.Children.Add(bodyGroup);
        }
        else bodyPanel.Children.Add(bodyText);
        var scroll = new ScrollViewer
        {
            CanContentScroll = false, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = bodyPanel
        };
        bodyPanel.SetBinding(MinHeightProperty, new Binding(nameof(ScrollViewer.ViewportHeight)) { Source = scroll });
        SetRow(scroll, 1);
        Children.Add(scroll);

        var buttonPanel = new WrapPanel
        {
            Name = "ModalButtons", Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(20, 0, 20, 16)
        };
        buttonsPanel = buttonPanel;
        SetRow(buttonPanel, 2);
        Children.Add(buttonPanel);
        var selected = choices.Any(choice => choice.Result == defaultResult) ? defaultResult : choices.Last().Result;
        // 关闭入口隐藏时，初始 Enter 仍取消；聚焦可见按钮后沿用各按钮的键盘行为。
        if (selected == MessageBoxResult.Cancel && !hasClose)
        {
            Focusable = true;
            KeyboardNavigation.SetIsTabStop(this, false);
            PreviewKeyDown += (_, e) =>
            {
                if (e.Key != Key.Enter || !ReferenceEquals(e.OriginalSource, this)) return;
                e.Handled = true;
                complete(MessageBoxResult.Cancel);
            };
        }
        foreach (var (key, result) in choices)
        {
            var isPrimary = result is MessageBoxResult.OK or MessageBoxResult.Yes;
            var isCancel = result == MessageBoxResult.Cancel;
            if (isCancel && !hasClose) continue;
            var button = isCancel ? new Button
            {
                Name = "ModalCancelButton", Tag = result,
                // RTL 仅改变正文阅读方向，取消仍固定在物理右上角。
                HorizontalAlignment = flowDirection == FlowDirection.RightToLeft ? HorizontalAlignment.Left : HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0), IsDefault = result == selected,
                Style = (Style)FindResource("TinyHarness.CaptionCloseButton"),
                Content = new AppIcon { Kind = IconKind.Dismiss, FontSize = 11 }
            } : new Button
            {
                Tag = result, MinWidth = 88, Height = 34,
                Margin = buttonPanel.Children.Count == 0 ? new Thickness(0) : new Thickness(10, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center, IsDefault = result == selected,
                // Esc 由承载处理，避免 IsCancel 误关外层 ShowDialog 编辑窗口。
                Style = (Style)FindResource(isDestructive && isPrimary ? "TinyHarness.DangerButton" : isPrimary ? "TinyHarness.Settings.AccentButton" : "TinyHarness.ModalSecondaryButton")
            };
            if (isCancel)
            {
                UiText.Bind(button, ToolTipProperty, "Shell.Close");
                UiText.Bind(button, AutomationProperties.NameProperty, "Shell.CloseWindow");
            }
            else if (isPrimary && positiveText is not null)
            {
                button.Content = positiveText;
                AutomationProperties.SetName(button, positiveText);
            }
            else
            {
                UiText.Bind(button, ContentControl.ContentProperty, key);
                UiText.Bind(button, AutomationProperties.NameProperty, key);
            }
            button.Click += (_, _) => complete(result);
            if (isCancel) Children.Insert(1, button);
            else buttonPanel.Children.Add(button);
            if (button.IsDefault) DefaultButton = button;
        }
    }

    internal double MinimumOperationHeight(double width)
    {
        titleSurface.Measure(new Size(Math.Max(1, width), double.PositiveInfinity));
        buttonsPanel.Measure(new Size(Math.Max(1, width), double.PositiveInfinity));
        // 按实际标题和按钮测量，正文至少容纳一行、完整图标及上下留白。
        return titleSurface.DesiredSize.Height + buttonsPanel.DesiredSize.Height + minimumBodyHeight;
    }

    internal double MinimumOperationWidth()
    {
        foreach (Button button in buttonsPanel.Children) button.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return buttonsPanel.Children.OfType<Button>().Max(button => button.DesiredSize.Width) + buttonsPanel.Margin.Left + buttonsPanel.Margin.Right;
    }

    internal static ModalMessageType ToMessageType(MessageBoxImage image) => image switch
    {
        MessageBoxImage.Error => ModalMessageType.Error,
        MessageBoxImage.Warning => ModalMessageType.Warning,
        _ => ModalMessageType.Info
    };

    private sealed class MessageBodyGrid(TextBlock text, bool centered) : Grid
    {
        protected override Size MeasureOverride(Size constraint)
        {
            if (centered)
            {
                // 按未换行宽度判断触边，重新测量也能在内容变短或窗口变宽时恢复居中。
                text.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                var side = BodyIconSize + BodyIconGap;
                var overflow = Math.Max(0, text.DesiredSize.Width + 2 * side - constraint.Width);
                ColumnDefinitions[2].Width = new GridLength(side - Math.Min(BodyIconGap, overflow));
                HorizontalAlignment = overflow > 0 ? HorizontalAlignment.Stretch : HorizontalAlignment.Center;
            }
            return base.MeasureOverride(constraint);
        }
    }

    private static (string Key, MessageBoxResult Result)[] GetButtons(MessageBoxButton buttons) => buttons switch
    {
        MessageBoxButton.OK => [("Shell.Ok", MessageBoxResult.OK)],
        MessageBoxButton.OKCancel => [("Shell.Cancel", MessageBoxResult.Cancel), ("Shell.Ok", MessageBoxResult.OK)],
        MessageBoxButton.YesNo => [("Shell.No", MessageBoxResult.No), ("Shell.Yes", MessageBoxResult.Yes)],
        _ => [("Shell.Cancel", MessageBoxResult.Cancel), ("Shell.No", MessageBoxResult.No), ("Shell.Yes", MessageBoxResult.Yes)]
    };

    private Grid CreateContentIcon(ModalMessageType iconType)
    {
        var (kind, brushKey) = iconType switch
        {
            ModalMessageType.Warning => (IconKind.Warning, "TinyHarness.Warning"),
            ModalMessageType.Error => (IconKind.ErrorCircle, "TinyHarness.Danger"),
            _ => (IconKind.Info, "TinyHarness.Link")
        };
        var icon = new Grid { Name = "ModalBodyIcon", Tag = iconType, Width = BodyIconSize, Height = BodyIconSize, VerticalAlignment = VerticalAlignment.Center };
        var vector = new AppIcon { Kind = kind, Width = BodyIconSize, Height = BodyIconSize };
        vector.SetResourceReference(Control.ForegroundProperty, brushKey);
        icon.Children.Add(vector);
        return icon;
    }
}
