// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace WrenClip.Settings;

/// <summary>How high a surface floats above the page. Every shadow in the program is one of these.</summary>
public enum Elevation { Tip, Menu, Card, Bar, Dialog }

/// <summary>
/// The shadow behind everything that floats: menus, lists, tooltips, bars, dialogs. Light comes from above, so each shadow has two parts:
/// a narrow one that grounds the edge and a wide, soft one below. It is computed once per shape, kept as a small picture and stretched
/// between the corners. So the content in front of it stays sharp, and moving or resizing costs nothing.
/// Popups need Room="True": the popup window gets exactly the space the shadow takes, otherwise Windows cuts it off with a hard edge.
/// </summary>
public sealed class SoftShadow : Decorator
{
    private readonly record struct Layer(double Drop, double Sigma, double Alpha);

    private static readonly Dictionary<Elevation, Layer[]> Layers = new()
    {
        [Elevation.Tip] = [new(1, 1.2, 0.26), new(4, 4.5, 0.32)],
        [Elevation.Menu] = [new(2, 2, 0.24), new(9, 9.5, 0.46)],
        [Elevation.Card] = [new(2, 2.5, 0.28), new(11, 11, 0.50)],
        [Elevation.Bar] = [new(2, 2.5, 0.26), new(9, 11, 0.50)],
        [Elevation.Dialog] = [new(3, 3.5, 0.26), new(16, 17, 0.52)],
    };

    /// <summary>From here on a shadow is weaker than half a color step.</summary>
    private const double Reach = 2.8;

    public static readonly DependencyProperty ElevationProperty = DependencyProperty.Register(nameof(Elevation), typeof(Elevation), typeof(SoftShadow),
        new FrameworkPropertyMetadata(Elevation.Menu, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange));
    public static readonly DependencyProperty CornerRadiusProperty = DependencyProperty.Register(nameof(CornerRadius), typeof(double), typeof(SoftShadow),
        new FrameworkPropertyMetadata(6.0, FrameworkPropertyMetadataOptions.AffectsArrange));
    public static readonly DependencyProperty RoomProperty = DependencyProperty.Register(nameof(Room), typeof(bool), typeof(SoftShadow),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public Elevation Elevation { get => (Elevation)GetValue(ElevationProperty); set => SetValue(ElevationProperty, value); }
    public double CornerRadius { get => (double)GetValue(CornerRadiusProperty); set => SetValue(CornerRadiusProperty, value); }
    /// <summary>Takes the space of the shadow into its own size.</summary>
    public bool Room { get => (bool)GetValue(RoomProperty); set => SetValue(RoomProperty, value); }

    private readonly Sheet _sheet = new();
    private (Size Size, double Scale, double Radius, Elevation Elevation) _drawn;

    public SoftShadow()
    {
        RenderOptions.SetEdgeMode(_sheet, EdgeMode.Aliased);  // the parts touch without a seam, at any position
        AddVisualChild(_sheet);
    }

    /// <summary>Puts the surface in front of its shadow.</summary>
    public static SoftShadow Under(UIElement surface, Elevation elevation, double cornerRadius = 12, bool room = true) =>
        new() { Child = surface, Elevation = elevation, CornerRadius = cornerRadius, Room = room };

    /// <summary>How far the shadow reaches beyond the surface on each side.</summary>
    public static Thickness RoomOf(Elevation elevation)
    {
        double side = 0, top = 0, bottom = 0;
        foreach (var l in Layers[elevation])
        {
            side = Math.Max(side, l.Sigma * Reach);
            top = Math.Max(top, l.Sigma * Reach - l.Drop);
            bottom = Math.Max(bottom, l.Sigma * Reach + l.Drop);
        }
        return new Thickness(Math.Ceiling(side), Math.Ceiling(top), Math.Ceiling(side), Math.Ceiling(bottom));
    }

    private Thickness Rim => Room ? RoomOf(Elevation) : default;

    protected override int VisualChildrenCount => base.VisualChildrenCount + 1;
    protected override Visual GetVisualChild(int index) => index == 0 ? _sheet : base.GetVisualChild(index - 1);

    protected override Size MeasureOverride(Size available)
    {
        var rim = Rim;
        double w = rim.Left + rim.Right, h = rim.Top + rim.Bottom;
        if (Child == null) return new Size(w, h);
        Child.Measure(new Size(Math.Max(0, available.Width - w), Math.Max(0, available.Height - h)));
        return new Size(Child.DesiredSize.Width + w, Child.DesiredSize.Height + h);
    }

    protected override Size ArrangeOverride(Size size)
    {
        var rim = Rim;
        var place = new Rect(rim.Left, rim.Top, Math.Max(0, size.Width - rim.Left - rim.Right), Math.Max(0, size.Height - rim.Top - rim.Bottom));
        Child?.Arrange(place);
        if (Visibility == Visibility.Visible) Draw(place);
        return size;
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == VisibilityProperty) InvalidateArrange();  // a hidden one (gallery cards at rest) has not been drawn yet
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        InvalidateArrange();
    }

