// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Threading;
using Microsoft.Win32;

namespace WrenClip.Settings;

/// <summary>
/// Performance recording: measures window and recorder for a while and writes a ZIP that can be passed on.
/// Only WrenClip's own values and the total load of the PC: no other program is opened or named, and no paths, clip names
/// or window titles are written. Nothing is sent anywhere.
/// report.txt = overview, trace.json = timeline (ui.perfetto.dev or chrome://tracing), system_info.json = PC and settings.
/// </summary>
internal sealed class PerfTrace
{
    private const int Interval = 250;         // ms between two samples
    private const double LongTask = 50;       // ms, from here on the window visibly stalls
    private const int MaxTasks = 400_000;     // against endless memory

    private sealed record Sample(double At, double UiCpu, double UiRam, double UiManaged, int UiThreads, int UiHandles, double Reply, double GcPause,
        double PcCpu, double PcRam, double GpuUi, double GpuCore, double GpuPc, double GpuEncode, bool Core, double CoreCpu, double CoreRam, double CoreHandles,
        double Captured, double Encoded, double EncodeMs, long Late, long QueueDrops, long WriteDrops);
    private readonly record struct UiTask(double At, double Ms, DispatcherPriority Priority, string Name);

    // Name of the method behind a task, only for the timeline; may be missing in a later .NET
    private static readonly PropertyInfo? TaskName = typeof(DispatcherOperation).GetProperty("Name", BindingFlags.Instance | BindingFlags.NonPublic);

    private readonly Dispatcher _ui;
    private readonly Func<string> _view;
    private readonly Stopwatch _clock = new();
    private readonly Stack<(DispatcherOperation Operation, double At)> _open = new();
    private readonly List<UiTask> _tasks = [];       // window thread only
    private readonly List<Sample> _samples = [];     // measuring thread only
    private readonly ConcurrentQueue<(double At, string Text)> _marks = new();
    private readonly DateTime _started = DateTime.UtcNow;
    private string _lastView = "";
    private double _reply;

    private PerfTrace(Dispatcher ui, Func<string> view) => (_ui, _view) = (ui, view);

    /// <summary>Measures, then writes the file. Call on the window thread. view describes what is open, progress gets the remaining seconds.</summary>
    public static async Task RecordAsync(string file, int seconds, Func<string> view, Action<int> progress, CancellationToken stop)
    {
        var trace = new PerfTrace(Dispatcher.CurrentDispatcher, view);
        await trace.MeasureAsync(seconds, progress, stop);
        await Task.Run(() =>
        {
            CultureInfo before = CultureInfo.CurrentCulture;
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;  // the same report in every language
            try
            {
                trace.Write(file);
            }
            finally
            {
                CultureInfo.CurrentCulture = before;
            }
        }, stop);
    }

    // ------------------------------------------------------------------ measuring

