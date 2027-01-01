// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace WrenClip.Settings;

/// <summary>Crop rectangle over the video: darkens the rest, can be moved and (with "Free") dragged at the corners.</summary>
public sealed class CropBox : FrameworkElement
{
    private const double MinSize = 0.1;
    private double Smallest => Bare ? 0.02 : MinSize;
    private static readonly Brush Shade = new SolidColorBrush(Color.FromArgb(170, 16, 16, 18));
    private Point _grabbed;
    private Rect _before;
    private int _corner = -1;  // 0 … 3 = corner, 4 = whole crop
    private bool _changed;

    /// <summary>Moving while dragging; Edited comes once at the end.</summary>
    public event Action? EditStarting, Editing, Edited;

    public CropBox() => Accent.Watch(this);

    /// <summary>Aspect ratio of the video (width divided by height).</summary>
    public double VideoAspect { get; set; } = 16 / 9.0;
    public bool Resizable { get; set; }
    /// <summary>Only the frame, without darkening the rest: the place of an effect.</summary>
    public bool Bare { get; set; }
    /// <summary>Crop as a fraction of the picture (0 … 1).</summary>
    public Rect Crop { get; private set; } = new(0, 0, 1, 1);

    public void Set(Rect crop, bool resizable)
    {
        Crop = crop;
        Resizable = resizable;
        IsHitTestVisible = resizable || Bare && crop.Width > 0 || !Bare && (crop.Width < 0.999 || crop.Height < 0.999);  // otherwise the click belongs to the video (play/pause)
        InvalidateVisual();
    }

    private Rect VideoRect()
    {
        double width = Math.Min(ActualWidth, ActualHeight * VideoAspect), height = width / VideoAspect;
        return new Rect((ActualWidth - width) / 2, (ActualHeight - height) / 2, width, height);
    }

    private Rect CropRect()
    {
        Rect v = VideoRect();
        return new Rect(v.X + Crop.X * v.Width, v.Y + Crop.Y * v.Height, Crop.Width * v.Width, Crop.Height * v.Height);
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo info) => InvalidateVisual();

    protected override void OnRender(DrawingContext dc)
    {
        if (!IsHitTestVisible || ActualWidth < 10 || ActualHeight < 10) return;
        Rect video = VideoRect(), crop = CropRect();
        if (!Bare) dc.DrawGeometry(Shade, null, new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(video), new RectangleGeometry(crop)));
        dc.DrawRectangle(Brushes.Transparent, null, crop);
        var accent = (Brush)FindResource("AccentBrush");
        dc.DrawRectangle(null, new Pen(accent, 2), crop);
        if (_corner >= 0)
        {
            var thirds = new Pen(new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)), 1);
            for (int i = 1; i < 3; i++)
            {
                dc.DrawLine(thirds, new Point(crop.X + crop.Width * i / 3, crop.Y), new Point(crop.X + crop.Width * i / 3, crop.Bottom));
                dc.DrawLine(thirds, new Point(crop.X, crop.Y + crop.Height * i / 3), new Point(crop.Right, crop.Y + crop.Height * i / 3));
            }
        }
        if (!Resizable) return;
        foreach (Point corner in Corners(crop)) dc.DrawRoundedRectangle(accent, null, new Rect(corner.X - 6, corner.Y - 6, 12, 12), 3, 3);
    }

    /// <summary>A crop stays within the picture, of an effect only the center has to.</summary>
    private double Inside(double at, double size) => Bare ? Math.Clamp(at, -size / 2, 1 - size / 2) : Math.Clamp(at, 0, 1 - size);

    private static Point[] Corners(Rect r) => [r.TopLeft, r.TopRight, r.BottomRight, r.BottomLeft];

    private int HitAt(Point p)
    {
        Rect crop = CropRect();
        if (Resizable)
        {
            Point[] corners = Corners(crop);
            for (int i = 0; i < 4; i++)
                if ((corners[i] - p).Length <= 14) return i;
        }
        return crop.Contains(p) ? 4 : -1;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        _grabbed = e.GetPosition(this);
        _corner = HitAt(_grabbed);
        if (_corner < 0) return;
        _before = Crop;
        _changed = false;
        CaptureMouse();
        InvalidateVisual();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        Point p = e.GetPosition(this);
        if (!IsMouseCaptured)
        {
            Cursor = HitAt(p) switch { 0 or 2 => Cursors.SizeNWSE, 1 or 3 => Cursors.SizeNESW, 4 => Cursors.SizeAll, _ => null };
            return;
        }
        if (!_changed && (p - _grabbed).Length < 4) return;
        if (!_changed)
        {
            EditStarting?.Invoke();
            _changed = true;
        }
        Rect video = VideoRect();
        double dx = (p.X - _grabbed.X) / video.Width, dy = (p.Y - _grabbed.Y) / video.Height;
        Rect b = _before;
        if (_corner == 4)
        {
            Crop = new Rect(Inside(b.X + dx, b.Width), Inside(b.Y + dy, b.Height), b.Width, b.Height);
        }
        else
        {
            double left = b.Left, top = b.Top, right = b.Right, bottom = b.Bottom;
            if (_corner is 0 or 3) left = Math.Clamp(left + dx, 0, right - Smallest); else right = Math.Clamp(right + dx, left + Smallest, 1);
            if (_corner is 0 or 1) top = Math.Clamp(top + dy, 0, bottom - Smallest); else bottom = Math.Clamp(bottom + dy, top + Smallest, 1);
            Crop = new Rect(left, top, right - left, bottom - top);
        }
        Editing?.Invoke();
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_changed) e.Handled = true;  // dragging is not a click on the video
        EndDrag();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e) => EndDrag();

    private void EndDrag()
    {
        bool edited = _changed;
        _corner = -1;
        _changed = false;
        if (IsMouseCaptured) ReleaseMouseCapture();
        InvalidateVisual();
        if (edited) Edited?.Invoke();
    }
}
