// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace WrenClip.Settings;

/// <summary>Shows an image for zooming and panning. Zoom 1 = one image pixel is one screen pixel.
/// Calculations use the size of the full image, even while only the preview is there: so nothing jumps.</summary>
public sealed class ZoomView : FrameworkElement
{
    public const double MaxZoom = 8;
    private const double Step = 1.25;

    private BitmapSource? _source;
    private int _width, _height;          // pixels of the full image
    private double _zoom = 1;
    private Point _center;                // image pixel at the center of the area
    private bool _fit = true;
    private Point? _drag;
    private bool _clicked;                // the first click of a double-click was meant for this image

    public event Action? Changed;

    private bool _framed;
    private Thickness _inset;

    /// <summary>Image with outline and soft shadow (large view, not in fullscreen).</summary>
    public bool Framed
    {
        get => _framed;
        set { _framed = value; InvalidateVisual(); }
    }

    /// <summary>Free margin when fitting; zoomed in, the image reaches up to the edge.</summary>
    public Thickness Inset
    {
        get => _inset;
        set { _inset = value; if (HasImage) Update(); }  // the other elements are still missing while XAML loads
    }

    public ZoomView()
    {
        ClipToBounds = true;
        UseLayoutRounding = true;
    }

    public bool HasImage => _width > 0 && _height > 0;
    public bool IsFit => _fit;
    public double Zoom => _zoom;
    public BitmapSource? Source => _source;
    public bool CanZoomIn => HasImage && _zoom < MaxZoom - 1e-9;
    public bool CanZoomOut => HasImage && !_fit && _zoom > FitZoom + 1e-9;
    public bool CanPan => HasImage && (_width * _zoom > ViewPixels.Width + 0.5 || _height * _zoom > ViewPixels.Height + 0.5);

    private double Dpi => VisualTreeHelper.GetDpi(this).DpiScaleX;
    private Size ViewPixels => new(ActualWidth * Dpi, ActualHeight * Dpi);

    // small images are not enlarged when fitting
    private double FitZoom => !HasImage || ActualWidth < 1 || ActualHeight < 1 ? 1
        : Math.Min(1, Math.Min(Math.Max(1, ViewPixels.Width - (_inset.Left + _inset.Right) * Dpi) / _width,
                               Math.Max(1, ViewPixels.Height - (_inset.Top + _inset.Bottom) * Dpi) / _height));

    /// <summary>Position of the image in the area (WPF units).</summary>
    public Rect ImageRect
    {
        get
        {
            double scale = _zoom / Dpi;
            return new Rect(ActualWidth / 2 - _center.X * scale, ActualHeight / 2 - _center.Y * scale, _width * scale, _height * scale);
        }
    }

    /// <summary>New image, fitted. width/height = size of the full image, source may be the preview at first.</summary>
    public void Show(BitmapSource? source, int width, int height)
    {
        EndDrag();
        _clicked = false;
        _source = source;
        _width = width;
        _height = height;
        Fit();
    }

    /// <summary>The full image is there: zoom and visible section stay.</summary>
    public void Replace(BitmapSource source)
    {
        _source = source;
        if (source.PixelWidth != _width || source.PixelHeight != _height)
        {
            _width = source.PixelWidth;
            _height = source.PixelHeight;
            _fit = true;
        }
        Update();
    }

    public void Clear() => Show(null, 0, 0);

    public void Fit()
    {
        _fit = true;
        Update();
    }

    /// <summary>Zooms so that the image pixel under anchor stays put (as far as the edges allow).</summary>
    public void ZoomAt(double zoom, Point anchor)
    {
        if (!HasImage) return;
        double fit = FitZoom;
        zoom = Math.Clamp(zoom, fit, MaxZoom);
        if (zoom <= fit + 1e-9)
        {
            Fit();
            return;
        }
        double old = _zoom / Dpi, scale = zoom / Dpi;
        var view = new Vector(anchor.X - ActualWidth / 2, anchor.Y - ActualHeight / 2);
        _center += view / old - view / scale;
        _zoom = zoom;
        _fit = false;
        Update();
    }

    public void ZoomTo(double zoom) => ZoomAt(zoom, new Point(ActualWidth / 2, ActualHeight / 2));

    /// <summary>One step larger (+1) or smaller (-1); 100 % is not skipped on the way.</summary>
    public void ZoomStep(double steps, Point? anchor = null)
    {
        double next = _zoom * Math.Pow(Step, steps);
        if ((_zoom - 1) * (next - 1) < 0 && Math.Abs(_zoom - 1) > 1e-9) next = 1;
        ZoomAt(next, anchor ?? new Point(ActualWidth / 2, ActualHeight / 2));
    }

