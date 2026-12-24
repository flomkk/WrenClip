// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace WrenClip.Settings;

/// <summary>
/// Drawing surface: an image and on it objects that stay movable until they are baked in with Render().
/// 1 unit = 1 image pixel, the caller scales via LayoutTransform. Every object has its own visual, so while dragging
/// only what changes is repainted. Blur and pixelate recompute everything below them on the image pixels and
/// cover it opaquely; magnifier and clone also see redactions that lie ABOVE them (otherwise they would show the original).
/// </summary>
internal sealed partial class AnnotationSurface : Grid
{
    private sealed class Layer : FrameworkElement
    {
        public readonly VisualCollection Items;
        public Layer() => Items = new VisualCollection(this);
        protected override int VisualChildrenCount => Items.Count;
        protected override Visual GetVisualChild(int index) => Items[index];
    }

    private sealed record State(BitmapSource Image, long Stamp, List<Annotation> Items);

    private static long _stamps;

    private readonly Layer _layer = new();
    private readonly Canvas _canvas = new() { ClipToBounds = false };
    private readonly DrawingVisual _base = new(), _spot = new(), _overlay = new();
    private readonly Dictionary<long, (DrawingVisual Visual, string Key)> _visuals = [];
    private readonly List<Annotation> _items = [];
    private readonly List<long> _selected = [];
    private readonly List<State> _undo = [], _redo = [];
    private BitmapSource _image;
    private long _stamp = ++_stamps;
    private string _spotKey = "";
    private AnnotationTool _tool = AnnotationTool.Rectangle;
    private string _mergeKey = "";
    private DateTime _mergeAt;

    public AnnotationOptions Options { get; }

    public event Action? Changed;
    public event Action? ToolChanged;
    /// <summary>Selection changed: the bar then shows the object's options.</summary>
    public event Action? SelectionChanged;
    /// <summary>Undo/Redo has replaced objects: the bar reads the values again.</summary>
    internal event Action? Restored;

    public AnnotationSurface(BitmapSource image)
    {
        _image = ImagePixels.Normalize(image);
        Options = AnnotationOptions.Load();
        Background = Brushes.Transparent;
        HorizontalAlignment = HorizontalAlignment.Left;
        VerticalAlignment = VerticalAlignment.Top;
        Focusable = true;  // takes back the keyboard focus when a list or the text field is done
        FocusVisualStyle = null;
        UseLayoutRounding = false;
        FlowDirection = FlowDirection.LeftToRight;
        Children.Add(_layer);
        Children.Add(_canvas);
        SizeToImage();
        Refresh();
        Cursor = Cursors.Cross;
    }

    public BitmapSource Image => _image;
    public int PixelWidth => _image.PixelWidth;
    public int PixelHeight => _image.PixelHeight;
    internal IReadOnlyList<Annotation> Items => _items;
    internal IReadOnlyList<Annotation> Selected => _items.Where(a => _selected.Contains(a.Id)).ToList();

    public bool HasAnnotations => _items.Count > 0;
    public bool CanUndo => _undo.Count > 0 || _editBefore != null && EditDirty;
    public bool CanRedo => _redo.Count > 0;

    public AnnotationTool Tool
    {
        get => _tool;
        set
        {
            if (_tool == value) return;
            CancelDrag();
            CommitText();
            _tool = value;
            if (value != AnnotationTool.Select && _selected.Count > 0) Select();
            IsHitTestVisible = value != AnnotationTool.Region;
            Cursor = value switch
            {
                AnnotationTool.Select => Cursors.Arrow,
                AnnotationTool.Text => Cursors.IBeam,
                _ => Cursors.Cross,
            };
            if (value is not (AnnotationTool.Region or AnnotationTool.Crop or AnnotationTool.CutOut))
            {
                Options.Tool = value;
                Options.Save();
            }
            _cropRect = Rect.Empty;
            DrawOverlay();
            ToolChanged?.Invoke();
        }
    }