    private void Draw(Rect place)
    {
        double scale = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var now = (place.Size, scale, CornerRadius, Elevation);
        _sheet.Offset = (Vector)place.TopLeft;
        if (now == _drawn) return;
        _drawn = now;
        using var dc = _sheet.RenderOpen();
        int w = (int)Math.Round(place.Width * scale), h = (int)Math.Round(place.Height * scale);
        if (w < 2 || h < 2) return;
        var room = RoomOf(Elevation);
        int left = (int)Math.Ceiling(room.Left * scale), top = (int)Math.Ceiling(room.Top * scale), right = left, bottom = (int)Math.Ceiling(room.Bottom * scale);
        // inside the surface the corner still influences the edge up to here, only beyond that may it be stretched
        int inner = (int)Math.Ceiling((CornerRadius + Layers[Elevation].Max(l => l.Sigma * Reach + l.Drop)) * scale);
        bool wide = w > 2 * inner + 1, high = h > 2 * inner + 1;
        int sw = wide ? 2 * inner + 1 : w, sh = high ? 2 * inner + 1 : h;
        var parts = Parts(Elevation, sw, sh, CornerRadius, scale, () =>
        {
            int[] fromX = wide ? [0, left + inner, left + inner + 1, left + sw + right] : [0, left + sw + right];
            int[] fromY = high ? [0, top + inner, top + inner + 1, top + sh + bottom] : [0, top + sh + bottom];
            return (fromX, fromY);
        });
        int[] toX = wide ? [-left, inner, w - inner, w + right] : [-left, w + right];
        int[] toY = high ? [-top, inner, h - inner, h + bottom] : [-top, h + bottom];
        for (int y = 0; y + 1 < toY.Length; y++)
            for (int x = 0; x + 1 < toX.Length; x++)
            {
                if (wide && high && x == 1 && y == 1) continue;  // completely behind the surface
                dc.DrawImage(parts[y * (toX.Length - 1) + x], new Rect(new Point(toX[x] / scale, toY[y] / scale), new Point(toX[x + 1] / scale, toY[y + 1] / scale)));
            }
    }

    private static readonly Dictionary<(Elevation, int, int, double, double), BitmapSource[]> Known = [];

    /// <summary>The picture cut along the given lines, row by row. Every shape is computed only once.</summary>
    private static BitmapSource[] Parts(Elevation elevation, int w, int h, double radius, double scale, Func<(int[] X, int[] Y)> cuts)
    {
        var key = (elevation, w, h, radius, scale);
        if (Known.TryGetValue(key, out var known)) return known;
        if (Known.Count > 60) Known.Clear();  // small surfaces such as tooltips have a picture per size
        var picture = Picture(elevation, w, h, radius, scale);
        var (cx, cy) = cuts();
        var parts = new List<BitmapSource>();
        for (int y = 0; y + 1 < cy.Length; y++)
            for (int x = 0; x + 1 < cx.Length; x++)
            {
                // copied instead of a CroppedBitmap: scaling must not mix in the pixels next to the part
                int pw = cx[x + 1] - cx[x], ph = cy[y + 1] - cy[y];
                var pixels = new byte[pw * ph * 4];
                picture.CopyPixels(new Int32Rect(cx[x], cy[y], pw, ph), pixels, pw * 4, 0);
                var part = BitmapSource.Create(pw, ph, 96, 96, PixelFormats.Pbgra32, null, pixels, pw * 4);
                part.Freeze();
                parts.Add(part);
            }
        return Known[key] = [.. parts];
    }