    private async Task MeasureAsync(int seconds, Action<int> progress, CancellationToken stop)
    {
        DispatcherHooks hooks = _ui.Hooks;
        _clock.Start();
        hooks.OperationStarted += OnStarted;
        hooks.OperationCompleted += OnCompleted;
        try
        {
            Task sampling = Task.Factory.StartNew(() => SampleLoop(seconds * 1000, stop), stop, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            for (int left = seconds; left > 0 && !sampling.IsCompleted; left--)
            {
                progress(left);
                await Task.WhenAny(sampling, Task.Delay(1000, stop));
                stop.ThrowIfCancellationRequested();
            }
            progress(0);
            await sampling;
        }
        finally
        {
            hooks.OperationStarted -= OnStarted;
            hooks.OperationCompleted -= OnCompleted;
            _clock.Stop();
        }
    }

    private double Now => _clock.Elapsed.TotalMilliseconds;

    private void OnStarted(object sender, DispatcherHookEventArgs e) => _open.Push((e.Operation, Now));

    private void OnCompleted(object sender, DispatcherHookEventArgs e)
    {
        // Tasks can be nested (dialogs). One that began before the recording is not on the stack
        if (!_open.Any(o => ReferenceEquals(o.Operation, e.Operation))) return;
        double at;
        DispatcherOperation operation;
        do (operation, at) = _open.Pop(); while (!ReferenceEquals(operation, e.Operation));
        double ms = Now - at;
        if (_tasks.Count < MaxTasks) _tasks.Add(new UiTask(at, ms, e.Operation.Priority, ms >= 4 ? TaskName?.GetValue(e.Operation) as string ?? "" : ""));
    }

    private void SampleLoop(int length, CancellationToken stop)
    {
        using var gpu = new GpuCounters();
        using Process self = Process.GetCurrentProcess();
        long core = CoreWindow.Performance(1) ?? 0;
        Raw last = Read(self);
        gpu.Read(Environment.ProcessId, core);  // the first value is only the basis
        while (last.At < length)
        {
            if (stop.WaitHandle.WaitOne(Interval)) return;
            // How long the window takes to react to anything at all
            double asked = Now;
            _ui.BeginInvoke(DispatcherPriority.Input, () =>
            {
                _reply = Math.Max(_reply, Now - asked);
                string view = _view();
                if (view != _lastView) _marks.Enqueue((Now, _lastView = view));
            });
            Raw raw = Read(self);
            if (raw.CorePid != core) last = last with { Core = raw.Core, CorePid = core = raw.CorePid };  // recorder restarted: do not calculate across it
            double ms = Math.Max(1, raw.At - last.At), per = 1000 / ms;
            var load = gpu.Read(Environment.ProcessId, core);
            // Counters start again at 0 with every new recording session
            double Rate(int i) => Math.Max(0, raw.Core[i] - last.Core[i]) * per;
            long encoded = Math.Max(0, raw.Core[7] - last.Core[7]);
            _samples.Add(new Sample(raw.At, Percent(raw.UiCpu - last.UiCpu, ms), raw.UiRam, GC.GetTotalMemory(false) / 1048576.0, raw.UiThreads, raw.UiHandles,
                Interlocked.Exchange(ref _reply, 0), (raw.Gc - last.Gc).TotalMilliseconds,
                raw.PcBusy + raw.PcIdle > last.PcBusy + last.PcIdle ? 100.0 * (raw.PcBusy - last.PcBusy) / (raw.PcBusy + raw.PcIdle - last.PcBusy - last.PcIdle) : 0, raw.PcRam,
                load.Ui, load.Core, load.Pc, load.Encode,
                raw.CorePid != 0, Percent(TimeSpan.FromTicks(Math.Max(0, raw.Core[2] - last.Core[2])), ms), raw.Core[3] / 1048576.0, raw.Core[5],
                Rate(6), Rate(7), encoded > 0 ? Math.Max(0, raw.Core[8] - last.Core[8]) / 1000.0 / encoded : 0,
                Math.Max(0, raw.Core[9] - last.Core[9]), Math.Max(0, raw.Core[10] - last.Core[10]), Math.Max(0, raw.Core[11] - last.Core[11])));
            last = raw;
        }

        // Like Task Manager: share of the whole processor
        static double Percent(TimeSpan cpu, double ms) => cpu.TotalMilliseconds / ms / Environment.ProcessorCount * 100;
    }

    private sealed record Raw(double At, TimeSpan UiCpu, double UiRam, int UiThreads, int UiHandles, TimeSpan Gc, long PcBusy, long PcIdle, double PcRam, long CorePid, long[] Core);

    private Raw Read(Process self)
    {
        self.Refresh();
        GetSystemTimes(out long idle, out long kernel, out long user);  // kernel includes idle
        var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        GlobalMemoryStatusEx(ref memory);
        var core = new long[12];
        long pid = CoreWindow.Performance(1) ?? 0;
        if (pid != 0) for (int i = 2; i < core.Length; i++) core[i] = CoreWindow.Performance(i) ?? 0;
        return new Raw(Now, self.TotalProcessorTime, self.WorkingSet64 / 1048576.0, self.Threads.Count, self.HandleCount, GC.GetTotalPauseDuration(),
            kernel + user - idle, idle, memory.Load, pid, core);
    }

    // ------------------------------------------------------------------ files

    private void Write(string file)
    {
        var system = JsonSerializer.Serialize(SystemInfo(), new JsonSerializerOptions { WriteIndented = true });
        string part = file + ".part";
        using (var zip = new ZipArchive(File.Create(part), ZipArchiveMode.Create))
        {
            Add("report.txt", s => s.Write(new UTF8Encoding(false).GetBytes(Report())));
            Add("system_info.json", s => s.Write(new UTF8Encoding(false).GetBytes(system)));
            Add("trace.json", Timeline);

            void Add(string name, Action<Stream> write)
            {
                using Stream stream = zip.CreateEntry(name, CompressionLevel.Optimal).Open();
                write(stream);
            }
        }
        File.Move(part, file, true);
    }

    private JsonObject SystemInfo()
    {
        JsonObject config = Core.LoadConfig();
        // Only what matters for the performance: no names of devices, windows, programs or folders
        var settings = new JsonObject();
        foreach (var (section, keys) in new (string, string[])[]
        {
            ("general", ["startReplayOnLaunch", "logLevel", "festive", "festiveMotion"]),
            ("capture", ["source", "captureCursor"]),
            ("video", ["codec", "encoder", "fps", "width", "height", "rateControl", "bitrateKbps", "quality", "keyframeIntervalSec"]),
            ("replay", ["seconds"]),
            ("overlay", ["enabled", "alwaysShow"]),
        })
        {
            var part = new JsonObject();
            foreach (string key in keys) part[key] = config[section]?[key]?.DeepClone() ?? "default";
            settings[section] = part;
        }
        settings["audioSources"] = config["audio"]?["sources"] is JsonArray sources ? sources.Count : "default";

        CoreStatus status = CoreWindow.Query();
        using RegistryKey? windows = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
        using RegistryKey? cpu = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
        return new JsonObject
        {
            ["wrenclip"] = AppInfo.Version,
            ["build"] = AppInfo.BuildDate,
            ["recorded_at"] = _started.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            ["duration_ms"] = Math.Round(Now),
            ["windows"] = $"{AppInfo.WindowsName} {windows?.GetValue("DisplayVersion")} build {windows?.GetValue("CurrentBuild")}.{windows?.GetValue("UBR")}",
            ["language"] = Lang.Current,
            ["cpu"] = (cpu?.GetValue("ProcessorNameString") as string ?? "").Trim(),
            ["logical_cores"] = Environment.ProcessorCount,
            ["memory_gb"] = Math.Round(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1073741824.0, 1),
            ["graphics"] = Graphics(),
            ["screens"] = Displays(),
            ["wpf_render_tier"] = _ui.Invoke(() => System.Windows.Media.RenderCapability.Tier >> 16),
            ["recorder"] = new JsonObject
            {
                ["running"] = status.Running, ["replay"] = status.Replay, ["recording"] = status.Recording, ["encoder"] = status.Encoder,
            },
            ["settings"] = settings,
        };
    }

    private static JsonArray Graphics()
    {
        var list = new JsonArray();
        try
        {
            using RegistryKey? video = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            foreach (string name in video?.GetSubKeyNames().Where(n => n.Length == 4 && char.IsDigit(n[0])) ?? [])
            {
                using RegistryKey? gpu = video!.OpenSubKey(name);
                if (gpu?.GetValue("DriverDesc") is string text) list.Add($"{text}, driver {gpu.GetValue("DriverVersion")}");
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or IOException or UnauthorizedAccessException)
        {
            // then without the graphics cards
        }
        return list;
    }

    private static JsonArray Displays()
    {
        var list = new JsonArray();
        foreach (Screen screen in Screen.All())
        {
            var mode = new byte[220];  // DEVMODEW: dmSize at 68, dmDisplayFrequency at 184
            BitConverter.TryWriteBytes(mode.AsSpan(68), (ushort)mode.Length);
            int hertz = EnumDisplaySettings(screen.Device, -1, mode) ? BitConverter.ToInt32(mode, 184) : 0;
            list.Add($"{screen.Bounds.Width}x{screen.Bounds.Height} {hertz} Hz{(screen.Primary ? ", main screen" : "")}");
        }
        return list;
    }

    private string Report()
    {
        JsonObject info = SystemInfo();
        var text = new StringBuilder();
        double seconds = _samples.Count > 0 ? _samples[^1].At / 1000 : 0;
        List<Sample> core = _samples.FindAll(s => s.Core), encoding = core.FindAll(s => s.Encoded > 0);
        List<double> frames = [.. _tasks.Where(IsFrame).Select(t => t.Ms).Order()];
        List<UiTask> slow = [.. _tasks.Where(t => t.Ms >= LongTask).OrderByDescending(t => t.Ms)];

        Line("WrenClip performance recording");
        Line($"WrenClip {info["wrenclip"]} (build {info["build"]}), {info["recorded_at"]}, {seconds:0.0} s");
        Line($"{info["windows"]}, {info["cpu"]}, {info["logical_cores"]} logical cores, {info["memory_gb"]} GB RAM");
        foreach (JsonNode? gpu in (JsonArray)info["graphics"]!) Line($"Graphics: {gpu}");
        foreach (JsonNode? screen in (JsonArray)info["screens"]!) Line($"Screen: {screen}");

        Head("Window (wrenclip.exe, settings)");
        Row("CPU, % of the whole PC", _samples, s => s.UiCpu);
        Row("GPU, %", _samples, s => s.GpuUi);
        Row("Memory, MB", _samples, s => s.UiRam);
        Row("Reaction time, ms", _samples, s => s.Reply);
        Line($"  {"Pictures drawn",-32}{frames.Count}{(frames.Count > 0 ? $", half take up to {At(frames, .5):0.0} ms, 99 % up to {At(frames, .99):0.0} ms, longest {frames[^1]:0.0} ms" : "")}");
        Line($"  {$"Stalls of {LongTask:0} ms or more",-32}{slow.Count}");
        Line($"  {"Garbage collection",-32}{_samples.Sum(s => s.GcPause):0.0} ms in total");

        Head("Recorder (wrenclip.exe, recorder)");
        if (core.Count == 0) Line("  Not running, or older than this window.");
        else
        {
            Row("CPU, % of the whole PC", core, s => s.CoreCpu);
            Row("GPU 3D, %", core, s => s.GpuCore);
            Row("Memory, MB", core, s => s.CoreRam);
            if (encoding.Count == 0) Line("  Nothing was being recorded, neither Replay nor a recording.");
            else
            {
                Line($"  {"Encoder",-32}{info["recorder"]!["encoder"]}, frame rate set to {info["settings"]!["video"]!["fps"]}");
                Row("Pictures from the screen, /s", encoding, s => s.Captured);
                Row("Pictures encoded, /s", encoding, s => s.Encoded);
                Row("Encoding per picture, ms", encoding, s => s.EncodeMs);
                Line($"  {"Pictures lost",-32}{core.Sum(s => s.Late)} woken late, {core.Sum(s => s.QueueDrops)} encoder full, {core.Sum(s => s.WriteDrops)} disk too slow");
            }
        }

        Head("Whole PC, all programs together");
        Row("CPU, %", _samples, s => s.PcCpu);
        Row("GPU 3D, %", _samples, s => s.GpuPc);
        Row("GPU video encoder, %", _samples, s => s.GpuEncode);
        Row("Memory in use, %", _samples, s => s.PcRam);

        Head("What was open");
        foreach (var (at, view) in _marks) Line($"  {at / 1000,5:0.0} s  {view}");

        if (slow.Count > 0)
        {
            Head("Longest stalls of the window");
            foreach (UiTask task in slow.Take(20)) Line($"  {task.At / 1000,5:0.0} s  {task.Ms,6:0} ms  {task.Priority}  {task.Name}");
        }

        Head("About this file");
        Line("  trace.json is a timeline, open it at https://ui.perfetto.dev or in chrome://tracing.");
        Line("  Contained are only values of WrenClip, the total load of the PC, its hardware and a few settings.");
        Line("  Not contained: names of clips, folders, windows, other programs or users. -1 = not available on this PC.");
        return text.ToString();

        void Line(string line) => text.Append(line).Append("\r\n");
        void Head(string title) => Line("\r\n" + title);
        void Row(string name, List<Sample> samples, Func<Sample, double> value)
        {
            if (samples.Count == 0) return;
            List<double> sorted = [.. samples.Select(value).Order()];
            Line($"  {name,-32}average {sorted.Average(),7:0.0}   95 % up to {At(sorted, .95),7:0.0}   highest {sorted[^1],7:0.0}");
        }
        static double At(List<double> sorted, double part) => sorted[Math.Min(sorted.Count - 1, (int)(sorted.Count * part))];
    }

    private static bool IsFrame(UiTask task) => task.Priority == DispatcherPriority.Render;

    /// <summary>Trace Event Format of Chromium, the same as in the recordings of Chrome and Electron programs.</summary>
    private void Timeline(Stream stream)
    {
        using var json = new Utf8JsonWriter(stream);
        json.WriteStartObject();
        json.WriteStartArray("traceEvents");
        Name("process_name", 1, 0, "WrenClip window");
        Name("thread_name", 1, 1, "Window thread");
        Name("thread_name", 1, 2, "What is open");
        Name("process_name", 2, 0, "WrenClip recorder");
        Name("process_name", 3, 0, "Whole PC");
        foreach (UiTask task in _tasks)
        {
            Begin(IsFrame(task) ? "Draw picture" : task.Name.Length > 0 ? task.Name : task.Priority.ToString(), "X", 1, 1, task.At);
            json.WriteNumber("dur", Math.Round(task.Ms * 1000));
            json.WriteStartObject("args");
            json.WriteString("priority", task.Priority.ToString());
            if (task.Name.Length > 0) json.WriteString("task", task.Name);
            json.WriteEndObject();
            json.WriteEndObject();
        }
        var marks = _marks.ToArray();
        for (int i = 0; i < marks.Length; i++)
        {
            Begin(marks[i].Text, "X", 1, 2, marks[i].At);
            json.WriteNumber("dur", Math.Round(((i + 1 < marks.Length ? marks[i + 1].At : Now) - marks[i].At) * 1000));
            json.WriteEndObject();
        }
        foreach (Sample s in _samples)
        {
            Count(1, s.At, "CPU %", s.UiCpu);
            Count(1, s.At, "GPU %", s.GpuUi);
            Count(1, s.At, "Memory MB", s.UiRam);
            Count(1, s.At, "Managed memory MB", s.UiManaged);
            Count(1, s.At, "Threads", s.UiThreads);
            Count(1, s.At, "Handles", s.UiHandles);
            Count(1, s.At, "Reaction time ms", s.Reply);
            Count(1, s.At, "Garbage collection ms", s.GcPause);
            Count(3, s.At, "CPU %", s.PcCpu);
            Count(3, s.At, "GPU 3D %", s.GpuPc);
            Count(3, s.At, "GPU video encoder %", s.GpuEncode);
            Count(3, s.At, "Memory %", s.PcRam);
            if (!s.Core) continue;
            Count(2, s.At, "CPU %", s.CoreCpu);
            Count(2, s.At, "GPU 3D %", s.GpuCore);
            Count(2, s.At, "Memory MB", s.CoreRam);
            Count(2, s.At, "Handles", s.CoreHandles);
            Count(2, s.At, "Pictures from the screen per s", s.Captured);
            Count(2, s.At, "Pictures encoded per s", s.Encoded);
            Count(2, s.At, "Encoding ms per picture", s.EncodeMs);
            Count(2, s.At, "Pictures lost", s.Late + s.QueueDrops + s.WriteDrops);
        }
        json.WriteEndArray();
        json.WriteString("displayTimeUnit", "ms");
        json.WriteEndObject();

        void Begin(string name, string kind, int process, int thread, double at)
        {
            json.WriteStartObject();
            json.WriteString("name", name);
            json.WriteString("cat", "wrenclip");
            json.WriteString("ph", kind);
            json.WriteNumber("pid", process);
            json.WriteNumber("tid", thread);
            json.WriteNumber("ts", Math.Round(at * 1000));
        }
        void Name(string what, int process, int thread, string name)
        {
            Begin(what, "M", process, thread, 0);
            json.WriteStartObject("args");
            json.WriteString("name", name);
            json.WriteEndObject();
            json.WriteEndObject();
        }
        void Count(int process, double at, string name, double value)
        {
            Begin(name, "C", process, 0, at);
            json.WriteStartObject("args");
            json.WriteNumber("value", Math.Round(value, 2));
            json.WriteEndObject();
            json.WriteEndObject();
        }
    }

    // ------------------------------------------------------------------ Windows

    /// <summary>GPU load from the performance counters of Windows, as in Task Manager. Other programs only count towards the total.</summary>
    private sealed class GpuCounters : IDisposable
    {
        private readonly IntPtr _query, _counter;

        public GpuCounters()
        {
            if (PdhOpenQuery(null, 0, out _query) != 0) _query = 0;
            else if (PdhAddEnglishCounter(_query, @"\GPU Engine(*)\Utilization Percentage", 0, out _counter) != 0) _counter = 0;
        }

        /// <summary>Busiest engine each, -1 = not available.</summary>
        public (double Ui, double Core, double Pc, double Encode) Read(long ui, long core)
        {
            if (_counter == 0 || PdhCollectQueryData(_query) != 0) return (-1, -1, -1, -1);
            int size = 0;
            PdhGetFormattedCounterArray(_counter, 0x200, ref size, out _, 0);
            if (size == 0) return (-1, -1, -1, -1);
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (PdhGetFormattedCounterArray(_counter, 0x200, ref size, out int count, buffer) != 0) return (-1, -1, -1, -1);
                Dictionary<string, double> own = [], recorder = [], all = [], encode = [];
                for (int i = 0; i < count; i++)
                {
                    IntPtr item = buffer + i * 24;  // name, status, value
                    string name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(item)) ?? "";  // pid_1_luid_0x0_0x1_phys_0_eng_0_engtype_3D
                    int luid = name.IndexOf("luid_", StringComparison.Ordinal);
                    if (luid < 0 || Marshal.ReadInt32(item + 8) is not (0 or 1)) continue;
                    double value = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(item + 16));
                    string engine = name[luid..];
                    if (engine.EndsWith("engtype_VideoEncode", StringComparison.Ordinal)) Add(encode);
                    if (!engine.EndsWith("engtype_3D", StringComparison.Ordinal)) continue;
                    Add(all);
                    if (name.StartsWith($"pid_{ui}_", StringComparison.Ordinal)) Add(own);
                    else if (name.StartsWith($"pid_{core}_", StringComparison.Ordinal)) Add(recorder);

                    void Add(Dictionary<string, double> to) => to[engine] = to.GetValueOrDefault(engine) + value;
                }
                return (Top(own), Top(recorder), Top(all), Top(encode));
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }

            static double Top(Dictionary<string, double> engines) => engines.Count == 0 ? 0 : Math.Min(100, engines.Values.Max());
        }

