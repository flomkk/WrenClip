// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace WrenClip.Settings;

/// <summary>Values of the "Adjustments". Lengths in image pixels.</summary>
internal sealed record Adjustments
{
    public double Brightness { get; init; }
    public double Contrast { get; init; }
    public double Saturation { get; init; }
    public double Hue { get; init; }
    public double Gamma { get; init; } = 1;
    public bool Gray { get; init; }
    public bool Sepia { get; init; }
    public bool Invert { get; init; }
    public double Sharpen { get; init; }      // 0 … 200 %
    public double Blur { get; init; }
    public double Pixelate { get; init; }
    public double Corners { get; init; }
    public double Border { get; init; }
    public Color BorderColor { get; init; } = Colors.Black;
    public double Shadow { get; init; }
    public string Watermark { get; init; } = "";
    public int WatermarkPosition { get; init; } = 3;   // 0 top left, 1 top right, 2 bottom left, 3 bottom right, 4 center
    public double WatermarkSize { get; init; } = 32;
    public double WatermarkOpacity { get; init; } = 60;

    public bool IsNeutral => this with { BorderColor = Colors.Black, WatermarkPosition = 3, WatermarkSize = 32, WatermarkOpacity = 60 } == new Adjustments();

    /// <summary>For the scaled-down preview.</summary>
    public Adjustments Scaled(double f) => this with
    {
        Blur = Blur * f, Pixelate = Pixelate * f, Corners = Corners * f, Border = Border * f, Shadow = Shadow * f, WatermarkSize = WatermarkSize * f,
    };
}

