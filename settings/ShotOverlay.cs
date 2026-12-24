// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace WrenClip.Settings;

/// <summary>
/// Region selection across all monitors on the frozen image, operated as in ShareX: click the window under the mouse or drag out
/// a region, on release the image is done. The toolbar's tools draw directly onto the screen beforehand.
/// Content and mouse work in image pixels; a single scaling brings them to WPF's dimensions.
/// </summary>
internal sealed class ShotOverlay : Window
{
    private const double MinDrag = 4;  // below this it counts as a click on the window under the mouse

    private readonly ShotRequest _request;
    private readonly List<Rect> _windows;
    private readonly Grid _root = new() { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, ClipToBounds = true };
    private readonly AnnotationSurface _surface;
    private readonly SelectionLayer _selection;
    private readonly Magnifier _magnifier;
    private readonly AnnotationToolbar _toolbar;
    private readonly Canvas _bar = new();

    private Point? _start;  // start of the drag
    private Point _last;
    private Rect _area;
    private bool _done;

    /// <summary>Exactly once: the image including drawings and the region in image pixels, or null on cancel.</summary>
    public event Action<BitmapSource?, Int32Rect>? Finished;

    public ShotOverlay(ShotRequest request)
    {
        _request = request;
        _windows = WindowFinder.Find(request.Bounds);
        Title = "WrenClip";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        UseLayoutRounding = true;
        Background = Brushes.Black;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = Top = -32000;  // OnSourceInitialized sets the correct position in pixels
        Width = Height = 10;
        SetResourceReference(FontFamilyProperty, "UiFont");

        _surface = new AnnotationSurface(request.Image);
        _selection = new SelectionLayer(request.Bounds.Width, request.Bounds.Height);
        _magnifier = new Magnifier(request);
        _toolbar = new AnnotationToolbar(_surface, overlay: true);
        _root.Width = request.Bounds.Width;
        _root.Height = request.Bounds.Height;
        _root.Children.Add(_surface);
        _root.Children.Add(_selection);
        _root.Children.Add(_magnifier);
        _root.Children.Add(_bar);
        _bar.Children.Add(_toolbar);
        Content = _root;

        _surface.ToolChanged += OnToolChanged;
        _surface.Tool = AnnotationTool.Region;
        OnToolChanged();
        Loaded += (_, _) => PlaceToolbar();
        _toolbar.SizeChanged += (_, _) => PlaceToolbar();
    }

    private bool Selecting => _surface.Tool == AnnotationTool.Region;

