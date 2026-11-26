using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using TinyHarness.Core;
using TinyHarness.Wpf.Localization;

namespace TinyHarness.Wpf;

// 预览只操作本地附件；不会触发模型、转发或自动打开未知文件。
public partial class ChatPanel
{
    private AttachmentView? previewAttachment;
    private IReadOnlyList<AttachmentView> previewItems = [];
    private int previewIndex;
    private bool previewIsDraft;
    private double previewZoom = 1;
    private Point? previewDragStart;
    private Point previewDragOffset;

    private async void Attach_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEditAttachments || !InputCard.IsVisible) return;
        var dialog = new OpenFileDialog
        {
            Title = "添加附件", Multiselect = true,
            Filter = "图片与文本|*.png;*.jpg;*.jpeg;*.gif;*.bmp;*.webp;*.txt;*.md;*.csv;*.json"
        };
        var owner = Window.GetWindow(this);
        if ((owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner)) == true) await AddFilesAsync(dialog.FileNames);
    }

    private void Panel_DragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        e.Effects = CanEditAttachments && InputCard.IsVisible ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void Panel_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;
        e.Handled = true;
        if (CanEditAttachments && InputCard.IsVisible) await AddFilesAsync(paths);
    }

    private async Task AddFilesAsync(string[] paths)
    {
        if (!CanEditAttachments || !InputCard.IsVisible) return;
        var draft = ActiveDraft;
        draft.LoadingFiles = true;
        draft.Notice = null;
        RenderComposer();
        try
        {
            foreach (var path in paths)
            {
                var media = AttachmentView.MediaType(path);
                if (media is null) { draft.Notice = "仅支持常用图片和文本附件。"; continue; }
                if (draft.Attachments.Count >= ChatAttachment.MaxCountPerMessage) { draft.Notice = "单条消息最多添加 6 个附件。"; break; }
                try
                {
                    await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
                    var available = ChatAttachment.MaxBytesPerMessage - draft.Attachments.Sum(item => item.Value.Content.Length);
                    if (file.Length is <= 0 || file.Length > available) { draft.Notice = "附件为空或超出单条消息的 12 MB 上限。"; continue; }
                    var bytes = new byte[(int)file.Length];
                    await file.ReadExactlyAsync(bytes);
                    draft.Attachments.Add(new AttachmentView(new ChatAttachment(Path.GetFileName(path), media, bytes)));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                { draft.Notice = "无法读取所选附件。"; }
            }
        }
        finally
        {
            draft.LoadingFiles = false;
            if (ReferenceEquals(draft, ActiveDraft)) { RenderComposer(); RenderStatus(); }
        }
    }

    private void Input_Pasting(object sender, DataObjectPastingEventArgs e)
    {
        if (CanEditAttachments && TryPasteAttachment(e.SourceDataObject)) e.CancelCommand();
    }

    private bool TryPasteAttachment(IDataObject data)
    {
        if (data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } paths) { _ = AddFilesAsync(paths); return true; }
        if (data.GetDataPresent(DataFormats.UnicodeText) || data.GetDataPresent(DataFormats.Text)) return false;
        if (!data.GetDataPresent("PNG") && !data.GetDataPresent(DataFormats.Bitmap)) return false;
        try
        {
            var available = ChatAttachment.MaxBytesPerMessage - ActiveDraft.Attachments.Sum(item => item.Value.Content.Length);
            if (ActiveDraft.Attachments.Count >= ChatAttachment.MaxCountPerMessage || available <= 0) { SetNotice("附件已达到单条消息上限。"); return true; }
            var raw = data.GetDataPresent("PNG") ? data.GetData("PNG") : null;
            var png = raw switch
            {
                byte[] bytes when bytes.Length <= available => bytes,
                MemoryStream stream when stream.Length <= available => stream.ToArray(),
                _ => null
            };
            if (png is null && data.GetData(DataFormats.Bitmap) is BitmapSource bitmap && AttachmentView.WithinImageBounds(bitmap))
                png = EncodePng(NormalizeClipboardBitmap(bitmap));
            if (png is not { Length: > 0 } || png.Length > available) { SetNotice("无法读取图片，或附件超出大小上限。"); return true; }
            var view = new AttachmentView(new ChatAttachment("剪贴板图片.png", "image/png", png));
            if (!view.HasThumbnail) { SetNotice("无法读取剪贴板图片。"); return true; }
            ActiveDraft.Notice = null;
            ActiveDraft.Attachments.Add(view);
            RenderComposer();
            RenderStatus();
        }
        catch (Exception error) when (error is ExternalException or IOException or ArgumentException or NotSupportedException)
        { SetNotice("无法读取剪贴板图片。"); }
        return true;
    }

    private static BitmapSource NormalizeClipboardBitmap(BitmapSource image)
    {
        if (image.Format != PixelFormats.Bgra32 && image.Format != PixelFormats.Pbgra32) return image;
        var stride = checked(image.PixelWidth * 4);
        var pixels = new byte[checked(stride * image.PixelHeight)];
        image.CopyPixels(pixels, stride, 0);
        for (var i = 3; i < pixels.Length; i += 4) if (pixels[i] != 0) return image;
        // 修正旧式位图的全零透明通道，不修改原始 PNG 的透明度。
        for (var i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
        return BitmapSource.Create(image.PixelWidth, image.PixelHeight, image.DpiX, image.DpiY, PixelFormats.Bgra32, null, pixels, stride);
    }

    private void AttachmentChip_Click(object sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, sender) && sender is FrameworkElement { DataContext: AttachmentView attachment })
            OpenPreview(attachment, ActiveDraft.Attachments.ToArray(), isDraft: true);
    }

    private void MessageAttachment_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: AttachmentView attachment } element) return;
        for (DependencyObject? parent = element; parent is not null; parent = VisualTreeHelper.GetParent(parent))
            if (parent is FrameworkElement { DataContext: MessageRow message })
            { OpenPreview(attachment, message.Attachments, isDraft: false); break; }
    }

    private void RemoveAttachment_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: AttachmentView attachment }) RemoveAttachment(attachment);
    }

    private void RemoveAttachment(AttachmentView item)
    {
        if (!CanEditAttachments || !ActiveDraft.Attachments.Remove(item)) return;
        if (previewIsDraft && previewAttachment is { } current)
        {
            var remaining = ActiveDraft.Attachments.Where(candidate => candidate.HasThumbnail).ToArray();
            if (ReferenceEquals(item, current))
            {
                if (current.HasThumbnail && remaining.Length > 0) OpenPreview(remaining[Math.Clamp(previewIndex, 0, remaining.Length - 1)], remaining, isDraft: true);
                else ClosePreview();
            }
            else if (current.HasThumbnail) UpdatePreviewNavigation(current, remaining);
        }
        RenderComposer();
    }

    private void OpenPreview(AttachmentView item, IReadOnlyList<AttachmentView> items, bool isDraft)
    {
        previewAttachment = item;
        previewIsDraft = isDraft;
        var bitmap = item.HasThumbnail ? AttachmentView.ReadBitmap(item.Value.Content) : null;
        PreviewImage.Source = bitmap;
        PreviewImage.Visibility = Visible(bitmap is not null);
        PreviewText.Visibility = Visible(bitmap is null);
        PreviewText.Text = bitmap is null ? item.TextPreview : "";
        AutomationPropertiesForPreview(item.Name);
        ImagePreviewOverlay.Visibility = Visibility.Visible;
        PreviewToolbar.Visibility = Visibility.Visible;
        PreviewResetButton.IsEnabled = bitmap is not null;
        PreviewDeleteButton.Visibility = Visible(isDraft);
        ResetImagePreview();
        UpdatePreviewNavigation(item, bitmap is not null ? items.Where(candidate => candidate.HasThumbnail).ToArray() : [item]);
        if (IsLoaded && Window.GetWindow(this)?.IsActive == true) (bitmap is not null ? (FrameworkElement)PreviewImage : PreviewText).Focus();
    }

    private void UpdatePreviewNavigation(AttachmentView item, AttachmentView[] available)
    {
        previewItems = available;
        previewIndex = Array.IndexOf(available, item);
        PreviewPreviousButton.IsEnabled = previewIndex > 0;
        PreviewNextButton.IsEnabled = previewIndex >= 0 && previewIndex + 1 < available.Length;
        var position = previewIndex + 1;
        AiUi.BindLabel(PreviewImage, ToolTipProperty, () => UiText.Format("Assistant.ImagePreviewPosition", position, available.Length));
    }

    private void AutomationPropertiesForPreview(string name)
    {
        System.Windows.Automation.AutomationProperties.SetName(PreviewText, name);
    }

    private void ClosePreview()
    {
        previewAttachment = null;
        previewItems = [];
        previewIsDraft = false;
        if (PreviewImage.IsMouseCaptured) PreviewImage.ReleaseMouseCapture();
        if (PreviewImage.ContextMenu is { } menu) menu.IsOpen = false;
        PreviewImage.Source = null;
        PreviewText.Clear();
        ImagePreviewOverlay.Visibility = Visibility.Collapsed;
        PreviewToolbar.Visibility = Visibility.Collapsed;
        ResetImagePreview();
    }

    private void ResetImagePreview()
    {
        previewZoom = 1;
        PreviewScale.ScaleX = PreviewScale.ScaleY = 1;
        PreviewTranslate.X = PreviewTranslate.Y = 0;
        previewDragStart = null;
    }

    private void ChangePreviewImage(int direction)
    {
        var index = previewIndex + direction;
        if (previewAttachment is not null && index >= 0 && index < previewItems.Count) OpenPreview(previewItems[index], previewItems, previewIsDraft);
    }

    private void SetPreviewZoom(double zoom, Point anchor)
    {
        zoom = Math.Clamp(zoom, 0.25, 8);
        var factor = zoom / previewZoom;
        var x = anchor.X - PreviewViewport.ActualWidth / 2;
        var y = anchor.Y - PreviewViewport.ActualHeight / 2;
        PreviewTranslate.X = x - (x - PreviewTranslate.X) * factor;
        PreviewTranslate.Y = y - (y - PreviewTranslate.Y) * factor;
        previewZoom = zoom;
        PreviewScale.ScaleX = PreviewScale.ScaleY = zoom;
        ClampPreviewPan();
    }

    private void ClampPreviewPan()
    {
        var x = Math.Max(0, (PreviewImage.ActualWidth * previewZoom - PreviewViewport.ActualWidth) / 2);
        var y = Math.Max(0, (PreviewImage.ActualHeight * previewZoom - PreviewViewport.ActualHeight) / 2);
        PreviewTranslate.X = Math.Clamp(PreviewTranslate.X, -x, x);
        PreviewTranslate.Y = Math.Clamp(PreviewTranslate.Y, -y, y);
    }

    private void Preview_KeyDown(object sender, KeyEventArgs e)
    {
        if (previewAttachment is null)
        {
            if (e.Key == Key.Escape && !HistoryPopup.IsOpen && ModelPickerToggle.IsChecked != true && !ToolsPopup.IsOpen && CollapseRequested is not null)
            { RequestCollapse(); e.Handled = true; }
            return;
        }
        if (e.Key == Key.Escape) { ClosePreview(); FocusInput(); e.Handled = true; return; }
        for (var source = e.OriginalSource as DependencyObject; source is not null;
             source = source is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(source) : (source as FrameworkContentElement)?.Parent)
            if (source is TextBoxBase or PasswordBox || source is ComboBox { IsEditable: true }) return;
        if (e.KeyboardDevice.Modifiers == ModifierKeys.None && e.Key is Key.Left or Key.Right)
        { ChangePreviewImage(e.Key == Key.Left ? -1 : 1); e.Handled = true; }
    }

    private void PreviewBackdrop_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (PreviewText.IsVisible && PreviewText.IsMouseOver) return;
        ClosePreview(); FocusInput(); e.Handled = true;
    }
    private void PreviewViewport_SizeChanged(object sender, SizeChangedEventArgs e) => ClampPreviewPan();
    private void PreviewPrevious_Click(object sender, RoutedEventArgs e) => ChangePreviewImage(-1);
    private void PreviewNext_Click(object sender, RoutedEventArgs e) => ChangePreviewImage(1);
    private void PreviewReset_Click(object sender, RoutedEventArgs e) => ResetImagePreview();
    private void PreviewClose_Click(object sender, RoutedEventArgs e) { ClosePreview(); FocusInput(); }
    private void PreviewDelete_Click(object sender, RoutedEventArgs e) { if (previewIsDraft && previewAttachment is { } item) RemoveAttachment(item); }

    private void Preview_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (PreviewImage.Source is null) return;
        SetPreviewZoom(previewZoom * Math.Pow(1.15, e.Delta / 120d), e.GetPosition(PreviewViewport));
        e.Handled = true;
    }

    private void PreviewImage_MouseDown(object sender, MouseButtonEventArgs e)
    {
        PreviewImage.Focus();
        previewDragStart = e.GetPosition(PreviewViewport);
        previewDragOffset = new Point(PreviewTranslate.X, PreviewTranslate.Y);
        PreviewImage.CaptureMouse();
        e.Handled = true;
    }

    private void PreviewImage_MouseMove(object sender, MouseEventArgs e)
    {
        if (previewDragStart is not { } start || !PreviewImage.IsMouseCaptured || e.LeftButton != MouseButtonState.Pressed) return;
        var offset = e.GetPosition(PreviewViewport) - start;
        PreviewTranslate.X = previewDragOffset.X + offset.X;
        PreviewTranslate.Y = previewDragOffset.Y + offset.Y;
        ClampPreviewPan();
        e.Handled = true;
    }

    private void PreviewImage_MouseUp(object sender, MouseButtonEventArgs e) { PreviewImage.ReleaseMouseCapture(); e.Handled = true; }
    private void PreviewImage_LostMouseCapture(object sender, MouseEventArgs e) => previewDragStart = null;

    private void PreviewCopy_Click(object sender, RoutedEventArgs e)
    {
        CopyFeedback.Reset(sender);
        if (PreviewImage.Source is not BitmapSource bitmap) return;
        try
        {
            var data = new DataObject();
            data.SetImage(bitmap);
            data.SetData("PNG", EncodePng(bitmap));
            Clipboard.SetDataObject(data, true);
            CopyFeedback.Show(sender);
        }
        catch (ExternalException) { SetNotice("暂时无法复制图片。"); }
        e.Handled = true;
    }

    private void PreviewSaveAs_Click(object sender, RoutedEventArgs e)
    {
        if (previewAttachment is not { } item) return;
        var bitmap = PreviewImage.Source as BitmapSource;
        var owner = Window.GetWindow(this);
        try
        {
            var dialog = new SaveFileDialog { Title = UiText.Get("Assistant.SaveImageAs"), OverwritePrompt = true,
                FileName = bitmap is null ? Path.GetFileName(item.Name) : UiText.Get("Assistant.ImageFileName"), AddExtension = true };
            if (bitmap is not null) { dialog.Filter = UiText.Get("Assistant.PngFilter") + "|*.png"; dialog.DefaultExt = ".png"; }
            if ((owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner)) == true)
                File.WriteAllBytes(dialog.FileName, bitmap is null ? item.Value.Content : EncodePng(bitmap));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { SetNotice("无法保存附件。"); }
        e.Handled = true;
    }

    private static byte[] EncodePng(BitmapSource bitmap)
    {
        var output = new PngBitmapEncoder();
        output.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        output.Save(stream);
        return stream.ToArray();
    }
}

