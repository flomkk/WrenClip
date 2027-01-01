// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Windows;
using System.Windows.Media;

namespace WrenClip.Settings;

/// <summary>
/// Picture on a tile of the editor's library: the own clip with a filter, an effect or in the middle of a transition. Only a hint at a glance,
/// the exact picture is drawn by the core.
/// </summary>
internal sealed class EditThumb : FrameworkElement
{
    private const double Shape = 82 / 47.0;
    private ImageSource? _before, _now;
    private readonly ColorGradeEffect? _grade;

    /// <summary>Show this filter.</summary>
    public EditColor? Look
    {
        init
        {
            if (value == null) return;
            try
            {
                _grade = new ColorGradeEffect();
                _grade.Set(value);
                Effect = _grade;
            }
            catch (Exception ex)  // no shader support: the plain picture
            {
                DebugLog.Write("WARN", "Filter preview: " + DebugLog.Msg(ex));
            }
        }
    }

    public string? Transition { get; init; }

    /// <summary>Show this effect, at a moment in which it is easy to recognise.</summary>
    public string EffectKind
    {
        init
        {
            if (!PictureFxEffect.Supported) return;
            var sample = EditEffect.New(value);
            sample.Strength = value is "flash" or "blur" or "pixelate" ? 0.6 : 0.9;
            if (sample.HasArea) (sample.W, sample.H) = (0.6, 0.6);
            var effect = new PictureFxEffect();
            effect.Frame(new Rect(0, 0, 1, 1), Shape);
            effect.Set(sample, value switch { "flash" => 0.1, "pulse" => 0.02, "shake" => 0.44, "glitch" => 0.34, _ => 1.5 });
            Effect = effect;
        }
    }

    public EditThumb() => RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);

    public void Show(ImageSource? before, ImageSource? now)
    {
        if (ReferenceEquals(before, _before) && ReferenceEquals(now, _now)) return;
        (_before, _now) = (before, now);
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size room)
    {
        double width = double.IsInfinity(room.Width) ? 82 : room.Width;
        return new Size(width, Math.Round(width / Shape));
    }

    protected override void OnRender(DrawingContext dc)
    {
        var all = new Rect(RenderSize);
        if (Transition is not { } kind)
        {
            Picture(dc, _now, all);
            return;
        }
        double w = all.Width, h = all.Height;
        Picture(dc, _before ?? _now, all);
        switch (kind)
        {
            case "dissolve":
                dc.PushOpacity(0.5);
                Picture(dc, _now, all);
                dc.Pop();
                break;
            case "dipBlack":
                dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(215, 0, 0, 0)), null, all);
                break;
            case "dipWhite":
                dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(190, 255, 255, 255)), null, all);
                break;
            case "push":
                Picture(dc, _before ?? _now, new Rect(-w / 2, 0, w, h), all);
                Picture(dc, _now, new Rect(w / 2, 0, w, h), all);
                break;
            case "wipe":
                Clipped(Geometry.Parse(FormattableString.Invariant($"M0,0 H{w * 0.58} L{w * 0.42},{h} H0 Z")));
                break;
            case "zoom":
                Picture(dc, _now, new Rect(w * 0.25, h * 0.25, w / 2, h / 2));
                break;
            case "spin":
                dc.PushClip(new RectangleGeometry(all));
                dc.PushTransform(new RotateTransform(-30, w / 2, h / 2));
                Picture(dc, _now, new Rect(w * 0.22, h * 0.22, w * 0.56, h * 0.56));
                dc.Pop();
                dc.Pop();
                break;
            case "whip":
                for (int i = 0; i < 9; i++) Ghost(_now, 1.0 / (i + 1), (i - 4) * w * 0.045, 0);
                break;
            case "blur":
                for (int i = 0; i < 16; i++) Ghost(i % 2 == 0 ? _now : _before ?? _now, 1.0 / (i + 1), (i % 4 - 1.5) * w * 0.035, (i / 4 - 1.5) * h * 0.06);
                break;
            case "glitch":
                for (int i = 0; i < 8; i++)
                {
                    double shift = ((i * 37 % 11) / 11.0 - 0.5) * w * 0.3;
                    Picture(dc, i % 3 == 0 ? _before ?? _now : _now, new Rect(shift - w * 0.16, -h * 0.16, w * 1.32, h * 1.32), new Rect(0, h * i / 8, w, h / 8 + 0.5));
                }
                break;
            case "circle":
                Clipped(new EllipseGeometry(new Point(w / 2, h / 2), h * 0.36, h * 0.36));
                break;
            case "flash":
                Picture(dc, _now, all);
                dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(135, 255, 255, 255)), null, all);
                break;
            case "stripes":
                for (int i = 0; i < 6; i++) Picture(dc, _now, new Rect(0, i % 2 == 0 ? -h / 2 : h / 2, w, h), new Rect(w * i / 6, 0, w / 6 + 0.5, h));
                break;
        }

        void Clipped(Geometry shape)
        {
            dc.PushClip(shape);
            Picture(dc, _now, all);
            dc.Pop();
        }

        void Ghost(ImageSource? image, double opacity, double x, double y)
        {
            dc.PushOpacity(opacity);
            Picture(dc, image, new Rect(x - w * 0.12, y - h * 0.12, w * 1.24, h * 1.24), all);
            dc.Pop();
        }
    }

    /// <summary>Fills the area without distorting.</summary>
    private static void Picture(DrawingContext dc, ImageSource? image, Rect area, Rect? visible = null)
    {
        if (image == null) return;
        double scale = Math.Max(area.Width / image.Width, area.Height / image.Height), width = image.Width * scale, height = image.Height * scale;
        dc.PushClip(new RectangleGeometry(visible ?? area));
        dc.DrawImage(image, new Rect(area.X + (area.Width - width) / 2, area.Y + (area.Height - height) / 2, width, height));
        dc.Pop();
    }
}
