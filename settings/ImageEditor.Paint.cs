// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace WrenClip.Settings;

// What the objects look like. The same function paints the preview and the finished image.
internal sealed partial class AnnotationSurface
{
    private static SolidColorBrush Brush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static Pen? MakePen(Color c, double size)
    {
        if (size <= 0 || c.A == 0) return null;
        var p = new Pen(Brush(c), size) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        p.Freeze();
        return p;
    }

    /// <summary>
    /// Soft shadow without Effect, because the same drawing also goes into the saved picture: faint layers, each a little narrower, add up to a
    /// smooth edge. Every layer is one flat surface, so overlapping strokes do not get darker. draw gets the color and the addition to the width.
    /// </summary>
    private static void Shadow(DrawingContext dc, bool on, Action<Color, double> draw)
    {
        if (!on) return;
        dc.PushTransform(new TranslateTransform(0, 2.5));
        for (int i = 0; i < ShadowLayers.Length; i++)
        {
            dc.PushOpacity(ShadowLayers[i]);
            draw(Colors.Black, (ShadowLayers.Length - 1 - i) * 2.5);
            dc.Pop();
        }
        dc.Pop();
    }

    private static readonly double[] ShadowLayers = [0.02, 0.035, 0.055, 0.075, 0.09, 0.1];

    private void Paint(DrawingContext dc, int index)
    {
        var a = _items[index];
        try
        {
            PaintItem(dc, a);
        }
        catch (Exception e)
        {
            DebugLog.Write("EDITOR", $"Paint {a.Kind} failed: {e.Message}");
            if (a.IsRedaction && !a.R.IsEmpty) dc.DrawRectangle(Brushes.DimGray, null, a.R);
        }
    }

