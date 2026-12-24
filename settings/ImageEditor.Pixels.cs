// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace WrenClip.Settings;

/// <summary>Computation on pixels (BGRA, 8 bits per channel, not premultiplied).</summary>
internal static class ImagePixels
{
    /// <summary>Nothing larger is edited, otherwise memory would not suffice.</summary>
    private const int MaxSide = 16000;
    private const long MaxPixels = 48_000_000;

    /// <summary>Normalize the input image: Bgra32, 96 dpi, frozen, at most MaxPixels.</summary>
    public static BitmapSource Normalize(BitmapSource image)
    {
        double f = Math.Min(1, Math.Min((double)MaxSide / Math.Max(image.PixelWidth, image.PixelHeight),
                                        Math.Sqrt((double)MaxPixels / ((double)image.PixelWidth * image.PixelHeight))));
        if (f < 1) image = new TransformedBitmap(image, new ScaleTransform(f, f));
        if (image.Format != PixelFormats.Bgra32) image = new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
        return Make(Read(image, new Int32Rect(0, 0, image.PixelWidth, image.PixelHeight)), image.PixelWidth, image.PixelHeight);
    }

    public static byte[] Read(BitmapSource image, Int32Rect area)
    {
        var data = new byte[(long)area.Width * area.Height * 4];
        image.CopyPixels(area, data, area.Width * 4, 0);
        return data;
    }

    public static BitmapSource Make(byte[] data, int width, int height, PixelFormat? format = null)
    {
        var b = BitmapSource.Create(width, height, 96, 96, format ?? PixelFormats.Bgra32, null, data, width * 4);
        b.Freeze();
        return b;
    }

    /// <summary>Smallest integer rectangle that fully contains r, limited to the image. Empty: width 0.</summary>
    public static Int32Rect Snap(Rect r, int width, int height)
    {
        if (r.IsEmpty || !double.IsFinite(r.X + r.Y + r.Width + r.Height)) return default;
        int x0 = (int)Math.Clamp(Math.Floor(r.Left), 0, width), y0 = (int)Math.Clamp(Math.Floor(r.Top), 0, height);
        int x1 = (int)Math.Clamp(Math.Ceiling(r.Right), 0, width), y1 = (int)Math.Clamp(Math.Ceiling(r.Bottom), 0, height);
        return x1 > x0 && y1 > y0 ? new Int32Rect(x0, y0, x1 - x0, y1 - y0) : default;
    }

    public static Int32Rect Intersect(Int32Rect a, Int32Rect b)
    {
        int x = Math.Max(a.X, b.X), y = Math.Max(a.Y, b.Y);
        int w = Math.Min(a.X + a.Width, b.X + b.Width) - x, h = Math.Min(a.Y + a.Height, b.Y + b.Height) - y;
        return w > 0 && h > 0 ? new Int32Rect(x, y, w, h) : default;
    }

    public static bool Contains(Int32Rect outer, Int32Rect inner) =>
        inner.X >= outer.X && inner.Y >= outer.Y && inner.X + inner.Width <= outer.X + outer.Width && inner.Y + inner.Height <= outer.Y + outer.Height;

    public static byte[] Cut(byte[] data, int width, Int32Rect part)
    {
        var o = new byte[part.Width * part.Height * 4];
        for (int y = 0; y < part.Height; y++)
            Buffer.BlockCopy(data, ((part.Y + y) * width + part.X) * 4, o, y * part.Width * 4, part.Width * 4);
        return o;
    }

    public static void Paste(byte[] data, int width, byte[] part, Int32Rect at)
    {
        for (int y = 0; y < at.Height; y++)
            Buffer.BlockCopy(part, y * at.Width * 4, data, ((at.Y + y) * width + at.X) * 4, at.Width * 4);
    }

    /// <summary>Put a premultiplied image (over) onto a straight BGRA image (data).</summary>
    public static void Over(byte[] data, byte[] over)
    {
        Parallel.For(0, data.Length / 4, p =>
        {
            int i = p * 4, a = over[i + 3];
            if (a == 0) return;
            int below = data[i + 3] * (255 - a) / 255, total = a + below;
            for (int c = 0; c < 3; c++) data[i + c] = (byte)Math.Min(255, (over[i + c] * 255 + data[i + c] * below + total / 2) / total);
            data[i + 3] = (byte)total;
        });
    }

    public static void Opaque(byte[] data)
    {
        for (int i = 3; i < data.Length; i += 4) data[i] = 255;
    }

    /// <summary>Blur: box filter three times (close to Gaussian), at the edge the edge pixel is repeated.</summary>
    public static void Blur(byte[] data, int width, int height, int radius)
    {
        if (radius < 1 || width < 1 || height < 1) return;
        var other = new byte[data.Length];
        for (int pass = 0; pass < 3; pass++)
        {
            Box(data, other, height, width, 4, width * 4, radius);   // rows
            Box(other, data, width, height, width * 4, 4, radius);   // columns
        }
    }

    private static void Box(byte[] from, byte[] to, int lines, int length, int step, int lineStep, int radius)
    {
        int window = radius * 2 + 1;
        Parallel.For(0, lines, line =>
        {
            int start = line * lineStep;
            for (int c = 0; c < 4; c++)
            {
                int first = start + c, sum = from[first] * (radius + 1);
                for (int i = 1; i <= radius; i++) sum += from[first + Math.Min(i, length - 1) * step];
                for (int i = 0; i < length; i++)
                {
                    to[first + i * step] = (byte)((sum + window / 2) / window);
                    sum += from[first + Math.Min(i + radius + 1, length - 1) * step] - from[first + Math.Max(i - radius, 0) * step];
                }
            }
        });
    }