internal sealed class AttachmentView(ChatAttachment value)
{
    internal ChatAttachment Value { get; } = value;
    public string Name => Value.Name;
    public ImageSource? Thumbnail { get; } = ChatAttachment.IsImage(value.MediaType) ? ReadBitmap(value.Content, 192) : null;
    public bool HasThumbnail => Thumbnail is not null;
    public bool IsImage => ChatAttachment.IsImage(Value.MediaType);
    public bool IsAvailable => HasThumbnail;
    public bool ShowAttachmentType => !HasThumbnail;
    public string AttachmentType => Path.GetExtension(Name).TrimStart('.').ToUpperInvariant();
    internal string TextPreview => ChatAttachment.IsText(Value.MediaType)
        ? Encoding.UTF8.GetString(Value.Content, 0, Math.Min(Value.Content.Length, 65536)) + (Value.Content.Length > 65536 ? "\n…（预览已截断）" : "")
        : $"{Name}\n\n无法预览此附件，可另存为本地文件。";

    internal static bool WithinImageBounds(BitmapSource image) => image.PixelWidth > 0 && image.PixelHeight > 0 &&
        image.PixelWidth <= 16000 && image.PixelHeight <= 16000 && (long)image.PixelWidth * image.PixelHeight <= 24_000_000;

    internal static BitmapSource? ReadBitmap(byte[] bytes, int target = 0)
    {
        if (bytes.Length is <= 0 or > ChatAttachment.MaxBytesPerMessage) return null;
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnDemand).Frames.FirstOrDefault();
            if (frame is null || !WithinImageBounds(frame)) return null;
            var width = frame.PixelWidth;
            var height = frame.PixelHeight;
            stream.Position = 0;
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            if (target > 0 && Math.Max(width, height) > target)
            {
                if (width >= height) image.DecodePixelWidth = target;
                else image.DecodePixelHeight = target;
            }
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception error) when (error is IOException or NotSupportedException or ArgumentException or InvalidOperationException or COMException) { return null; }
    }

    internal static string? MediaType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".gif" => "image/gif", ".webp" => "image/webp", ".bmp" => "image/bmp",
        ".txt" => "text/plain", ".md" => "text/markdown", ".csv" => "text/csv", ".json" => "application/json", _ => null
    };
}