        public void Dispose()
        {
            if (_query != 0) PdhCloseQuery(_query);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, Load;
        public ulong TotalPhys, AvailPhys, TotalPage, AvailPage, TotalVirtual, AvailVirtual, AvailExtended;
    }

    [DllImport("kernel32.dll")] private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
    [DllImport("kernel32.dll")] private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
    [DllImport("user32.dll", EntryPoint = "EnumDisplaySettingsW", CharSet = CharSet.Unicode)] private static extern bool EnumDisplaySettings(string device, int mode, [In, Out] byte[] data);
    [DllImport("pdh.dll", EntryPoint = "PdhOpenQueryW", CharSet = CharSet.Unicode)] private static extern int PdhOpenQuery(string? source, IntPtr user, out IntPtr query);
    [DllImport("pdh.dll", EntryPoint = "PdhAddEnglishCounterW", CharSet = CharSet.Unicode)] private static extern int PdhAddEnglishCounter(IntPtr query, string path, IntPtr user, out IntPtr counter);
    [DllImport("pdh.dll")] private static extern int PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll")] private static extern int PdhCloseQuery(IntPtr query);
    [DllImport("pdh.dll", EntryPoint = "PdhGetFormattedCounterArrayW")] private static extern int PdhGetFormattedCounterArray(IntPtr counter, uint format, ref int size, out int count, IntPtr items);
}
