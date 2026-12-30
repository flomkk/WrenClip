// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace WrenClip.Settings;

// Size of the window when it opens: it follows the screen it appears on, a fixed size looks lost on a big one
public partial class MainWindow
{
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (WindowStartupLocation != WindowStartupLocation.CenterScreen) return;  // started again at its old place (--bounds)
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(MonitorFromWindow(new WindowInteropHelper(this).Handle, 2), ref info)) return;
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

    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr window, int flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
}
