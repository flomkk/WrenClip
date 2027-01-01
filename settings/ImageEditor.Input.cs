// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace WrenClip.Settings;

// Mouse, handles, selection box and text input in the image.
internal sealed partial class AnnotationSurface
{
    private enum Drag { None, Create, Move, Handle, Rubber, Band }

    private const int LineStart = 8, LineEnd = 9, LineBend = 10, Tail = 11;

    private Drag _drag;
    private State? _before, _editBefore;
    private Point _start, _last;
    private int _handle;
    private long _liveId, _editId;
    private Annotation? _made;
    private List<Annotation> _origin = [];
    private Rect _cropRect = Rect.Empty, _rubber = Rect.Empty;
    private TextBox? _editor;

    public bool IsEditingText => _editId != 0;
    internal bool IsDragging => _drag != Drag.None;

    /// <summary>Display factor (window points per image pixel): handles and hit distance thus stay the same size on screen.</summary>
    private double ViewScale
    {
        get
        {
            if (Window.GetWindow(this) is { } window && window.IsAncestorOf(this))
            {
                double w = TransformToAncestor(window).TransformBounds(new Rect(0, 0, 100, 100)).Width / 100;
                if (w > 0.01) return w;
            }
            return LayoutTransform is ScaleTransform { ScaleX: > 0 } s ? s.ScaleX : 1;
        }
    }

    internal void RefreshHandles() => DrawOverlay();

    // ------------------------------------------------------------------ Hits and handles

    private static IEnumerable<(Point At, int Kind)> Handles(Annotation a)
    {
        if (a.IsLine)
        {
            yield return (a.A, LineStart);
            yield return (a.B, LineEnd);
            yield return (a.Bent ? a.C : a.A + (a.B - a.A) / 2, LineBend);
            yield break;
        }
        if (a.IsStroke) yield break;
        var r = a.R;
        double mx = r.X + r.Width / 2, my = r.Y + r.Height / 2;
        Point[] all = [r.TopLeft, new(mx, r.Top), r.TopRight, new(r.Right, my), r.BottomRight, new(mx, r.Bottom), r.BottomLeft, new(r.Left, my)];
        int[] kinds = a.Kind switch
        {
            AnnotationTool.Text => [3, 7],
            AnnotationTool.Step or AnnotationTool.Emoji or AnnotationTool.Cursor or AnnotationTool.Image => [0, 2, 4, 6],
            _ => [0, 1, 2, 3, 4, 5, 6, 7],
        };
        foreach (int k in kinds) yield return (all[k], k);
        if (a.Kind == AnnotationTool.Balloon) yield return (a.C, Tail);
    }

    private int HandleAt(Point p)
    {
        if (_selected.Count != 1 || Selected.FirstOrDefault() is not { } a) return -1;
        double reach = 8 / ViewScale;
        foreach (var (at, kind) in Handles(a).Reverse())
            if (Math.Abs(at.X - p.X) <= reach && Math.Abs(at.Y - p.Y) <= reach) return kind;
        return -1;
    }

    /// <summary>strict: unfilled shapes only at the outline (otherwise nothing new could be drawn inside them).</summary>
    private bool Hits(Annotation a, Point p, bool strict)
    {
        double tolerance = Math.Max(a.Style.Size, 12 / ViewScale);
        var pen = new Pen(Brushes.Black, tolerance);
        if (a.IsLine)
        {
            var g = new StreamGeometry();
            using (var c = g.Open())
            {
                c.BeginFigure(a.A, false, false);
                if (a.Bent) c.QuadraticBezierTo(a.Control, a.B, true, false);
                else c.LineTo(a.B, true, false);
            }
            return g.StrokeContains(pen, p);
        }
        if (a.IsStroke) return a.Points.Count > 0 && StrokeShape(a.Points).StrokeContains(pen, p);
        if (a.Kind is AnnotationTool.Rectangle or AnnotationTool.Ellipse && strict && a.Style.Fill.A == 0)
        {
            Geometry g = a.Kind == AnnotationTool.Ellipse ? new EllipseGeometry(a.R) : new RectangleGeometry(a.R);
            return g.StrokeContains(pen, p);
        }
        if (a.Kind == AnnotationTool.Balloon) return BalloonShape(a).FillContains(p);
        return a.Kind == AnnotationTool.Ellipse ? new EllipseGeometry(a.R).FillContains(p) : a.R.Contains(p);
    }

