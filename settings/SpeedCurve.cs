// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace WrenClip.Settings;

/// <summary>
/// Small chart on the speed page: the speed over the length of the segment. A click sets a point, dragging moves it, a right click
/// takes it away. Changes the segment directly; the page takes care of undo and redrawing.
/// </summary>
internal sealed class SpeedCurve : FrameworkElement
{
    private const double Pad = 8, Hit = 11;
    private EditSegment? _segment;
    private double _now;
    private EditPace? _drag;

    public event Action? Grabbed, Changed, Released;

    public SpeedCurve()
    {
        (Height, Margin, Cursor) = (84, new Thickness(0, 4, 0, 6), Cursors.Hand);
        IsEnabledChanged += (_, _) => Opacity = IsEnabled ? 1 : 0.4;
        Accent.Watch(this);
    }

    public void Show(EditSegment? segment, double time)
    {
        (_segment, _now) = (segment, time);
        InvalidateVisual();
    }

    private double X(double time) => Pad + (time - _segment!.Start) / Math.Max(0.01, _segment.Length) * (ActualWidth - 2 * Pad);
    /// <summary>Logarithmic: 50 % is as far below the middle as 200 % is above it.</summary>
    private double Y(double speed) => Pad + (0.5 - Math.Log2(speed) / 4) * (ActualHeight - 2 * Pad);
    private double Time(double x) => _segment!.Start + Math.Clamp((x - Pad) / Math.Max(1, ActualWidth - 2 * Pad), 0, 1) * _segment.Length;
    private double Speed(double y)
    {
        double speed = Math.Pow(2, (0.5 - (y - Pad) / (ActualHeight - 2 * Pad)) * 4);
        speed = Math.Abs(speed - 1) < 0.07 ? 1 : Math.Round(speed * 20) / 20;  // 100 % is easy to hit
        return Math.Clamp(speed, EditSegment.MinSpeed, EditSegment.MaxSpeed);
    }

    private EditPace? PointAt(Point p) => _segment?.Curve.Where(c => InView(c)).MinBy(c => (new Point(X(c.Time), Y(c.Speed)) - p).Length) is { } near && (new Point(X(near.Time), Y(near.Speed)) - p).Length <= Hit ? near : null;
    private bool InView(EditPace c) => c.Time >= _segment!.Start - 1e-6 && c.Time <= _segment.End + 1e-6;

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        dc.DrawRoundedRectangle((Brush)FindResource("ControlBrush"), null, new Rect(0, 0, w, h), 4, 4);
        if (_segment == null || w < 40) return;
        var muted = (Brush)FindResource("MutedBrush");
        var line = new Pen((Brush)FindResource("StrokeStrongBrush"), 1);
        dc.DrawLine(line, new Point(Pad, Math.Round(Y(1)) + 0.5), new Point(w - Pad, Math.Round(Y(1)) + 0.5));
        var accent = (Brush)FindResource("AccentBrush");
        bool curve = _segment.HasCurve;
        var points = new List<Point> { new(Pad, Y(Within(_segment.SpeedAt(_segment.Start)))) };
        for (int i = 1; i < 80; i++) points.Add(new Point(Pad + (w - 2 * Pad) * i / 80, Y(Within(_segment.SpeedAt(_segment.Start + _segment.Length * i / 80)))));
        points.Add(new Point(w - Pad, Y(Within(_segment.SpeedAt(_segment.End)))));
        var shape = new StreamGeometry();
        using (var c = shape.Open())
        {
            c.BeginFigure(points[0], false, false);
            c.PolyLineTo(points.Skip(1).ToList(), true, true);
        }
        shape.Freeze();
        dc.DrawGeometry(null, new Pen(curve ? accent : muted, 2) { LineJoin = PenLineJoin.Round }, shape);
        if (_now >= _segment.Start && _now <= _segment.End) dc.DrawLine(new Pen(Brushes.White, 1) { DashStyle = null }, new Point(Math.Round(X(_now)) + 0.5, 3), new Point(Math.Round(X(_now)) + 0.5, h - 3));
        if (curve)
            foreach (var c in _segment.Curve.Where(InView)) dc.DrawEllipse(Brushes.White, c == _drag ? new Pen(accent, 2) : null, new Point(X(c.Time), Y(c.Speed)), 4.5, 4.5);
        if (_drag == null) return;
        var text = new FormattedText($"{_drag.Speed * 100:0} %", Lang.Culture, FlowDirection.LeftToRight, new Typeface((FontFamily)FindResource("UiFont"), FontStyles.Normal, FontWeights.Medium, FontStretches.Normal), 12, Brushes.White, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        double x = X(_drag.Time), y = Y(_drag.Speed);
        dc.DrawText(text, new Point(Math.Clamp(x + 9, 4, w - text.Width - 6), y > h / 2 ? y - 20 : y + 6));
    }

    private static double Within(double speed) => Math.Clamp(speed, EditSegment.MinSpeed, EditSegment.MaxSpeed);

    /// <summary>For tests and for the mouse: what happens at this point.</summary>
    internal void Press(Point p)
    {
        if (_segment is not { } s) return;
        Grabbed?.Invoke();
        _drag = PointAt(p);
        if (_drag == null)
        {
            if (s.Curve.Count == 0) s.Curve = [new EditPace { Time = s.Start, Speed = s.Speed }, new EditPace { Time = s.End, Speed = s.Speed }];  // it starts out as it was
            _drag = new EditPace { Time = Time(p.X), Speed = Speed(p.Y) };
            s.Curve.Add(_drag);
        }
        Move(p);
    }

    internal void Move(Point p)
    {
        if (_drag == null || _segment is not { } s) return;
        int at = s.Curve.IndexOf(_drag);
        if (at < 0) return;
        bool edge = Math.Abs(_drag.Time - s.Start) < 1e-6 || Math.Abs(_drag.Time - s.End) < 1e-6;  // the points at both ends only go up and down
        _drag.Speed = Speed(p.Y);
        if (!edge)
        {
            var others = s.Curve.Where(c => c != _drag).ToList();
            double time = Time(p.X), low = others.Where(c => c.Time <= _drag.Time).Select(c => c.Time).DefaultIfEmpty(s.Start).Max() + 0.03, high = others.Where(c => c.Time > _drag.Time).Select(c => c.Time).DefaultIfEmpty(s.End).Min() - 0.03;
            if (high > low) _drag.Time = Math.Clamp(time, low, high);
        }
        s.CurveChanged();
        InvalidateVisual();
        Changed?.Invoke();
    }

    internal void Release()
    {
        if (_drag == null) return;
        _drag = null;
        InvalidateVisual();
        Released?.Invoke();
    }

    internal void Remove(Point p)
    {
        if (_segment is not { } s || PointAt(p) is not { } point) return;
        Grabbed?.Invoke();
        s.Curve.Remove(point);
        if (s.Curve.Count < 2) s.Curve = [];  // one value alone is just a speed
        if (s.Curve.Count == 0) s.Speed = Within(Math.Round(point.Speed * 20) / 20);
        s.CurveChanged();
        InvalidateVisual();
        Changed?.Invoke();
        Released?.Invoke();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        e.Handled = true;
        Press(e.GetPosition(this));
        CaptureMouse();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (IsMouseCaptured) Move(e.GetPosition(this));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) => ReleaseMouseCapture();
    protected override void OnLostMouseCapture(MouseEventArgs e) => Release();

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        e.Handled = true;
        Remove(e.GetPosition(this));
    }
}