    private void PaintItem(DrawingContext dc, Annotation a)
    {
        var s = a.Style;
        switch (a.Kind)
        {
            case AnnotationTool.Rectangle:
            {
                bool filled = s.Fill.A > 0;
                double radius = Math.Min(s.Radius, Math.Min(a.R.Width, a.R.Height) / 2);
                Shadow(dc, s.Shadow && (s.Size > 0 || filled), (c, extra) =>
                    dc.DrawRoundedRectangle(filled ? Brush(c) : null, MakePen(c, s.Size + extra), a.R, radius, radius));
                dc.DrawRoundedRectangle(filled ? Brush(s.Fill) : null, MakePen(s.Color, s.Size), a.R, radius, radius);
                break;
            }
            case AnnotationTool.Ellipse:
            {
                bool filled = s.Fill.A > 0;
                var center = new Point(a.R.X + a.R.Width / 2, a.R.Y + a.R.Height / 2);
                Shadow(dc, s.Shadow && (s.Size > 0 || filled), (c, extra) =>
                    dc.DrawEllipse(filled ? Brush(c) : null, MakePen(c, s.Size + extra), center, a.R.Width / 2, a.R.Height / 2));
                dc.DrawEllipse(filled ? Brush(s.Fill) : null, MakePen(s.Color, s.Size), center, a.R.Width / 2, a.R.Height / 2);
                break;
            }
            case AnnotationTool.Line or AnnotationTool.Arrow:
                Shadow(dc, s.Shadow, (c, extra) => PaintLine(dc, a, c, extra));
                PaintLine(dc, a, s.Color, 0);
                break;
            case AnnotationTool.Freehand:
                Shadow(dc, s.Shadow, (c, extra) => PaintStroke(dc, a, Brush(c), s.Size + extra));
                PaintStroke(dc, a, Brush(s.Color), s.Size);
                break;
            case AnnotationTool.Eraser:
                PaintStroke(dc, a, Brush(a.Sample), s.Size);
                break;
            case AnnotationTool.Highlight:
            {
                if (a.Cache is not { } c) break;
                var brush = new ImageBrush(c.Image)
                {
                    ViewportUnits = BrushMappingMode.Absolute,
                    Viewport = new Rect(c.At.X, c.At.Y, c.At.Width, c.At.Height),
                    Stretch = Stretch.Fill,
                };
                if (s.Box) dc.DrawRectangle(brush, null, a.R);
                else PaintStroke(dc, a, brush, s.Size);
                break;
            }
            case AnnotationTool.Blur or AnnotationTool.Pixelate:
            {
                var area = ImagePixels.Snap(a.R, _image.PixelWidth, _image.PixelHeight);
                if (area.Width == 0) break;
                var rect = new Rect(area.X, area.Y, area.Width, area.Height);
                if (a.Cache is not { } c)
                {
                    dc.DrawRectangle(Brushes.DimGray, null, rect);  // never leave the original showing
                    break;
                }
                // without anti-aliasing, so nothing of the original shines through at the edge
                var exact = new DrawingGroup { ClipGeometry = new RectangleGeometry(rect) };
                RenderOptions.SetBitmapScalingMode(exact, BitmapScalingMode.NearestNeighbor);
                exact.Children.Add(new ImageDrawing(c.Image, new Rect(c.At.X, c.At.Y, c.At.Width, c.At.Height)));
                dc.DrawDrawing(exact);
                break;
            }
            case AnnotationTool.Magnify or AnnotationTool.Clone:
            {
                if (a.R.Width < 1 || a.R.Height < 1) break;
                double radius = Math.Min(s.Radius, Math.Min(a.R.Width, a.R.Height) / 2);
                Geometry shape = s.Round && a.Kind == AnnotationTool.Magnify ? new EllipseGeometry(a.R) : new RectangleGeometry(a.R, radius, radius);
                bool framed = a.Kind == AnnotationTool.Magnify || s.Size > 0;
                Shadow(dc, s.Shadow && framed, (col, extra) => dc.DrawGeometry(null, MakePen(col, Math.Max(2, s.Size) + extra), shape));
                if (a.Cache is { } c)
                {
                    var from = a.Kind == AnnotationTool.Magnify ? MagnifySource(a) : a.Source;
                    if (from.Width > 0 && from.Height > 0)
                    {
                        double fx = a.R.Width / from.Width, fy = a.R.Height / from.Height;
                        dc.PushClip(shape);
                        dc.DrawImage(c.Image, new Rect(a.R.X + (c.At.X - from.X) * fx, a.R.Y + (c.At.Y - from.Y) * fy, c.At.Width * fx, c.At.Height * fy));
                        dc.Pop();
                    }
                }
                if (framed) dc.DrawGeometry(null, MakePen(s.Color, s.Size), shape);
                break;
            }
            case AnnotationTool.Image or AnnotationTool.Cursor when a.Picture != null:
                Shadow(dc, s.Shadow && a.Kind == AnnotationTool.Image, (c, extra) => dc.DrawRectangle(Brush(c), MakePen(c, extra), a.R));
                dc.DrawImage(a.Picture, a.R);
                if (MakePen(s.Color, s.Size) is { } border) dc.DrawRectangle(null, border, a.R);
                break;
            case AnnotationTool.Cursor:
                dc.DrawGeometry(Brushes.White, MakePen(Colors.Black, 1.5), Geometry.Parse(string.Format(CultureInfo.InvariantCulture,
                    "M{0},{1} l0,22 l5,-5 l4,9 l4,-2 l-4,-8 l7,0 Z", a.R.X, a.R.Y)));
                break;
            case AnnotationTool.Emoji:
                EmojiArt.Draw(dc, s.Emoji, a.R);
                break;
            case AnnotationTool.Text:
                PaintText(dc, a);
                break;
            case AnnotationTool.Balloon:
                PaintBalloon(dc, a);
                break;
            case AnnotationTool.Step:
            {
                var center = new Point(a.R.X + a.R.Width / 2, a.R.Y + a.R.Height / 2);
                double r = a.R.Width / 2;
                Shadow(dc, s.Shadow, (c, extra) => dc.DrawEllipse(Brush(c), null, center, r + extra / 2, r + extra / 2));
                dc.DrawEllipse(Brush(s.Fill), MakePen(s.Color, s.Size), center, r, r);
                string number = a.Number.ToString(CultureInfo.InvariantCulture);
                double size = r * (number.Length <= 2 ? 1.15 : number.Length == 3 ? 0.9 : 0.7);
                var text = new FormattedText(number, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Face(s with { Bold = true }), Math.Max(1, size), Brush(s.TextColor), 1);
                // center by the drawn area, not by the line height
                Rect ink = text.BuildGeometry(new Point()).Bounds;
                if (!ink.IsEmpty) dc.DrawText(text, new Point(center.X - ink.X - ink.Width / 2, center.Y - ink.Y - ink.Height / 2));
                break;
            }
        }
    }

