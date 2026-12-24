// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32.SafeHandles;

namespace WrenClip.Settings;

/// <summary>
/// Smooth live preview of a screen via DXGI Desktop Duplication. It is scaled down on the graphics card (mipmaps),
/// only the small image reaches the CPU. Reads only the desktop: no foreign window, no process, no hooks.
/// The mouse pointer is missing from the image on purpose. If DXGI fails, about one frame per second comes via Screen.CopyTo.
/// Picture has the size of the matching mip level (at least as large as requested), WPF scales the rest.
/// Use only from the window thread.
/// </summary>
internal sealed class LiveScreen : IDisposable
{
    private readonly Screen _screen;
    private readonly Dispatcher _ui;
    private readonly Thread _thread;
    private readonly AutoResetEvent _wake = new(false);
    private readonly object _gate = new();
    private volatile bool _stop, _resized;
    private volatile int _maxFps = 60;
    private long _size;  // target size, width in the high half, height in the low half

    // under _gate: what the window thread still has to pick up
    private byte[] _front = [], _back = [];
    private int _frontWidth, _frontHeight;
    private bool _fresh, _posted;

    private WriteableBitmap? _bitmap;

    public ImageSource? Picture => _bitmap;
    /// <summary>Picture is a new instance (first frame or different size). Otherwise the same bitmap is written to.</summary>
    public event Action? PictureChanged;

    /// <summary>Frames that have arrived in the window thread so far (for measuring).</summary>
    public int Updates { get; private set; }
    /// <summary>true = frames come via Desktop Duplication, false = fallback or paused.</summary>
    public bool Live { get; private set; }

    /// <summary>Maximum frame rate; 0 = paused, the duplication is released meanwhile.</summary>
    public int MaxFps
    {
        get => _maxFps;
        set
        {
            value = Math.Max(0, value);
            if (_maxFps == value) return;
            _maxFps = value;
            Wake();
        }
    }

    public LiveScreen(Screen screen, int width, int height, Dispatcher ui)
    {
        _screen = screen;
        _ui = ui;
        _size = Pack(width, height);
        _thread = new Thread(Run) { IsBackground = true, Name = "LiveScreen " + screen.Device };
        _thread.Start();
    }

    /// <summary>Target size in real pixels.</summary>
    public void Resize(int width, int height)
    {
        long size = Pack(width, height);
        if (Interlocked.Exchange(ref _size, size) == size) return;
        _resized = true;
        Wake();
    }

    /// <summary>Waits briefly for the thread: otherwise it would still hold the duplication when a new preview comes right after.</summary>
    public void Dispose()
    {
        if (_stop) return;
        _stop = true;
        _wake.Set();
        if (_thread.Join(1000)) _wake.Dispose();
        _bitmap = null;
    }

    private void Wake()
    {
        if (!_stop) _wake.Set();
    }

    private static long Pack(int width, int height) => ((long)Math.Max(1, width) << 32) | (uint)Math.Max(1, height);

    /// <summary>Deepest mip level that is still at least as large as the target.</summary>
    internal static int MipLevel(int width, int height, int targetWidth, int targetHeight)
    {
        int level = 0;
        while (width >> (level + 1) >= targetWidth && height >> (level + 1) >= targetHeight) level++;
        return level;
    }

    // ------------------------------------------------------------------ Background thread