/// <summary>Image operations of the editor. Inputs are frozen Bgra32 images, results too.</summary>
internal static class ImageOps
{
    private static BitmapSource Draw(int width, int height, Action<DrawingContext> draw)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen()) draw(dc);
        var target = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        target.Render(visual);
        var data = new byte[width * height * 4];
        new FormatConvertedBitmap(target, PixelFormats.Bgra32, null, 0).CopyPixels(data, width * 4, 0);
        return ImagePixels.Make(data, width, height);
    }

    public static BitmapSource Resize(BitmapSource image, int width, int height)
    {
        var group = new DrawingGroup();
        RenderOptions.SetBitmapScalingMode(group, BitmapScalingMode.HighQuality);
        group.Children.Add(new ImageDrawing(image, new Rect(0, 0, width, height)));
        return Draw(width, height, dc => dc.DrawDrawing(group));
    }

    /// <summary>Enlarge the canvas (positive margins) or crop it (negative).</summary>
    public static BitmapSource Canvas(BitmapSource image, int left, int top, int right, int bottom, Color fill)
    {
        int w = image.PixelWidth + left + right, h = image.PixelHeight + top + bottom;
        return Draw(w, h, dc =>
        {
            if (fill.A > 0) dc.DrawRectangle(new SolidColorBrush(fill), null, new Rect(0, 0, w, h));
            dc.DrawImage(image, new Rect(left, top, image.PixelWidth, image.PixelHeight));
        });
    }

    public static BitmapSource Transform(BitmapSource image, Transform transform) =>
        ImagePixels.Normalize(new TransformedBitmap(image, transform));

    /// <summary>The part that only computes on pixels (may run in the background).</summary>
    public static BitmapSource Pixels(BitmapSource image, Adjustments a)
    {
        int w = image.PixelWidth, h = image.PixelHeight;
        var data = ImagePixels.Read(image, new Int32Rect(0, 0, w, h));
        if (a.Brightness != 0 || a.Contrast != 0 || a.Saturation != 0 || a.Hue != 0 || a.Gamma != 1 || a.Gray || a.Sepia || a.Invert)
            ImagePixels.Tone(data, a.Brightness, a.Contrast, a.Saturation, a.Hue, a.Gamma, a.Gray, a.Sepia, a.Invert);
        if (a.Sharpen > 0) ImagePixels.Sharpen(data, w, h, a.Sharpen / 100);
        if (a.Blur >= 1) ImagePixels.Blur(data, w, h, (int)Math.Round(a.Blur));
        if (a.Pixelate >= 2) ImagePixels.Pixelate(data, w, h, (int)Math.Round(a.Pixelate));
        return ImagePixels.Make(data, w, h);
    }

    /// <summary>Corners, border, watermark, shadow.</summary>
    public static BitmapSource Decorate(BitmapSource image, Adjustments a)
    {
        int w = image.PixelWidth, h = image.PixelHeight;
        double radius = Math.Min(a.Corners, Math.Min(w, h) / 2.0);
        if (radius >= 1 || a.Border >= 0.5 || a.Watermark.Trim().Length > 0)
        {
            var source = image;
            image = Draw(w, h, dc =>
            {
                var all = new Rect(0, 0, w, h);
                dc.PushClip(new RectangleGeometry(all, radius, radius));
                dc.DrawImage(source, all);
                dc.Pop();
                if (a.Border >= 0.5)
                {
                    double b = Math.Min(a.Border, Math.Min(w, h) / 2.0);
                    double r = Math.Max(0, radius - b / 2);
                    dc.DrawRoundedRectangle(null, new Pen(new SolidColorBrush(a.BorderColor), b), new Rect(b / 2, b / 2, w - b, h - b), r, r);
                }
                if (a.Watermark.Trim() is { Length: > 0 } mark) Watermark(dc, a, mark, w, h);
            });
        }
        return a.Shadow >= 1 ? Shadow(image, (int)Math.Round(a.Shadow)) : image;
    }

    private static void Watermark(DrawingContext dc, Adjustments a, string mark, int w, int h)
    {
        byte alpha = (byte)Math.Round(Math.Clamp(a.WatermarkOpacity, 0, 100) * 2.55);
        var face = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        double size = Math.Max(1, a.WatermarkSize), pad = size * 0.5;
        FormattedText Text(Color c) => new(mark, Lang.Culture, FlowDirection.LeftToRight, face, size, new SolidColorBrush(c), 1);
        var text = Text(Color.FromArgb(alpha, 255, 255, 255));
        double x = a.WatermarkPosition switch { 0 or 2 => pad, 4 => (w - text.Width) / 2, _ => w - text.Width - pad };
        double y = a.WatermarkPosition switch { 0 or 1 => pad, 4 => (h - text.Height) / 2, _ => h - text.Height - pad };
        dc.DrawText(Text(Color.FromArgb((byte)(alpha / 2), 0, 0, 0)), new Point(x + size / 16, y + size / 16));
        dc.DrawText(text, new Point(x, y));
    }

    private static BitmapSource Shadow(BitmapSource image, int size)
    {
        int w = image.PixelWidth, h = image.PixelHeight, ow = w + size * 2, oh = h + size * 2, drop = size / 4;
        var source = ImagePixels.Read(image, new Int32Rect(0, 0, w, h));
        var shade = new byte[ow * oh * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                shade[((y + size + drop) * ow + x + size) * 4 + 3] = (byte)(source[(y * w + x) * 4 + 3] * 150 / 255);
        ImagePixels.Blur(shade, ow, oh, Math.Max(1, size / 4));  // three passes: with the drop it just reaches the edge, so nothing is cut off
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int s = (y * w + x) * 4, d = ((y + size) * ow + x + size) * 4;
                int sa = source[s + 3], da = shade[d + 3] * (255 - sa) / 255, a = sa + da;
                for (int c = 0; c < 3; c++) shade[d + c] = (byte)(a == 0 ? 0 : (source[s + c] * sa + shade[d + c] * da) / a);
                shade[d + 3] = (byte)a;
            }
        return ImagePixels.Make(shade, ow, oh);
    }

    public static BitmapSource Adjust(BitmapSource image, Adjustments a) => Decorate(Pixels(image, a), a);

    /// <summary>Put on white, for formats without transparency.</summary>
    public static BitmapSource Flatten(BitmapSource image) => Canvas(image, 0, 0, 0, 0, Colors.White);

    /// <summary>Save by file extension. Encode completely first, then replace.</summary>
    public static void Save(BitmapSource image, string path)
    {
        BitmapEncoder encoder = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => new JpegBitmapEncoder { QualityLevel = 92 },
            ".bmp" => new BmpBitmapEncoder(),
            ".gif" => new GifBitmapEncoder(),
            ".tif" or ".tiff" => new TiffBitmapEncoder(),
            _ => new PngBitmapEncoder(),
        };
        encoder.Frames.Add(BitmapFrame.Create(encoder is PngBitmapEncoder or TiffBitmapEncoder ? image : Flatten(image)));
        using var memory = new MemoryStream();
        encoder.Save(memory);
        // own name so that no foreign file is overwritten; on errors nothing is left behind
        string tmp = $"{path}.{Guid.NewGuid().ToString("N")[..6]}.tmp";
        try
        {
            File.WriteAllBytes(tmp, memory.ToArray());
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    /// <summary>To the clipboard: PNG (keeps transparency) and additionally an ordinary bitmap.</summary>
    public static void ToClipboard(BitmapSource image)
    {
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(image));
        var memory = new MemoryStream();
        png.Save(memory);
        var data = new DataObject();
        data.SetImage(Flatten(image));
        data.SetData("PNG", memory, false);
        Clipboard.SetDataObject(data, true);
    }
}