    private static void PaintLine(DrawingContext dc, Annotation a, Color color, double extra)
    {
        var s = a.Style;
        var pen = MakePen(color, Math.Max(1, s.Size) + extra);
        if (pen == null) return;
        Point from = a.A, to = a.B, control = a.Control;
        bool arrow = a.Kind == AnnotationTool.Arrow;
        bool atEnd = arrow && s.Heads is ArrowHeads.End or ArrowHeads.Both or ArrowHeads.Open;
        bool atStart = arrow && s.Heads is ArrowHeads.Start or ArrowHeads.Both;
        bool open = s.Heads == ArrowHeads.Open;
        double head = Math.Min(a.HeadLength, Math.Max(6, (a.B - a.A).Length * 0.75));

        static Vector Unit(Vector v)
        {
            if (v.Length < 0.001) return new Vector(1, 0);
            v.Normalize();
            return v;
        }
        Vector end = Unit(to - (a.Bent ? control : from)), start = Unit(from - (a.Bent ? control : to));
        // the stroke ends below the tip so that it stays sharp
        Point lineFrom = atStart && !open ? from - start * head * 0.8 : from, lineTo = atEnd && !open ? to - end * head * 0.8 : to;

        var line = new StreamGeometry();
        using (var g = line.Open())
        {
            g.BeginFigure(lineFrom, false, false);
            if (a.Bent) g.QuadraticBezierTo(control, lineTo, true, true);
            else g.LineTo(lineTo, true, true);
        }
        dc.DrawGeometry(null, pen, line);

        void Head(Point tip, Vector direction)
        {
            var side = new Vector(-direction.Y, direction.X);
            var back = tip - direction * head;
            var g = new StreamGeometry();
            using (var c = g.Open())
            {
                if (open)
                {
                    c.BeginFigure(back + side * head * 0.6, false, false);
                    c.LineTo(tip, true, true);
                    c.LineTo(back - side * head * 0.6, true, true);
                }
                else
                {
                    c.BeginFigure(tip, true, true);
                    c.LineTo(back + side * head * 0.5, true, true);
                    c.LineTo(back - side * head * 0.5, true, true);
                }
            }
            dc.DrawGeometry(open ? null : pen.Brush, open ? pen : MakePen(color, 1.5 + extra), g);
        }
        if (atEnd) Head(to, end);
        if (atStart) Head(from, start);
    }

    private static StreamGeometry StrokeShape(List<Point> points)
    {
        var g = new StreamGeometry();
        using (var c = g.Open())
        {
            c.BeginFigure(points[0], false, false);
            if (points.Count == 1) c.LineTo(new Point(points[0].X + 0.01, points[0].Y), true, true);
            else c.PolyLineTo(points.Skip(1).ToList(), true, true);
        }
        g.Freeze();
        return g;
    }

    private static void PaintStroke(DrawingContext dc, Annotation a, System.Windows.Media.Brush brush, double size)
    {
        if (a.Points.Count == 0) return;
        var pen = new Pen(brush, Math.Max(1, size)) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        dc.DrawGeometry(null, pen, StrokeShape(a.Points));
    }

    // ------------------------------------------------------------------ Text

    private static FontFamily Family(string name)
    {
        try
        {
            return new FontFamily(name + ", Segoe UI");  // if the font is missing, the second one applies
        }
        catch (Exception e) when (e is ArgumentException or UriFormatException)
        {
            return new FontFamily("Segoe UI");
        }
    }

    private static Typeface Face(AnnotationStyle s) =>
        new(Family(s.Font), s.Italic ? FontStyles.Italic : FontStyles.Normal, s.Bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal);

    private static FormattedText Format(Annotation a, string text, double width)
    {
        var t = new FormattedText(text.Length == 0 ? " " : text, Lang.Culture, FlowDirection.LeftToRight, Face(a.Style), a.Style.FontSize, Brush(a.Style.TextColor), 1);
        if (width > 0) t.MaxTextWidth = Math.Max(a.Style.FontSize, width);
        if (a.Kind == AnnotationTool.Balloon) t.TextAlignment = TextAlignment.Center;
        return t;
    }

    private static double TextPad(Annotation a) => a.Kind == AnnotationTool.Balloon ? 10 : Math.Max(4, Math.Round(a.Style.FontSize * 0.2));

    /// <summary>Size of a text box from its content.</summary>
    private static void Measure(Annotation a)
    {
        if (!a.HasText) return;
        double pad = TextPad(a);
        if (a.Kind == AnnotationTool.Text)
        {
            var t = Format(a, a.Text, a.FixedWidth ? a.R.Width - 2 * pad : 0);
            double width = a.FixedWidth ? a.R.Width : Math.Ceiling(t.WidthIncludingTrailingWhitespace + 2 * pad);
            a.R = new Rect(a.R.X, a.R.Y, width, Math.Ceiling(t.Height + 2 * pad));
        }
        else
        {
            var t = Format(a, a.Text, a.R.Width - 2 * pad);
            if (t.Height + 2 * pad > a.R.Height) a.R = new Rect(a.R.X, a.R.Y, a.R.Width, Math.Ceiling(t.Height + 2 * pad));
        }
    }