    // ------------------------------------------------------------------ Position

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        Place();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        Dispatcher.BeginInvoke(Place);  // WPF then sets its own suggested size
        Rescale(newDpi.DpiScaleX);
    }

    private void Place()
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        Int32Rect b = _request.Bounds;
        SetWindowPos(hwnd, new IntPtr(-1), b.X, b.Y, b.Width, b.Height, 0x10);  // SWP_NOACTIVATE
        Rescale(VisualTreeHelper.GetDpi(this).DpiScaleX);
    }

    private void Rescale(double scale) => _root.LayoutTransform = new ScaleTransform(1 / scale, 1 / scale);

    public void TakeFocus()
    {
        Activate();
        SetForegroundWindow(new WindowInteropHelper(this).Handle);
        Focus();
        if (GetCursorPos(out POINT p)) Hover(new Point(p.X - _request.Bounds.X, p.Y - _request.Bounds.Y));
    }

    private bool _placed;

    /// <summary>At the top center of the monitor with the mouse, in that monitor's own scaling.</summary>
    private void PlaceToolbar()
    {
        if (_placed || _toolbar.ActualWidth < 1) return;
        _placed = true;
        GetCursorPos(out POINT cursor);
        ShotScreen screen = _request.Screens.FirstOrDefault(s => Contains(s.Bounds, cursor.X, cursor.Y)) ?? _request.Screens.FirstOrDefault(s => s.Primary) ?? _request.Screens[0];
        double scale = MonitorScale(screen.Bounds);
        _toolbar.LayoutTransform = new ScaleTransform(scale, scale);
        double left = screen.Bounds.X - _request.Bounds.X + (screen.Bounds.Width - _toolbar.ActualWidth * scale) / 2;
        Canvas.SetLeft(_toolbar, Math.Round(Math.Max(screen.Bounds.X - _request.Bounds.X, left)));
        Canvas.SetTop(_toolbar, screen.Bounds.Y - _request.Bounds.Y + 12);
        _magnifier.Zoom = scale;
        _selection.Zoom = scale;
    }

    private static bool Contains(Int32Rect r, int x, int y) => x >= r.X && y >= r.Y && x < r.X + r.Width && y < r.Y + r.Height;

    private static double MonitorScale(Int32Rect bounds)
    {
        IntPtr monitor = MonitorFromPoint(new POINT { X = bounds.X + bounds.Width / 2, Y = bounds.Y + bounds.Height / 2 }, 2);
        return GetDpiForMonitor(monitor, 0, out uint dpi, out _) == 0 && dpi >= 96 ? dpi / 96.0 : 1;
    }

    // ------------------------------------------------------------------ Mouse

    private void OnToolChanged()
    {
        bool selecting = Selecting;
        _start = null;
        _root.Cursor = selecting ? Cursors.Cross : null;
        _selection.Dim = selecting;
        _magnifier.Visibility = selecting ? Visibility.Visible : Visibility.Collapsed;
        if (!selecting) _selection.Show(Rect.Empty, false);
    }

    private bool OverToolbar(DependencyObject? node)
    {
        while (node != null)
        {
            if (ReferenceEquals(node, _toolbar)) return true;
            node = node is Visual ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);
        }
        return false;
    }

    protected override void OnPreviewMouseMove(MouseEventArgs e)
    {
        base.OnPreviewMouseMove(e);
        if (!Selecting) return;
        bool over = _start == null && OverToolbar(e.OriginalSource as DependencyObject);
        _magnifier.Visibility = over ? Visibility.Collapsed : Visibility.Visible;
        if (over) _selection.Show(Rect.Empty, false);
        else Hover(e.GetPosition(_root));
    }

    private void Hover(Point at)
    {
        at = new Point(Math.Clamp(Math.Floor(at.X), 0, _request.Bounds.Width - 1), Math.Clamp(Math.Floor(at.Y), 0, _request.Bounds.Height - 1));
        if (_start is { } start)
        {
            if (Keyboard.IsKeyDown(Key.Space))  // Space: move the region instead of resizing it
            {
                start = new Point(Math.Clamp(start.X + at.X - _last.X, 0, _request.Bounds.Width - 1), Math.Clamp(start.Y + at.Y - _last.Y, 0, _request.Bounds.Height - 1));
                _start = start;
            }
            _area = Area(start, at, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
        }
        else _area = WindowAt(at);
        _last = at;
        if (!Selecting) return;
        _selection.Show(_area, _start != null);
        _magnifier.MoveTo(at, _area);
    }

    /// <summary>Both corner pixels are included; square with Shift.</summary>
    private static Rect Area(Point a, Point b, bool square)
    {
        double width = Math.Abs(b.X - a.X), height = Math.Abs(b.Y - a.Y);
        if (square) width = height = Math.Min(width, height);
        return new Rect(b.X < a.X ? a.X - width : a.X, b.Y < a.Y ? a.Y - height : a.Y, width + 1, height + 1);
    }

    private Rect WindowAt(Point p)
    {
        foreach (Rect window in _windows)
            if (window.Contains(p)) return window;
        return ScreenAt(p);
    }

    private Rect ScreenAt(Point p)
    {
        foreach (ShotScreen screen in _request.Screens)
        {
            var area = new Rect(screen.Bounds.X - _request.Bounds.X, screen.Bounds.Y - _request.Bounds.Y, screen.Bounds.Width, screen.Bounds.Height);
            if (area.Contains(p)) return area;
        }
        return new Rect(0, 0, _request.Bounds.Width, _request.Bounds.Height);
    }

    protected override void OnPreviewMouseDown(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseDown(e);
        if (OverToolbar(e.OriginalSource as DependencyObject)) return;
        switch (e.ChangedButton)
        {
            case MouseButton.Left when Selecting:
                Hover(e.GetPosition(_root));
                _start = _last;
                _root.CaptureMouse();
                e.Handled = true;
                break;
            case MouseButton.Right when _start != null:  // cancel dragging
                StopDrag();
                e.Handled = true;
                break;
            case MouseButton.Right when Selecting:
                Complete(null);
                e.Handled = true;
                break;
            case MouseButton.XButton1:
                Complete(new Rect(0, 0, _request.Bounds.Width, _request.Bounds.Height));
                e.Handled = true;
                break;
            case MouseButton.XButton2:
                Complete(ScreenAt(e.GetPosition(_root)));
                e.Handled = true;
                break;
        }
    }

    protected override void OnPreviewMouseUp(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseUp(e);
        if (e.ChangedButton != MouseButton.Left || _start is not { } start || !Selecting) return;
        e.Handled = true;
        Hover(e.GetPosition(_root));
        bool click = Math.Abs(_last.X - start.X) < MinDrag && Math.Abs(_last.Y - start.Y) < MinDrag;
        Rect area = click ? WindowAt(_last) : _area;
        _start = null;
        _root.ReleaseMouseCapture();
        Complete(area);
    }

    private void StopDrag()
    {
        _start = null;
        _root.ReleaseMouseCapture();
        Hover(_last);
    }

    // ------------------------------------------------------------------ Keys

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (_start != null)
        {
            if (key == Key.Escape) StopDrag();
            e.Handled = key != Key.System;
            return;
        }
        if (_surface.HandleKey(e)) return;  // sets Handled itself: while typing in the image the key has to keep going
        if (e.OriginalSource is TextBox) return;  // input in the toolbar
        switch (key)
        {
            case Key.Escape when !Selecting:  // first back to the selection, then cancel
                _surface.Tool = AnnotationTool.Region;
                break;
            case Key.Escape:
                Complete(null);
                break;
            case Key.Enter when Keyboard.Modifiers == ModifierKeys.Control:
                Complete(new Rect(0, 0, _request.Bounds.Width, _request.Bounds.Height));
                break;
            case Key.Enter:
                Complete(ScreenAt(_last));
                break;
            case Key.C when Keyboard.Modifiers == ModifierKeys.None && Selecting:  // color value under the mouse
                CopyColor();
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    private void CopyColor()
    {
        string hex = _magnifier.HexAt(_last);
        try
        {
            Clipboard.SetText(hex);
            _magnifier.Note(L.F("{0} kopiert", hex));
        }
        catch (Exception ex) when (ex is ExternalException)
        {
            DebugLog.Write("WARN", "Clipboard not available: " + DebugLog.Msg(ex));  // locked by another program
        }
    }

    // ------------------------------------------------------------------ Result

    private void Complete(Rect? area)
    {
        if (_done) return;
        _done = true;
        if (area is not { } r || r.IsEmpty)
        {
            Finished?.Invoke(null, default);
            return;
        }
        r.Intersect(new Rect(0, 0, _request.Bounds.Width, _request.Bounds.Height));
        if (r.IsEmpty || r.Width < 1 || r.Height < 1)
        {
            _done = false;
            return;
        }
        var region = new Int32Rect((int)r.X, (int)r.Y, (int)r.Width, (int)r.Height);
        BitmapSource image = _surface.HasAnnotations ? _surface.Render(region) : new CroppedBitmap(_request.Image, region);
        Finished?.Invoke(image, region);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct POINT { public int X, Y; }

    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(POINT p, uint flags);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint x, out uint y);

    // ------------------------------------------------------------------ Selection frame

    /// <summary>Dimming outside the selection, and the frame. Takes no mouse input.</summary>
    private sealed class SelectionLayer : FrameworkElement
    {
        private static readonly Brush Shade = Frozen(Color.FromArgb(0x66, 0, 0, 0));
        private readonly Rect _full;
        private Rect _area = Rect.Empty;
        private bool _dragging, _dim;

        public SelectionLayer(double width, double height)
        {
            _full = new Rect(0, 0, width, height);
            IsHitTestVisible = false;
        }

        public double Zoom { get; set; } = 1;

        public bool Dim
        {
            set { _dim = value; InvalidateVisual(); }
        }

        public void Show(Rect area, bool dragging)
        {
            if (area == _area && dragging == _dragging) return;
            _area = area;
            _dragging = dragging;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            if (!_dim) return;
            if (_area.IsEmpty)
            {
                dc.DrawRectangle(Shade, null, _full);
                return;
            }
            // four strips instead of one rectangle with a hole: no antialiasing, much cheaper at 4480 × 1440
            dc.DrawRectangle(Shade, null, new Rect(0, 0, _full.Width, _area.Top));
            dc.DrawRectangle(Shade, null, new Rect(0, _area.Bottom, _full.Width, Math.Max(0, _full.Height - _area.Bottom)));
            dc.DrawRectangle(Shade, null, new Rect(0, _area.Top, _area.Left, _area.Height));
            dc.DrawRectangle(Shade, null, new Rect(_area.Right, _area.Top, Math.Max(0, _full.Width - _area.Right), _area.Height));
            double line = Math.Max(1, Math.Round(Zoom * (_dragging ? 1 : 2)));
            var frame = _area;
            frame.Inflate(line / 2, line / 2);
            frame.Intersect(new Rect(line / 2, line / 2, _full.Width - line, _full.Height - line));
            if (!frame.IsEmpty) dc.DrawRectangle(null, new Pen(new SolidColorBrush(Accent.Instance.Base), line), frame);
        }
    }

    // ------------------------------------------------------------------ Magnifier

    /// <summary>Magnified section next to the mouse with position, size and color value.</summary>
    private sealed class Magnifier : FrameworkElement
    {
        private const int Count = 15;       // image pixels per side, odd: one lies exactly in the middle
        private const double Cell = 10;     // size of one image pixel in the magnifier
        private const double Side = Count * Cell, Label = 46;
        private static readonly Brush Panel = Frozen(Color.FromRgb(0x29, 0x2A, 0x2F)), Text = Frozen(Color.FromRgb(0xF4, 0xF4, 0xF5)), Muted = Frozen(Color.FromRgb(0xB4, 0xB5, 0xBB));
        private static readonly Pen Edge = Frozen(new Pen(Frozen(Color.FromRgb(0x53, 0x55, 0x5D)), 1)), Dark = Frozen(new Pen(Frozen(Color.FromArgb(0xB0, 0, 0, 0)), 3));

        private readonly ShotRequest _request;
        private readonly TranslateTransform _move = new();
        private readonly byte[] _cells = new byte[Count * Count * 4];
        private readonly WriteableBitmap _zoomed = new(Count, Count, 96, 96, PixelFormats.Bgr32, null);
        private Point _at;
        private Rect _area;
        private string _note = "";
        private Point _noteAt;

        public Magnifier(ShotRequest request)
        {
            _request = request;
            IsHitTestVisible = false;
            HorizontalAlignment = HorizontalAlignment.Left;
            VerticalAlignment = VerticalAlignment.Top;
            RenderTransform = _move;
            RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.NearestNeighbor);
        }

        public double Zoom { get; set; } = 1;

        private int Offset(int x, int y) => (y * _request.Bounds.Width + x) * 4;

        public string HexAt(Point p)
        {
            int at = Offset((int)p.X, (int)p.Y);
            return $"#{_request.Pixels[at + 2]:X2}{_request.Pixels[at + 1]:X2}{_request.Pixels[at]:X2}";
        }

        public void Note(string text)
        {
            _note = text;
            _noteAt = _at;
            InvalidateVisual();
        }

        public void MoveTo(Point at, Rect area)
        {
            _at = at;
            _area = area;
            if (_note.Length > 0 && (at - _noteAt).Length > 6) _note = "";
            Array.Clear(_cells);
            int half = Count / 2;
            for (int y = 0; y < Count; y++)
                for (int x = 0; x < Count; x++)
                {
                    int px = (int)at.X + x - half, py = (int)at.Y + y - half;
                    if (px < 0 || py < 0 || px >= _request.Bounds.Width || py >= _request.Bounds.Height) continue;
                    Buffer.BlockCopy(_request.Pixels, Offset(px, py), _cells, (y * Count + x) * 4, 4);
                }
            _zoomed.WritePixels(new Int32Rect(0, 0, Count, Count), _cells, Count * 4, 0);

            // bottom right of the mouse, at the monitor edge on the other side: between two monitors it should not be split
            double width = Side * Zoom, height = (Side + Label) * Zoom, gap = 24 * Zoom;
            var screen = _request.Screens.Select(s => new Rect(s.Bounds.X - _request.Bounds.X, s.Bounds.Y - _request.Bounds.Y, s.Bounds.Width, s.Bounds.Height))
                                         .FirstOrDefault(r => r.Contains(at), new Rect(0, 0, _request.Bounds.Width, _request.Bounds.Height));
            _move.X = Math.Round(at.X + gap + width > screen.Right ? at.X - gap - width : at.X + gap);
            _move.Y = Math.Round(at.Y + gap + height > screen.Bottom ? at.Y - gap - height : at.Y + gap);
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            dc.PushTransform(new ScaleTransform(Zoom, Zoom));
            dc.PushClip(new RectangleGeometry(new Rect(0, 0, Side, Side + Label), 12, 12));
            dc.DrawRectangle(Panel, null, new Rect(0, 0, Side, Side + Label));
            dc.DrawImage(_zoomed, new Rect(0, 0, Side, Side));
            var center = new Rect(Count / 2 * Cell, Count / 2 * Cell, Cell, Cell);
            dc.DrawRectangle(null, Dark, center);
            dc.DrawRectangle(null, new Pen(new SolidColorBrush(Accent.Instance.Base), 1), center);
            dc.DrawRoundedRectangle(null, Edge, new Rect(0.5, 0.5, Side - 1, Side + Label - 1), 12, 12);
            Write(dc, _note.Length > 0 ? _note : $"{_area.Width:0} × {_area.Height:0}", 6, Text, true);
            Write(dc, $"{_at.X + _request.Bounds.X:0}, {_at.Y + _request.Bounds.Y:0}   {HexAt(_at)}", 24, Muted, false);
            dc.Pop();
            dc.Pop();
        }

        private void Write(DrawingContext dc, string text, double top, Brush brush, bool strong)
        {
            var family = TryFindResource("UiFont") as FontFamily ?? new FontFamily("Segoe UI");
            var formatted = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                                              new Typeface(family, FontStyles.Normal, strong ? FontWeights.SemiBold : FontWeights.Normal, FontStretches.Normal),
                                              strong ? 13 : 12, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip) { MaxTextWidth = Side - 12, MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis };
            dc.DrawText(formatted, new Point((Side - formatted.Width) / 2, Side + top - 2));
        }
    }

    private static SolidColorBrush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Pen Frozen(Pen pen)
    {
        pen.Freeze();
        return pen;
    }
}