    private Annotation? Topmost(Point p, Func<Annotation, bool> filter, bool strict)
    {
        for (int i = _items.Count - 1; i >= 0; i--)
            if (filter(_items[i]) && Hits(_items[i], p, strict)) return _items[i];
        return null;
    }

    // ------------------------------------------------------------------ Mouse

    internal void PointerDown(Point p, ModifierKeys mods, int clicks = 1)
    {
        if (_tool == AnnotationTool.Region || _drag != Drag.None) return;
        if (_editId != 0)
        {
            CommitText();
            return;
        }
        _start = _last = p;
        _made = null;
        if (_tool is AnnotationTool.Crop or AnnotationTool.CutOut)
        {
            _before = null;
            _cropRect = Rect.Empty;
            _drag = Drag.Band;
            DrawOverlay();
            return;
        }
        int handle = HandleAt(p);
        if (handle >= 0)
        {
            Begin(Drag.Handle);
            _handle = handle;
            _liveId = _selected[0];
            return;
        }
        bool stroke = _tool is AnnotationTool.Freehand or AnnotationTool.Eraser || _tool == AnnotationTool.Highlight && !Options.Style(_tool).Box;
        if (clicks >= 2 && Topmost(p, a => a.HasText, false) is { } text && _tool is AnnotationTool.Select or AnnotationTool.Text or AnnotationTool.Balloon)
        {
            BeginText(text);
            return;
        }
        bool add = (mods & (ModifierKeys.Control | ModifierKeys.Shift)) != 0;
        if (_tool == AnnotationTool.Select)
        {
            var hit = Topmost(p, a => _selected.Contains(a.Id), false) ?? Topmost(p, _ => true, false);
            if (hit == null)
            {
                if (!add) Select();
                _drag = Drag.Rubber;
                _rubber = new Rect(p, p);
                return;
            }
            if (add) Select(_selected.Contains(hit.Id) ? _selected.Where(id => id != hit.Id).ToArray() : [.. _selected, hit.Id]);
            else if (!_selected.Contains(hit.Id)) Select(hit.Id);
            BeginMove();
            return;
        }
        // drawing tool: selected objects and those of the same kind can be grabbed directly
        if (!stroke && Topmost(p, a => _selected.Contains(a.Id) || a.Kind == _tool && !a.IsStroke, true) is { } grabbed)
        {
            if (!_selected.Contains(grabbed.Id)) Select(grabbed.Id);
            BeginMove();
            return;
        }
        Create(p);
    }

    private void Begin(Drag drag)
    {
        _drag = drag;
        _before = Snapshot();
        _origin = _before.Items;
    }

    private void BeginMove()
    {
        if (_selected.Count == 0) return;
        Begin(Drag.Move);
        _liveId = _selected.Count == 1 ? _selected[0] : 0;
    }

