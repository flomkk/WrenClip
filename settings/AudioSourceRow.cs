// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;

namespace WrenClip.Settings;

/// <summary>History of a level for the waveform (0 to 1 per tick, newest last).</summary>
public sealed class Waveform(int capacity = 120)
{
    private readonly float[] _values = new float[capacity];
    private int _next;

    public int Count { get; private set; }

    public event Action? Changed;

    /// <summary>0 = oldest.</summary>
    public float this[int index] => _values[(_next - Count + index + _values.Length) % _values.Length];

    public void Push(double value)
    {
        _values[_next] = (float)Math.Clamp(value, 0, 1);
        _next = (_next + 1) % _values.Length;
        Count = Math.Min(Count + 1, _values.Length);
        Changed?.Invoke();
    }

    public void Clear()
    {
        _next = Count = 0;
        Changed?.Invoke();
    }
}

/// <summary>Noise floor of a microphone for the "Lower while talking" display, same rule as AudioProcessor::TrackNoise in the core.</summary>
internal sealed class NoiseFloor
{
    private readonly float[] _last = Enumerable.Repeat(1f, 100).ToArray();  // 5 s at 20 values per second
    private int _next;
    private bool _known;

    /// <summary>Takes in the new level; true if it is at least 10 dB above the noise and above −45 dB.</summary>
    public bool Over(float level)
    {
        if (!_known && level <= 0) return false;
        _known = true;
        _last[_next] = level;
        _next = (_next + 1) % _last.Length;
        return level >= Math.Clamp(_last.Min() * 3.1623f, 0.0056234f, 0.1f);
    }
}

/// <summary>An audio source (device or program) with its values, as stored in the settings under audio.sources.</summary>
public sealed class AudioSourceRow : INotifyPropertyChanged
{
    public const int MaxTrack = 8;     // like kMaxAudioTracks in the core
    public const int MaxSources = 16;  // like kMaxAudioSources in the core

    public const int MinGain = -30, MaxGain = 12, GateOff = -60, MaxGate = -20, MaxOffset = 300;

    private static readonly string[] Keys = ["kind", "deviceId", "track", "name", "app", "label", "muted", "gainDb", "gateDb", "mono", "offsetMs", "duck"];

    private double _track = 1;
    private string _name = "", _label = "", _problem = "";
    private bool _missing, _muted, _mono, _duck, _notRunning, _quiet, _hot, _isFine;
    private int _gain, _gate = GateOff, _offset;

    /// <summary>"output" = playback (loopback), "input" = input (microphone …), "app" = a single program.</summary>
    public string Kind { get; init; } = "output";

    /// <summary>WASAPI endpoint ID; empty = Windows default device (and for programs).</summary>
    public string DeviceId { get; init; } = "";

    /// <summary>Program file in lower case, only for Kind "app".</summary>
    public string App { get; init; } = "";

    /// <summary>Keys from the file that the UI does not know; they are kept on saving.</summary>
    private JsonObject? _extra;

    public bool IsApp => Kind == "app";
    public bool IsInput => Kind == "input";

    /// <summary>Device or program name.</summary>
    public string Name
    {
        get => _name;
        set
        {
            if (Set(ref _name, value)) TextsChanged();
        }
    }

    /// <summary>Name given by the user; empty = device or program name.</summary>
    public string Label
    {
        get => _label;
        set
        {
            if (Set(ref _label, value)) OnChanged(nameof(SubText));
        }
    }

    /// <summary>Only the order of the tracks; the rank (1 to 8) goes into the file.</summary>
    public double Track
    {
        get => _track;
        set => Set(ref _track, value);
    }

    /// <summary>Where the own track was last: "Own track" leads back there.</summary>
    public double Home { get; set; } = 1;

    public bool Muted
    {
        get => _muted;
        set
        {
            if (!Set(ref _muted, value)) return;
            LaneChanged();
            OnChanged(nameof(MuteText));
        }
    }

    public int GainDb
    {
        get => _gain;
        set
        {
            if (Set(ref _gain, Math.Clamp(value, MinGain, MaxGain))) OnChanged(nameof(GainText));
        }
    }

    public int GateDb
    {
        get => _gate;
        set
        {
            if (Set(ref _gate, Math.Clamp(value, GateOff, MaxGate))) OnChanged(nameof(GateText));
        }
    }

    public bool Mono { get => _mono; set => Set(ref _mono, value); }

    public int OffsetMs
    {
        get => _offset;
        set
        {
            if (Set(ref _offset, Math.Clamp(value, -MaxOffset, MaxOffset))) OnChanged(nameof(OffsetText));
        }
    }

    public bool Duck { get => _duck; set => Set(ref _duck, value); }

    // ------------------------------------------------------------------ State (not saved)

    /// <summary>Device was not connected at the last sync.</summary>
    public bool Missing
    {
        get => _missing;
        set
        {
            if (Set(ref _missing, value)) LaneChanged();
        }
    }

    public bool NotRunning
    {
        get => _notRunning;
        set
        {
            if (Set(ref _notRunning, value)) LaneChanged();
        }
    }

    /// <summary>Nothing has been heard for a while.</summary>
    public bool Quiet
    {
        get => _quiet;
        set
        {
            if (Set(ref _quiet, value)) LaneChanged();
        }
    }

    public bool Hot
    {
        get => _hot;
        set
        {
            if (Set(ref _hot, value)) OnChanged(nameof(SubText));
        }
    }

    public bool IsFine
    {
        get => _isFine;
        set => Set(ref _isFine, value);
    }

