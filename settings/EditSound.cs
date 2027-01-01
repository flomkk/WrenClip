// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace WrenClip.Settings;

/// <summary>Something on the music track: a song, one of the built-in noises or a spoken comment.</summary>
public sealed class EditSound : EditBar
{
    public string File { get; set; } = "";
    /// <summary>One of the built-in noises (Noises.All); then File is empty.</summary>
    public string Noise { get; set; } = "";
    /// <summary>Spoken comment: stays as loud as it is, and the music becomes quieter for it.</summary>
    public bool Voice { get; set; }
    public double From { get; set; }      // second of the file at which it begins
    public double Length { get; set; }    // of the whole file, seconds
    public double Gain { get; set; }      // dB
    public double FadeIn { get; set; }
    public double FadeOut { get; set; }

    [JsonIgnore] public string Path => Noise != "" ? Noises.FileOf(Noise) : File;
    [JsonIgnore] public string Name => Voice ? L.T("Kommentar") : Noise != "" ? Noises.NameOf(Noise) : System.IO.Path.GetFileNameWithoutExtension(File);
    [JsonIgnore] public bool IsMusic => !Voice && Noise == "";

    public override double MaxLength => Math.Max(0.1, Length - From);
    public override void TrimStart(double start)
    {
        start = Math.Max(start, Start - From);  // there is nothing before the beginning of the file
        (From, Start) = (From + start - Start, start);
    }

    /// <summary>Same as level() in src/output/SoundLayers.cpp.</summary>
    public double FadeAt(double sequence) =>
        (FadeIn > 0 ? Math.Clamp((sequence - Start) / FadeIn, 0, 1) : 1) * (FadeOut > 0 ? Math.Clamp((End - sequence) / FadeOut, 0, 1) : 1);

    public EditSound Cut(double at)
    {
        var second = (EditSound)MemberwiseClone();
        second.TrimStart(at);
        (second.FadeIn, FadeOut, End) = (0, 0, at);
        return second;
    }

    public JsonObject ToSpec(double shift, double trackGain, bool duck) => new()
    {
        ["file"] = Path, ["start"] = Start - shift, ["end"] = Math.Min(End, Start + MaxLength) - shift, ["from"] = From, ["gain"] = Gain + trackGain,
        ["fadeIn"] = FadeIn, ["fadeOut"] = FadeOut, ["duck"] = duck && IsMusic,
    };
}

/// <summary>The noises of the library. WrenClip computes them itself, so they belong to nobody and may be used in every video.</summary>
internal static class Noises
{
    private const int Rate = 48000, Version = 1;

    public static (string Id, string Name)[] All =>
        [("hit", L.T("Treffer")), ("whoosh", L.T("Whoosh")), ("bass", L.T("Bass")), ("rise", L.T("Spannung")), ("shutter", L.T("Kameraklick")), ("roll", L.T("Trommelwirbel"))];
    public static string NameOf(string id) => All.FirstOrDefault(n => n.Id == id).Name ?? id;

    public static string FileOf(string id)
    {
        string file = Path.Combine(Core.LocalDir, "sounds", $"{id}-{Version}.wav");
        if (File.Exists(file)) return file;
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        string temp = file + ".tmp";
        WriteWave(temp, Make(id), 2);
        File.Move(temp, file, overwrite: true);
        return file;
    }

    public static void WriteWave(string file, short[] pcm, int channels)
    {
        using var stream = File.Create(file);
        WriteHead(stream, pcm.Length * 2, channels);
        stream.Write(MemoryMarshal.AsBytes(pcm.AsSpan()));
    }

    public static void WriteHead(Stream stream, int bytes, int channels)
    {
        using var w = new BinaryWriter(stream, System.Text.Encoding.ASCII, leaveOpen: true);
        w.Write("RIFF"u8); w.Write(36 + bytes); w.Write("WAVEfmt "u8); w.Write(16); w.Write((short)1); w.Write((short)channels);
        w.Write(Rate); w.Write(Rate * 2 * channels); w.Write((short)(2 * channels)); w.Write((short)16); w.Write("data"u8); w.Write(bytes);
    }

