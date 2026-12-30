// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace WrenClip.Settings;

// The window always opens in the middle of the main screen. Its size is the one in MainWindow.xaml, only a small screen makes it smaller
public partial class MainWindow
{
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (WindowStartupLocation == WindowStartupLocation.CenterScreen) PlaceOnMainScreen();  // otherwise started again at its old place (--bounds)
    }

    private void PlaceOnMainScreen()
    {
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(MonitorFromPoint(0, 1), ref info)) return;  // the main screen contains the point 0,0
        // Windows creates the window where the mouse is. Move it over first: the main screen may have a different scaling
        SetWindowPos(new WindowInteropHelper(this).Handle, IntPtr.Zero, info.Work.Left, info.Work.Top, 0, 0, 0x0001 | 0x0004 | 0x0010);  // NOSIZE, NOZORDER, NOACTIVATE
        double dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        var work = new Rect(info.Work.Left / dpi, info.Work.Top / dpi, (info.Work.Right - info.Work.Left) / dpi, (info.Work.Bottom - info.Work.Top) / dpi);
        Rect start = StartBounds(work, _openSize.Width, _openSize.Height);
        MinWidth = Math.Min(MinWidth, work.Width);
        MinHeight = Math.Min(MinHeight, work.Height);
        (Width, Height, Left, Top) = (start.Width, start.Height, start.Left, start.Top);
    }

    /// <summary>The given size in the middle of the work area, never larger than it.</summary>
    internal static Rect StartBounds(Rect work, double width, double height)
    {
        width = Math.Min(width, work.Width);
        height = Math.Min(height, work.Height);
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