    /// <summary>Pixelate. The grid is tied to the image (originX/Y = position of the buffer), not to the region.</summary>
    public static void Pixelate(byte[] data, int width, int height, int block, int originX = 0, int originY = 0)
    {
        if (block < 2) return;
        int firstRow = originY / block, lastRow = (originY + height - 1) / block;
        Parallel.For(firstRow, lastRow + 1, row =>
        {
            int y0 = Math.Max(0, row * block - originY), y1 = Math.Min(height, (row + 1) * block - originY);
            for (int bx = originX / block; bx <= (originX + width - 1) / block; bx++)
            {
                int x0 = Math.Max(0, bx * block - originX), x1 = Math.Min(width, (bx + 1) * block - originX);
                long b = 0, g = 0, r = 0, a = 0;
                for (int y = y0; y < y1; y++)
                    for (int i = (y * width + x0) * 4, end = (y * width + x1) * 4; i < end; i += 4)
                    {
                        b += data[i]; g += data[i + 1]; r += data[i + 2]; a += data[i + 3];
                    }
                long n = Math.Max(1, (long)(x1 - x0) * (y1 - y0));
                byte bb = (byte)(b / n), gg = (byte)(g / n), rr = (byte)(r / n), aa = (byte)(a / n);
                for (int y = y0; y < y1; y++)
                    for (int i = (y * width + x0) * 4, end = (y * width + x1) * 4; i < end; i += 4)
                    {
                        data[i] = bb; data[i + 1] = gg; data[i + 2] = rr; data[i + 3] = aa;
                    }
            }
        });
    }

    public static void Multiply(byte[] data, Color c)
    {
        Parallel.For(0, data.Length / 4, new ParallelOptions(), p =>
        {
            int i = p * 4;
            data[i] = (byte)(data[i] * c.B / 255);
            data[i + 1] = (byte)(data[i + 1] * c.G / 255);
            data[i + 2] = (byte)(data[i + 2] * c.R / 255);
        });
    }

    /// <summary>Unsharp mask: original plus a share of the difference to the soft version.</summary>
    public static void Sharpen(byte[] data, int width, int height, double amount)
    {
        var soft = (byte[])data.Clone();
        Blur(soft, width, height, 1);
        Parallel.For(0, height, y =>
        {
            for (int i = y * width * 4, end = i + width * 4; i < end; i += 4)
                for (int c = 0; c < 3; c++)
                    data[i + c] = (byte)Math.Clamp(data[i + c] + amount * (data[i + c] - soft[i + c]), 0, 255);
        });
    }

    /// <summary>Brightness, contrast, saturation (-100 … 100), hue (-180 … 180), gamma (0.2 … 3), grayscale, sepia, invert.</summary>
    public static void Tone(byte[] data, double brightness, double contrast, double saturation, double hue, double gamma, bool gray, bool sepia, bool invert)
    {
        var lut = new byte[256];
        double k = contrast >= 0 ? 1 + contrast / 50 : 1 + contrast / 100;
        for (int i = 0; i < 256; i++)
        {
            double v = Math.Pow(i / 255.0, 1 / Math.Clamp(gamma, 0.1, 10));
            v = (v - 0.5) * k + 0.5 + brightness / 100;
            lut[i] = (byte)Math.Clamp(Math.Round(v * 255), 0, 255);
        }
        // hue rotates around the gray axis, saturation mixes with the gray value
        double s = 1 + saturation / 100, cos = Math.Cos(hue * Math.PI / 180), sin = Math.Sin(hue * Math.PI / 180);
        double t = (1 - cos) / 3, q = sin / Math.Sqrt(3);
        double[] m = [cos + t, t - q, t + q, t + q, cos + t, t - q, t - q, t + q, cos + t];
        bool matrix = saturation != 0 || hue != 0;
        Parallel.For(0, data.Length / 4, p =>
        {
            int i = p * 4;
            double b = lut[data[i]], g = lut[data[i + 1]], r = lut[data[i + 2]];
            if (matrix)
            {
                double nr = m[0] * r + m[1] * g + m[2] * b, ng = m[3] * r + m[4] * g + m[5] * b, nb = m[6] * r + m[7] * g + m[8] * b;
                double l = 0.299 * nr + 0.587 * ng + 0.114 * nb;
                r = l + (nr - l) * s; g = l + (ng - l) * s; b = l + (nb - l) * s;
            }
            if (gray) r = g = b = 0.299 * r + 0.587 * g + 0.114 * b;
            if (sepia) (r, g, b) = (0.393 * r + 0.769 * g + 0.189 * b, 0.349 * r + 0.686 * g + 0.168 * b, 0.272 * r + 0.534 * g + 0.131 * b);
            if (invert) (r, g, b) = (255 - r, 255 - g, 255 - b);
            data[i] = (byte)Math.Clamp(b + 0.5, 0, 255);
            data[i + 1] = (byte)Math.Clamp(g + 0.5, 0, 255);
            data[i + 2] = (byte)Math.Clamp(r + 0.5, 0, 255);
        });
    }
}