    private void Run()
    {
        Duplication? dxgi = null;
        HighResTimer? timer = null;
        var clock = Stopwatch.StartNew();
        double next = 0, retryAt = 0, gdiAt = 0;
        int failures = 0;
        bool seeded = false;
        try
        {
            timer = new HighResTimer();
            WaitHandle[] waits = [_wake, timer];

            while (!_stop)
            {
                int fps = _maxFps;
                if (fps <= 0)
                {
                    dxgi?.Dispose();
                    dxgi = null;
                    Live = false;
                    if (_frontWidth == 0) CopyGdi();  // paused from the start: one still image instead of an empty tile
                    _wake.WaitOne();
                    failures = 0;
                    retryAt = gdiAt = 0;
                    seeded = false;  // on resume the current image again right away
                    continue;
                }
                try
                {
                    if (!seeded)
                    {
                        // an image at once, even if nothing is happening on the desktop
                        seeded = true;
                        CopyGdi();
                    }
                    double now = clock.Elapsed.TotalMilliseconds;
                    if (dxgi == null && now >= retryAt)
                    {
                        dxgi = new Duplication(_screen.Device);
                        next = 0;
                        _resized = false;
                        DebugLog.Write("SCREEN", $"Duplication started for {_screen.Device}: {dxgi.Width}x{dxgi.Height}, rotation {dxgi.Rotation}");
                    }
                    if (dxgi == null)
                    {
                        // Fallback: about 1 frame per second. The first two errors are usually just a brief switch.
                        if (failures > 2 && (now >= gdiAt || _resized))
                        {
                            _resized = false;
                            CopyGdi();
                            gdiAt = now + 1000;
                        }
                        double until = failures > 2 ? Math.Min(retryAt, gdiAt) : retryAt;
                        _wake.WaitOne(Math.Max(1, (int)(until - clock.Elapsed.TotalMilliseconds)));
                        continue;
                    }
                    if (_resized && dxgi.HasImage)
                    {
                        _resized = false;
                        Publish(dxgi, timer);
                    }
                    double wait = next - clock.Elapsed.TotalMilliseconds;
                    if (wait > 0.5)
                    {
                        timer.Set(wait);
                        if (WaitHandle.WaitAny(waits) == 0) continue;  // new setting: evaluate first
                    }
                    if (!dxgi.Acquire(Math.Clamp(1000 / fps, 16, 100), out bool image))
                    {
                        next = 0;
                        continue;
                    }
                    double interval = 1000.0 / fps;
                    now = clock.Elapsed.TotalMilliseconds;
                    // fixed tick; do not catch up after a pause
                    next = next + interval < now - interval ? now + interval : next + interval;
                    if (image)
                    {
                        _resized = false;
                        Publish(dxgi, timer);
                        if (!Live) DebugLog.Write("SCREEN", $"First duplicated frame for {_screen.Device}");
                        Live = true;
                        failures = 0;
                    }
                }
                catch (Exception ex)
                {
                    dxgi?.Dispose();
                    dxgi = null;
                    Live = false;
                    failures++;
                    // Lost access (resolution, UAC, lock screen, fullscreen) heals by itself, so wait shorter there
                    int code = (ex as COMException)?.HResult ?? 0;
                    bool passing = code is Duplication.AccessLost or Duplication.AccessDenied;
                    int delay = failures <= 3 ? 250 : Math.Min(passing ? 2000 : 10000, 500 << Math.Min(failures - 3, 6));
                    retryAt = clock.Elapsed.TotalMilliseconds + delay;
                    gdiAt = 0;
                    if (failures <= 4 || failures % 20 == 0)
                        DebugLog.Write("SCREEN", $"Duplication failed for {_screen.Device} (attempt {failures}, retry in {delay} ms): {ex.Message}");
                }
            }
        }
        catch (Exception ex)  // nothing may take the process down with it
        {
            DebugLog.Write("SCREEN", $"Preview thread stopped for {_screen.Device}: {ex.Message}");
        }
        finally
        {
            Live = false;
            dxgi?.Dispose();
            timer?.Dispose();
        }
    }

    private void CopyGdi()
    {
        long size = Interlocked.Read(ref _size);
        int w = _screen.Bounds.Width, h = _screen.Bounds.Height;
        int level = MipLevel(w, h, (int)(size >> 32), (int)size);
        w = Math.Max(1, w >> level);
        h = Math.Max(1, h >> level);
        if (_back.Length != w * h * 4) _back = new byte[w * h * 4];
        if (_screen.CopyTo(_back, w, h)) Offer(w, h);
    }

    private void Publish(Duplication dxgi, HighResTimer timer)
    {
        long size = Interlocked.Read(ref _size);
        dxgi.Read((int)(size >> 32), (int)size, timer, ref _back, out int width, out int height);
        Offer(width, height);
    }