    private void Create(Point p)
    {
        if (_tool == AnnotationTool.Image)
        {
            if (PickImageFile(Window.GetWindow(this)) is { } picture) InsertPicture(picture, p);
            return;
        }
        var style = Options.Style(_tool);
        var at = new Point(Math.Round(p.X), Math.Round(p.Y));
        Select();
        Begin(Drag.Create);
        if (_tool == AnnotationTool.Clone)  // first drag out the region, then the copy is created
        {
            _drag = Drag.Band;
            return;
        }
        var a = new Annotation { Kind = _tool, Style = style, R = new Rect(at, at), A = at, B = at, C = at };
        switch (_tool)
        {
            case AnnotationTool.Freehand or AnnotationTool.Eraser or AnnotationTool.Highlight when !(_tool == AnnotationTool.Highlight && style.Box):
                a.Points.Add(p);
                break;
            case AnnotationTool.Step:
                double d = Math.Round(style.FontSize * 2);
                a.Number = NextNumber();
                a.R = new Rect(at.X - d / 2, at.Y - d / 2, d, d);
                break;
            case AnnotationTool.Emoji:
                a.R = new Rect(at.X - style.FontSize / 2, at.Y - style.FontSize / 2, style.FontSize, style.FontSize);
                break;
            case AnnotationTool.Cursor:
                int size = (int)Math.Round(style.FontSize);
                a.Picture = EmojiArt.Cursor(size);
                a.R = new Rect(at.X, at.Y, a.Picture?.PixelWidth ?? 16, a.Picture?.PixelHeight ?? 26);
                break;
        }
        if (_tool == AnnotationTool.Eraser)
        {
            var one = ImagePixels.Snap(new Rect(Math.Clamp(Math.Floor(p.X), 0, PixelWidth - 1), Math.Clamp(Math.Floor(p.Y), 0, PixelHeight - 1), 1, 1), PixelWidth, PixelHeight);
            var bgra = Compose(_items.Count, one);
            a.Sample = Color.FromArgb(bgra[3], bgra[2], bgra[1], bgra[0]);
        }
        if (_tool is AnnotationTool.Step or AnnotationTool.Emoji or AnnotationTool.Cursor)
        {
            _items.Add(a);
            _made = a;
            _selected.Add(a.Id);
            _drag = Drag.Move;
            _origin = [a.Clone()];
            SelectionChanged?.Invoke();
        }
        else
        {
            _made = a;
            _items.Add(a);
        }
        _liveId = a.Id;
        Notify();
    }

    internal void PointerMove(Point p, ModifierKeys mods)
    {
        if (_drag == Drag.None) return;
        _last = p;
        bool shift = (mods & ModifierKeys.Shift) != 0;
        var at = new Point(Math.Round(p.X), Math.Round(p.Y));
        var start = new Point(Math.Round(_start.X), Math.Round(_start.Y));
        switch (_drag)
        {
            case Drag.Create when _made is { } a:
                if (a.IsStroke)
                {
                    if ((a.Points[^1] - p).Length < 1.5) return;
                    if (shift) a.Points.RemoveRange(1, a.Points.Count - 1);  // Shift: straight line
                    a.Points.Add(shift ? Snap45(a.Points[0], p) : p);
                }
                else if (a.IsLine) a.B = shift ? Snap45(start, at) : at;
                else
                {
                    a.R = new Rect(start, shift ? Square(start, at) : at);
                    if (a.Kind == AnnotationTool.Balloon) a.C = DefaultTip(a.R);
                    if (a.Kind == AnnotationTool.Step) a.R = StepRect(a.R);
                }
                a.Touch();
                break;
            case Drag.Move:
                var offset = at - start;
                foreach (var item in _items.Where(i => _selected.Contains(i.Id)))
                {
                    var o = _origin.Find(i => i.Id == item.Id);
                    if (o == null) continue;
                    CopyGeometry(o, item);
                    item.Move(offset);
                }
                break;
            case Drag.Handle:
                Resize(at, shift);
                break;
            case Drag.Rubber:
                _rubber = new Rect(_start, p);
                Select(_items.Where(i => _rubber.IntersectsWith(i.Bounds)).Select(i => i.Id).ToArray());
                DrawOverlay();
                return;
            case Drag.Band:
                _cropRect = new Rect(start, shift && _tool != AnnotationTool.CutOut ? Square(start, at) : at);
                DrawOverlay();
                return;
        }
        Notify();
    }

    internal void PointerUp(Point p, ModifierKeys mods)
    {
        if (_drag == Drag.None) return;
        if (p != _last) PointerMove(p, mods);
        var drag = _drag;
        _drag = Drag.None;
        _liveId = 0;
        switch (drag)
        {
            case Drag.Rubber:
                _rubber = Rect.Empty;
                DrawOverlay();
                return;
            case Drag.Band:
                FinishBand();
                return;
            case Drag.Create when _made is { } a:
                Finish(a);
                return;
        }
        if (_before != null) Push(_before);
        _before = null;
        Notify();
        SelectionChanged?.Invoke();  // e.g. new number
    }

