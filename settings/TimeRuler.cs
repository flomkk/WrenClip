// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Windows;
using System.Windows.Media;

namespace WrenClip.Settings;

/// <summary>
/// Time ruler in the Replay panel: now is on the right, to the left the buffered time in the accent color. While the buffer runs,
/// the ticks move slowly to the left. One redraw per status query (1 s) is enough for this, there is no continuous loop.
/// </summary>
public sealed class TimeRuler : FrameworkElement
{
    public TimeRuler() => Accent.Watch(this);

    private int Ticks => IsPlain ? 120 : 60;  // six ticks per section, the first one is taller

    /// <summary>Filled fraction 0..1; changes glide.</summary>
    public static readonly DependencyProperty FillProperty = DependencyProperty.Register(nameof(Fill), typeof(double), typeof(TimeRuler),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public double Fill { get => (double)GetValue(FillProperty); set => SetValue(FillProperty, value); }

    /// <summary>Only the scale, without the mark for "now" (Replay page).</summary>
    public bool IsPlain { get; set; }

    private double _target = -1;
    private bool _running;
    private DateTime _clock = DateTime.UtcNow;
    private double _shift;  // sections covered, 0..1

    public void Show(double fill, bool running, bool animate)
    {
        DateTime now = DateTime.UtcNow;
        if (_running) _shift = (_shift + Math.Min(5, (now - _clock).TotalSeconds) / 60) % 1;  // one section per minute
        _clock = now;
        bool redraw = _running || running != _running;
        _running = running;
        if (Math.Abs(fill - _target) > 0.0005)
        {
            Motion.SetValue(this, FillProperty, fill, animate && _target >= 0);
            _target = fill;
        }
        if (redraw) InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 1 || h < 1) return;
        double step = IsPlain ? (w - 2) / Ticks : w / Ticks, shift = _shift * step * 6, lit = w * (1 - Math.Clamp(Fill, 0, 1));
        var on = (Brush)FindResource("AccentBrush");
        var off = (Brush)FindResource("StrokeStrongBrush");
        dc.PushClip(new RectangleGeometry(new Rect(0, 0, w, h)));
        for (int i = 0; i <= Ticks + 6; i++)
        {
            double x = i * step - shift, tall = i % (IsPlain ? 12 : 6) == 0 ? h : h * 0.58;
            dc.DrawRectangle(Fill > 0.001 && x >= lit - 0.5 ? on : off, null, new Rect(x, h - tall, 2, tall));
        }
        dc.Pop();
        if (!IsPlain) dc.DrawRoundedRectangle((Brush)FindResource(_running ? "RecBrush" : "StrokeStrongBrush"), null, new Rect(w - 3, -4, 4, h + 8), 2, 2);  // now
    }
}