    /// <summary>Passes _back on if it differs from the last image.</summary>
    private void Offer(int width, int height)
    {
        // The preview is itself on the screen: without this comparison every update would produce the next one
        if (width == _frontWidth && height == _frontHeight && _back.AsSpan().SequenceEqual(_front)) return;
        lock (_gate)
        {
            (_front, _back) = (_back, _front);
            _frontWidth = width;
            _frontHeight = height;
            _fresh = true;
            Post();
        }
    }

    /// <summary>Under _gate. At most one job is pending.</summary>
    private void Post()
    {
        if (_posted || _stop) return;
        _posted = true;
        _ui.BeginInvoke(DispatcherPriority.Render, Deliver);
    }

    // ------------------------------------------------------------------ Window thread

    private void Deliver()
    {
        bool picture = false;
        lock (_gate)
        {
            _posted = false;
            if (_stop) return;
            if (_fresh)
            {
                _fresh = false;
                if (_bitmap?.PixelWidth != _frontWidth || _bitmap.PixelHeight != _frontHeight)
                {
                    _bitmap = new WriteableBitmap(_frontWidth, _frontHeight, 96, 96, PixelFormats.Bgr32, null);
                    picture = true;
                }
                _bitmap.WritePixels(new Int32Rect(0, 0, _frontWidth, _frontHeight), _front, _frontWidth * 4, 0);
                Updates++;
            }
        }
        if (picture) PictureChanged?.Invoke();
    }

    // ------------------------------------------------------------------ Rotation

    /// <summary>Rotates the unrotated image (width × height) to the way it is on the desktop. rotation = DXGI_MODE_ROTATION.</summary>
    internal static void Rotate(int[] source, int width, int height, int rotation, int[] target)
    {
        bool side = rotation is 2 or 4;
        int w = side ? height : width, h = side ? width : height;
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
            target[y * w + x] = rotation switch
            {
                2 => source[(height - 1 - x) * width + y],                     // 90° clockwise
                3 => source[(height - 1 - y) * width + (width - 1 - x)],       // 180°
                4 => source[x * width + (width - 1 - y)],                      // 270°
                _ => source[y * width + x],
            };
    }

    // ------------------------------------------------------------------ Timer

    /// <summary>Waits below 15 ms without changing the timer resolution of the whole system.</summary>
    private sealed class HighResTimer : WaitHandle
    {
        public HighResTimer()
        {
            const uint highResolution = 2, allAccess = 0x1F0003;
            IntPtr handle = CreateWaitableTimerEx(IntPtr.Zero, IntPtr.Zero, highResolution, allAccess);
            if (handle == IntPtr.Zero) handle = CreateWaitableTimerEx(IntPtr.Zero, IntPtr.Zero, 0, allAccess);  // before Windows 10 1803
            if (handle == IntPtr.Zero) throw new System.ComponentModel.Win32Exception();
            SafeWaitHandle = new SafeWaitHandle(handle, true);
        }

        public void Set(double milliseconds)
        {
            long due = -(long)(milliseconds * 10_000);
            SetWaitableTimer(SafeWaitHandle, ref due, 0, IntPtr.Zero, IntPtr.Zero, false);
        }

        [DllImport("kernel32.dll", EntryPoint = "CreateWaitableTimerExW", SetLastError = true)]
        private static extern IntPtr CreateWaitableTimerEx(IntPtr attributes, IntPtr name, uint flags, uint access);
        [DllImport("kernel32.dll")]
        private static extern bool SetWaitableTimer(SafeWaitHandle timer, ref long due, int period, IntPtr routine, IntPtr arg, bool resume);
    }

    // ------------------------------------------------------------------ DXGI / D3D11

    /// <summary>
    /// One duplication with device and textures; lives entirely in the background thread. COM without wrappers: pointers and the
    /// slots in the vtable (from d3d11.h, dxgi1_2.h, dxgi1_5.h).
    /// </summary>
    private sealed class Duplication : IDisposable
    {
        public const int AccessLost = unchecked((int)0x887A0026), AccessDenied = unchecked((int)0x80070005);
        private const int WaitTimeout = unchecked((int)0x887A0027), StillDrawing = unchecked((int)0x887A000A);
        private const int Bgra8 = 87;