    private void PaintText(DrawingContext dc, Annotation a)
    {
        var s = a.Style;
        double pad = TextPad(a), radius = Math.Min(s.Radius, a.R.Height / 2);
        if (s.Fill.A > 0)
        {
            Shadow(dc, s.Shadow, (c, extra) => dc.DrawRoundedRectangle(Brush(c), MakePen(c, extra), a.R, radius, radius));
            dc.DrawRoundedRectangle(Brush(s.Fill), null, a.R, radius, radius);
        }
        if (a.Text.Length == 0) return;  // also during input: the text field on top is transparent and shows only the caret
        var text = Format(a, a.Text, a.FixedWidth ? a.R.Width - 2 * pad : 0);
        var at = new Point(a.R.X + pad, a.R.Y + pad);
        var shape = s.Size > 0 && s.Color.A > 0 || s.Shadow && s.Fill.A == 0 ? text.BuildGeometry(at) : null;
        if (shape != null && s.Fill.A == 0) Shadow(dc, s.Shadow, (c, extra) => dc.DrawGeometry(Brush(c), MakePen(c, s.Size + extra), shape));
        if (shape != null && MakePen(s.Color, s.Size * 2) is { } outline) dc.DrawGeometry(null, outline, shape);
        dc.DrawText(text, at);
    }

    private static Geometry BalloonShape(Annotation a)
    {
        var r = a.R;
        double radius = Math.Min(a.Style.Radius, Math.Min(r.Width, r.Height) / 2);
        Geometry body = new RectangleGeometry(r, radius, radius);
        var center = new Point(r.X + r.Width / 2, r.Y + r.Height / 2);
        var toTip = a.C - center;
        if (r.Contains(a.C) || toTip.Length < 1) return body;
        toTip.Normalize();
        var side = new Vector(-toTip.Y, toTip.X) * Math.Max(4, Math.Min(r.Width, r.Height) * 0.22);
        var tail = new StreamGeometry();
        using (var g = tail.Open())
        {
            g.BeginFigure(a.C, true, true);
            g.LineTo(center + side, true, false);
            g.LineTo(center - side, true, false);
        }
        return Geometry.Combine(body, tail, GeometryCombineMode.Union, null);
    }

    private void PaintBalloon(DrawingContext dc, Annotation a)
    {
        var s = a.Style;
        var shape = BalloonShape(a);
        Shadow(dc, s.Shadow, (c, extra) => dc.DrawGeometry(Brush(c), MakePen(c, s.Size + extra), shape));
        dc.DrawGeometry(Brush(s.Fill), MakePen(s.Color, s.Size), shape);
        if (a.Text.Length == 0) return;
        double pad = TextPad(a);
        var text = Format(a, a.Text, a.R.Width - 2 * pad);
        dc.PushClip(new RectangleGeometry(a.R));
        dc.DrawText(text, new Point(a.R.X + pad, a.R.Y + Math.Max(pad, (a.R.Height - text.Height) / 2)));
        dc.Pop();
    }

    // ------------------------------------------------------------------ Spotlight

    private string SpotKey() =>
        string.Join(',', _items.Where(a => a.Kind == AnnotationTool.Spotlight).Select(a => a.Rev)) + "@" + _stamp;

    /// <summary>One shared dimming with holes: several spotlights do not dim twice.</summary>
    private void PaintSpotlight(DrawingContext dc)
    {
        Geometry? holes = null;
        double dark = 0;
        foreach (var a in _items.Where(a => a.Kind == AnnotationTool.Spotlight))
        {
            Geometry hole = a.Style.Round ? new EllipseGeometry(a.R) : new RectangleGeometry(a.R, a.Style.Radius, a.Style.Radius);
            holes = holes == null ? hole : Geometry.Combine(holes, hole, GeometryCombineMode.Union, null);
            dark = Math.Max(dark, a.Style.Strength / 100);
        }
        if (holes == null) return;
        var all = new RectangleGeometry(new Rect(0, 0, _image.PixelWidth, _image.PixelHeight));
        dc.DrawGeometry(Brush(Color.FromArgb((byte)Math.Round(dark * 255), 0, 0, 0)), null, Geometry.Combine(all, holes, GeometryCombineMode.Exclude, null));
    }
}