/// <summary>
/// Visible windows and their controls, frontmost first, for selection by click. Reads only what Windows tells every program
/// about windows anyway: position, visibility and style. No access to foreign processes.
/// </summary>
internal static class WindowFinder
{
    public static List<Rect> Find(Int32Rect bounds)
    {
        var found = new List<Rect>();
        var full = new Rect(0, 0, bounds.Width, bounds.Height);
        uint own = (uint)Environment.ProcessId;
        void Add(RECT r)
        {
            var area = new Rect(r.Left - bounds.X, r.Top - bounds.Y, Math.Max(0, r.Right - r.Left), Math.Max(0, r.Bottom - r.Top));
            area.Intersect(full);
            if (!area.IsEmpty && area.Width >= 8 && area.Height >= 8) found.Add(area);
        }
        EnumWindows((window, _) =>
        {
            if (!IsWindowVisible(window) || IsIconic(window)) return true;
            GetWindowThreadProcessId(window, out uint process);
            if (process == own || (GetWindowLong(window, -20) & 0x20) != 0) return true;  // click-through overlays
            if (DwmGetWindowAttribute(window, 14, out int cloaked, 4) == 0 && cloaked != 0) return true;  // hidden Store apps, other desktops
            var name = new StringBuilder(64);
            GetClassName(window, name, name.Capacity);
            if (name.ToString() is "Progman" or "WorkerW") return true;  // desktop: then the whole monitor counts
            if (DwmGetFrame(window, 9, out RECT frame, 16) != 0 && !GetWindowRect(window, out frame)) return true;
            // small controls before the window they belong to: the first hit wins
            var children = new List<RECT>();
            EnumChildWindows(window, (child, _) =>
            {
                if (IsWindowVisible(child) && GetWindowRect(child, out RECT r)) children.Add(Cut(r, frame));
                return children.Count < 400;
            }, IntPtr.Zero);
            foreach (RECT child in children.OrderBy(r => (long)(r.Right - r.Left) * (r.Bottom - r.Top))) Add(child);
            Add(frame);
            return found.Count < 4000;
        }, IntPtr.Zero);
        return found;
    }

    private static RECT Cut(RECT r, RECT by) => new()
    {
        Left = Math.Max(r.Left, by.Left), Top = Math.Max(r.Top, by.Top), Right = Math.Min(r.Right, by.Right), Bottom = Math.Min(r.Bottom, by.Bottom),
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    private delegate bool EnumProc(IntPtr window, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc callback, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumProc callback, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out RECT rect);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(IntPtr window, int index);
    [DllImport("user32.dll", EntryPoint = "GetClassNameW", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder name, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);
    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")] private static extern int DwmGetFrame(IntPtr window, int attribute, out RECT value, int size);
}
