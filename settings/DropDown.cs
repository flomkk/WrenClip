// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;

namespace WrenClip.Settings;

/// <summary>
/// Places everything that opens: lists, menus, context menus, tooltips. Nothing ever leaves the window it belongs to, not even its shadow.
/// At a button: same edge, always the same gap, on the other side if there is no room. Too long for both sides: the list becomes shorter and scrolls.
/// The room for the shadow does not count, so it never shifts the surface. All positions here are pixels on the screen.
/// </summary>
public static class DropDown
{
    public const double Gap = 6;
    /// <summary>Distance to the edge of the window.</summary>
    private const double Edge = 8;
    /// <summary>A list never gets shorter than this, it rather covers its button.</summary>
    private const double Shortest = 140;

    /// <summary>Where the mouse is. Replaceable for tests.</summary>
    internal static Func<Point> Pointer { get; set; } = () => GetCursorPos(out var p) ? new Point(p.X, p.Y) : default;

    /// <summary>The mouse when a menu or tooltip opened: it stays there, even if its content changes later.</summary>
    private static readonly ConditionalWeakTable<DependencyObject, object> OpenedAt = [];

    static DropDown()
    {
        // Menus that place themselves: cut, copy and paste in text fields, tooltips opened with the keyboard
        EventManager.RegisterClassHandler(typeof(ContextMenu), ContextMenu.OpenedEvent, new RoutedEventHandler((s, _) => KeepInside((FrameworkElement)s)));
        EventManager.RegisterClassHandler(typeof(ToolTip), ToolTip.OpenedEvent, new RoutedEventHandler((s, _) => KeepInside((FrameworkElement)s)));
    }

    /// <summary>On the Popup in a template: "Below" or "Above", with "Right" (right edges aligned) or "Center" behind it.</summary>
    public static readonly DependencyProperty PlaceProperty = DependencyProperty.RegisterAttached("Place", typeof(string), typeof(DropDown), new PropertyMetadata(null, (d, e) =>
    {
        if (d is not Popup popup || e.NewValue is not string place) return;
        popup.Placement = PlacementMode.Custom;
        popup.CustomPopupPlacementCallback = AtTarget(place, popup);
        MenuSwitch.Add(popup);
    }));

    public static string? GetPlace(DependencyObject d) => (string?)d.GetValue(PlaceProperty);
    public static void SetPlace(DependencyObject d, string? value) => d.SetValue(PlaceProperty, value);

    /// <summary>In the style of context menus and tooltips: they open at the mouse, unless they belong to a button.</summary>
    public static readonly DependencyProperty AtMouseProperty = DependencyProperty.RegisterAttached("AtMouse", typeof(bool), typeof(DropDown), new PropertyMetadata(false, (d, e) =>
    {
        if (e.NewValue is true && d.ReadLocalValue(PlacementOf(d)) == DependencyProperty.UnsetValue) Follow(d);
    }));

    public static bool GetAtMouse(DependencyObject d) => (bool)d.GetValue(AtMouseProperty);
    public static void SetAtMouse(DependencyObject d, bool value) => d.SetValue(AtMouseProperty, value);

    private static DependencyProperty PlacementOf(DependencyObject d) => d is ToolTip ? ToolTip.PlacementProperty : ContextMenu.PlacementProperty;

    private static void Follow(DependencyObject owner)
    {
        owner.SetValue(PlacementOf(owner), PlacementMode.Custom);
        owner.SetValue(owner is ToolTip ? ToolTip.CustomPopupPlacementCallbackProperty : ContextMenu.CustomPopupPlacementCallbackProperty, AtPointer(owner));
        BindingOperations.SetBinding(owner, IsOpenProperty, new Binding("IsOpen") { RelativeSource = RelativeSource.Self, Mode = BindingMode.OneWay });
    }

    /// <summary>Follows IsOpen. The Closed event comes only after fading out: a quick second right-click would get the old position.</summary>
    private static readonly DependencyProperty IsOpenProperty = DependencyProperty.RegisterAttached("IsOpen", typeof(bool), typeof(DropDown), new PropertyMetadata(false, (d, e) =>
    {
        if (e.NewValue is false) OpenedAt.Remove(d);
    }));

    /// <summary>For a menu that belongs to a button. Opened at the mouse it needs nothing of this.</summary>
    public static void Attach(ContextMenu menu, UIElement target, string place = "Below")
    {
        menu.PlacementTarget = target;
        SetPlace(menu, place);
        menu.Placement = PlacementMode.Custom;
        menu.CustomPopupPlacementCallback = AtTarget(place, menu);
    }

