// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace WrenClip.Settings;

/// <summary>
/// Live preview of another window, drawn by Windows itself as in the taskbar (DWM). The program behind it
/// notices nothing of this. Windows paints the preview over our window, so here it is limited to the visible part of the
/// scroll area and hidden under dialogs.
/// </summary>
public sealed class WindowPreview : FrameworkElement
{
    // page and dialogs move when appearing without WPF reporting a layout
    private readonly DispatcherTimer _follow = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(60) };
    private IntPtr _source, _thumb;
    private PROPERTIES _shown;

    public WindowPreview()
    {
        _follow.Tick += (_, _) => Place();
        LayoutUpdated += (_, _) => { if (_thumb != IntPtr.Zero) Place(); };
        IsVisibleChanged += (_, _) => Renew();
        Unloaded += (_, _) => Release();
    }

    /// <summary>The window shown, 0 = none.</summary>
    internal IntPtr Source
    {
        get => _source;
        set
        {
            // same window, but no preview (Windows rejected it): try again on the next assignment
            if (_source == value && (_thumb != IntPtr.Zero || value == IntPtr.Zero)) return;
            _source = value;
            Renew();
        }
    }

    /// <summary>true if Windows is currently drawing the preview.</summary>
    internal bool IsLive => _thumb != IntPtr.Zero && _shown.Visible != 0;

    private void Renew()
    {
        Release();
        if (_source == IntPtr.Zero || !IsVisible || Window.GetWindow(this) is not { } window) return;
        if (DwmRegisterThumbnail(new WindowInteropHelper(window).Handle, _source, out _thumb) != 0)
        {
            _thumb = IntPtr.Zero;
            return;
        }
        _follow.Start();
        Place();
    }

    private void Release()
    {
        _follow.Stop();
        if (_thumb != IntPtr.Zero) DwmUnregisterThumbnail(_thumb);
        _thumb = IntPtr.Zero;
        _shown = default;
    }

    private void Place()
    {
        if (_thumb == IntPtr.Zero) return;
        // hardly anything moves in the background, so a calmer interval is enough
        var pace = TimeSpan.FromMilliseconds(Window.GetWindow(this)?.IsActive == true ? 60 : 250);
        if (_follow.Interval != pace) _follow.Interval = pace;
        var p = new PROPERTIES { Flags = 0x1F, Opacity = 255 };  // destination, source rect, opacity, visible, client area only
        if (!AppDialog.IsOpen && Fit(out Rect whole, out Rect seen, out Size size))
        {
            p.Visible = 1;
            p.To = Pixels(seen, 1, 1, default);
            p.From = Pixels(seen, size.Width / whole.Width, size.Height / whole.Height, whole.TopLeft);
        }
        if (p.Equals(_shown)) return;
        if (DwmUpdateThumbnailProperties(_thumb, ref p) != 0) Release();  // window closed
        else _shown = p;
    }

    /// <summary>whole = fitted preview, seen = its visible part, both in pixels of our window. false = nothing to see.</summary>
    private bool Fit(out Rect whole, out Rect seen, out Size size)
    {
        whole = seen = default;
        size = default;
        if (DwmQueryThumbnailSourceSize(_thumb, out SIZE s) != 0 || s.Width <= 0 || s.Height <= 0) return false;
        if (PresentationSource.FromVisual(this) is not HwndSource { RootVisual: Visual root, CompositionTarget: { } target } || !IsAncestor(root)) return false;
        size = new Size(s.Width, s.Height);
        double k = Math.Min(ActualWidth / s.Width, ActualHeight / s.Height);
        var inside = new Rect((ActualWidth - s.Width * k) / 2, (ActualHeight - s.Height * k) / 2, s.Width * k, s.Height * k);
        whole = Rect.Transform(TransformToAncestor(root).TransformBounds(inside), target.TransformToDevice);
        seen = whole;
        for (DependencyObject? up = this; up != null; up = VisualTreeHelper.GetParent(up))
            if (up is ScrollContentPresenter view)
                seen.Intersect(Rect.Transform(view.TransformToAncestor(root).TransformBounds(new Rect(view.RenderSize)), target.TransformToDevice));
        return !seen.IsEmpty && seen.Width >= 1 && seen.Height >= 1;
    }

    private bool IsAncestor(Visual root) => root.IsAncestorOf(this);

    private static OpenWindows.RECT Pixels(Rect r, double kx, double ky, Point origin) => new()
    {
        Left = (int)Math.Round((r.Left - origin.X) * kx),
        Top = (int)Math.Round((r.Top - origin.Y) * ky),
        Right = (int)Math.Round((r.Right - origin.X) * kx),
        Bottom = (int)Math.Round((r.Bottom - origin.Y) * ky),
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE { public int Width, Height; }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct PROPERTIES
    {
        public int Flags;
        public OpenWindows.RECT To, From;
        public byte Opacity;
        public int Visible, ClientOnly;
    }

    [DllImport("dwmapi.dll")] private static extern int DwmRegisterThumbnail(IntPtr to, IntPtr from, out IntPtr thumb);
    [DllImport("dwmapi.dll")] private static extern int DwmUnregisterThumbnail(IntPtr thumb);
    [DllImport("dwmapi.dll")] private static extern int DwmQueryThumbnailSourceSize(IntPtr thumb, out SIZE size);
    [DllImport("dwmapi.dll")] private static extern int DwmUpdateThumbnailProperties(IntPtr thumb, ref PROPERTIES properties);
}