    private void FinishBand()
    {
        var r = _cropRect.IsEmpty ? default : ImagePixels.Snap(_cropRect, PixelWidth, PixelHeight);
        if (_tool == AnnotationTool.CutOut)
        {
            var drawn = _cropRect;
            _cropRect = Rect.Empty;
            DrawOverlay();
            if (drawn.IsEmpty || Math.Max(drawn.Width, drawn.Height) < 3) return;
            bool vertical = drawn.Width >= drawn.Height;
            if (vertical && r.Width > 0) CutOut(true, r.X, r.X + r.Width);
            else if (!vertical && r.Height > 0) CutOut(false, r.Y, r.Y + r.Height);
            return;
        }
        if (_tool == AnnotationTool.Clone)
        {
            _cropRect = Rect.Empty;
            if (r.Width >= 3 && r.Height >= 3 && _before != null)
            {
                var source = new Rect(r.X, r.Y, r.Width, r.Height);
                var a = new Annotation { Kind = AnnotationTool.Clone, Style = Options.Style(AnnotationTool.Clone), Source = source, R = source };
                a.Move(new Vector(Math.Min(24, Math.Max(0, PixelWidth - source.Right)), Math.Min(24, Math.Max(0, PixelHeight - source.Bottom))));
                _items.Add(a);
                Push(_before);
                Select(a.Id);
            }
            _before = null;
            Notify();
            return;
        }
        if (r.Width < 3 || r.Height < 3) _cropRect = Rect.Empty;
        DrawOverlay();
        Changed?.Invoke();  // the bar enables "Crop"
    }

    private void Finish(Annotation a)
    {
        bool tiny = a.IsLine ? (a.B - a.A).Length < 4 : !a.IsStroke && (a.R.Width < 4 || a.R.Height < 4);
        var at = new Point(Math.Round(_start.X), Math.Round(_start.Y));
        if (a.Kind == AnnotationTool.Text)
        {
            a.FixedWidth = a.R.Width >= 40;
            a.R = new Rect(tiny ? at.X : a.R.X, tiny ? at.Y - a.Style.FontSize * 0.7 : a.R.Y, a.FixedWidth ? a.R.Width : 0, 0);
            Measure(a);
            a.Touch();
            var before = _before!;
            _before = null;
            BeginText(a, before);
            return;
        }
        if (a.Kind == AnnotationTool.Balloon)
        {
            if (tiny || a.R.Width < 60 || a.R.Height < 30)
            {
                a.R = new Rect(at.X, at.Y, Math.Max(220, a.R.Width), Math.Max(80, a.R.Height));
                a.C = DefaultTip(a.R);
            }
            a.Touch();
            var before = _before!;
            _before = null;
            BeginText(a, before);
            return;
        }
        if (tiny) _items.Remove(a);
        else if (_before != null) Push(_before);
        _before = null;
        if (!tiny && !a.IsStroke) Select(a.Id);
        Notify();
    }

    private Point DefaultTip(Rect r) =>
        new(Math.Round(r.X + r.Width * 0.2), Math.Round(r.Bottom + 40 > PixelHeight && r.Top >= 40 ? r.Top - 40 : r.Bottom + 40));

    private static Rect StepRect(Rect r)
    {
        double d = Math.Max(16, Math.Max(r.Width, r.Height));
        return new Rect(r.X, r.Y, d, d);
    }

    private static Point Square(Point from, Point to)
    {
        double d = Math.Max(Math.Abs(to.X - from.X), Math.Abs(to.Y - from.Y));
        return new Point(from.X + (to.X < from.X ? -d : d), from.Y + (to.Y < from.Y ? -d : d));
    }

    private static Point Snap45(Point from, Point to)
    {
        var v = to - from;
        double angle = Math.Round(Math.Atan2(v.Y, v.X) / (Math.PI / 4)) * (Math.PI / 4), cos = Math.Cos(angle), sin = Math.Sin(angle);
        double length = v.X * cos + v.Y * sin;
        return new Point(from.X + Math.Round(length * cos), from.Y + Math.Round(length * sin));
    }

    private static void CopyGeometry(Annotation from, Annotation to)
    {
        to.R = from.R;
        to.A = from.A;
        to.B = from.B;
        to.C = from.C;
        to.Bent = from.Bent;
        to.Points = [.. from.Points];
        to.Touch();
    }