    /// <summary>Back to a menu that opens at the mouse.</summary>
    public static void Detach(ContextMenu menu)
    {
        menu.ClearValue(ContextMenu.PlacementTargetProperty);
        menu.ClearValue(PlaceProperty);
        Follow(menu);
    }

    // ---------- size ----------

    /// <summary>The largest surface that still fits into the window, for the shadow around it. Asked while measuring, so nothing jumps afterwards.</summary>
    internal static Size Room(SoftShadow shadow)
    {
        var none = new Size(double.PositiveInfinity, double.PositiveInfinity);
        DependencyObject? owner = shadow.Parent is Popup popup ? popup : shadow.TemplatedParent as Control;
        if (owner is not (Popup or ContextMenu or ToolTip) || Target(owner) is not { } target || Space(target, null, Dpi(target) * Zoom(target)) is not { } at) return none;
        var free = Free(at, Rim(owner, at.Scale));
        double high = free.Height;
        // Only lists and menus can scroll; everything else may cover its button if the window is that small
        if (GetPlace(owner) != null && (owner is ContextMenu || shadow.TemplatedParent is ComboBox))
        {
            double gap = Gap * at.Scale;
            double side = Math.Max(free.Bottom - at.Anchor.Bottom - gap, at.Anchor.Top - gap - free.Top);
            high = Math.Min(high, Math.Max(side, Shortest * at.Scale));
        }
        return new Size(free.Width / at.Scale, high / at.Scale);
    }

    // ---------- position ----------

    private static CustomPopupPlacementCallback AtTarget(string place, DependencyObject owner) => (popup, anchor, _) =>
    {
        var target = Target(owner);
        double scale = ScaleOf(owner, target, popup);
        var rim = Rim(owner, scale);
        double w = popup.Width - rim.Left - rim.Right, h = popup.Height - rim.Top - rim.Bottom, gap = Gap * scale;
        double x = place.EndsWith("Right", StringComparison.Ordinal) ? anchor.Width - w : place.EndsWith("Center", StringComparison.Ordinal) ? (anchor.Width - w) / 2 : 0;
        bool up = place.StartsWith("Above", StringComparison.Ordinal);
        if (target == null || Space(target, null, scale) is not { } at) return [At(x - rim.Left, (up ? -h - gap : anchor.Height + gap) - rim.Top)];

        var free = Free(at, rim);
        double below = free.Bottom - at.Anchor.Bottom - gap, above = at.Anchor.Top - gap - free.Top;
        // half a pixel of tolerance: the popup rounds its size up
        up = up ? above >= h - 0.5 || (below < h - 0.5 && above >= below) : below < h - 0.5 && (above >= h - 0.5 || above > below);
        // a button closer to the edge than the distance keeps its menu flush
        double left = Math.Min(free.Left, Math.Max(at.Window.Left, at.Anchor.Left)), right = Math.Max(free.Right, Math.Min(at.Window.Right, at.Anchor.Right));
        var surface = new Point(Within(at.Anchor.Left + x, w, left, right),
            Within(up ? at.Anchor.Top - gap - h : at.Anchor.Bottom + gap, h, free.Top, free.Bottom));
        return [Put(owner, surface, popup, rim, at)];
    };

    private static CustomPopupPlacementCallback AtPointer(DependencyObject owner) => (popup, anchor, _) =>
    {
        bool tip = owner is ToolTip;
        var target = Target(owner);
        double scale = ScaleOf(owner, target, popup);
        var rim = Rim(owner, scale);
        if (target == null) return [At(-rim.Left, anchor.Height - rim.Top)];
        if (!OpenedAt.TryGetValue(owner, out var stored)) OpenedAt.Add(owner, stored = Pointer());
        var mouse = (Point)stored;
        if (Space(target, mouse, scale) is not { } at) return [At(-rim.Left, anchor.Height - rim.Top)];
        // Opened with the keyboard, the mouse is somewhere else
        if (!Rect.Inflate(at.Anchor, 1, 1).Contains(mouse)) mouse = new Point(at.Anchor.Left + at.Anchor.Width / 2, at.Anchor.Top + at.Anchor.Height / 2);

        double w = popup.Width - rim.Left - rim.Right, h = popup.Height - rim.Top - rim.Bottom;
        var free = Free(at, rim);
        // A tooltip starts below the pointer, a menu with its corner at the tip of the pointer
        double x = mouse.X + (tip ? 8 : 2) * scale, y = mouse.Y + (tip ? 25 * SystemParameters.CursorHeight / 32 : 2) * scale;
        if (!tip && x + w > free.Right) x = mouse.X - 2 * scale - w;
        if (y + h > free.Bottom) y = mouse.Y - (tip ? 6 : 2) * scale - h;
        var surface = new Point(Within(x, w, free.Left, free.Right), Within(y, h, free.Top, free.Bottom));
        return [Put(owner, surface, popup, rim, at)];
    };

