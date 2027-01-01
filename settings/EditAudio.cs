// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;

namespace WrenClip.Settings;

/// <summary>
/// Plays several audio tracks of a clip at once in the editor. The MediaElement of Windows only knows the first one; here a helper
/// process (WrenClipEncoder.exe --edit-audio) decodes all of them, and they are mixed while playing, so switches and sliders take
/// effect at once. The picture leads: the sound follows the position of the player.
/// </summary>
internal sealed class EditAudio : IDisposable
{
    private const int Rate = 48000, Block = 4800, Chunk = 960, Queue = 6, Magic = 0x4143434C;
    private const double DeviceDelay = 0.03;   // seconds between the sound card's counter and the ear
    private const int Search = 480;            // when stretching: this far the best continuation is searched

    private readonly Process _process;
    private readonly Thread _thread;
    private readonly AutoResetEvent _wake = new(false);
    private readonly object _lock = new();
    private readonly Dictionary<long, short[][]> _blocks = [];

    // from the UI (_lock)
    private double _clock, _speed = 1;
    private long _clockAt, _movedAt;
    private bool _running, _moving;            // moving: the picture really runs; after a jump the player needs a moment
    private float[] _gains = [];

    private volatile bool _stop;
    private int _tracks;
    private float[] _gainsNow = [];

    public string FilePath { get; }
    /// <summary>The first sound is there. Until then the player keeps its own.</summary>
    public bool Ready { get; private set; }
    public bool Broken { get; private set; }
    /// <summary>For measuring: deviation from the picture in seconds, and how often the sound had to jump.</summary>
    internal double Offset { get; private set; }
    internal int Jumps { get; private set; }
    internal float Peak { get; private set; }

    /// <summary>started: the helper from Start, if it was started beforehand in the background.</summary>
    public EditAudio(string path, Process? started = null)
    {
        FilePath = path;
        _process = started ?? Start(path);
        MainWindow.CoreReaders[_process] = path;  // renaming and deleting terminate it
        _thread = new Thread(Run) { IsBackground = true, Name = "Edit audio", Priority = ThreadPriority.Highest };
        _thread.Start();
    }

    public static Process Start(string path) => MainWindow.StartCore(["--edit-audio", path], input: true);

    /// <summary>Position of the picture (seconds in the original), speed and volume per track; not running = silence at once.</summary>
    public void Follow(double position, double speed, bool running, float[] gains)
    {
        bool wake;
        long now = Stopwatch.GetTimestamp();
        lock (_lock)
        {
            bool before = _running && _moving;
            double step = position - _clock;
            if (!running || !_running || step < 0 || step > 0.5 * Math.Max(1, speed)) _moving = false;  // started or jumped
            else if (step > 0) (_moving, _movedAt) = (true, now);
            else if (Stopwatch.GetElapsedTime(_movedAt, now).TotalSeconds > 0.12) _moving = false;
            (_clock, _speed, _running, _gains, _clockAt) = (position, speed, running, gains, now);
            wake = before != (_running && _moving);
        }
        if (wake) _wake.Set();
    }

    private (double Position, double Speed, bool Running) Now()
    {
        lock (_lock)
        {
            double since = Stopwatch.GetElapsedTime(_clockAt).TotalSeconds;
            // no news for a while: the window hangs or playback ended without a message
            return (_clock + since * _speed, _speed, _running && _moving && since < 0.6);
        }
    }

