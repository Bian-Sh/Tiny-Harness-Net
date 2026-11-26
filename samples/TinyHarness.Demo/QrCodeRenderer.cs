using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Net.Codecrete.QrCodeGenerator;

namespace TinyHarness.Demo;

// 只绘制服务返回的绑定内容。
internal static class QrCodeRenderer
{
    public static BitmapSource Render(string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        var qr = QrCode.EncodeText(text, QrCode.Ecc.Medium);
        const int quiet = 4;
        const int module = 6;
        var size = (qr.Size + 2 * quiet) * module;
        var visual = new DrawingVisual();
        using (var draw = visual.RenderOpen())
        {
            draw.DrawRectangle(Brushes.White, null, new Rect(0, 0, size, size));
            for (var y = 0; y < qr.Size; y++)
            for (var x = 0; x < qr.Size; x++)
                if (qr.GetModule(x, y)) draw.DrawRectangle(Brushes.Black, null,
                    new Rect((x + quiet) * module, (y + quiet) * module, module, module));
        }
        var bitmap = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }
}