    private void SizeToImage()
    {
        Width = _layer.Width = _canvas.Width = _image.PixelWidth;
        Height = _layer.Height = _canvas.Height = _image.PixelHeight;
        using var dc = _base.RenderOpen();
        dc.DrawImage(_image, new Rect(0, 0, _image.PixelWidth, _image.PixelHeight));
    }

    private Int32Rect Whole => new(0, 0, _image.PixelWidth, _image.PixelHeight);

    // ------------------------------------------------------------------ Rendering

    /// <summary>Sync the visuals with the model; only what changed is painted.</summary>
    private void Refresh()
    {
        // The dimming lies directly on the image, below all objects
        var wanted = new List<Visual> { _base, _spot };
        var alive = new HashSet<long>();
        for (int i = 0; i < _items.Count; i++)
        {
            var a = _items[i];
            alive.Add(a.Id);
            if (!_visuals.TryGetValue(a.Id, out var v)) v = (new DrawingVisual(), "");
            if (a.IsEffect) UpdateEffect(i, a.Id == _liveId);
            string key = $"{a.Rev}|{a.Cache?.Key}|{a.Cache?.At}|{a.Id == _editId}";
            if (v.Key != key)
            {
                using (var dc = v.Visual.RenderOpen()) Paint(dc, i);
                v.Key = key;
            }
            _visuals[a.Id] = v;
            wanted.Add(v.Visual);
        }
        wanted.Add(_overlay);
        foreach (long id in _visuals.Keys.Where(k => !alive.Contains(k)).ToList()) _visuals.Remove(id);

        string spot = SpotKey();
        if (spot != _spotKey)
        {
            _spotKey = spot;
            using var dc = _spot.RenderOpen();
            PaintSpotlight(dc);
        }

        if (wanted.Count != _layer.Items.Count || wanted.Where((w, i) => !ReferenceEquals(w, _layer.Items[i])).Any())
        {
            _layer.Items.Clear();
            foreach (var w in wanted) _layer.Items.Add(w);
        }
        DrawOverlay();
    }

    private void Notify()
    {
        Refresh();
        Changed?.Invoke();
    }

    // ------------------------------------------------------------------ Effects

    /// <summary>Image area that the effect reads.</summary>
    private Int32Rect SourceArea(Annotation a) => ImagePixels.Snap(a.Kind switch
    {
        AnnotationTool.Magnify => MagnifySource(a),
        AnnotationTool.Clone => a.Source,
        AnnotationTool.Highlight => a.Bounds,
        _ => a.R,
    }, _image.PixelWidth, _image.PixelHeight);

    private static Rect MagnifySource(Annotation a)
    {
        double w = a.R.Width / a.Style.Strength, h = a.R.Height / a.Style.Strength;
        return new Rect(a.R.X + (a.R.Width - w) / 2, a.R.Y + (a.R.Height - h) / 2, w, h);
    }

    private static bool Displaces(Annotation a) => a.Kind is AnnotationTool.Magnify or AnnotationTool.Clone;

    private string EffectKey(int index, Int32Rect area)
    {
        var a = _items[index];
        var key = new StringBuilder().Append(_stamp).Append('|').Append(a.Kind).Append('|').Append(a.Style.Strength);
        if (a.Kind == AnnotationTool.Highlight) key.Append(a.Style.Color);
        var r = new Rect(area.X, area.Y, area.Width, area.Height);
        for (int i = 0; i < _items.Count; i++)
        {
            var o = _items[i];
            if (i == index || o.Kind == AnnotationTool.Spotlight || !o.Bounds.IntersectsWith(r)) continue;
            if (i < index || Displaces(a) && o.IsRedaction) key.Append(';').Append(i < index ? '<' : '>').Append(o.Rev).Append(o.Cache?.Key.GetHashCode());
        }
        return key.Append('#').Append(SpotKey()).ToString();
    }

