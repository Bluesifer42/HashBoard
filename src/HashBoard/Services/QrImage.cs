using System.Windows.Media;
using System.Windows.Media.Imaging;
using HashBoard.Core;

namespace HashBoard.Services;

/// <summary>Draws a QR code as a black-and-white picture with the quiet border scanners need.</summary>
public static class QrImage
{
    public static BitmapSource Render(QrCode q, int scale = 8)
    {
        const int quiet = 4;
        int n = q.Size + quiet * 2, px = n * scale;
        var pixels = new byte[px * px];
        Array.Fill(pixels, (byte)255);
        for (int y = 0; y < q.Size; y++)
            for (int x = 0; x < q.Size; x++)
            {
                if (!q[x, y]) continue;
                int top = (y + quiet) * scale, left = (x + quiet) * scale;
                for (int dy = 0; dy < scale; dy++) Array.Fill(pixels, (byte)0, (top + dy) * px + left, scale);
            }
        var bmp = BitmapSource.Create(px, px, 96, 96, PixelFormats.Gray8, null, pixels, px);
        bmp.Freeze();
        return bmp;
    }

    /// <summary>Saves a QR code as a PNG with a line or two of text under it (to send to a phone or tablet).</summary>
    public static void SavePng(QrCode q, string label, string path)
    {
        var qr = Render(q, 10);
        int w = qr.PixelWidth, textHeight = 110;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Brushes.White, null, new System.Windows.Rect(0, 0, w, w + textHeight));
            dc.DrawImage(qr, new System.Windows.Rect(0, 0, w, w));
            var text = new FormattedText(label, System.Globalization.CultureInfo.InvariantCulture, System.Windows.FlowDirection.LeftToRight,
                new Typeface("Segoe UI"), 24, Brushes.Black, 1.0) { MaxTextWidth = w - 60, TextAlignment = System.Windows.TextAlignment.Center };
            dc.DrawText(text, new System.Windows.Point(30, w - 10));
        }
        var image = new RenderTargetBitmap(w, w + textHeight, 96, 96, PixelFormats.Pbgra32);
        image.Render(visual);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(image));
        System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        using var fs = System.IO.File.Create(path);
        png.Save(fs);
    }
}
