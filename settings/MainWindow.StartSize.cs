// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace WrenClip.Settings;

// Size of the window when it opens: always on the main screen and in a size that fits it, a fixed size looks lost on a big one
public partial class MainWindow
{
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (WindowStartupLocation != WindowStartupLocation.CenterScreen) return;  // started again at its old place (--bounds)
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(MonitorFromPoint(0, 1), ref info)) return;  // the main screen contains the point 0,0
        // Windows creates the window where the mouse is. Move it over first: the main screen may have a different scaling
        SetWindowPos(new WindowInteropHelper(this).Handle, IntPtr.Zero, info.Work.Left, info.Work.Top, 0, 0, 0x0001 | 0x0004 | 0x0010);  // NOSIZE, NOZORDER, NOACTIVATE
        double dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        var work = new Rect(info.Work.Left / dpi, info.Work.Top / dpi, (info.Work.Right - info.Work.Left) / dpi, (info.Work.Bottom - info.Work.Top) / dpi);
        Rect start = StartBounds(work);
        MinWidth = Math.Min(MinWidth, work.Width);
        MinHeight = Math.Min(MinHeight, work.Height);
        (Width, Height, Left, Top) = (start.Width, start.Height, start.Left, start.Top);
    }

    /// <summary>72 % of the width in 16:10, at least 1280x800. A small screen always keeps an edge around the window.</summary>
    internal static Rect StartBounds(Rect work)
    {
        double height = Math.Min(Math.Max(800, work.Width * 0.72 / 1.6), work.Height * 0.94);
        double width = Math.Min(Math.Max(1280, Math.Min(work.Width * 0.72, height * 1.6)), work.Width * 0.94);
        width = Math.Min(work.Width, Math.Max(1040, Math.Round(width)));
        height = Math.Min(work.Height, Math.Max(640, Math.Round(height)));
        return new Rect(Math.Round(work.Left + (work.Width - width) / 2), Math.Round(work.Top + (work.Height - height) / 2), width, height);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Edges { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public Edges Screen, Work;
        public int Flags;
    }

    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(long point, int flags);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
}