    private void Resize(Point p, bool shift)
    {
        var a = _items.Find(i => i.Id == _liveId);
        var o = _origin.Find(i => i.Id == _liveId);
        if (a == null || o == null) return;
        CopyGeometry(o, a);
        a.Style = o.Style;
        a.FixedWidth = o.FixedWidth;
        switch (_handle)
        {
            case LineStart:
                a.A = shift ? Snap45(o.B, p) : p;
                if (a.Bent) a.C = o.C + (a.A - o.A) / 2;
                break;
            case LineEnd:
                a.B = shift ? Snap45(o.A, p) : p;
                if (a.Bent) a.C = o.C + (a.B - o.B) / 2;
                break;
            case LineBend:
                var middle = o.A + (o.B - o.A) / 2;
                a.Bent = (p - middle).Length > 6 / ViewScale;
                a.C = p;
                break;
            case Tail:
                a.C = p;
                break;
            default:
                double left = o.R.Left, top = o.R.Top, right = o.R.Right, bottom = o.R.Bottom;
                if (_handle is 0 or 6 or 7) left = p.X;
                if (_handle is 2 or 3 or 4) right = p.X;
                if (_handle is 0 or 1 or 2) top = p.Y;
                if (_handle is 4 or 5 or 6) bottom = p.Y;
                bool corner = _handle is 0 or 2 or 4 or 6;
                // Shift: for images the aspect ratio, otherwise square; number and emoji always stay square
                bool keep = corner && (a.Kind is AnnotationTool.Step or AnnotationTool.Emoji || shift);
                if (keep && o.R.Width > 0 && o.R.Height > 0)
                {
                    double ratio = a.Kind is AnnotationTool.Image or AnnotationTool.Cursor or AnnotationTool.Clone ? o.R.Width / o.R.Height : 1;
                    double w = Math.Max(Math.Abs(right - left), Math.Abs(bottom - top) * ratio), h = w / ratio;
                    if (_handle is 0 or 6) left = right - Math.CopySign(w, right - left);
                    else right = left + Math.CopySign(w, right - left);
                    if (_handle is 0 or 2) top = bottom - Math.CopySign(h, bottom - top);
                    else bottom = top + Math.CopySign(h, bottom - top);
                }
                a.R = new Rect(new Point(left, top), new Point(right, bottom));
                if (a.Kind == AnnotationTool.Text)
                {
                    a.FixedWidth = true;
                    a.R.Width = Math.Max(a.R.Width, a.Style.FontSize * 1.5);
                    Measure(a);
                }
                break;
        }
        a.Touch();
    }

