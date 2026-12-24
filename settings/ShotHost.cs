// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace WrenClip.Settings;

/// <summary>A frozen monitor, coordinates in physical pixels of the virtual desktop.</summary>
internal sealed record ShotScreen(Int32Rect Bounds, bool Primary);

/// <summary>Job from the core (src/output/ScreenFreeze.cpp): all monitors in one image.</summary>
internal sealed class ShotRequest
{
    public required string Mode { get; init; }  // region | last | window
    public required string Source { get; init; }
    public required Int32Rect Bounds { get; init; }
    public required IReadOnlyList<ShotScreen> Screens { get; init; }
    public required BitmapSource Image { get; init; }
    public required byte[] Pixels { get; init; }  // BGRA, for magnifier and color value
    public Int32Rect? Window { get; init; }

    /// <summary>Reads the job and deletes its files, even if it is not readable.</summary>
    public static ShotRequest Load(string manifest)
    {
        string folder = Path.GetDirectoryName(manifest)!;
        var files = new List<string> { manifest };
        try
        {
            JsonNode root = JsonNode.Parse(File.ReadAllText(manifest)) ?? throw new InvalidDataException();
            var parts = new List<(ShotScreen Screen, string File)>();
            foreach (JsonNode? node in root["screens"]!.AsArray())
            {
                string file = Path.Combine(folder, Path.GetFileName((string)node!["file"]!));
                files.Add(file);
                parts.Add((new ShotScreen(new Int32Rect((int)node["x"]!, (int)node["y"]!, (int)node["width"]!, (int)node["height"]!), (bool)node["primary"]!), file));
            }
            int left = parts.Min(p => p.Screen.Bounds.X), top = parts.Min(p => p.Screen.Bounds.Y);
            int width = parts.Max(p => p.Screen.Bounds.X + p.Screen.Bounds.Width) - left, height = parts.Max(p => p.Screen.Bounds.Y + p.Screen.Bounds.Height) - top;
            byte[] pixels = new byte[checked(width * height * 4)];
            foreach (var (screen, file) in parts)
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
                int row = screen.Bounds.Width * 4, start = ((screen.Bounds.Y - top) * width + screen.Bounds.X - left) * 4;
                for (int y = 0; y < screen.Bounds.Height; y++) stream.ReadExactly(pixels, start + y * width * 4, row);
            }
            var image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, pixels, width * 4);
            image.Freeze();
            Int32Rect? window = root["window"] is JsonArray w ? new Int32Rect((int)w[0]!, (int)w[1]!, (int)w[2]!, (int)w[3]!) : null;
            return new ShotRequest
            {
                Mode = (string?)root["mode"] ?? "region", Source = (string?)root["source"] ?? "", Bounds = new Int32Rect(left, top, width, height),
                Screens = [.. parts.Select(p => p.Screen)], Image = image, Pixels = pixels, Window = window,
            };
        }
        finally
        {
            foreach (string file in files)
            {
                try { File.Delete(file); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }  // the core cleans it up on the next start
            }
        }
    }
}

/// <summary>
/// Separate process for region captures, independent of the main window. The core starts it the first time and sends it
/// the frozen screens. After that it stays ready for a while: so the selection appears at once instead of after WPF starts up.
/// </summary>
internal static class ShotHost
{
    private const string Argument = "--shot-host";
    public const string WindowTitle = "WrenClip.ShotHost";
    private const int WmClose = 0x10, WmCopyData = 0x4A, ShotId = 0x4C435348;
    private static readonly TimeSpan KeepReady = TimeSpan.FromMinutes(20);

    private static Mutex? _mutex;
    private static HwndSource? _window;
    private static ShotOverlay? _overlay;
    private static int _running;  // jobs in progress (editor, uploading)
    private static DateTime _lastUse = DateTime.UtcNow;
    private static bool _closing;

    public static bool Handles(string[] args) => args.Contains(Argument, StringComparer.OrdinalIgnoreCase);

