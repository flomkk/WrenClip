// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Runtime.InteropServices;

namespace WrenClip.Settings;

/// <summary>
/// Levels of the audio devices and individual programs for the display in the settings. Only queries the Windows level meters,
/// records nothing. Foreign processes are never opened: which PID is which program comes from the Windows snapshot.
/// Everything runs in its own thread because a hanging device (USB, Bluetooth) can block a call for seconds.
/// </summary>
internal sealed class AudioMeters : IDisposable
{
    private readonly object _lock = new();
    private readonly Dictionary<(string Kind, string Id), float?> _levels = [];
    private readonly ManualResetEventSlim _stop = new();
    private HashSet<(string Kind, string Id)> _wanted = [];
    private HashSet<string>? _running;  // running programs, null = not checked yet

    public AudioMeters()
    {
        var thread = new Thread(Run) { IsBackground = true, Name = "Audio meters" };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
    }

    /// <summary>kind "output" or "input" (empty id = default device) or "app" (id = program file).</summary>
    public void SetSources(IEnumerable<(string kind, string id)> sources)
    {
        lock (_lock) _wanted = sources.Select(s => (s.kind, s.id)).ToHashSet();
    }

    /// <summary>0 to 1; null = device missing or not queried yet. Never waits.</summary>
    public float? Level(string kind, string id)
    {
        lock (_lock) return _levels.GetValueOrDefault((kind, id));
    }

    /// <summary>Is the program running? null = not checked yet. Never waits.</summary>
    public bool? Running(string exe)
    {
        lock (_lock) return _running?.Contains(exe);
    }

    // The thread cleans up itself: if a device is hanging, that must not hold up the UI
    public void Dispose() => _stop.Set();