    private static BitmapSource Picture(Elevation elevation, int w, int h, double radius, double scale)
    {
        var room = RoomOf(elevation);
        int left = (int)Math.Ceiling(room.Left * scale), top = (int)Math.Ceiling(room.Top * scale), bottom = (int)Math.Ceiling(room.Bottom * scale);
        int pw = w + 2 * left, ph = h + top + bottom;
        var light = new double[pw * ph];  // what the layers let through
        Array.Fill(light, 1);
        foreach (var layer in Layers[elevation])
        {
            var shade = Blur(Shape(pw, ph, left, top + layer.Drop * scale, w, h, Math.Min(radius * scale, Math.Min(w, h) / 2.0)), pw, ph, layer.Sigma * scale);
            for (int i = 0; i < light.Length; i++) light[i] *= 1 - shade[i] * layer.Alpha;
        }
        var pixels = new byte[pw * ph * 4];  // premultiplied black: only the opacity counts
        for (int i = 0; i < light.Length; i++) pixels[i * 4 + 3] = (byte)Math.Round((1 - light[i]) * 255);
        var picture = BitmapSource.Create(pw, ph, 96, 96, PixelFormats.Pbgra32, null, pixels, pw * 4);
        picture.Freeze();
        return picture;
    }

    /// <summary>Rounded rectangle with smooth edges, 0 to 1 per pixel.</summary>
    private static float[] Shape(int pw, int ph, double x, double y, double w, double h, double r)
    {
        var shape = new float[pw * ph];
        double cx = x + w / 2, cy = y + h / 2;
        for (int j = 0; j < ph; j++)
            for (int i = 0; i < pw; i++)
            {
                double dx = Math.Abs(i + 0.5 - cx) - w / 2 + r, dy = Math.Abs(j + 0.5 - cy) - h / 2 + r;
                double distance = dx > 0 && dy > 0 ? Math.Sqrt(dx * dx + dy * dy) - r : Math.Max(dx, dy) - r;
                shape[j * pw + i] = (float)Math.Clamp(0.5 - distance, 0, 1);
            }
        return shape;
    }

    /// <summary>Three passes of an average come very close to a bell curve and cost the same for any width.</summary>
    private static float[] Blur(float[] m, int w, int h, double sigma)
    {
        double r = (Math.Sqrt(4 * sigma * sigma + 1) - 1) / 2;
        int whole = (int)r;
        float part = (float)(r - whole), scale = (float)(1 / (2 * r + 1));
        int room = whole + 1;
        var line = new float[Math.Max(w, h) + 2 * room + 1];  // empty on both sides, so the ends need no special case
        void Pass(int start, int length, int step)
        {
            Array.Clear(line);
            for (int i = 0, at = start; i < length; i++, at += step) line[i + room] = m[at];
            float sum = 0;
            for (int i = room - whole; i <= room + whole; i++) sum += line[i];
            for (int i = 0, at = start; i < length; i++, at += step)
            {
                float left = line[i], right = line[i + 2 * room];
                m[at] = Math.Max(0, sum + part * (left + right)) * scale;
                sum += right - line[i + 1];
            }
        }
        for (int n = 0; n < 3; n++)
        {
            for (int y = 0; y < h; y++) Pass(y * w, w, 1);
            for (int x = 0; x < w; x++) Pass(x, h, w);
        }
        return m;
    }