    /// <summary>
    /// Update the effect image. While the object itself is being dragged (live), the whole image is computed once and while
    /// moving only the region is shown; afterwards only the needed part stays in memory.
    /// </summary>
    private void UpdateEffect(int index, bool live)
    {
        var a = _items[index];
        var area = SourceArea(a);
        if (area.Width == 0)
        {
            a.Cache = null;
            return;
        }
        if (a.Cache is { } c && ImagePixels.Contains(c.At, area) && c.Key == EffectKey(index, c.At))
        {
            bool tooBig = !live && (long)c.At.Width * c.At.Height > 2L * area.Width * area.Height + 65536;
            if (!tooBig) return;
            var cut = new Int32Rect(area.X - c.At.X, area.Y - c.At.Y, area.Width, area.Height);
            a.Cache = new EffectCache(EffectKey(index, area), ImagePixels.Make(ImagePixels.Read(c.Image, cut), area.Width, area.Height), area);
            return;
        }
        try
        {
            var target = live ? Whole : area;
            var image = ComputeEffect(index, target);
            a.Cache = new EffectCache(EffectKey(index, target), image, target);
        }
        catch (Exception e)  // e.g. too little memory: redaction then becomes an opaque area
        {
            DebugLog.Write("EDITOR", $"Effect {a.Kind} failed: {e.Message}");
            a.Cache = null;
        }
    }

    private BitmapSource ComputeEffect(int index, Int32Rect area)
    {
        var a = _items[index];
        int strength = (int)Math.Round(a.Style.Strength);
        if (a.Kind == AnnotationTool.Blur)
        {
            var wide = ImagePixels.Intersect(new Int32Rect(area.X - strength * 3, area.Y - strength * 3, area.Width + strength * 6, area.Height + strength * 6), Whole);
            var data = Compose(index, wide);
            ImagePixels.Blur(data, wide.Width, wide.Height, strength);
            var cut = ImagePixels.Cut(data, wide.Width, new Int32Rect(area.X - wide.X, area.Y - wide.Y, area.Width, area.Height));
            ImagePixels.Opaque(cut);
            return ImagePixels.Make(cut, area.Width, area.Height);
        }
        if (a.Kind == AnnotationTool.Pixelate)
        {
            // extend to whole blocks so that the result does not depend on the region
            int x = area.X / strength * strength, y = area.Y / strength * strength;
            var wide = ImagePixels.Intersect(new Int32Rect(x, y, (area.X + area.Width - x + strength - 1) / strength * strength,
                (area.Y + area.Height - y + strength - 1) / strength * strength), Whole);
            var data = Compose(index, wide);
            ImagePixels.Pixelate(data, wide.Width, wide.Height, strength, wide.X, wide.Y);
            var cut = ImagePixels.Cut(data, wide.Width, new Int32Rect(area.X - wide.X, area.Y - wide.Y, area.Width, area.Height));
            ImagePixels.Opaque(cut);
            return ImagePixels.Make(cut, area.Width, area.Height);
        }
        var pixels = Compose(index, area);
        if (a.Kind == AnnotationTool.Highlight) ImagePixels.Multiply(pixels, a.Style.Color);
        else ApplyRedactionsAbove(index, pixels, area);
        return ImagePixels.Make(pixels, area.Width, area.Height);
    }

    /// <summary>Magnifier and clone: redactions above them also apply to what they show.</summary>
    private void ApplyRedactionsAbove(int index, byte[] data, Int32Rect area)
    {
        for (int i = index + 1; i < _items.Count; i++)
        {
            var o = _items[i];
            if (!o.IsRedaction) continue;
            var hit = ImagePixels.Intersect(ImagePixels.Snap(o.R, _image.PixelWidth, _image.PixelHeight), area);
            if (hit.Width == 0) continue;
            var local = new Int32Rect(hit.X - area.X, hit.Y - area.Y, hit.Width, hit.Height);
            var part = ImagePixels.Cut(data, area.Width, local);
            int strength = (int)Math.Round(o.Style.Strength);
            if (o.Kind == AnnotationTool.Pixelate) ImagePixels.Pixelate(part, hit.Width, hit.Height, strength, hit.X, hit.Y);
            else ImagePixels.Blur(part, hit.Width, hit.Height, strength);
            ImagePixels.Paste(data, area.Width, part, local);
        }
    }