    private void Run()
    {
        var meters = new Dictionary<(string Kind, string Id), Meter>();
        var retry = new Dictionary<(string Kind, string Id), long>();
        var apps = new AppMeters();
        try
        {
            while (!_stop.Wait(40))
            {
                HashSet<(string Kind, string Id)> wanted;
                lock (_lock) wanted = _wanted;
                foreach (var gone in meters.Keys.Where(k => !wanted.Contains(k)).ToList())
                {
                    meters[gone].Dispose();
                    meters.Remove(gone);
                }
                lock (_lock)
                    foreach (var gone in _levels.Keys.Where(k => !wanted.Contains(k)).ToList()) _levels.Remove(gone);
                var programs = wanted.Where(k => k.Kind == "app").Select(k => k.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (programs.Count > 0)
                {
                    // Programs and their audio sessions come and go: search again once per second
                    if (apps.Due(programs))
                    {
                        HashSet<string> running = apps.Refresh(programs);
                        lock (_lock) _running = running;
                    }
                    foreach (string exe in programs)
                    {
                        float peak = apps.Peak(exe);
                        lock (_lock) _levels[("app", exe)] = peak;
                    }
                }
                foreach (var key in wanted)
                {
                    if (_stop.IsSet) return;
                    if (key.Kind == "app") continue;
                    if (!meters.TryGetValue(key, out Meter? meter))
                    {
                        // Search for a missing device again only every second
                        if (retry.TryGetValue(key, out long next) && Environment.TickCount64 < next) continue;
                        retry[key] = Environment.TickCount64 + 1000;
                        meter = Meter.Open(key.Kind == "input", key.Id);
                        if (meter != null) meters[key] = meter;
                    }
                    // The default device can change: reopen now and then
                    if (meter != null && key.Id.Length == 0 && Environment.TickCount64 - meter.Opened > 3000 && !meter.IsStillDefault())
                    {
                        meter.Dispose();
                        meters.Remove(key);
                        retry.Remove(key);
                        continue;
                    }
                    float? level = meter?.Peak();
                    if (meter != null && level == null)
                    {
                        meter.Dispose();
                        meters.Remove(key);
                    }
                    lock (_lock) _levels[key] = level;
                }
            }
        }
        catch (Exception e)
        {
            // The display is decoration: better no bars than a terminated program
            DebugLog.Write("ERROR", "Audio meters stopped: " + e.Message);
            lock (_lock) _levels.Clear();
        }
        finally
        {
            foreach (Meter m in meters.Values) m.Dispose();
            apps.Dispose();
        }
    }

    /// <summary>Levels of the audio sessions of individual programs, on all playback devices.</summary>
    private sealed class AppMeters : IDisposable
    {
        private readonly List<(string Exe, IAudioMeterInformation Meter)> _sessions = [];
        private long _next;
        private string _for = "";

        public bool Due(HashSet<string> programs)
        {
            string wanted = string.Join('|', programs.Order());
            if (wanted == _for && Environment.TickCount64 < _next) return false;
            _for = wanted;
            _next = Environment.TickCount64 + 1000;
            return true;
        }

        public float Peak(string exe)
        {
            float peak = 0;
            foreach (var (name, meter) in _sessions)
                if (string.Equals(name, exe, StringComparison.OrdinalIgnoreCase))
                    try
                    {
                        if (meter.GetPeakValue(out float value) == 0) peak = Math.Max(peak, Math.Clamp(value, 0f, 1f));
                    }
                    catch (COMException) { }  // session has just ended
            return peak;
        }

        /// <summary>Search for sessions again; returns the wanted programs that are running.</summary>
        public HashSet<string> Refresh(HashSet<string> programs)
        {
            Dispose();
            Dictionary<uint, (string Exe, uint Parent)> processes = Processes();
            var running = new HashSet<string>(processes.Values.Where(p => programs.Contains(p.Exe)).Select(p => p.Exe), StringComparer.OrdinalIgnoreCase);
            if (running.Count == 0) return running;
            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
            IMMDeviceCollection? devices = null;
            try
            {
                if (enumerator.EnumAudioEndpoints(0, 1, out devices) != 0 || devices == null || devices.GetCount(out uint count) != 0) return running;
                for (uint i = 0; i < count; i++) AddSessions(devices, i, processes, programs);
            }
            catch (Exception e) when (e is COMException or InvalidCastException or UnauthorizedAccessException)
            {
                // device is just disappearing: again next time
            }
            finally
            {
                Release(devices);
                Release(enumerator);
            }
            return running;
        }

        private void AddSessions(IMMDeviceCollection devices, uint index, Dictionary<uint, (string Exe, uint Parent)> processes, HashSet<string> programs)
        {
            IMMDevice? device = null;
            object? manager = null;
            IAudioSessionEnumerator? sessions = null;
            try
            {
                Guid iid = typeof(IAudioSessionManager2).GUID;
                if (devices.Item(index, out device) != 0 || device == null || device.Activate(ref iid, ClsctxAll, IntPtr.Zero, out manager) != 0
                    || manager is not IAudioSessionManager2 info || info.GetSessionEnumerator(out sessions) != 0 || sessions == null
                    || sessions.GetCount(out int count) != 0) return;
                for (int i = 0; i < count; i++)
                {
                    if (sessions.GetSession(i, out object? session) != 0 || session == null) continue;
                    bool keep = false;
                    if (session is IAudioSessionControl2 control && control.GetProcessId(out uint pid) >= 0 && pid != 0
                        && session is IAudioMeterInformation meter && Owner(pid, processes, programs) is { } exe)
                    {
                        _sessions.Add((exe, meter));
                        keep = true;
                    }
                    if (!keep) Release(session);
                }
            }
            catch (Exception e) when (e is COMException or InvalidCastException or UnauthorizedAccessException)
            {
            }
            finally
            {
                Release(sessions);
                Release(manager);
                Release(device);
            }
        }

        // The sound can come from a child process (browser, Discord): check the parents too, like the core does with the process tree
        private static string? Owner(uint pid, Dictionary<uint, (string Exe, uint Parent)> processes, HashSet<string> programs)
        {
            for (int depth = 0; depth < 5 && processes.TryGetValue(pid, out var process); depth++)
            {
                if (programs.Contains(process.Exe)) return process.Exe;
                pid = process.Parent;
            }
            return null;
        }

        private static Dictionary<uint, (string Exe, uint Parent)> Processes()
        {
            var list = new Dictionary<uint, (string, uint)>();
            IntPtr snapshot = CreateToolhelp32Snapshot(2, 0);  // TH32CS_SNAPPROCESS
            if (snapshot == new IntPtr(-1)) return list;
            try
            {
                var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
                for (bool ok = Process32First(snapshot, ref entry); ok; ok = Process32Next(snapshot, ref entry))
                    list[entry.ProcessId] = (entry.ExeFile.ToLowerInvariant(), entry.ParentProcessId);
            }
            finally
            {
                CloseHandle(snapshot);  // only the snapshot, no process
            }
            return list;
        }

        public void Dispose()
        {
            foreach (var (_, meter) in _sessions) Release(meter);
            _sessions.Clear();
        }

        private static void Release(object? o)
        {
            if (o != null && Marshal.IsComObject(o)) Marshal.ReleaseComObject(o);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size, Usage, ProcessId;
        public IntPtr DefaultHeap;
        public uint ModuleId, Threads, ParentProcessId;
        public int Priority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string ExeFile;
    }

    [DllImport("kernel32.dll")] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);
    [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", CharSet = CharSet.Unicode)] private static extern bool Process32First(IntPtr snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", EntryPoint = "Process32NextW", CharSet = CharSet.Unicode)] private static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);

    private sealed class Meter : IDisposable
    {
        private readonly bool _input;
        private readonly string _id;
        private IAudioMeterInformation? _meter;
        private IAudioClient? _client;

        public long Opened { get; private set; } = Environment.TickCount64;

        private Meter(bool input, string id, IAudioMeterInformation meter, IAudioClient? client)
        {
            (_input, _id, _meter, _client) = (input, id, meter, client);
        }

        public static Meter? Open(bool input, string id)
        {
            IMMDevice? device = null;
            object? meter = null, client = null;
            try
            {
                device = Find(input, id);
                if (device == null || device.GetState(out int state) != 0 || state != 1 || device.GetId(out string realId) != 0) return null;
                Guid iid = typeof(IAudioMeterInformation).GUID;
                if (device.Activate(ref iid, ClsctxAll, IntPtr.Zero, out meter) != 0 || meter is not IAudioMeterInformation info) return null;
                // A microphone only measures while someone is using it. Nobody picks up the data here.
                if (input) client = StartClient(device);
                var result = new Meter(input, realId, info, client as IAudioClient);
                meter = client = null;
                return result;
            }
            catch (Exception e) when (e is COMException or InvalidCastException or UnauthorizedAccessException)
            {
                return null;
            }
            finally
            {
                Release(device);
                Release(meter);
                Release(client);
            }
        }

        private static object? StartClient(IMMDevice device)
        {
            Guid iid = typeof(IAudioClient).GUID;
            if (device.Activate(ref iid, ClsctxAll, IntPtr.Zero, out object? o) != 0 || o is not IAudioClient client) return null;
            IntPtr format = IntPtr.Zero;
            try
            {
                if (client.GetMixFormat(out format) == 0 && client.Initialize(0, 0, 2_000_000, 0, format, IntPtr.Zero) == 0 && client.Start() == 0) return client;
            }
            finally
            {
                Marshal.FreeCoTaskMem(format);
            }
            Release(client);  // no access to the microphone: the level meter still works as soon as WrenClip records
            return null;
        }

        private static IMMDevice? Find(bool input, string id)
        {
            var all = (IMMDeviceEnumerator)new MMDeviceEnumerator();
            try
            {
                // role eConsole, like the core (src/audio/WasapiSource.cpp)
                int hr = id.Length > 0 ? all.GetDevice(id, out IMMDevice? device) : all.GetDefaultAudioEndpoint(input ? 1 : 0, 0, out device);
                return hr == 0 ? device : null;
            }
            finally
            {
                Release(all);
            }
        }

        public bool IsStillDefault()
        {
            Opened = Environment.TickCount64;
            IMMDevice? device = null;
            try
            {
                device = Find(_input, "");
                return device != null && device.GetId(out string id) == 0 && id == _id;
            }
            catch (COMException)
            {
                return false;
            }
            finally
            {
                Release(device);
            }
        }

        public float? Peak()
        {
            try
            {
                return _meter != null && _meter.GetPeakValue(out float peak) == 0 ? Math.Clamp(peak, 0f, 1f) : null;
            }
            catch (COMException)
            {
                return null;
            }
        }

        public void Dispose()
        {
            try
            {
                _client?.Stop();
            }
            catch (COMException) { }  // device is already gone
            Release(_client);
            Release(_meter);
            _client = null;
            _meter = null;
        }

        private static void Release(object? o)
        {
            if (o != null && Marshal.IsComObject(o)) Marshal.ReleaseComObject(o);
        }
    }

    private const int ClsctxAll = 23;

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumerator;

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int flow, int states, out IMMDeviceCollection? devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice? device);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice? device);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, out IMMDevice? device);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        [PreserveSig] int GetAudioSessionControl(IntPtr session, int flags, out IntPtr control);
        [PreserveSig] int GetSimpleAudioVolume(IntPtr session, int flags, out IntPtr volume);
        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator? sessions);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetSession(int index, [MarshalAs(UnmanagedType.IUnknown)] out object? session);
    }

    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        // IAudioSessionControl (not used, only keeps the order)
        [PreserveSig] int GetState(out int state);
        [PreserveSig] int GetDisplayName(out IntPtr name);
        [PreserveSig] int SetDisplayName(IntPtr name, IntPtr context);
        [PreserveSig] int GetIconPath(out IntPtr path);
        [PreserveSig] int SetIconPath(IntPtr path, IntPtr context);
        [PreserveSig] int GetGroupingParam(out Guid group);
        [PreserveSig] int SetGroupingParam(IntPtr group, IntPtr context);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr events);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr events);
        // IAudioSessionControl2
        [PreserveSig] int GetSessionIdentifier(out IntPtr id);
        [PreserveSig] int GetSessionInstanceIdentifier(out IntPtr id);
        [PreserveSig] int GetProcessId(out uint processId);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int context, IntPtr parameters, [MarshalAs(UnmanagedType.IUnknown)] out object? result);
        [PreserveSig] int OpenPropertyStore(int access, out IntPtr store);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out int state);
    }

    [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioMeterInformation
    {
        [PreserveSig] int GetPeakValue(out float peak);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, int flags, long duration, long period, IntPtr format, IntPtr session);
        [PreserveSig] int GetBufferSize(out uint frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint padding);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
        [PreserveSig] int GetMixFormat(out IntPtr format);
        [PreserveSig] int GetDevicePeriod(out long normal, out long minimum);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
    }
}