    public static void Run(Application app, string[] args)
    {
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        _mutex = new Mutex(true, @"Local\WrenClip.ShotHost", out bool created);
        if (!created)
        {
            app.Shutdown();
            return;
        }
        DebugSettings.LoadFromFile();
        StartLog();
        app.DispatcherUnhandledException += (_, e) =>
        {
            DebugLog.Write("ERROR", "Region capture: " + DebugLog.Msg(e.Exception) + " " + e.Exception.StackTrace);
            e.Handled = true;  // an error while drawing must neither leave the screen covered nor prevent further captures
            CloseOverlay();
        };
        _window = new HwndSource(new HwndSourceParameters(WindowTitle) { Width = 0, Height = 0, WindowStyle = unchecked((int)0x80000000), ExtendedWindowStyle = 0x80 });
        _window.AddHook(Hook);
        var watch = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        watch.Tick += (_, _) =>
        {
            if (_overlay != null || _running > 0) return;
            if (_closing || DateTime.UtcNow - _lastUse > KeepReady || !CoreWindow.IsRunning) app.Shutdown();
        };
        watch.Start();
        DebugLog.Write("START", $"Region capture ready after {(DateTime.Now - Process.GetCurrentProcess().StartTime).TotalMilliseconds:0} ms");
    }

    /// <summary>Own log: the main window already writes to wrenclip-debug.log.</summary>
    private static void StartLog()
    {
        if (!DebugSettings.Current.WriteFile) return;
        try
        {
            string path = Path.Combine(Core.LocalDir, "logs", "wrenclip-shots.log");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (new FileInfo(path) is { Exists: true, Length: > 1 << 19 }) File.Move(path, path + ".old", overwrite: true);
            DebugLog.LineAdded += line =>
            {
                try { File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-dd ", System.Globalization.CultureInfo.InvariantCulture) + line + "\n"); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CopyData { public IntPtr Id; public int Size; public IntPtr Text; }

    private static IntPtr Hook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == WmClose)  // the core is exiting, for an update for instance
        {
            handled = true;
            _closing = true;
            if (_overlay != null) CloseOverlay();
            if (_running == 0) Application.Current.Shutdown();
            return IntPtr.Zero;
        }
        if (message != WmCopyData) return IntPtr.Zero;
        var data = Marshal.PtrToStructure<CopyData>(lParam);
        if (data.Id != ShotId || data.Size is < 2 or > 4096 || data.Text == IntPtr.Zero) return IntPtr.Zero;
        handled = true;
        if (_overlay != null) return 2;  // a selection is already open
        string path = Marshal.PtrToStringUni(data.Text, data.Size / 2).TrimEnd('\0');
        // only jobs from our own folder: the files are deleted after reading
        if (!string.Equals(Path.GetDirectoryName(Path.GetFullPath(path)), Path.Combine(Core.LocalDir, "temp"), StringComparison.OrdinalIgnoreCase)
            || !Path.GetFileName(path).StartsWith("shot-", StringComparison.Ordinal) || Path.GetExtension(path) != ".json")
        {
            DebugLog.Write("WARN", "Region capture: request from an unexpected folder rejected");
            return IntPtr.Zero;
        }
        var clock = Stopwatch.StartNew();
        Application.Current.Dispatcher.BeginInvoke(DispatcherPriority.Send, () => Start(path, clock));
        return 1;
    }

    private static void Start(string path, Stopwatch clock)
    {
        if (_overlay != null) return;
        _lastUse = DateTime.UtcNow;
        try
        {
            var config = Core.LoadConfig();
            Accent.Instance.Set(config.Section("general").Get("accentColor", Accent.Default));  // may have changed since last time
            var request = ShotRequest.Load(path);
            if (request.Mode == "window" && request.Window is { } window && Crop(request, window) is { } active)
            {
                Finish(new CroppedBitmap(request.Image, active), request.Source);
                return;
            }
            if (request.Mode == "last" && LastRegion.Load() is { } last && Crop(request, last) is { } again)
            {
                Finish(new CroppedBitmap(request.Image, again), request.Source);
                return;
            }
            string source = request.Source;
            var overlay = new ShotOverlay(request);
            _overlay = overlay;
            overlay.Finished += (image, region) =>
            {
                CloseOverlay();
                if (image == null)
                {
                    DebugLog.Write("ACTION", "Region capture cancelled");
                    return;
                }
                LastRegion.Save(new Int32Rect(region.X + request.Bounds.X, region.Y + request.Bounds.Y, region.Width, region.Height));
                DebugLog.Write("ACTION", $"Region captured: {region.Width} x {region.Height}");
                Finish(image, source);
            };
            overlay.Closed += (_, _) =>
            {
                if (ReferenceEquals(_overlay, overlay)) _overlay = null;  // closed from outside, with Alt+F4 for instance
                Rest();
            };
            overlay.ContentRendered += (_, _) => DebugLog.Write("START", $"Selection visible after {clock.ElapsedMilliseconds} ms");
            overlay.Show();
            overlay.TakeFocus();
        }
        catch (Exception ex)
        {
            CloseOverlay();
            DebugLog.Write("ERROR", "Region capture: " + DebugLog.Msg(ex) + " " + ex.StackTrace);
            CoreWindow.Notice("error", L.T("Bereichsaufnahme nicht möglich"), ex.Message);
        }
    }

    /// <summary>Part of the full image for a rectangle of the desktop; null if none of it is visible (anymore).</summary>
    private static Int32Rect? Crop(ShotRequest request, Int32Rect area)
    {
        int left = Math.Max(area.X - request.Bounds.X, 0), top = Math.Max(area.Y - request.Bounds.Y, 0);
        int right = Math.Min(area.X - request.Bounds.X + area.Width, request.Bounds.Width), bottom = Math.Min(area.Y - request.Bounds.Y + area.Height, request.Bounds.Height);
        return right - left < 1 || bottom - top < 1 ? null : new Int32Rect(left, top, right - left, bottom - top);
    }

    private static void CloseOverlay()
    {
        if (_overlay is not { } overlay) return;
        _overlay = null;
        try { overlay.Close(); }
        catch (InvalidOperationException) { }  // is just closing
    }

    /// <summary>Gives up what it can until the next capture: the images of all monitors otherwise take several hundred MB.</summary>
    private static async void Rest()
    {
        await Task.Delay(1500);  // only once the window including its images is really torn down
        if (_overlay != null || _running > 0) return;
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        SetProcessWorkingSetSize(GetCurrentProcess(), -1, -1);
    }

    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] private static extern bool SetProcessWorkingSetSize(IntPtr process, IntPtr min, IntPtr max);

    private static async void Finish(BitmapSource image, string source)
    {
        _running++;
        try
        {
            // copy: the crop would otherwise keep the image of all monitors in memory
            var copy = new WriteableBitmap(image);
            copy.Freeze();
            await ShotFlow.RunAsync(copy, source.Length > 0 ? source : null);
        }
        catch (Exception ex)
        {
            DebugLog.Write("ERROR", "After capture: " + DebugLog.Msg(ex) + " " + ex.StackTrace);
            CoreWindow.Notice("error", L.T("Screenshot nicht fertig verarbeitet"), ex.Message);
        }
        finally
        {
            _running--;
            _lastUse = DateTime.UtcNow;
            Rest();
            if (_closing && _running == 0 && _overlay == null) Application.Current.Shutdown();
        }
    }
}

/// <summary>Last selected region in pixels of the virtual desktop.</summary>
internal static class LastRegion
{
    public static Int32Rect? Load()
    {
        try
        {
            if (Db.Get("lastRegion") is not { } text || JsonNode.Parse(text) is not JsonArray { Count: 4 } a) return null;
            return new Int32Rect((int)a[0]!, (int)a[1]!, Math.Max(1, (int)a[2]!), Math.Max(1, (int)a[3]!));
        }
        catch (Exception ex)
        {
            DebugLog.Write("WARN", "Last region not readable: " + DebugLog.Msg(ex));
            return null;
        }
    }

    public static void Save(Int32Rect area)
    {
        try { Db.Set("lastRegion", new JsonArray(area.X, area.Y, area.Width, area.Height)); }
        catch (DbException ex) { DebugLog.Write("WARN", "Last region not saved: " + DebugLog.Msg(ex)); }
    }
}