    private static double Within(double start, double length, double from, double to) => Math.Max(from, Math.Min(start, to - length));

    private static CustomPopupPlacement At(double x, double y) => new(new Point(x, y), PopupPrimaryAxis.None);

    private static CustomPopupPlacement Put(DependencyObject owner, Point surface, Size popup, Thickness rim, Place at)
    {
        var corner = new Point(surface.X - rim.Left, surface.Y - rim.Top);
        CutShadow(Shadow(owner), new Rect(corner, popup), at);
        return At(corner.X - at.Anchor.Left, corner.Y - at.Anchor.Top);
    }

    /// <summary>The shadow ends at the edge of the window too.</summary>
    private static void CutShadow(UIElement? shadow, Rect popup, Place at)
    {
        if (shadow == null) return;
        if (at.Window.Contains(popup))
        {
            if (shadow.Clip != null) shadow.Clip = null;
            return;
        }
        var seen = Rect.Intersect(popup, at.Window);
        if (seen.IsEmpty) return;
        shadow.Clip = new RectangleGeometry(new Rect((seen.X - popup.X) / at.Scale, (seen.Y - popup.Y) / at.Scale, seen.Width / at.Scale, seen.Height / at.Scale));
    }

    /// <summary>Moves something that placed itself back into the window.</summary>
    private static void KeepInside(FrameworkElement owner)
    {
        var mode = (PlacementMode)owner.GetValue(PlacementOf(owner));
        if (mode is PlacementMode.MousePoint or PlacementMode.Mouse) Follow(owner);  // text fields reset their menu on every opening; it moves right away
        if (mode is PlacementMode.Custom or PlacementMode.MousePoint or PlacementMode.Mouse) return;
        if (Target(owner) is not { } target || Space(target, null, Dpi(target)) is not { } at || PresentationSource.FromVisual(owner) == null) return;
        var rim = Rim(owner, at.Scale);
        var popup = ScreenRect(owner);
        double w = Math.Max(0, popup.Width - rim.Left - rim.Right), h = Math.Max(0, popup.Height - rim.Top - rim.Bottom);
        var free = Free(at, rim);
        double x = Within(popup.X + rim.Left, w, free.Left, free.Right) - rim.Left;
        double y = Within(popup.Y + rim.Top, h, free.Top, free.Bottom) - rim.Top;
        CutShadow(Shadow(owner), new Rect(x, y, popup.Width, popup.Height), at);
        bool tip = owner is ToolTip;
        void Shift(DependencyProperty p, double pixels)
        {
            if (Math.Abs(pixels) >= 0.5) owner.SetCurrentValue(p, (double)owner.GetValue(p) + pixels / at.Scale);
        }
        Shift(tip ? ToolTip.HorizontalOffsetProperty : ContextMenu.HorizontalOffsetProperty, x - popup.X);
        Shift(tip ? ToolTip.VerticalOffsetProperty : ContextMenu.VerticalOffsetProperty, y - popup.Y);
    }

    /// <summary>A popup that found its own place inside the window: only its shadow is left to cut.</summary>
    internal static void CutShadow(Popup popup, FrameworkElement content)
    {
        if (Target(popup) is not { } target || Space(target, null, Dpi(target)) is not { } at || PresentationSource.FromVisual(content) == null) return;
        if (VisualTreeHelper.GetChildrenCount(content) == 0) return;
        for (DependencyObject o = VisualTreeHelper.GetChild(content, 0); ; o = VisualTreeHelper.GetChild(o, 0))
        {
            if (o is SoftShadow shadow) CutShadow(shadow, ScreenRect(shadow), at);
            if (o is SoftShadow || VisualTreeHelper.GetChildrenCount(o) == 0) return;
        }
    }

    // ---------- where things are ----------

    /// <summary>Screen is empty if the window is not on any screen.</summary>
    private sealed record Place(Rect Window, Rect Anchor, Rect Screen, double Scale);