        private IntPtr _factory, _adapter, _output, _device, _context, _duplication, _full, _view, _staging;
        private bool _held;
        private int _textureWidth, _textureHeight, _level = -1;
        private int[] _small = [], _turned = [];

        public int Width { get; }   // as on the desktop, i.e. rotated
        public int Height { get; }
        public int Rotation { get; }
        public bool HasImage { get; private set; }

        // After the first failure in the constructor, Dispose clears away everything created up to then
        public Duplication(string deviceName)
        {
            try
            {
                Guid factoryId = new("770aae78-f26f-4dba-a829-253c83d1b387");
                Check(CreateDXGIFactory1(ref factoryId, out _factory), "CreateDXGIFactory1");
                var desc = FindOutput(deviceName);
                Width = desc.Right - desc.Left;
                Height = desc.Bottom - desc.Top;

                // driver type 0 = specified graphics card; 0x20 = BGRA; 7 = SDK version
                Check(D3D11CreateDevice(_adapter, 0, IntPtr.Zero, 0x20, IntPtr.Zero, 0, 7, out _device, IntPtr.Zero, out _context), "D3D11CreateDevice");
                Duplicate();

                Method<GetDuplicationDesc>(_duplication, 7)(_duplication, out var info);
                Rotation = info.Rotation;
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private OutputDesc FindOutput(string deviceName)
        {
            var adapters = Method<EnumObjects>(_factory, 12);
            for (uint a = 0; adapters(_factory, a, out IntPtr adapter) >= 0; a++)
            {
                var outputs = Method<EnumObjects>(adapter, 7);
                for (uint o = 0; outputs(adapter, o, out IntPtr output) >= 0; o++)
                {
                    if (Method<GetOutputDesc>(output, 7)(output, out var desc) >= 0 && desc.DeviceName == deviceName)
                    {
                        _adapter = adapter;
                        _output = output;
                        return desc;
                    }
                    Marshal.Release(output);
                }
                Marshal.Release(adapter);
            }
            throw new InvalidOperationException("No DXGI output named " + deviceName);
        }

        private void Duplicate()
        {
            // IDXGIOutput5 allows explicitly requesting 8-bit BGRA (HDR screens); otherwise IDXGIOutput1
            Guid output5 = new("80a07424-ab52-42eb-833c-0c42fd282d98");
            if (Marshal.QueryInterface(_output, in output5, out IntPtr five) >= 0)
            {
                int format = Bgra8;
                int result = Method<DuplicateOutput1>(five, 26)(five, _device, 0, 1, ref format, out _duplication);
                Marshal.Release(five);
                if (result >= 0) return;
                _duplication = IntPtr.Zero;
            }
            Guid output1 = new("00cddea8-939b-4b83-a340-a685226666cc");
            Check(Marshal.QueryInterface(_output, in output1, out IntPtr one), "IDXGIOutput1");
            int hr = Method<DuplicateOutput>(one, 22)(one, _device, out _duplication);
            Marshal.Release(one);
            Check(hr, "DuplicateOutput");
        }

        /// <summary>
        /// Fetches the next frame into the full texture. false = nothing happened during the wait.
        /// The frame is only released before the next call: until then Windows collects changes without copying.
        /// </summary>
        public bool Acquire(int timeout, out bool image)
        {
            image = false;
            Release();
            int hr = Method<AcquireNextFrame>(_duplication, 8)(_duplication, timeout, out FrameInfo info, out IntPtr resource);
            if (hr == WaitTimeout) return false;
            Check(hr, "AcquireNextFrame");
            _held = true;
            try
            {
                if (info.LastPresentTime != 0)  // 0 = only the pointer has moved
                {
                    CopyFrame(resource);
                    image = true;
                }
            }
            finally
            {
                if (resource != IntPtr.Zero) Marshal.Release(resource);
            }
            return true;
        }

        private void CopyFrame(IntPtr resource)
        {
            Guid textureId = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
            Check(Marshal.QueryInterface(resource, in textureId, out IntPtr texture), "ID3D11Texture2D");
            try
            {
                Method<GetTextureDesc>(texture, 10)(texture, out TextureDesc source);
                if (_full == IntPtr.Zero || source.Width != _textureWidth || source.Height != _textureHeight)
                {
                    Drop(ref _view);
                    Drop(ref _staging);
                    Drop(ref _full);
                    _level = -1;
                    HasImage = false;
                    // MipLevels 0 = full chain; 0x28 = SHADER_RESOURCE | RENDER_TARGET; MiscFlags 1 = GENERATE_MIPS
                    var desc = new TextureDesc { Width = source.Width, Height = source.Height, ArraySize = 1, Format = Bgra8, SampleCount = 1, BindFlags = 0x28, MiscFlags = 1 };
                    Check(Method<CreateTexture>(_device, 5)(_device, ref desc, IntPtr.Zero, out _full), "CreateTexture2D (mips)");
                    (_textureWidth, _textureHeight) = (source.Width, source.Height);
                }
                // only level 0; CopyResource would not work because the number of levels differs
                Method<CopySubresource>(_context, 46)(_context, _full, 0, 0, 0, 0, texture, 0, IntPtr.Zero);
                HasImage = true;
            }
            finally
            {
                Marshal.Release(texture);
            }
        }

        /// <summary>Scales the last fetched frame down on the graphics card and reads the small level.</summary>
        public void Read(int targetWidth, int targetHeight, HighResTimer pause, ref byte[] pixels, out int width, out int height)
        {
            bool side = Rotation is 2 or 4;
            int level = MipLevel(_textureWidth, _textureHeight, side ? targetHeight : targetWidth, side ? targetWidth : targetHeight);
            int w = Math.Max(1, _textureWidth >> level), h = Math.Max(1, _textureHeight >> level);
            if (level != _level)
            {
                Drop(ref _view);
                Drop(ref _staging);
                _level = -1;
                // The view only reaches the needed level, GenerateMips then computes only that one
                var view = new ViewDesc { Format = Bgra8, Dimension = 4, MipLevels = level + 1 };
                Check(Method<CreateView>(_device, 7)(_device, _full, ref view, out _view), "CreateShaderResourceView");
                var desc = new TextureDesc { Width = w, Height = h, MipLevels = 1, ArraySize = 1, Format = Bgra8, SampleCount = 1, Usage = 3, CpuAccess = 0x20000 };
                Check(Method<CreateTexture>(_device, 5)(_device, ref desc, IntPtr.Zero, out _staging), "CreateTexture2D (staging)");
                _level = level;
            }
            if (level > 0) Method<GenerateMips>(_context, 54)(_context, _view);
            Method<CopySubresource>(_context, 46)(_context, _staging, 0, 0, 0, 0, _full, level, IntPtr.Zero);

            width = side ? h : w;
            height = side ? w : h;
            if (pixels.Length != w * h * 4) pixels = new byte[w * h * 4];
            // A waiting Map busy-waits in the driver and costs a multiple of CPU: so poll and sleep in between
            Method<VoidCall>(_context, 111)(_context);  // Flush
            var mapResource = Method<MapResource>(_context, 14);
            Mapped mapped;
            int hr, tries = 0;
            do
            {
                pause.Set(1.5);
                pause.WaitOne();
                hr = mapResource(_context, _staging, 0, 1, 0x100000, out mapped);  // 1 = read, 0x100000 = do not wait
            }
            while (hr == StillDrawing && ++tries < 300);
            Check(hr, "Map");
            try
            {
                if (Rotation is 2 or 3 or 4)
                {
                    if (_small.Length != w * h) (_small, _turned) = (new int[w * h], new int[w * h]);
                    for (int y = 0; y < h; y++) Marshal.Copy(mapped.Data + y * mapped.RowPitch, _small, y * w, w);
                    Rotate(_small, w, h, Rotation, _turned);
                    Buffer.BlockCopy(_turned, 0, pixels, 0, pixels.Length);
                }
                else
                {
                    for (int y = 0; y < h; y++) Marshal.Copy(mapped.Data + y * mapped.RowPitch, pixels, y * w * 4, w * 4);
                }
            }
            finally
            {
                Method<UnmapResource>(_context, 15)(_context, _staging, 0);
            }
        }

        private void Release()
        {
            if (!_held) return;
            _held = false;
            Check(Method<Simple>(_duplication, 14)(_duplication), "ReleaseFrame");
        }

        public void Dispose()
        {
            if (_held)
            {
                _held = false;
                Method<Simple>(_duplication, 14)(_duplication);
            }
            Drop(ref _view);
            Drop(ref _staging);
            Drop(ref _full);
            Drop(ref _duplication);
            if (_context != IntPtr.Zero)
            {
                // D3D11 otherwise releases with a delay
                Method<VoidCall>(_context, 110)(_context);  // ClearState
                Method<VoidCall>(_context, 111)(_context);  // Flush
            }
            Drop(ref _context);
            Drop(ref _device);
            Drop(ref _output);
            Drop(ref _adapter);
            Drop(ref _factory);
        }

        private static void Drop(ref IntPtr com)
        {
            if (com != IntPtr.Zero) Marshal.Release(com);
            com = IntPtr.Zero;
        }

        private static T Method<T>(IntPtr com, int slot) where T : Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(com), slot * IntPtr.Size));

