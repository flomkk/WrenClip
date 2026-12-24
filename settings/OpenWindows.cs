// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace WrenClip.Settings;

/// <summary>An entry of the window list. Handle 0 = the program is not open right now.</summary>
internal sealed class WindowEntry : INotifyPropertyChanged
{
    private string _title = "";
    private ImageSource? _icon;

    public IntPtr Handle { get; init; }
    public string Exe { get; init; } = "";
    public string Path { get; init; } = "";
    /// <summary>Offer from the search box: take exactly this typed program.</summary>
    public bool IsOffer { get; init; }
    public string Glyph => IsOffer ? "\uE710" : "\uE7FC";

    public string Title
    {
        get => _title;
        set => Set(ref _title, value, nameof(Title));
    }

    public ImageSource? Icon
    {
        get => _icon;
        set => Set(ref _icon, value, nameof(Icon));
    }

    public override string ToString() => Title + ", " + Exe;  // for screen readers

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Set<T>(ref T field, T value, string name)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

/// <summary>
/// The open windows, by the same rules as in the core (CaptureTarget.cpp). As there, without OpenProcess and without sending a
/// message to a foreign window: Windows gives title and program path this way too (anti-cheat).
/// </summary>
internal static class OpenWindows
{
    private static readonly Dictionary<string, Task<ImageSource?>> Icons = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>All capturable windows, topmost first.</summary>
    public static List<WindowEntry> All()
    {
        var list = new List<WindowEntry>();
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || GetAncestor(hwnd, 2) != hwnd || (GetWindowLongPtr(hwnd, -20) & 0x80) != 0) return true;  // WS_EX_TOOLWINDOW
            var title = new StringBuilder(512);
            if (GetWindowText(hwnd, title, title.Capacity) == 0) return true;
            if (DwmGetWindowAttribute(hwnd, 14, out int cloaked, 4) == 0 && cloaked != 0) return true;  // invisible UWP shell
            string path = PathOf(hwnd);
            list.Add(new WindowEntry { Handle = hwnd, Title = title.ToString(), Path = path, Exe = System.IO.Path.GetFileName(path) });
            return true;
        }, IntPtr.Zero);
        return list;
    }

    /// <summary>Which window the core would capture with these details (same order of precedence as ResolveTarget).</summary>
    public static WindowEntry? Match(IEnumerable<WindowEntry> windows, string exe, string title)
    {
        bool TitleFits(WindowEntry w) => title.Length > 0 && w.Title.Contains(title, StringComparison.OrdinalIgnoreCase);
        var open = windows.Where(w => w.Handle != IntPtr.Zero);
        if (exe.Length == 0) return open.FirstOrDefault(TitleFits);
        return open.Where(w => string.Equals(w.Exe, exe, StringComparison.OrdinalIgnoreCase))
                   .OrderByDescending(w => !IsIconic(w.Handle)).ThenByDescending(TitleFits).ThenByDescending(w => Area(w.Handle)).FirstOrDefault();
    }

    public static bool IsMinimized(IntPtr hwnd) => IsIconic(hwnd);

    /// <summary>Icon from the program file, read only once per file.</summary>
    public static async void LoadIcon(WindowEntry entry)
    {
        if (entry.Path.Length == 0) return;
        if (!Icons.TryGetValue(entry.Path, out var icon)) Icons[entry.Path] = icon = Task.Run(() => ReadIcon(entry.Path));
        entry.Icon = await icon;
    }

    private static ImageSource? ReadIcon(string path)
    {
        try
        {
            var icons = new IntPtr[1];
            if (PrivateExtractIcons(DosPath(path), 0, 32, 32, icons, null, 1, 0) is 0 or uint.MaxValue || icons[0] == IntPtr.Zero) return null;
            try
            {
                var image = Imaging.CreateBitmapSourceFromHIcon(icons[0], Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                image.Freeze();
                return image;
            }
            finally
            {
                DestroyIcon(icons[0]);
            }
        }
        catch (Exception ex)  // catch everything: otherwise the exception would end up in LoadIcon (async void) and terminate the program
        {
            DebugLog.Write("WARN", "Program icon failed: " + DebugLog.Msg(ex));
            return null;  // then the generic icon stays
        }
    }

    /// <summary>\Device\HarddiskVolume3\… → C:\…, network paths → \\Server\Share.</summary>
    private static string DosPath(string path)
    {
        if (path.StartsWith(@"\Device\Mup\", StringComparison.OrdinalIgnoreCase)) return @"\\" + path[12..];
        foreach (string drive in Environment.GetLogicalDrives())
        {
            var device = new StringBuilder(260);
            if (QueryDosDevice(drive[..2], device, device.Capacity) != 0 && path.StartsWith(device + "\\", StringComparison.OrdinalIgnoreCase))
                return drive[..2] + path[device.Length..];
        }
        return path;
    }

    private static string PathOf(IntPtr hwnd)
    {
        if (GetWindowThreadProcessId(hwnd, out uint pid) == 0 || pid == 0) return "";
        IntPtr buffer = Marshal.AllocHGlobal(2048);
        try
        {
            var info = new ProcessIdInformation { ProcessId = (nint)pid, MaximumLength = 2048, Buffer = buffer };
            if (NtQuerySystemInformation(88, ref info, Marshal.SizeOf<ProcessIdInformation>(), IntPtr.Zero) < 0) return "";
            return Marshal.PtrToStringUni(buffer, info.Length / 2);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static long Area(IntPtr hwnd)
    {
        RECT r;
        if (IsIconic(hwnd))  // when minimized, the size after restoring counts, as in the core
        {
            var placement = new WINDOWPLACEMENT { Length = Marshal.SizeOf<WINDOWPLACEMENT>() };
            if (!GetWindowPlacement(hwnd, ref placement)) return 0;
            r = placement.Normal;
        }
        else if (DwmGetWindowAttribute(hwnd, 9, out r, 16) != 0 && !GetWindowRect(hwnd, out r)) return 0;
        return Math.Max(0L, r.Right - r.Left) * Math.Max(0, r.Bottom - r.Top);
    }

    private delegate bool WindowProc(IntPtr hwnd, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessIdInformation
    {
        public nint ProcessId;
        public ushort Length, MaximumLength;  // as in UNICODE_STRING, in bytes
        public IntPtr Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPLACEMENT
    {
        public int Length, Flags, ShowCmd, MinX, MinY, MaxX, MaxY;
        public RECT Normal;
    }

    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowProc proc, IntPtr data);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] private static extern bool GetWindowPlacement(IntPtr hwnd, ref WINDOWPLACEMENT placement);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtr(IntPtr hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "GetWindowTextW", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int max);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll", EntryPoint = "PrivateExtractIconsW", CharSet = CharSet.Unicode)] private static extern uint PrivateExtractIcons(string file, int index, int cx, int cy, IntPtr[] icons, uint[]? ids, uint count, uint flags);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
    [DllImport("kernel32.dll", EntryPoint = "QueryDosDeviceW", CharSet = CharSet.Unicode)] private static extern uint QueryDosDevice(string name, StringBuilder target, int max);
    [DllImport("ntdll.dll")] private static extern int NtQuerySystemInformation(int kind, ref ProcessIdInformation info, int size, IntPtr returned);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out RECT value, int size);
}