    private void CancelDrag()
    {
        if (_drag == Drag.None) return;
        var drag = _drag;
        _drag = Drag.None;
        _liveId = 0;
        _rubber = Rect.Empty;
        if (drag == Drag.Band) _cropRect = Rect.Empty;
        else if (_before != null)
        {
            Restore(_before);
            Refresh();
        }
        _before = null;
        if (IsMouseCaptured) ReleaseMouseCapture();
        DrawOverlay();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (e.Handled || _tool == AnnotationTool.Region) return;
        e.Handled = true;
        PointerDown(e.GetPosition(this), Keyboard.Modifiers, e.ClickCount);
        if (_drag != Drag.None) CaptureMouse();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_drag != Drag.None)
        {
            if (e.LeftButton == MouseButtonState.Pressed) PointerMove(e.GetPosition(this), Keyboard.Modifiers);
            else PointerUp(_last, Keyboard.Modifiers);
            return;
        }
        if (_tool == AnnotationTool.Region || _editId != 0) return;
        var p = e.GetPosition(this);
        Cursor = HandleAt(p) switch
        {
            0 or 4 => Cursors.SizeNWSE,
            2 or 6 => Cursors.SizeNESW,
            1 or 5 => Cursors.SizeNS,
            3 or 7 => Cursors.SizeWE,
            >= 8 => Cursors.SizeAll,
            _ when _tool is AnnotationTool.Crop or AnnotationTool.CutOut => Cursors.Cross,
            _ when Topmost(p, a => _tool == AnnotationTool.Select || _selected.Contains(a.Id), _tool != AnnotationTool.Select) != null => Cursors.SizeAll,
            _ => _tool == AnnotationTool.Select ? Cursors.Arrow : _tool == AnnotationTool.Text ? Cursors.IBeam : Cursors.Cross,
        };
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_drag == Drag.None) return;
        e.Handled = true;
        PointerUp(e.GetPosition(this), Keyboard.Modifiers);
        ReleaseMouseCapture();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_drag != Drag.None && !IsMouseCaptured) PointerUp(_last, ModifierKeys.None);
    }

    /// <summary>Discard the dragged crop box.</summary>
    internal void ClearCrop()
    {
        CancelDrag();
        if (_cropRect.IsEmpty) return;
        _cropRect = Rect.Empty;
        DrawOverlay();
        Changed?.Invoke();
    }

    // ------------------------------------------------------------------ Handles and boxes

    private void DrawOverlay()
    {
        using var dc = _overlay.RenderOpen();
        if (_tool == AnnotationTool.Region) return;
        double f = 1 / ViewScale;
        var accent = ((SolidColorBrush)Application.Current.FindResource("AccentBrush")).Color;
        var line = new Pen(Brush(accent), 1.5 * f);
        var dash = new Pen(Brushes.White, 1.5 * f) { DashStyle = new DashStyle([4, 4], 0) };
        var under = new Pen(Brush(Color.FromArgb(150, 0, 0, 0)), 1.5 * f);

        void Frame(Rect r)
        {
            dc.DrawRectangle(null, under, r);
            dc.DrawRectangle(null, dash, r);
        }

        if (!_cropRect.IsEmpty)
        {
            var r = _cropRect;
            if (_tool == AnnotationTool.CutOut)
            {
                r = r.Width >= r.Height ? new Rect(r.X, 0, r.Width, PixelHeight) : new Rect(0, r.Y, PixelWidth, r.Height);
                dc.DrawRectangle(Brush(Color.FromArgb(120, 0xE5, 0x48, 0x4D)), null, r);
                Frame(r);
            }
            else if (_tool == AnnotationTool.Clone) Frame(r);
            else
            {
                var all = new RectangleGeometry(new Rect(0, 0, PixelWidth, PixelHeight));
                dc.DrawGeometry(Brush(Color.FromArgb(140, 0, 0, 0)), null, Geometry.Combine(all, new RectangleGeometry(r), GeometryCombineMode.Exclude, null));
                dc.DrawRectangle(null, line, r);
            }
        }
        if (!_rubber.IsEmpty) Frame(_rubber);

        var chosen = Selected.ToList();
        foreach (var a in chosen)
        {
            if (chosen.Count > 1 || a.IsStroke || a.Kind is AnnotationTool.Text or AnnotationTool.Balloon or AnnotationTool.Step or AnnotationTool.Emoji
                    or AnnotationTool.Image or AnnotationTool.Cursor or AnnotationTool.Ellipse or AnnotationTool.Blur or AnnotationTool.Pixelate or AnnotationTool.Spotlight or AnnotationTool.Magnify)
                Frame(a.IsStroke || a.IsLine ? a.Bounds : a.R);
        }
        if (chosen.Count != 1 || _editId != 0) return;
        foreach (var (at, kind) in Handles(chosen[0]))
        {
            if (kind >= LineBend) dc.DrawEllipse(Brush(accent), new Pen(Brushes.White, 1.5 * f), at, 5.5 * f, 5.5 * f);
            else dc.DrawRoundedRectangle(Brushes.White, line, new Rect(at.X - 4.5 * f, at.Y - 4.5 * f, 9 * f, 9 * f), 2 * f, 2 * f);
        }
    }

    // ------------------------------------------------------------------ Text in the image

    private bool EditDirty => _editBefore != null && Differs(_editBefore);

    private static readonly Lazy<ControlTemplate> BareTextBox = new(() => (ControlTemplate)XamlReader.Parse(
        "<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='TextBox'>" +
        "<ScrollViewer x:Name='PART_ContentHost' Focusable='False' HorizontalScrollBarVisibility='Hidden' VerticalScrollBarVisibility='Hidden'/></ControlTemplate>"));

    internal void BeginText(Annotation a) => BeginText(a, null);

    private void BeginText(Annotation a, State? before)
    {
        CommitText();
        _editBefore = before ?? Snapshot();
        _editId = a.Id;
        _editor = new TextBox
        {
            Template = BareTextBox.Value,
            Style = null,
            Text = a.Text,
            AcceptsReturn = true,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            MinHeight = 0,
            MinWidth = 0,
            MaxLength = 5000,
            ContextMenu = null,
        };
        StyleEditor(a);
        _editor.TextChanged += (_, _) =>
        {
            if (_items.Find(i => i.Id == _editId) is not { } item || _editor == null) return;
            item.Text = _editor.Text.Replace("\r\n", "\n");
            item.Touch();
            Measure(item);
            PlaceEditor(item);
            Notify();
        };
        KeyFocus.SetHome(_editor, _editor);  // typing goes on while color or font are chosen
        _editor.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape && !(e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control)) return;
            CommitText();
            e.Handled = true;
        };
        _canvas.Children.Add(_editor);
        _selected.Clear();
        _selected.Add(a.Id);
        Notify();
        var box = _editor;
        box.Loaded += (_, _) => Keyboard.Focus(box);
        Keyboard.Focus(box);
        box.CaretIndex = box.Text.Length;
        SelectionChanged?.Invoke();
    }

    private void StyleEditor(Annotation a)
    {
        if (_editor == null) return;
        var s = a.Style;
        _editor.FontFamily = Family(s.Font);
        _editor.FontSize = s.FontSize;
        _editor.FontWeight = s.Bold ? FontWeights.Bold : FontWeights.Normal;
        _editor.FontStyle = s.Italic ? FontStyles.Italic : FontStyles.Normal;
        // The object paints the text itself (with outline), so the result is visible while typing
        _editor.Foreground = Brushes.Transparent;
        _editor.CaretBrush = Brush(a.Kind == AnnotationTool.Text && s.Fill.A == 0 && s.Size > 0 && s.Color.A > 0 ? s.Color : s.TextColor);
        _editor.SelectionOpacity = 0.35;
        PlaceEditor(a);
    }

    private void PlaceEditor(Annotation a)
    {
        if (_editor == null) return;
        double pad = TextPad(a);
        bool balloon = a.Kind == AnnotationTool.Balloon, wrap = balloon || a.FixedWidth;
        _editor.TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap;
        _editor.TextAlignment = balloon ? TextAlignment.Center : TextAlignment.Left;
        // TextBox content is indented by 2 points by itself
        _editor.Width = (wrap ? Math.Max(1, a.R.Width - 2 * pad) : Math.Max(a.R.Width, a.Style.FontSize * 4)) + 4;
        double top = a.R.Y + pad;
        if (balloon)
        {
            var text = Format(a, a.Text, a.R.Width - 2 * pad);
            top = a.R.Y + Math.Max(pad, (a.R.Height - text.Height) / 2);
        }
        Canvas.SetLeft(_editor, a.R.X + pad - 2);
        Canvas.SetTop(_editor, top);
    }

    /// <summary>Finish the open text input. Empty text objects disappear again.</summary>
    public void CommitText()
    {
        if (_editId == 0) return;
        long id = _editId;
        var before = _editBefore!;
        bool focused = _editor?.IsKeyboardFocusWithin == true;
        _editId = 0;
        _editBefore = null;
        if (_editor != null) _canvas.Children.Remove(_editor);
        _editor = null;
        if (_items.Find(i => i.Id == id) is { Kind: AnnotationTool.Text } a && string.IsNullOrWhiteSpace(a.Text))
        {
            _items.Remove(a);
            _selected.Remove(id);
        }
        Push(before);
        if (focused) Keyboard.Focus(this);
        Notify();
        SelectionChanged?.Invoke();
    }

    // ------------------------------------------------------------------ Image from file

    /// <summary>Load an image file; null if it is missing or broken.</summary>
    internal static BitmapSource? LoadImageFile(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames[0];
            frame.Freeze();
            return ImagePixels.Normalize(frame);
        }
        catch (Exception e)
        {
            DebugLog.Write("EDITOR", "Image file not readable: " + e.Message);
            return null;
        }
    }

    internal static Func<Window?, BitmapSource?> PickImageFile = owner =>
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = L.T("Bilder") + "|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff;*.webp;*.ico" };
        if (dialog.ShowDialog(owner) != true) return null;
        var image = LoadImageFile(dialog.FileName);
        if (image == null) AppDialog.Notify(owner, L.T("Bild nicht lesbar"), L.T("Die Datei ist kein lesbares Bild."));
        return image;
    };
}