        private static void Check(int hr, string what)
        {
            if (hr < 0) throw new COMException($"{what} failed (0x{hr:X8})", hr);
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int EnumObjects(IntPtr self, uint index, out IntPtr item);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetOutputDesc(IntPtr self, out OutputDesc desc);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int DuplicateOutput(IntPtr self, IntPtr device, out IntPtr duplication);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int DuplicateOutput1(IntPtr self, IntPtr device, uint flags, uint count, ref int formats, out IntPtr duplication);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void GetDuplicationDesc(IntPtr self, out DuplicationDesc desc);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int AcquireNextFrame(IntPtr self, int timeout, out FrameInfo info, out IntPtr resource);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int Simple(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateTexture(IntPtr self, ref TextureDesc desc, IntPtr data, out IntPtr texture);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateView(IntPtr self, IntPtr resource, ref ViewDesc desc, out IntPtr view);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void GetTextureDesc(IntPtr self, out TextureDesc desc);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void CopySubresource(IntPtr self, IntPtr to, int toIndex, int x, int y, int z, IntPtr from, int fromIndex, IntPtr box);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void GenerateMips(IntPtr self, IntPtr view);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int MapResource(IntPtr self, IntPtr resource, int index, int type, int flags, out Mapped mapped);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void UnmapResource(IntPtr self, IntPtr resource, int index);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void VoidCall(IntPtr self);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct OutputDesc
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
            public int Left, Top, Right, Bottom, Attached, Rotation;
            public IntPtr Monitor;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DuplicationDesc
        {
            public int Width, Height, RefreshNumerator, RefreshDenominator, Format, Scanline, Scaling, Rotation, InSystemMemory;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FrameInfo
        {
            public long LastPresentTime, LastMouseUpdateTime;
            public int AccumulatedFrames, RectsCoalesced, ProtectedMasked, PointerX, PointerY, PointerVisible, MetadataBytes, PointerShapeBytes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TextureDesc
        {
            public int Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality, Usage, BindFlags, CpuAccess, MiscFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ViewDesc
        {
            public int Format, Dimension, MostDetailedMip, MipLevels, Unused1, Unused2;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Mapped
        {
            public IntPtr Data;
            public int RowPitch, DepthPitch;
        }

        [DllImport("dxgi.dll")] private static extern int CreateDXGIFactory1(ref Guid id, out IntPtr factory);
        [DllImport("d3d11.dll")]
        private static extern int D3D11CreateDevice(IntPtr adapter, int driverType, IntPtr software, uint flags, IntPtr levels, uint levelCount, uint sdk,
                                                    out IntPtr device, IntPtr level, out IntPtr context);
    }
}