    /// <summary>Image with the first count objects within the region area, as Bgra32 bytes.</summary>
    private byte[] Compose(int count, Int32Rect area)
    {
        var rect = new Rect(area.X, area.Y, area.Width, area.Height);
        var hits = new List<int>();
        for (int i = 0; i < count; i++)
            if (_items[i].Kind != AnnotationTool.Spotlight && _items[i].Bounds.IntersectsWith(rect)) hits.Add(i);
        var data = ImagePixels.Read(_image, area);
        bool spot = _items.Any(a => a.Kind == AnnotationTool.Spotlight);
        if (hits.Count == 0 && !spot) return data;

        foreach (int i in hits)
            if (_items[i].IsEffect) UpdateEffect(i, _items[i].Id == _liveId);
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.PushTransform(new TranslateTransform(-area.X, -area.Y));
            PaintSpotlight(dc);
            foreach (int i in hits) Paint(dc, i);
            dc.Pop();
        }
        // Only the objects are rendered and put onto the image ourselves: untouched pixels thus stay bit-exact
        var target = new RenderTargetBitmap(area.Width, area.Height, 96, 96, PixelFormats.Pbgra32);
        target.Render(visual);
        var over = new byte[data.Length];
        target.CopyPixels(over, area.Width * 4, 0);
        ImagePixels.Over(data, over);
        return data;
    }

    /// <summary>Region including drawings, without selection box and handles. 96 dpi, Bgra32, frozen.</summary>
    public BitmapSource Render(Int32Rect area)
    {
        CommitText();
        area = ImagePixels.Intersect(area, Whole);
        if (area.Width == 0) return ImagePixels.Make(new byte[4], 1, 1);
        for (int i = 0; i < _items.Count; i++)
            if (_items[i].IsEffect) UpdateEffect(i, false);
        return ImagePixels.Make(Compose(_items.Count, area), area.Width, area.Height);
    }

    // ------------------------------------------------------------------ Undo

    private State Snapshot() => new(_image, _stamp, _items.Select(a => a.Clone()).ToList());

    private bool Differs(State s) =>
        s.Stamp != _stamp || s.Items.Count != _items.Count || s.Items.Where((a, i) => a.Id != _items[i].Id || a.Rev != _items[i].Rev).Any();

    private void Push(State before, string mergeKey = "")
    {
        if (!Differs(before)) return;
        _redo.Clear();
        // one drag of a slider should stay one step
        bool merge = mergeKey.Length > 0 && mergeKey == _mergeKey && DateTime.UtcNow - _mergeAt < TimeSpan.FromSeconds(1.5) && _undo.Count > 0;
        _mergeKey = mergeKey;
        _mergeAt = DateTime.UtcNow;
        if (merge) return;
        _undo.Add(before);
        // every image state costs megabytes: keep at most 8 different ones
        while (_undo.Count > 300 || _undo.Select(s => s.Stamp).Distinct().Count() > 8) _undo.RemoveAt(0);
    }

    private void Restore(State s)
    {
        bool resized = s.Stamp != _stamp;
        _image = s.Image;
        _stamp = s.Stamp;
        _items.Clear();
        _items.AddRange(s.Items.Select(a => a.Clone()));
        _selected.RemoveAll(id => _items.All(a => a.Id != id));
        if (resized) SizeToImage();
        _cropRect = Rect.Empty;
        _mergeKey = "";
    }

    private void Reloaded()
    {
        Notify();
        Restored?.Invoke();
        SelectionChanged?.Invoke();
    }

    public void Undo()
    {
        CancelDrag();
        CommitText();
        if (_undo.Count == 0) return;
        _redo.Add(Snapshot());
        Restore(_undo[^1]);
        _undo.RemoveAt(_undo.Count - 1);
        Reloaded();
    }

    public void Redo()
    {
        CancelDrag();
        CommitText();
        if (_redo.Count == 0) return;
        _undo.Add(Snapshot());
        Restore(_redo[^1]);
        _redo.RemoveAt(_redo.Count - 1);
        Reloaded();
    }

    // ------------------------------------------------------------------ Selection and changes

    internal void Select(params long[] ids)
    {
        if (_selected.SequenceEqual(ids)) return;
        _selected.Clear();
        _selected.AddRange(ids);
        DrawOverlay();
        SelectionChanged?.Invoke();
    }

    public void SelectAll()
    {
        CommitText();
        Tool = AnnotationTool.Select;
        Select(_items.Select(a => a.Id).ToArray());
    }

    private void Change(Action action, string mergeKey = "")
    {
        CommitText();
        var before = Snapshot();
        action();
        Push(before, mergeKey);
        Notify();
    }

    public void DeleteSelected()
    {
        if (_selected.Count == 0) return;
        Change(() => _items.RemoveAll(a => _selected.Contains(a.Id)));
        Select();
    }

    public void Duplicate()
    {
        if (_selected.Count == 0) return;
        var copies = new List<Annotation>();
        Change(() =>
        {
            foreach (var a in Selected)
            {
                var c = a.Clone(true);
                c.Move(new Vector(16, 16));
                if (c.Kind == AnnotationTool.Step) c.Number = NextNumber() + copies.Count(x => x.Kind == AnnotationTool.Step);
                copies.Add(c);
            }
            _items.AddRange(copies);
        });
        Select(copies.Select(c => c.Id).ToArray());
    }

    /// <summary>Order: 1 one forward, -1 one back, int.MaxValue to the very front, int.MinValue to the very back.</summary>
    public void Reorder(int direction)
    {
        if (_selected.Count == 0) return;
        Change(() =>
        {
            var chosen = Selected.ToList();
            if (direction is int.MaxValue or int.MinValue)
            {
                _items.RemoveAll(chosen.Contains);
                _items.InsertRange(direction > 0 ? _items.Count : 0, chosen);
                return;
            }
            if (direction > 0) chosen.Reverse();
            foreach (var a in chosen)
            {
                int i = _items.IndexOf(a), j = Math.Clamp(i + direction, 0, _items.Count - 1);
                if (chosen.Contains(_items[j])) continue;
                _items.RemoveAt(i);
                _items.Insert(j, a);
            }
        });
    }

    public void Nudge(double dx, double dy)
    {
        if (_selected.Count == 0) return;
        Change(() =>
        {
            foreach (var a in Selected) a.Move(new Vector(dx, dy));
        }, "nudge" + string.Join(',', _selected));
    }

    /// <summary>Tool whose options the bar shows: the selected object, otherwise the tool.</summary>
    public AnnotationTool OptionsTool => _selected.Count > 0 && Selected.FirstOrDefault() is { } a ? a.Kind : _tool;

    public AnnotationStyle CurrentStyle => _selected.Count > 0 && Selected.FirstOrDefault() is { } a ? a.Style : Options.Style(_tool);

    /// <summary>Change an option: for the selection and as the tool's default.</summary>
    public void ApplyStyle(string name, Func<AnnotationStyle, AnnotationStyle> change)
    {
        var tool = OptionsTool;
        Options.Styles[tool] = change(Options.Style(tool)).Sane(tool);
        Options.Save();
        if (_editId != 0)
        {
            var edited = _items.Find(a => a.Id == _editId);
            if (edited != null)
            {
                edited.Style = change(edited.Style).Sane(edited.Kind);
                edited.Touch();
                Measure(edited);
                StyleEditor(edited);
                Notify();
            }
        }
        else if (_selected.Count > 0)
        {
            Change(() =>
            {
                foreach (var a in Selected)
                {
                    a.Style = change(a.Style).Sane(a.Kind);
                    if (a.HasText) Measure(a);
                    a.Touch();
                }
            }, name + string.Join(',', _selected));
        }
        else Changed?.Invoke();
    }

    /// <summary>Start value of the step numbers, or the number of the selected one.</summary>
    public int StepStart { get; set; } = 1;

    public int NextNumber()
    {
        var steps = _items.Where(a => a.Kind == AnnotationTool.Step).Select(a => a.Number).ToList();
        return steps.Count == 0 ? StepStart : steps.Max() + 1;
    }

    public void SetNumber(int number)
    {
        number = Math.Clamp(number, 0, 9999);
        if (Selected.FirstOrDefault(a => a.Kind == AnnotationTool.Step) is { } step)
            Change(() => { step.Number = number; step.Touch(); }, "number" + step.Id);
        else
        {
            StepStart = number;
            Changed?.Invoke();
        }
    }

    /// <summary>Step numbers: the size also sets the circle of the selected numbers.</summary>
    public void SetStepSize(double size) => Resized("fontsize", x => x with { FontSize = size }, AnnotationTool.Step, Math.Round(size * 2));

    public void SetEmojiSize(double size) => Resized("fontsize", x => x with { FontSize = size }, AnnotationTool.Emoji, size);

    public void SetCursorSize(double size)
    {
        ApplyStyle("fontsize", x => x with { FontSize = size });
        var chosen = Selected.Where(a => a.Kind == AnnotationTool.Cursor).ToList();
        if (chosen.Count == 0 || EmojiArt.Cursor((int)Math.Round(size)) is not { } picture) return;
        foreach (var a in chosen)
        {
            a.Picture = picture;
            a.R = new Rect(a.R.X, a.R.Y, picture.PixelWidth, picture.PixelHeight);
            a.Touch();
        }
        Notify();
    }

    private void Resized(string name, Func<AnnotationStyle, AnnotationStyle> change, AnnotationTool kind, double side)
    {
        ApplyStyle(name, change);
        var chosen = Selected.Where(a => a.Kind == kind && Math.Abs(a.R.Width - side) > 0.5).ToList();
        if (chosen.Count == 0) return;
        foreach (var a in chosen)  // belongs to the same undo step as the option
        {
            a.R = new Rect(a.R.X + (a.R.Width - side) / 2, a.R.Y + (a.R.Height - side) / 2, side, side);
            a.Touch();
        }
        Notify();
    }

    /// <summary>Keep typing after picking a color or using the font list.</summary>
    internal void FocusEditor() => Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () =>
    {
        // otherwise the focus would stay in the list, and Ctrl+Z, Del or the arrow keys would do nothing
        if (_editor != null) Keyboard.Focus(_editor);
        else Keyboard.Focus(this);  // the window itself would give the focus back to the list
    });

    /// <summary>Insert an image as an object (centered at at or in the middle of the image), scaled down if needed.</summary>
    public void InsertPicture(BitmapSource picture, Point? at = null)
    {
        try
        {
            picture = ImagePixels.Normalize(picture);
        }
        catch (Exception e)
        {
            DebugLog.Write("EDITOR", "Picture not usable: " + e.Message);
            return;
        }
        double f = Math.Min(1, Math.Min(PixelWidth * 0.8 / picture.PixelWidth, PixelHeight * 0.8 / picture.PixelHeight));
        var size = new Size(picture.PixelWidth * f, picture.PixelHeight * f);
        var center = at ?? ViewCenter();
        var a = new Annotation { Kind = AnnotationTool.Image, Style = Options.Style(AnnotationTool.Image), Picture = picture };
        a.R = new Rect(Math.Round(center.X - size.Width / 2), Math.Round(center.Y - size.Height / 2), size.Width, size.Height);
        Change(() => _items.Add(a));
        Tool = AnnotationTool.Select;
        Select(a.Id);
    }

    /// <summary>Insert text as a text object.</summary>
    public void InsertText(string text, Point? at = null)
    {
        text = text.Replace("\r\n", "\n").Trim();
        if (text.Length == 0) return;
        if (text.Length > 5000) text = text[..5000];
        var a = new Annotation { Kind = AnnotationTool.Text, Style = Options.Style(AnnotationTool.Text), Text = text };
        var p = at ?? ViewCenter();
        a.R = new Rect(p.X, p.Y, 0, 0);
        Measure(a);
        a.R.Offset(-a.R.Width / 2, -a.R.Height / 2);
        Change(() => _items.Add(a));
        Tool = AnnotationTool.Select;
        Select(a.Id);
    }

    public void Paste()
    {
        if (ImageClipboard.Image() is { } image) InsertPicture(image);
        else InsertText(ImageClipboard.Text());
    }

    /// <summary>Center of the visible part (in the editor with scrollbars), otherwise the center of the image.</summary>
    internal Func<Point>? VisibleCenter;

    private Point ViewCenter() => VisibleCenter?.Invoke() ?? new Point(PixelWidth / 2.0, PixelHeight / 2.0);

    /// <summary>Replace the image (crop, rotate, adjustments …). Drawings are then part of the image, Undo brings them back.</summary>
    public void ReplaceImage(BitmapSource image)
    {
        CancelDrag();
        CommitText();
        var before = Snapshot();
        _image = ImagePixels.Normalize(image);
        _stamp = ++_stamps;
        _items.Clear();
        _cropRect = Rect.Empty;
        SizeToImage();
        Push(before);
        Select();
        Notify();
    }

    /// <summary>The rectangle dragged out for cropping.</summary>
    public bool HasCrop => !_cropRect.IsEmpty;

    public void ApplyCrop()
    {
        var r = ImagePixels.Snap(_cropRect, PixelWidth, PixelHeight);
        _cropRect = Rect.Empty;
        if (r.Width > 0) ReplaceImage(Render(r));
        else DrawOverlay();
    }

    /// <summary>Remove a vertical (vertical) or horizontal strip [from, to) and push the halves together.</summary>
    public void CutOut(bool vertical, int from, int to)
    {
        int length = vertical ? PixelWidth : PixelHeight;
        from = Math.Clamp(from, 0, length);
        to = Math.Clamp(to, 0, length);
        if (to <= from || to - from >= length) return;
        var full = Render(Whole);
        int w = vertical ? PixelWidth - (to - from) : PixelWidth, h = vertical ? PixelHeight : PixelHeight - (to - from);
        var data = new byte[w * h * 4];
        if (vertical)
        {
            if (from > 0) full.CopyPixels(new Int32Rect(0, 0, from, h), data, w * 4, 0);
            if (to < length) full.CopyPixels(new Int32Rect(to, 0, length - to, h), data, w * 4, from * 4);
        }
        else
        {
            if (from > 0) full.CopyPixels(new Int32Rect(0, 0, w, from), data, w * 4, 0);
            if (to < length) full.CopyPixels(new Int32Rect(0, to, w, length - to), data, w * 4, from * w * 4);
        }
        ReplaceImage(ImagePixels.Make(data, w, h));
    }

    // ------------------------------------------------------------------ Keyboard

    private static readonly Dictionary<Key, AnnotationTool> ToolKeys = new()
    {
        [Key.V] = AnnotationTool.Select, [Key.M] = AnnotationTool.Select, [Key.R] = AnnotationTool.Rectangle, [Key.E] = AnnotationTool.Ellipse,
        [Key.L] = AnnotationTool.Line, [Key.A] = AnnotationTool.Arrow, [Key.F] = AnnotationTool.Freehand, [Key.T] = AnnotationTool.Text,
        [Key.S] = AnnotationTool.Balloon, [Key.N] = AnnotationTool.Step, [Key.G] = AnnotationTool.Image, [Key.K] = AnnotationTool.Clone,
        [Key.J] = AnnotationTool.Emoji, [Key.U] = AnnotationTool.Cursor, [Key.H] = AnnotationTool.Highlight, [Key.D] = AnnotationTool.Eraser,
        [Key.B] = AnnotationTool.Blur, [Key.P] = AnnotationTool.Pixelate, [Key.Z] = AnnotationTool.Magnify, [Key.O] = AnnotationTool.Spotlight,
        [Key.C] = AnnotationTool.Crop, [Key.X] = AnnotationTool.CutOut, [Key.Q] = AnnotationTool.Region,
    };

    /// <summary>Tools Region (Q), Crop and Cut out only if the bar offers them.</summary>
    internal bool HasRegionTool, HasCropTools = true;

    public static string KeyOf(AnnotationTool tool) => ToolKeys.FirstOrDefault(p => p.Value == tool).Key.ToString();

    /// <summary>
    /// Keys of the surface. true = handled, the caller then no longer evaluates its own shortcuts. The surface sets e.Handled itself
    /// where necessary; the caller must NOT set it, otherwise no character arrives while typing in the image.
    /// </summary>
    public bool HandleKey(KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key;
        bool handled = Press(key, Keyboard.Modifiers, e.OriginalSource, out bool swallow);
        if (handled && !swallow) e.Handled = true;
        return handled;
    }

    /// <summary>Core of HandleKey (without keyboard state, for the check). typing: the key belongs to the text field.</summary>
    internal bool Press(Key key, ModifierKeys mods, object? source, out bool typing)
    {
        typing = false;
        if (_editId != 0)
        {
            if (key == Key.Escape || key == Key.Enter && mods == ModifierKeys.Control) CommitText();
            else typing = true;
            return true;
        }
        if (source is TextBox or ComboBox or ComboBoxItem or PasswordBox) return false;  // e.g. color value, font list
        if (key == Key.Escape)
        {
            if (_drag == Drag.None && _cropRect.IsEmpty) return false;
            CancelDrag();
            _cropRect = Rect.Empty;
            Notify();
            return true;
        }
        if (mods == ModifierKeys.Control)
        {
            switch (key)
            {
                case Key.Z: Undo(); return true;
                case Key.Y: Redo(); return true;
                case Key.D: Duplicate(); return true;
                case Key.A: SelectAll(); return true;
                case Key.V: Paste(); return true;
            }
            return false;
        }
        if (mods == (ModifierKeys.Control | ModifierKeys.Shift) && key == Key.Z)
        {
            Redo();
            return true;
        }
        if (mods is not (ModifierKeys.None or ModifierKeys.Shift)) return false;
        if (_selected.Count > 0)
        {
            double step = mods == ModifierKeys.Shift ? 10 : 1;
            switch (key)
            {
                case Key.Delete or Key.Back: DeleteSelected(); return true;
                case Key.Left: Nudge(-step, 0); return true;
                case Key.Right: Nudge(step, 0); return true;
                case Key.Up: Nudge(0, -step); return true;
                case Key.Down: Nudge(0, step); return true;
                case Key.PageUp: Reorder(mods == ModifierKeys.Shift ? int.MaxValue : 1); return true;
                case Key.PageDown: Reorder(mods == ModifierKeys.Shift ? int.MinValue : -1); return true;
                case Key.F2 when Selected.FirstOrDefault(a => a.HasText) is { } text: BeginText(text); return true;
            }
        }
        if (key == Key.Enter && _tool == AnnotationTool.Crop && HasCrop)
        {
            ApplyCrop();
            return true;
        }
        if (mods != ModifierKeys.None || !ToolKeys.TryGetValue(key, out var tool)) return false;
        if (tool == AnnotationTool.Region && !HasRegionTool || tool is AnnotationTool.Crop or AnnotationTool.CutOut && !HasCropTools) return false;
        Tool = tool;
        return true;
    }
}