    /// <summary>Double-click: switch between fit and 100 %.</summary>
    public void Toggle(Point anchor)
    {
        if (_fit) ZoomAt(1, anchor);
        else Fit();
    }

    public void PanBy(Vector delta)
    {
        if (!HasImage) return;
        _center -= delta / (_zoom / Dpi);
        Update();
    }

    // redo the fit, otherwise keep the section within bounds
    private void Update()
    {
        if (HasImage)
        {
            double fit = FitZoom;
            if (_fit || _zoom <= fit) { _zoom = fit; _fit = true; }
            var view = ViewPixels;
            _center = new Point(Limit(_center.X, _width, view.Width / _zoom), Limit(_center.Y, _height, view.Height / _zoom));
        }
        RenderOptions.SetBitmapScalingMode(this, _zoom >= 2 ? BitmapScalingMode.NearestNeighbor : BitmapScalingMode.HighQuality);
        Cursor = CanPan ? Cursors.ScrollAll : null;
        InvalidateVisual();
        Changed?.Invoke();

        // if the image fits into the area it is centered, otherwise the section does not reach past the edge
        static double Limit(double center, double image, double visible) =>
            image <= visible ? image / 2 : Math.Clamp(center, visible / 2, image - visible / 2);
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));  // the whole area takes the mouse
        if (_source == null || !HasImage) return;
        var rect = ImageRect;
        double dpi = Dpi;
        // place on whole screen pixels so that 100 % stays sharp
        rect.X = Math.Round(rect.X * dpi) / dpi;
        rect.Y = Math.Round(rect.Y * dpi) / dpi;
        if (_framed) ImagePlate.Draw(this, dc, rect);
        dc.DrawImage(_source, rect);
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        Update();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi) => Update();

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        e.Handled = true;
        ZoomStep(e.Delta / 120.0, e.GetPosition(this));
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        e.Handled = true;
        bool second = e.ClickCount == 2 && _clicked;  // not: double-click on the tile that just opened the image
        _clicked = e.ClickCount == 1;
        if (second)
        {
            EndDrag();
            Toggle(e.GetPosition(this));
        }
        else if (CanPan && CaptureMouse()) _drag = e.GetPosition(this);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_drag is not { } last) return;
        var now = e.GetPosition(this);
        _drag = now;
        PanBy(now - last);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) => EndDrag();

    protected override void OnLostMouseCapture(MouseEventArgs e) => _drag = null;

    private void EndDrag()
    {
        _drag = null;
        if (IsMouseCaptured) ReleaseMouseCapture();
    }
}

/// <summary>Backing of an image on the canvas: soft shadow, 1 px outline. Drawn instead of an effect, so it stays
/// fast and sharp even at high zoom. Only outside the image, below it is the color of the canvas.</summary>
internal static class ImagePlate
{
    private static readonly Brush Soft = Frozen(Color.FromArgb(0x13, 0, 0, 0));
    private static readonly Pen Line = FrozenPen(Color.FromRgb(0x0D, 0x0E, 0x0F));

    public static void Draw(FrameworkElement owner, DrawingContext dc, Rect image)
    {
        var far = image;
        far.Inflate(60, 60);
        dc.PushClip(Geometry.Combine(new RectangleGeometry(far), new RectangleGeometry(image), GeometryCombineMode.Exclude, null));
        for (int grow = -14; grow <= 22; grow += 4)
        {
            var ring = new Rect(image.X, image.Y + 12, image.Width, image.Height);
            ring.Inflate(Math.Max(grow, -image.Width / 2), Math.Max(grow, -image.Height / 2));
            double radius = Math.Max(2, grow + 8);
            dc.DrawRoundedRectangle(Soft, null, ring, radius, radius);
        }
        dc.Pop();
        dc.DrawRectangle((Brush)owner.FindResource("WorkBrush"), null, image);
        var edge = image;
        edge.Inflate(0.5, 0.5);
        dc.DrawRectangle(null, Line, edge);
    }

    private static Brush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Pen FrozenPen(Color color)
    {
        var pen = new Pen(Frozen(color), 1);
        pen.Freeze();
        return pen;
    }
}

/// <summary>The same backing as a separate surface behind the drawing surface of the image editor.</summary>
internal sealed class PlateElement : FrameworkElement
{
    public PlateElement() => IsHitTestVisible = false;

    protected override void OnRender(DrawingContext dc) => ImagePlate.Draw(this, dc, new Rect(RenderSize));

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        InvalidateVisual();
    }
}