    /// <summary>Only a picture: never catches the mouse.</summary>
    private sealed class Sheet : DrawingVisual
    {
        protected override HitTestResult? HitTestCore(PointHitTestParameters hitTestParameters) => null;
        protected override GeometryHitTestResult? HitTestCore(GeometryHitTestParameters hitTestParameters) => null;
    }
}

/// <summary>
/// Opens lists and menus flush with their button: same edge, always the same gap, above it if there is no room below.
/// The room for the shadow does not count, so it never shifts the surface.
/// </summary>
public static class DropDown
{
    public const double Gap = 6;

    /// <summary>Opened at the mouse, the corner of the menu sits at the pointer and not the corner of its shadow.</summary>
    public static double MouseX { get; } = 2 - SoftShadow.RoomOf(Elevation.Menu).Left;
    public static double MouseY { get; } = 2 - SoftShadow.RoomOf(Elevation.Menu).Top;
    public static double TipX { get; } = 8 - SoftShadow.RoomOf(Elevation.Tip).Left;
    public static double TipY { get; } = 4 - SoftShadow.RoomOf(Elevation.Tip).Top;

    /// <summary>On the Popup in a template: "Below" or "Above", with "Right" (right edges aligned) or "Center" behind it.</summary>
    public static readonly DependencyProperty PlaceProperty = DependencyProperty.RegisterAttached("Place", typeof(string), typeof(DropDown), new PropertyMetadata(null, (d, e) =>
    {
        if (d is not Popup popup || e.NewValue is not string place) return;
        popup.Placement = PlacementMode.Custom;
        popup.CustomPopupPlacementCallback = Callback(place, popup, () => popup.PlacementTarget ?? VisualTreeHelper.GetParent(popup) as UIElement);
        MenuSwitch.Add(popup);
    }));

    public static string? GetPlace(DependencyObject d) => (string?)d.GetValue(PlaceProperty);
    public static void SetPlace(DependencyObject d, string? value) => d.SetValue(PlaceProperty, value);

    /// <summary>For a menu that belongs to a button. Opened at the mouse it needs nothing of this.</summary>
    public static void Attach(ContextMenu menu, UIElement target, string place = "Below")
    {
        menu.PlacementTarget = target;
        menu.HorizontalOffset = menu.VerticalOffset = 0;  // the style moves menus at the mouse
        menu.Placement = PlacementMode.Custom;
        menu.CustomPopupPlacementCallback = Callback(place, menu, () => target);
    }

    /// <summary>Back to a menu that opens at the mouse.</summary>
    public static void Detach(ContextMenu menu)
    {
        foreach (var p in new[] { ContextMenu.PlacementTargetProperty, ContextMenu.PlacementProperty, ContextMenu.HorizontalOffsetProperty, ContextMenu.VerticalOffsetProperty, ContextMenu.CustomPopupPlacementCallbackProperty })
            menu.ClearValue(p);
    }

    private static CustomPopupPlacementCallback Callback(string place, DependencyObject owner, Func<UIElement?> target) => (popup, anchor, _) =>
    {
        // sizes arrive in pixels, the target may in addition be zoomed
        double scale = target() is { } t ? VisualTreeHelper.GetDpi(t).PixelsPerDip : 1;
        var rim = SoftShadow.RoomOf(Elevation.Menu);
        double x = place.EndsWith("Right", StringComparison.Ordinal) ? anchor.Width - popup.Width + rim.Right * scale
            : place.EndsWith("Center", StringComparison.Ordinal) ? (anchor.Width - popup.Width) / 2 : -rim.Left * scale;
        var below = new CustomPopupPlacement(new Point(x, anchor.Height + (Gap - rim.Top) * scale), PopupPrimaryAxis.Horizontal);
        var above = new CustomPopupPlacement(new Point(x, -popup.Height + (rim.Bottom - Gap) * scale), PopupPrimaryAxis.Horizontal);
        return place.StartsWith("Above", StringComparison.Ordinal) ? [above, below] : [below, above];
    };
}
