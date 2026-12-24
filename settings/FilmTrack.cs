// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace WrenClip.Settings;

/// <summary>
/// Filmstrip behind the player's seek bar: frames of the clip. As long as there are
/// no images it is an empty gray area. It is only drawn on new images or a new size, not during playback.
/// </summary>
public sealed class FilmTrack : FrameworkElement
{
    private const double Radius = 10;
    private static readonly Brush Empty = Frozen(0xFF, 0x29, 0x2A, 0x2F), Gap = Frozen(0xB0, 0x1C, 0x1D, 0x20);

    private BitmapSource? _strip;
    private int _count;

    private static Brush Frozen(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    public FilmTrack() => RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);

    /// <summary>Strip of "count" equally wide frames or null.</summary>
    public void SetStrip(BitmapSource? strip, int count)
    {
        if (ReferenceEquals(_strip, strip)) return;
        (_strip, _count) = (strip, count);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double width = ActualWidth, height = ActualHeight;
        if (width < 1 || height < 1) return;
        dc.PushClip(new RectangleGeometry(new Rect(0, 0, width, height), Radius, Radius));
        dc.DrawRectangle(Empty, null, new Rect(0, 0, width, height));
        if (_strip is { } strip && _count > 0 && strip.PixelWidth >= _count)
        {
            // as many images as fit next to each other; each shows the spot under its middle
            int source = strip.PixelWidth / _count;
            int cells = Math.Max(1, (int)Math.Round(width / (height * source / strip.PixelHeight)));
            double cell = width / cells;
            for (int i = 0; i < cells; i++)
            {
                int index = Math.Min(_count - 1, (int)((i + 0.5) / cells * _count));
                var frame = new CroppedBitmap(strip, new Int32Rect(index * source, 0, source, strip.PixelHeight));
                frame.Freeze();
                dc.DrawImage(frame, new Rect(i * cell, 0, cell, height));
                if (i > 0) dc.DrawRectangle(Gap, null, new Rect(i * cell - 0.5, 0, 1, height));
            }
        }
        dc.Pop();
    }
}
