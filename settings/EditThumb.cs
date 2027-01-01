// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Windows;
using System.Windows.Media;

namespace WrenClip.Settings;

/// <summary>
/// Picture on a tile of the editor's library: the own clip with a filter or in the middle of a transition. Only a hint at a glance,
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
        }
    }

    /// <summary>Fills the area without distorting.</summary>
    private static void Picture(DrawingContext dc, ImageSource? image, Rect area)
    {
        if (image == null) return;
        double scale = Math.Max(area.Width / image.Width, area.Height / image.Height), width = image.Width * scale, height = image.Height * scale;
        dc.PushClip(new RectangleGeometry(area));
        dc.DrawImage(image, new Rect(area.X + (area.Width - width) / 2, area.Y + (area.Height - height) / 2, width, height));
        dc.Pop();
    }
}