    private void Run()
    {
        Output? output = null;
        try
        {
            Load(0);
            Ready = true;
            while (!_stop)
            {
                if (!Now().Running)
                {
                    output?.Dispose();
                    output = null;
                    Peak = 0;
                    _wake.WaitOne(500);
                    continue;
                }
                output ??= new Output();
                Play(output);
                output.Reset();
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or ObjectDisposedException)
        {
            if (!_stop) DebugLog.Write("WARN", "Edit audio: " + DebugLog.Msg(ex));
        }
        finally
        {
            Broken = true;
            Ready = false;
            output?.Dispose();
        }
    }

    /// <summary>From one start or jump to the next stop or jump.</summary>
    private void Play(Output output)
    {
        double source = Now().Position * Rate;
        Prefetch(source, 2);  // takes the longest after a jump, so look at the clock again afterwards
        source = (Now().Position + DeviceDelay * Now().Speed) * Rate;
        double drift = 0, shift = 0;
        int pieces = 0;
        float[] tail = new float[Chunk * 2], mix = new float[Chunk * 2];
        bool stretching = false;
        Array.Clear(_gainsNow);
        while (!_stop)
        {
            var (position, speed, running) = Now();
            if (!running) return;
            if (output.Queued >= Queue)
            {
                if (!Prefetch(source, 10, 1)) output.Wait();
                continue;
            }
            double heard = source / Rate - (output.Delay + DeviceDelay) * speed, error = heard - position;
            Offset = error;
            // the picture jumped, or it didn't keep the pace after a change of speed (then it stays off, so look at the average)
            if (Math.Abs(error) > 0.3 || (++pieces > 15 && Math.Abs(drift) > 0.06))
            {
                Jumps++;
                return;
            }
            drift += (error - drift) * 0.08;
            // off for longer: run a trace faster or slower, that can't be heard
            shift = Math.Abs(drift) > 0.015 ? -Math.Clamp(drift * 0.3, -0.01, 0.01) : 0;
            double step = speed * (1 + shift);
            Prefetch(source, 3);
            if (Math.Abs(speed - 1) < 0.02)
            {
                Resample(source, step, mix);
                source += Chunk * step;
                stretching = false;
            }
            else
            {
                source = Stretch(source, step, mix, tail, ref stretching);
            }
            output.Write(mix);
            float peak = 0;
            foreach (float v in mix) peak = Math.Max(peak, Math.Abs(v));
            Peak = peak;
        }
    }

    private void Resample(double from, double step, float[] mix)
    {
        long first = (long)Math.Floor(from);
        int need = (int)Math.Ceiling(Chunk * step) + 2;
        float[] src = Mixed(first, need, ramp: true);
        for (int i = 0; i < Chunk; i++)
        {
            double at = from - first + i * step;
            int k = (int)at;
            float t = (float)(at - k);
            for (int c = 0; c < 2; c++) mix[i * 2 + c] = src[k * 2 + c] + (src[k * 2 + 2 + c] - src[k * 2 + c]) * t;
        }
    }

    /// <summary>Other speed at the same pitch: overlapping pieces, each placed where it continues the previous one best.</summary>
    private double Stretch(double from, double step, float[] mix, float[] tail, ref bool running)
    {
        long at = (long)from;
        float[] src = Mixed(at - Search, 2 * Chunk + 2 * Search, ramp: true);
        int best = Search;
        if (running)
        {
            double top = double.MinValue;
            for (int o = 0; o <= 2 * Search; o += 4)
            {
                double sum = 0, energy = 1e-6;
                for (int i = 0; i < Chunk; i += 6)
                {
                    float v = src[(o + i) * 2] + src[(o + i) * 2 + 1];
                    sum += v * (tail[i * 2] + tail[i * 2 + 1]);
                    energy += v * v;
                }
                double score = sum / Math.Sqrt(energy);
                if (score > top) (top, best) = (score, o);
            }
        }
        for (int i = 0; i < Chunk; i++)
        {
            float t = running ? 0.5f - 0.5f * MathF.Cos(MathF.PI * i / Chunk) : 1;
            for (int c = 0; c < 2; c++) mix[i * 2 + c] = src[(best + i) * 2 + c] * t + tail[i * 2 + c] * (1 - t);
        }
        Array.Copy(src, (best + Chunk) * 2, tail, 0, Chunk * 2);
        running = true;
        return from + Chunk * step;
    }

    /// <summary>All tracks with their volume; it changes gradually within the piece, a hard step would click.</summary>
    private float[] Mixed(long from, int count, bool ramp)
    {
        float[] target;
        lock (_lock) target = _gains;
        var result = new float[count * 2];
        for (int t = 0; t < _tracks; t++)
        {
            float a = _gainsNow[t], b = t < target.Length ? target[t] : 0;
            if (ramp) _gainsNow[t] = b;
            if (a == 0 && b == 0) continue;
            for (int i = 0; i < count;)
            {
                long sample = from + i, block = Math.DivRem(sample, Block, out long inside);
                if (sample < 0)
                {
                    i++;
                    continue;
                }
                int part = (int)Math.Min(count - i, Block - inside);
                if (_blocks.TryGetValue(block, out var data))
                {
                    short[] pcm = data[t];
                    for (int k = 0; k < part; k++)
                    {
                        float g = (a + (b - a) * Math.Min(1f, (i + k) / (float)Chunk)) / 32768f;
                        result[(i + k) * 2] += pcm[(inside + k) * 2] * g;
                        result[(i + k) * 2 + 1] += pcm[(inside + k) * 2 + 1] * g;
                    }
                }
                i += part;
            }
        }
        return result;
    }

    /// <summary>Loads what will be needed next, at most <paramref name="most"/> blocks. True if there was something to load.</summary>
    private bool Prefetch(double source, int ahead, int most = int.MaxValue)
    {
        long first = Math.Max(0, (long)(source - Search) / Block);
        bool any = false;
        for (long b = first; b <= first + ahead && most > 0; b++)
        {
            if (_blocks.ContainsKey(b)) continue;
            Load(b);
            any = true;
            most--;
        }
        if (_blocks.Count > 60)
            foreach (long old in _blocks.Keys.Where(k => k < first - 5 || k > first + 40).ToList()) _blocks.Remove(old);
        return any;
    }

    private void Load(long block)
    {
        _process.StandardInput.Write(string.Create(CultureInfo.InvariantCulture, $"{block * Block}\n"));
        _process.StandardInput.Flush();
        var stream = _process.StandardOutput.BaseStream;
        byte[] head = new byte[16];
        stream.ReadExactly(head);
        int tracks = BinaryPrimitives.ReadInt32LittleEndian(head.AsSpan(4));
        if (BinaryPrimitives.ReadInt32LittleEndian(head) != Magic || tracks is < 1 or > 64) throw new InvalidDataException("unexpected data");
        var data = new short[tracks][];
        for (int t = 0; t < tracks; t++)
        {
            data[t] = new short[Block * 2];
            stream.ReadExactly(MemoryMarshal.AsBytes(data[t].AsSpan()));
        }
        if (_tracks != tracks) (_tracks, _gainsNow) = (tracks, new float[tracks]);
        _blocks[block] = data;
    }

    public void Dispose()
    {
        _stop = true;
        _wake.Set();
        MainWindow.CoreReaders.Remove(_process);
        try
        {
            if (!_process.HasExited) _process.Kill();  // immediately, so the file is free right away
            _process.WaitForExit(1000);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // already terminated
        }
        _thread.Join(1000);
        _process.Dispose();
    }

    /// <summary>The default output device, 16 bit stereo.</summary>
    private sealed class Output : IDisposable
    {
        private readonly IntPtr _device;
        private readonly AutoResetEvent _done = new(false);
        private readonly IntPtr[] _headers = new IntPtr[Queue];
        private readonly IntPtr[] _data = new IntPtr[Queue];
        private readonly short[] _pcm = new short[Chunk * 2];
        private int _next;

        public Output()
        {
            var format = new WaveFormat { Tag = 1, Channels = 2, Rate = Rate, BytesPerSecond = Rate * 4, Align = 4, Bits = 16 };
            int r = waveOutOpen(out _device, uint.MaxValue, ref format, _done.SafeWaitHandle.DangerousGetHandle(), IntPtr.Zero, 0x50000);
            if (r != 0) throw new InvalidOperationException($"no output device ({r})");
            for (int i = 0; i < Queue; i++)
            {
                _data[i] = Marshal.AllocHGlobal(Chunk * 4);
                _headers[i] = Marshal.AllocHGlobal(Marshal.SizeOf<WaveHeader>());
                Marshal.StructureToPtr(new WaveHeader { Data = _data[i], Length = Chunk * 4 }, _headers[i], false);
                waveOutPrepareHeader(_device, _headers[i], Marshal.SizeOf<WaveHeader>());
            }
        }

        private static readonly int FlagsAt = (int)Marshal.OffsetOf<WaveHeader>(nameof(WaveHeader.Flags));
        private bool InQueue(int i) => (Marshal.ReadInt32(_headers[i], FlagsAt) & 0x10) != 0;

        public int Queued => Enumerable.Range(0, Queue).Count(InQueue);

        /// <summary>Seconds that are written but not played yet.</summary>
        public double Delay
        {
            get
            {
                var time = new MmTime { Type = 2 };  // samples
                waveOutGetPosition(_device, ref time, Marshal.SizeOf<MmTime>());
                uint waiting = _written - (time.Type == 2 ? time.Value : _written);
                return waiting > Rate ? 0 : waiting / (double)Rate;
            }
        }
        private uint _written;

        public void Wait() => _done.WaitOne(20);

        public void Write(float[] mix)
        {
            while (InQueue(_next)) Wait();
            // several tracks together can be louder than full scale: bend instead of clipping
            for (int i = 0; i < _pcm.Length; i++)
            {
                float v = mix[i], a = Math.Abs(v);
                if (a > 0.8f) v = MathF.Sign(v) * (0.8f + 0.2f * MathF.Tanh((a - 0.8f) / 0.2f));
                _pcm[i] = (short)(v * 32767);
            }
            Marshal.Copy(_pcm, 0, _data[_next], _pcm.Length);
            if (waveOutWrite(_device, _headers[_next], Marshal.SizeOf<WaveHeader>()) is var r and not 0) throw new InvalidOperationException($"output device lost ({r})");
            _next = (_next + 1) % Queue;
            _written += Chunk;
        }

        public void Reset()
        {
            waveOutReset(_device);
            _written = 0;
        }

        public void Dispose()
        {
            waveOutReset(_device);
            for (int i = 0; i < Queue; i++)
            {
                waveOutUnprepareHeader(_device, _headers[i], Marshal.SizeOf<WaveHeader>());
                Marshal.FreeHGlobal(_headers[i]);
                Marshal.FreeHGlobal(_data[i]);
            }
            waveOutClose(_device);
            _done.Dispose();
        }

        [StructLayout(LayoutKind.Sequential, Pack = 2)]
        private struct WaveFormat { public ushort Tag, Channels; public int Rate, BytesPerSecond; public ushort Align, Bits, Extra; }
        [StructLayout(LayoutKind.Sequential)]
        private struct WaveHeader { public IntPtr Data; public int Length, Recorded; public IntPtr User; public int Flags, Loops; public IntPtr Next, Reserved; }
        [StructLayout(LayoutKind.Sequential)]
        private struct MmTime { public int Type; public uint Value, Rest; }

        [DllImport("winmm.dll")] private static extern int waveOutOpen(out IntPtr device, uint id, ref WaveFormat format, IntPtr callback, IntPtr instance, int flags);
        [DllImport("winmm.dll")] private static extern int waveOutPrepareHeader(IntPtr device, IntPtr header, int size);
        [DllImport("winmm.dll")] private static extern int waveOutUnprepareHeader(IntPtr device, IntPtr header, int size);
        [DllImport("winmm.dll")] private static extern int waveOutWrite(IntPtr device, IntPtr header, int size);
        [DllImport("winmm.dll")] private static extern int waveOutReset(IntPtr device);
        [DllImport("winmm.dll")] private static extern int waveOutClose(IntPtr device);
        [DllImport("winmm.dll")] private static extern int waveOutGetPosition(IntPtr device, ref MmTime time, int size);
    }
}