    /// <summary>Where a surface may be. At the edge of the screen its shadow needs room too: Windows would push the whole popup back otherwise.</summary>
    private static Rect Free(Place at, Thickness rim)
    {
        double edge = Edge * at.Scale;
        double left = at.Window.Left + edge, top = at.Window.Top + edge, right = at.Window.Right - edge, bottom = at.Window.Bottom - edge;
        if (!at.Screen.IsEmpty)
        {
            left = Math.Max(left, at.Screen.Left + rim.Left);
            top = Math.Max(top, at.Screen.Top + rim.Top);
            right = Math.Min(right, at.Screen.Right - rim.Right);
            bottom = Math.Min(bottom, at.Screen.Bottom - rim.Bottom);
        }
        return new Rect(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));
    }

    private static UIElement? Target(DependencyObject owner) => owner switch
    {
        Popup p => p.PlacementTarget ?? VisualTreeHelper.GetParent(p) as UIElement,
        ContextMenu m => m.PlacementTarget,
        ToolTip t => t.PlacementTarget,
        _ => null,
    };

    private static SoftShadow? Shadow(DependencyObject owner) => owner is Popup p ? p.Child as SoftShadow
        : VisualTreeHelper.GetChildrenCount(owner) > 0 ? VisualTreeHelper.GetChild(owner, 0) as SoftShadow : null;

    private static Thickness Rim(DependencyObject owner, double scale)
    {
        if (Shadow(owner) is not { Room: true } shadow) return default;
        var r = SoftShadow.RoomOf(shadow.Elevation);
        return new Thickness(r.Left * scale, r.Top * scale, r.Right * scale, r.Bottom * scale);
    }

    /// <summary>The visible part of the window around the target. A window that hangs over the edge of the screen counts only as far as it is seen.</summary>
    private static Place? Space(UIElement target, Point? near, double scale)
    {
        if (PresentationSource.FromVisual(target) == null || WindowOf(target)?.Content is not UIElement content || PresentationSource.FromVisual(content) == null) return null;
        Rect window = ScreenRect(content), anchor = ScreenRect(target), screen = Rect.Empty;
        var middle = near ?? new Point(anchor.X + anchor.Width / 2, anchor.Y + anchor.Height / 2);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (GetMonitorInfo(MonitorFromPoint(new Spot { X = (int)middle.X, Y = (int)middle.Y }, 2), ref info))
        {
            var area = info.Work.Contains(middle) ? info.Work.ToRect() : info.Monitor.ToRect();
            var seen = Rect.Intersect(window, area);
            if (!seen.IsEmpty && seen.Contains(middle)) (window, screen) = (seen, area);
        }
        return new Place(window, anchor, screen, scale);
    }

    private static double Dpi(UIElement target) => VisualTreeHelper.GetDpi(target).PixelsPerDip;

    /// <summary>How much the page around the target is enlarged or reduced (the setup grows with the window).</summary>
    private static double Zoom(UIElement target)
    {
        double width = target.RenderSize.Width * Dpi(target);
        return PresentationSource.FromVisual(target) != null && width > 0 && ScreenRect(target).Width is > 0 and var seen ? seen / width : 1;
    }

    /// <summary>Pixels per unit inside the popup. WPF zooms a list together with the page around its button, so the shadow shrinks or grows too.</summary>
    private static double ScaleOf(DependencyObject owner, UIElement? target, Size popup)
    {
        if (target == null) return 1;
        double dpi = Dpi(target), zoomed = dpi * Zoom(target);
        if (Shadow(owner) is not { DesiredSize.Width: > 0 } shadow) return dpi;
        double real = popup.Width / shadow.DesiredSize.Width;
        return Math.Abs(real - zoomed) < Math.Abs(real - dpi) ? zoomed : dpi;
    }

    private static Rect ScreenRect(UIElement e) => new(e.PointToScreen(default), e.PointToScreen(new Point(e.RenderSize.Width, e.RenderSize.Height)));

    /// <summary>The window of an element, also from inside an open menu.</summary>
    private static Window? WindowOf(DependencyObject start)
    {
        for (DependencyObject? o = start; o != null;)
        {
            if (Window.GetWindow(o) is { } window) return window;
            o = o switch
            {
                Popup { PlacementTarget: { } t } => t,
                ContextMenu { PlacementTarget: { } t } => t,
                _ => LogicalTreeHelper.GetParent(o) ?? (o is Visual ? VisualTreeHelper.GetParent(o) : null) ?? (o as FrameworkElement)?.TemplatedParent,
            };
        }
        return null;
    }

    [StructLayout(LayoutKind.Sequential)] private struct Spot { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct Box
    {
        public int Left, Top, Right, Bottom;
        public readonly Rect ToRect() => new(Left, Top, Right - Left, Bottom - Top);
        public readonly bool Contains(Point p) => ToRect().Contains(p);
    }
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo { public int Size; public Box Monitor, Work; public int Flags; }

    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Spot point);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(Spot point, int flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
}