    /// <summary>Why the row cannot be saved like this, otherwise empty.</summary>
    public string Problem
    {
        get => _problem;
        set => Set(ref _problem, value);
    }

    public bool Heard { get; set; }
    public Waveform Wave { get; } = new();

    // for the level display
    public int SilentTicks { get; set; }
    public int GateHold { get; set; }
    internal NoiseFloor Noise { get; set; } = new();
    public long HotUntil { get; set; }

    // ------------------------------------------------------------------ Texts

    /// <summary>No waveform: muted, device gone or program not running.</summary>
    public bool LaneBlank => Muted || Missing || NotRunning;

    private void LaneChanged()
    {
        OnChanged(nameof(LaneText));
        OnChanged(nameof(LaneBlank));
    }

    private string DeviceTitle => IsApp ? (Name.Length > 0 ? Name : App) : DeviceId.Length == 0 ? L.T("Windows-Standard") : Split(Name).Short;

    /// <summary>Windows names devices "System (TC-Helicon GoXLR)": what you recognize comes first, the hardware in parentheses.</summary>
    private static (string Short, string Hardware) Split(string name)
    {
        int at = name.IndexOf(" (", StringComparison.Ordinal);
        return at > 0 && name.EndsWith(')') ? (name[..at], name[(at + 2)..^1]) : (name, "");
    }

    /// <summary>Displayed name; input becomes the label.</summary>
    public string Title
    {
        get => Label.Length > 0 ? Label : DeviceTitle;
        set => Label = value == DeviceTitle ? "" : value;
    }

    public void TextsChanged()
    {
        OnChanged(nameof(Title));
        OnChanged(nameof(SubText));
        OnChanged(nameof(VolumeName));
        OnChanged(nameof(FineName));
        OnChanged(nameof(MoreName));
    }

    public string SubText
    {
        get
        {
            if (Hot) return L.T("Zu laut, stell es leiser");
            string kind = IsApp ? L.T("Nur dieses Programm") : IsInput ? L.T("Eingang") : L.T("Wiedergabe");
            if (!IsApp && DeviceId.Length == 0) return L.F("{0}, folgt Windows", kind);
            if (IsApp) return Label.Length > 0 ? $"{kind}, {DeviceTitle}" : kind;
            string device = Label.Length > 0 ? Name : Split(Name).Hardware;
            return device.Length > 0 ? $"{kind}, {device}" : kind;
        }
    }

    /// <summary>Text above the waveform, otherwise empty.</summary>
    public string LaneText =>
        Muted ? L.T("Stumm, in neuen Clips nicht zu hören")
        : Missing ? L.T("Nicht angeschlossen, wird gerade nicht aufgenommen")
        : NotRunning ? L.T("Läuft gerade nicht")
        : Quiet ? L.T("Gerade kein Ton") : "";

    public static string Decibel(int db) => (db > 0 ? "+" : db < 0 ? "\u2212" : "") + Math.Abs(db) + " dB";

    public string GainText => Decibel(GainDb);
    public string GateText => GateDb > GateOff ? Decibel(GateDb) : L.T("Aus");
    public string OffsetText => (OffsetMs < 0 ? "\u2212" : "") + Math.Abs(OffsetMs) + " ms";
    public string MuteText => Muted ? L.T("Wieder aufnehmen") : L.T("Stummschalten");
    public string VolumeName => L.F("Lautstärke {0}", Title);
    public string FineName => L.F("Feineinstellung für {0}", Title);
    public string MoreName => L.F("Mehr zu {0}", Title);

    // ------------------------------------------------------------------ File

    public static AudioSourceRow FromJson(JsonObject src)
    {
        string kind = src.Get("kind", "output");
        if (kind is not ("input" or "app")) kind = "output";
        var row = new AudioSourceRow
        {
            Kind = kind,
            DeviceId = kind == "app" ? "" : src.Get("deviceId", ""),
            App = kind == "app" ? src.Get("app", "").ToLowerInvariant() : "",
            Name = src.Get("name", ""),
            Label = src.Get("label", ""),
            Track = Math.Clamp(src.Get("track", 1), 1, MaxTrack),
            Muted = src.Get("muted", false),
            GainDb = src.Get("gainDb", 0),
            GateDb = src.Get("gateDb", GateOff),
            Mono = src.Get("mono", false),
            OffsetMs = src.Get("offsetMs", 0),
            Duck = src.Get("duck", false),
        };
        row.Home = row.Track;
        var extra = new JsonObject();
        foreach (var (key, value) in src)
            if (!Keys.Contains(key)) extra[key] = value?.DeepClone();
        if (extra.Count > 0) row._extra = extra;
        return row;
    }

    public JsonObject ToJson(int track)
    {
        var json = new JsonObject
        {
            ["kind"] = Kind,
            ["deviceId"] = DeviceId,
            ["track"] = track,
            ["name"] = IsApp || DeviceId.Length > 0 ? Name : "",
            ["app"] = App,
            ["label"] = Label.Trim(),
            ["muted"] = Muted,
            ["gainDb"] = GainDb,
            ["gateDb"] = GateDb,
            ["mono"] = Mono,
            ["offsetMs"] = OffsetMs,
            ["duck"] = Duck,
        };
        if (_extra != null)
            foreach (var (key, value) in _extra) json[key] = value?.DeepClone();
        return json;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? property = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnChanged(property);
        return true;
    }

    private void OnChanged([CallerMemberName] string? property = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
}