    private static short[] Make(string id)
    {
        double length = id switch { "hit" => 1.0, "whoosh" => 1.0, "bass" => 2.2, "rise" => 4.0, "shutter" => 0.5, _ => 3.0 };
        int count = (int)(length * Rate);
        var random = new Random(7);
        double Noise() => random.NextDouble() * 2 - 1;
        var left = new double[count];
        var right = new double[count];
        double phase = 0, phase2 = 0;
        double[] low = new double[2], band = new double[2];

        // noise through a filter whose pitch can move (state variable filter)
        double Band(int c, double input, double hertz, double width)
        {
            double f = 2 * Math.Sin(Math.PI * Math.Min(hertz, 7000) / Rate);
            low[c] += f * band[c];
            double high = input - low[c] - width * band[c];
            band[c] += f * high;
            return band[c];
        }
        void Drum(double at, double volume, double decay)
        {
            double turn = 0;
            for (int i = (int)(at * Rate), k = 0; i < count && k < decay * 6 * Rate; i++, k++)
            {
                double t = (double)k / Rate;
                turn += 2 * Math.PI * (175 + 90 * Math.Exp(-t * 60)) / Rate;
                double body = Math.Sin(turn) * 0.5 * Math.Exp(-t / decay), snare = 0.6 * Math.Exp(-t / (decay * 0.8));
                left[i] += volume * (body + Noise() * snare);
                right[i] += volume * (body + Noise() * snare);
            }
        }
        if (id == "roll")
        {
            for (double at = 0; at < 2.35; at += 0.047) Drum(at, 0.1 + 0.4 * Math.Pow(at / 2.35, 1.6) * (0.9 + 0.2 * random.NextDouble()), 0.03);
            Drum(2.4, 1, 0.11);
        }
        else
            for (int i = 0; i < count; i++)
            {
                double t = (double)i / Rate, p = t / length;
                double Both(double hertz, double width, int c) => Band(c, Noise(), hertz, width);
                switch (id)
                {
                    case "hit":
                        phase += 2 * Math.PI * (48 + 170 * Math.Exp(-t * 32)) / Rate;
                        double thump = Math.Tanh(2.2 * Math.Sin(phase) * Math.Exp(-t * 6.5)), crack = Math.Exp(-t * 55) * 0.7;
                        (left[i], right[i]) = (thump + Noise() * crack, thump + Noise() * crack);
                        break;
                    case "whoosh":
                        double swell = Math.Pow(Math.Sin(Math.PI * Math.Pow(p, 1.35)), 2.2), pitch = 250 + 3600 * Math.Pow(Math.Sin(Math.PI * Math.Min(1, p * 1.05)), 2);
                        (left[i], right[i]) = (Both(pitch, 0.55, 0) * swell * (1.25 - p), Both(pitch * 1.06, 0.55, 1) * swell * (0.35 + p));
                        break;
                    case "bass":
                        phase += 2 * Math.PI * (30 + 75 * Math.Exp(-t * 2.6)) / Rate;
                        double deep = Math.Tanh(1.9 * Math.Sin(phase) * Math.Min(1, t * 200) * Math.Exp(-t * 1.5));
                        left[i] = right[i] = deep * Math.Min(1, (length - t) * 5);
                        break;
                    case "rise":
                        double tone = 110 * Math.Pow(2, 2 * p * p);
                        phase += 2 * Math.PI * tone / Rate;
                        phase2 += 2 * Math.PI * tone * 1.507 / Rate;
                        double pulse = 0.75 + 0.25 * Math.Sin(2 * Math.PI * (3 * t + 1.6 * t * t)), loud = Math.Pow(p, 1.7) * Math.Min(1, (length - t) * 40);
                        double chord = 0.35 * (Math.Sin(phase) + 0.5 * Math.Sin(2 * phase) + 0.3 * Math.Sin(3 * phase) + 0.6 * Math.Sin(phase2));
                        (left[i], right[i]) = ((chord * pulse + Both(400 + 5000 * p * p, 0.7, 0) * 0.5) * loud, (chord * pulse + Both(430 + 5200 * p * p, 0.7, 1) * 0.5) * loud);
                        break;
                    default:  // shutter: opens and closes
                        double Click(double at) => t < at ? 0 : Math.Exp(-(t - at) * 130) + 0.25 * Math.Exp(-(t - at) * 28);
                        double snap = Click(0.005) + 0.8 * Click(0.105);
                        (left[i], right[i]) = (Both(2600, 0.8, 0) * snap, Both(2900, 0.8, 1) * snap);
                        break;
                }
            }
        double top = Math.Max(left.Max(Math.Abs), right.Max(Math.Abs)), scale = 0.8 / Math.Max(top, 1e-6) * 32767;
        var pcm = new short[count * 2];
        for (int i = 0; i < count; i++)
        {
            double end = Math.Min(1, (count - i) / 480.0);  // no click at the end
            (pcm[i * 2], pcm[i * 2 + 1]) = ((short)(left[i] * scale * end), (short)(right[i] * scale * end));
        }
        return pcm;
    }
}

/// <summary>Records the microphone into a WAV file (48 kHz, mono) for a spoken comment.</summary>
internal sealed class VoiceRecorder : IDisposable
{
    private const int Buffers = 8, Bytes = 4800;  // 50 ms each
    private readonly IntPtr _device;
    private readonly AutoResetEvent _filled = new(false);
    private readonly IntPtr[] _headers = new IntPtr[Buffers];
    private readonly FileStream _file;
    private readonly Thread _thread;
    private volatile bool _stop;
    private int _written;

    public string FilePath { get; }
    public double Seconds => _written / 96000.0;

    /// <summary>deviceId: of Windows, as in the audio sources; empty = the default device. Throws if it cannot be opened.</summary>
    public VoiceRecorder(string file, string deviceId)
    {
        FilePath = file;
        var format = new WaveFormat { Tag = 1, Channels = 1, Rate = 48000, BytesPerSecond = 96000, Align = 2, Bits = 16 };
        int r = waveInOpen(out _device, Find(deviceId), ref format, _filled.SafeWaitHandle.DangerousGetHandle(), IntPtr.Zero, 0x50000);
        if (r != 0) throw new InvalidOperationException($"no microphone ({r})");
        _file = File.Create(file);
        Noises.WriteHead(_file, 0, 1);
        for (int i = 0; i < Buffers; i++)
        {
            _headers[i] = Marshal.AllocHGlobal(Marshal.SizeOf<WaveHeader>());
            Marshal.StructureToPtr(new WaveHeader { Data = Marshal.AllocHGlobal(Bytes), Length = Bytes }, _headers[i], false);
            waveInPrepareHeader(_device, _headers[i], Marshal.SizeOf<WaveHeader>());
            waveInAddBuffer(_device, _headers[i], Marshal.SizeOf<WaveHeader>());
        }
        _thread = new Thread(Run) { IsBackground = true, Name = "Voice recorder" };
        waveInStart(_device);
        _thread.Start();
    }

    private static uint Find(string deviceId)
    {
        const uint idOf = 0x0811, sizeOf = 0x0812;  // DRV_QUERYFUNCTIONINSTANCEID, …SIZE
        for (uint i = 0; deviceId.Length > 0 && i < waveInGetNumDevs(); i++)
        {
            var size = new byte[8];
            if (waveInMessage((IntPtr)i, sizeOf, size, IntPtr.Zero) != 0) continue;
            int bytes = BitConverter.ToInt32(size);
            if (bytes is < 2 or > 4096) continue;
            var text = new byte[bytes];
            if (waveInMessage((IntPtr)i, idOf, text, (IntPtr)bytes) == 0 && System.Text.Encoding.Unicode.GetString(text).TrimEnd('\0') == deviceId) return i;
        }
        return uint.MaxValue;
    }

    private void Run()
    {
        int next = 0;
        var data = new byte[Bytes];
        while (true)
        {
            var head = Marshal.PtrToStructure<WaveHeader>(_headers[next]);
            if ((head.Flags & 1) == 0)  // not filled yet
            {
                if (_stop) return;
                _filled.WaitOne(100);
                continue;
            }
            Marshal.Copy(head.Data, data, 0, head.Recorded);
            _file.Write(data, 0, head.Recorded);
            _written += head.Recorded;
            if (!_stop) waveInAddBuffer(_device, _headers[next], Marshal.SizeOf<WaveHeader>());
            else if (head.Recorded == 0) return;
            else Marshal.WriteInt32(_headers[next], FlagsAt, 0);
            next = (next + 1) % Buffers;
        }
    }

    private static readonly int FlagsAt = (int)Marshal.OffsetOf<WaveHeader>(nameof(WaveHeader.Flags));

    /// <summary>Ends the recording; the file is complete afterwards.</summary>
    public void Dispose()
    {
        _stop = true;
        waveInReset(_device);  // hands back all buffers, also the half-filled one
        _filled.Set();
        _thread.Join(2000);
        for (int i = 0; i < Buffers; i++)
        {
            IntPtr data = Marshal.PtrToStructure<WaveHeader>(_headers[i]).Data;
            waveInUnprepareHeader(_device, _headers[i], Marshal.SizeOf<WaveHeader>());
            Marshal.FreeHGlobal(data);
            Marshal.FreeHGlobal(_headers[i]);
        }
        waveInClose(_device);
        _file.Position = 0;
        Noises.WriteHead(_file, _written, 1);
        _file.Dispose();
        _filled.Dispose();
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WaveFormat { public ushort Tag, Channels; public int Rate, BytesPerSecond; public ushort Align, Bits, Extra; }
    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHeader { public IntPtr Data; public int Length, Recorded; public IntPtr User; public int Flags, Loops; public IntPtr Next, Reserved; }

    [DllImport("winmm.dll")] private static extern uint waveInGetNumDevs();
    [DllImport("winmm.dll")] private static extern int waveInMessage(IntPtr device, uint message, byte[] first, IntPtr second);
    [DllImport("winmm.dll")] private static extern int waveInOpen(out IntPtr device, uint id, ref WaveFormat format, IntPtr callback, IntPtr instance, int flags);
    [DllImport("winmm.dll")] private static extern int waveInPrepareHeader(IntPtr device, IntPtr header, int size);
    [DllImport("winmm.dll")] private static extern int waveInUnprepareHeader(IntPtr device, IntPtr header, int size);
    [DllImport("winmm.dll")] private static extern int waveInAddBuffer(IntPtr device, IntPtr header, int size);
    [DllImport("winmm.dll")] private static extern int waveInStart(IntPtr device);
    [DllImport("winmm.dll")] private static extern int waveInReset(IntPtr device);
    [DllImport("winmm.dll")] private static extern int waveInClose(IntPtr device);
}
