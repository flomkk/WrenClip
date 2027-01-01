// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace WrenClip.Settings;

// Effects of the editor view (Agent 3): color like Lumetri, transitions, motion with keyframes, reverse/freeze frame, titles,
// audio and export presets. Everything is stored as separate fields in the draft; older drafts without these fields load with
// the default values. The core applies it on export (src/output/ClipEditor.*, EditEffects.*).

/// <summary>Keyframe of a motion; time in seconds of the original, values in between are interpolated linearly.</summary>
public sealed class EditKey
{
    public double Time { get; set; }
    public double PosX { get; set; }       // fraction of the picture width, 0 = center
    public double PosY { get; set; }
    public double Scale { get; set; } = 1; // 1 = 100 %
    public double Rotation { get; set; }   // degrees
    public double Opacity { get; set; } = 1;
    public double VolumeDb { get; set; }
}

/// <summary>Lumetri "Basic correction" and "Creative". Default values leave the picture unchanged.</summary>
public sealed class EditColor
{
    public double Exposure { get; set; }     // stops, -3 … 3
    public double Contrast { get; set; }     // -100 … 100
    public double Highlights { get; set; }
    public double Shadows { get; set; }
    public double Whites { get; set; }
    public double Blacks { get; set; }
    public double Temperature { get; set; }
    public double Tint { get; set; }
    public double Saturation { get; set; } = 100;  // 0 … 200
    public double Vibrance { get; set; }
    public double Sharpen { get; set; }      // 0 … 100
    public double Vignette { get; set; }     // -100 … 100
    public double Fade { get; set; }         // 0 … 100
    public string Look { get; set; } = "";   // name of the chosen preset (display only)

    public bool Active => Exposure != 0 || Contrast != 0 || Highlights != 0 || Shadows != 0 || Whites != 0 || Blacks != 0 || Temperature != 0 ||
                          Tint != 0 || Saturation != 100 || Vibrance != 0 || Sharpen != 0 || Vignette != 0 || Fade != 0;

    public void Reset() => CopyFrom(new EditColor());

    public void CopyFrom(EditColor o)
    {
        (Exposure, Contrast, Highlights, Shadows, Whites, Blacks) = (o.Exposure, o.Contrast, o.Highlights, o.Shadows, o.Whites, o.Blacks);
        (Temperature, Tint, Saturation, Vibrance, Sharpen, Vignette, Fade, Look) = (o.Temperature, o.Tint, o.Saturation, o.Vibrance, o.Sharpen, o.Vignette, o.Fade, o.Look);
    }

    /// <summary>Presets: ID → values. The UI shows the names translated.</summary>
    public static (string Id, string Name, EditColor Values, bool Film)[] Looks =>
    [
        ("vivid", L.T("Lebendig"), new EditColor { Contrast = 15, Saturation = 135, Vibrance = 30, Sharpen = 20 }, false),
        ("warm", L.T("Warm"), new EditColor { Temperature = 35, Tint = 5, Contrast = 8, Saturation = 110 }, false),
        ("cool", L.T("Kühl"), new EditColor { Temperature = -35, Contrast = 8, Saturation = 105 }, false),
        ("cinema", L.T("Kino"), new EditColor { Contrast = 25, Saturation = 85, Temperature = -12, Shadows = -10, Vignette = 35, Fade = 10 }, true),
        ("faded", L.T("Verblasst"), new EditColor { Contrast = -15, Saturation = 80, Fade = 40, Highlights = -10 }, true),
        ("bw", L.T("Schwarzweiß"), new EditColor { Saturation = 0, Contrast = 20 }, true),
        ("punch", L.T("Kontrastreich"), new EditColor { Contrast = 40, Blacks = -15, Whites = 15, Sharpen = 30, Saturation = 115 }, false),
        ("retro", L.T("Retro"), new EditColor { Temperature = 25, Tint = 12, Saturation = 90, Fade = 30, Vignette = 25, Contrast = -5 }, true),
        ("night", L.T("Nacht"), new EditColor { Exposure = -0.5, Temperature = -45, Contrast = 20, Saturation = 75, Vignette = 40 }, false),
        ("neon", L.T("Neon"), new EditColor { Contrast = 30, Saturation = 165, Vibrance = 40, Tint = 25, Temperature = -20, Blacks = -10 }, false),
        ("sunset", L.T("Abendrot"), new EditColor { Temperature = 60, Tint = 25, Saturation = 120, Highlights = -15, Contrast = 10 }, false),
        ("ice", L.T("Eis"), new EditColor { Temperature = -60, Tint = -10, Exposure = 0.3, Saturation = 80, Whites = 15 }, false),
        ("film", L.T("Film"), new EditColor { Contrast = 12, Saturation = 90, Temperature = 10, Tint = -6, Fade = 18, Shadows = 12, Highlights = -18 }, true),
        ("matte", L.T("Matt"), new EditColor { Contrast = -25, Blacks = 25, Saturation = 85, Fade = 25 }, true),
        ("sepia", L.T("Sepia"), new EditColor { Saturation = 22, Temperature = 75, Tint = 12, Contrast = 8, Fade = 12 }, true),
        ("clear", L.T("Klar"), new EditColor { Contrast = 12, Sharpen = 45, Vibrance = 18, Highlights = -10, Shadows = 15 }, false),
    ];
}

/// <summary>Something that lies over the video for a while: a bar in the rows above it. Times in seconds of the sequence (of the finished clip).</summary>
public abstract class EditBar
{
    public double Start { get; set; }
    public double End { get; set; }

    public bool At(double sequence) => sequence >= Start && sequence < End;
    /// <summary>The longest it can be from its start on.</summary>
    [JsonIgnore] public virtual double MaxLength => double.MaxValue;
    /// <summary>Later or earlier beginning, the end stays.</summary>
    public virtual void TrimStart(double start) => Start = start;
}

/// <summary>An effect on the picture (src/output/PictureFx.cpp). Place and size as fractions of the whole picture.</summary>
public sealed class EditEffect : EditBar
{
    public string Kind { get; set; } = "";
    public double Strength { get; set; } = 0.5;
    public double X { get; set; } = 0.5;
    public double Y { get; set; } = 0.5;
    public double W { get; set; } = 0.3;
    public double H { get; set; } = 0.3;

    /// <summary>Covers a rectangle that the user places.</summary>
    [JsonIgnore] public bool HasArea => Kind is "pixelate" or "blur";
    /// <summary>Works around a point.</summary>
    [JsonIgnore] public bool HasPoint => Kind is "zoomIn" or "pulse" or "depth" or "spot";
    /// <summary>The point has a sharp or bright circle around it.</summary>
    [JsonIgnore] public bool HasCircle => Kind is "depth" or "spot";
    [JsonIgnore] public bool HasStrength => Kind != "mirror";

    public static (string Id, string Name, string Group)[] Kinds =>
    [
        ("zoomIn", L.T("Heranzoomen"), "motion"), ("pan", L.T("Kamerafahrt"), "motion"), ("shake", L.T("Wackeln"), "motion"), ("pulse", L.T("Impuls"), "motion"),
        ("flash", L.T("Blitz"), "motion"), ("glitch", "Glitch", "style"), ("shift", L.T("Farbversatz"), "style"), ("pixelate", L.T("Verpixeln"), "hide"),
        ("blur", L.T("Unschärfe"), "hide"), ("depth", L.T("Tiefe"), "hide"), ("vhs", "VHS", "style"), ("grain", L.T("Filmkorn"), "style"),
        ("mirror", L.T("Spiegeln"), "style"), ("vignette", L.T("Vignette"), "style"), ("spot", L.T("Spotlicht"), "hide"), ("bars", L.T("Kinobalken"), "style"),
    ];

    public static string NameOf(string kind) => Kinds.FirstOrDefault(k => k.Id == kind).Name ?? kind;

    /// <summary>A new effect; one that is over in a moment is short from the start.</summary>
    public static EditEffect New(string kind) => new() { Kind = kind, End = kind == "flash" ? 0.4 : kind is "shake" or "glitch" ? 1 : 3, W = 0.3, H = kind is "depth" or "spot" ? 0.5 : 0.3 };

    public JsonObject ToSpec(double shift) => new()  // the start may be before the beginning: what depends on time goes on as it was
    {
        ["kind"] = Kind, ["start"] = Start - shift, ["end"] = End - shift, ["strength"] = Strength, ["x"] = X, ["y"] = Y, ["w"] = W, ["h"] = H,
    };
}

/// <summary>A text layer.</summary>
public sealed class EditTitle : EditBar
{
    public string Text { get; set; } = "";
    public string Font { get; set; } = "Segoe\u0020UI";  // \u0020: no translation text
    public double Size { get; set; } = 0.08;   // fraction of the picture height
    public string Color { get; set; } = "#FFFFFF";
    public string OutlineColor { get; set; } = "#000000";
    public double Outline { get; set; }        // fraction of the font height, 0 … 0.2
    public double X { get; set; } = 0.5;       // center of the text as a fraction of the picture
    public double Y { get; set; } = 0.85;
    public bool Bold { get; set; } = true;
    public bool Italic { get; set; }
    public bool Shadow { get; set; } = true;
    public double FadeIn { get; set; }
    public double FadeOut { get; set; }
    public string Box { get; set; } = "";        // color of a box behind the text, "" = none
    public string Glow { get; set; } = "";       // color of a soft light around the letters, "" = none
    /// <summary>type | count | pop | rise | slide; "" = it is simply there. Times as in the core (EditEffects.cpp, TitleRenderer).</summary>
    public string Animation { get; set; } = "";

    /// <summary>How long the animation runs: typing takes its time per letter, everything else is quick.</summary>
    public double AnimationLength => Math.Min((End - Start) * 0.7, Animation switch { "type" => Text.Length * 0.06, "count" => 1.5, _ => 0.4 });

    /// <summary>"Onest" comes with the program, everything else from Windows.</summary>
    public static System.Windows.Media.FontFamily Family(string font) => font == "Onest" ? (System.Windows.Media.FontFamily)System.Windows.Application.Current.FindResource("UiFont") : new System.Windows.Media.FontFamily(font);

    public EditTitle Clone() => (EditTitle)MemberwiseClone();

    private static uint Rgb(string hex) =>
        hex.Length == 7 && hex[0] == '#' && uint.TryParse(hex.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint v) ? v : 0xFFFFFF;

    public JsonObject ToSpec(double shift) => new()
    {
        ["text"] = Text, ["start"] = Math.Max(0, Start - shift), ["end"] = End - shift, ["font"] = Font, ["size"] = Size,
        ["color"] = Rgb(Color), ["outlineColor"] = Rgb(OutlineColor), ["outline"] = Outline, ["x"] = X, ["y"] = Y,
        ["bold"] = Bold, ["italic"] = Italic, ["shadow"] = Shadow, ["fadeIn"] = FadeIn, ["fadeOut"] = FadeOut,
        ["pitch"] = Family(Font).LineSpacing, ["baseline"] = Family(Font).Baseline,
        ["box"] = Box == "" ? -1 : (int)Rgb(Box), ["glow"] = Glow == "" ? -1 : (int)Rgb(Glow), ["animation"] = Animation,
    };
}

/// <summary>Audio for the whole clip ("Essential Sound").</summary>
public sealed class EditAudioFx
{
    public bool Normalize { get; set; }
    public double NormalizeDb { get; set; } = -1;  // target peak level
    public double Noise { get; set; }              // noise reduction 0 … 100
    public bool Compressor { get; set; }
    public bool Limiter { get; set; }
    /// <summary>The music becomes quieter while someone speaks.</summary>
    public bool Duck { get; set; }
    public bool Active => Normalize || Noise > 0 || Compressor || Limiter;
}

/// <summary>Output: preset, frame rate, target size, audio only.</summary>
public sealed class EditOutput
{
    public string Preset { get; set; } = "source";  // source | youtube | discord25 | discord10 | vertical | audio | custom
    public double Fps { get; set; }                 // 0 = like the source
    public double TargetMb { get; set; }            // 0 = by quality; otherwise target size in MB (bitrate is computed)
    public int BitrateKbps { get; set; }            // 0 = by quality (video bitrate)
    public int AudioKbps { get; set; } = 192;
    public bool AudioOnly { get; set; }
    public bool Gif { get; set; }                   // animated GIF without audio
    public int GifSize { get; set; } = 480;         // longer side in pixels
    public int GifFps { get; set; } = 15;
    public const double MaxGifSeconds = 60;
    public bool MixTracks { get; set; }             // mix all enabled audio tracks into one (Discord: saves data rate)

    /// <summary>Presets: ID → (display name, description). The UI translates both.</summary>
    public static (string Id, string Name, string Hint)[] Presets =>
    [
        ("source", L.T("Wie Quelle"), L.T("Auflösung und Bildrate des Originals.")),
        ("youtube", "YouTube", L.T("1080p, 60 Bilder pro Sekunde, H.264, hohe Qualität.")),
        ("discord25", "Discord 25 MB", L.T("Passt in das Upload-Limit von 25 MB; die Bitrate wird aus der Länge berechnet.")),
        ("discord10", "Discord 10 MB", L.T("Passt in das Upload-Limit von 10 MB; die Bitrate wird aus der Länge berechnet.")),
        ("vertical", L.T("Hochformat"), L.T("Für TikTok und Shorts: 1080×1920, Bildausschnitt aus der Mitte (verschiebbar).")),
        ("audio", L.T("Nur Ton"), L.T("Nur der Ton als M4A (AAC).")),
        ("gif", "GIF", L.T("Bewegtes Bild ohne Ton, höchstens 60 Sekunden. Setz In (I) und Out (O) um die Stelle, die du zeigen willst.")),
    ];

    /// <summary>Sets the preset. Returns the wanted aspect ratio ("9:16"), which the UI sets with SetAspect, otherwise null.</summary>
    public static string? Apply(EditProject p, string id)
    {
        var o = p.Output;
        o.Preset = id;
        (o.Fps, o.TargetMb, o.BitrateKbps, o.AudioOnly, o.AudioKbps, o.MixTracks, o.Gif) = (0, 0, 0, false, 192, false, false);
        p.Mode = "encode";
        switch (id)
        {
            case "youtube": p.MaxHeight = 1080; o.Fps = 60; p.Codec = "h264"; p.Quality = 0; p.Container = "mp4"; break;
            case "discord25": p.MaxHeight = 0; o.TargetMb = 25; p.Codec = "h264"; p.Container = "mp4"; o.MixTracks = true; break;
            case "discord10": p.MaxHeight = 0; o.TargetMb = 10; p.Codec = "h264"; p.Container = "mp4"; o.AudioKbps = 96; o.MixTracks = true; break;
            case "vertical": p.MaxHeight = 1080; p.Codec = "h264"; p.Container = "mp4"; return "9:16";
            case "audio": o.AudioOnly = true; break;
            case "gif": o.Gif = true; p.MaxHeight = 0; break;
            default: p.MaxHeight = 0; p.Mode = ""; break;
        }
        return null;
    }
}

// ---------------------------------------------------------------------------------------------- Parts of segment, track, draft

public sealed partial class EditSegment
{
    public string Transition { get; set; } = "";    // MainWindow.TransitionOffers: dissolve, dipBlack, push … (transition from the previous segment to this one)
    public double TransitionLen { get; set; } = 1;  // seconds
    public bool Reverse { get; set; }
    public bool Freeze { get; set; }
    public double PosX { get; set; }
    public double PosY { get; set; }
    public double Scale { get; set; } = 1;
    public double Rotation { get; set; }
    public double Opacity { get; set; } = 1;
    public List<EditKey> Keys { get; set; } = [];
    /// <summary>Motion between keyframes starts and ends softly.</summary>
    public bool Smooth { get; set; }
    /// <summary>Speed curve in source time, sorted. Empty: Speed applies to the whole segment.</summary>
    public List<EditPace> Curve { get; set; } = [];

    public bool HasTransition => Transition != "" && TransitionLen > 0;
    public bool HasMotion => Keys.Count > 0 || PosX != 0 || PosY != 0 || Scale != 1 || Rotation != 0 || Opacity != 1;
    /// <summary>Needs the core on export (re-encoding).</summary>
    public bool HasFx => HasTransition || Reverse || Freeze || HasMotion;

    /// <summary>For cloning: keyframes and curve must not be shared between the copies.</summary>
    private void CloneFx()
    {
        Keys = Keys.Select(k => new EditKey { Time = k.Time, PosX = k.PosX, PosY = k.PosY, Scale = k.Scale, Rotation = k.Rotation, Opacity = k.Opacity, VolumeDb = k.VolumeDb }).ToList();
        Curve = Curve.Select(c => new EditPace { Time = c.Time, Speed = c.Speed }).ToList();
    }

    /// <summary>Motion values at the source time (between keyframes evenly or softly), same computation as ValuesAt in the core.</summary>
    public EditKey ValuesAt(double time)
    {
        if (Keys.Count == 0) return new EditKey { Time = time, PosX = PosX, PosY = PosY, Scale = Scale, Rotation = Rotation, Opacity = Opacity };
        var keys = Keys.OrderBy(k => k.Time).ToList();
        if (time <= keys[0].Time) return keys[0];
        if (time >= keys[^1].Time) return keys[^1];
        for (int i = 0; i + 1 < keys.Count; i++)
        {
            var (a, b) = (keys[i], keys[i + 1]);
            if (time >= b.Time) continue;
            double f = b.Time > a.Time ? (time - a.Time) / (b.Time - a.Time) : 1;
            if (Smooth) f = f * f * (3 - 2 * f);
            double Mix(double x, double y) => x + (y - x) * f;
            return new EditKey { Time = time, PosX = Mix(a.PosX, b.PosX), PosY = Mix(a.PosY, b.PosY), Scale = Mix(a.Scale, b.Scale), Rotation = Mix(a.Rotation, b.Rotation), Opacity = Mix(a.Opacity, b.Opacity), VolumeDb = Mix(a.VolumeDb, b.VolumeDb) };
        }
        return keys[^1];
    }

    /// <summary>offset: where the clip of this segment begins in source time; the core counts each file from 0.</summary>
    public JsonObject FxSpec(double offset = 0)
    {
        var o = new JsonObject
        {
            ["transition"] = HasTransition ? Transition : "", ["transitionLen"] = TransitionLen, ["reverse"] = Reverse, ["freeze"] = Freeze,
            ["posX"] = PosX, ["posY"] = PosY, ["scale"] = Scale, ["rotation"] = Rotation, ["opacity"] = Opacity,
        };
        if (HasCurve) o["curve"] = new JsonArray(Curve.Select(c => (JsonNode)new JsonObject { ["t"] = c.Time - offset, ["speed"] = c.Speed }).ToArray());
        if (Smooth) o["smooth"] = true;
        if (Keys.Count > 0)
            o["keys"] = new JsonArray(Keys.OrderBy(k => k.Time).Select(k => (JsonNode)new JsonObject
            {
                ["t"] = k.Time - offset, ["posX"] = k.PosX, ["posY"] = k.PosY, ["scale"] = k.Scale, ["rotation"] = k.Rotation, ["opacity"] = k.Opacity, ["volumeDb"] = k.VolumeDb,
            }).ToArray());
        return o;
    }
}

/// <summary>A point of the speed curve: at this second of the original the clip runs at this speed.</summary>
public sealed class EditPace
{
    public double Time { get; set; }
    public double Speed { get; set; } = 1;
}

public sealed partial class EditTrack
{
    /// <summary>"" = stereo like the source | left | right | mix: this channel or the mix plays on both sides.</summary>
    public string Channels { get; set; } = "";
}

public sealed partial class EditProject
{
    public EditColor Color { get; set; } = new();
    public List<EditTitle> Titles { get; set; } = [];
    public List<EditEffect> Effects { get; set; } = [];
    /// <summary>Second picture track.</summary>
    public List<EditPicture> Pictures { get; set; } = [];
    /// <summary>Music track: songs, noises and spoken comments, with volume, mute and solo like the tracks of the clip.</summary>
    public List<EditSound> Sounds { get; set; } = [];
    public EditTrack MusicTrack { get; set; } = new();
    /// <summary>Everything that lies over the video as a bar.</summary>
    [JsonIgnore] public IEnumerable<EditBar> Overlays => Titles.Concat<EditBar>(Effects).Concat(Pictures);
    /// <summary>Everything with a beginning and an end of its own, the music track included.</summary>
    [JsonIgnore] public IEnumerable<EditBar> Bars => Overlays.Concat(Sounds);

    public void RemoveBar(EditBar bar)
    {
        if (bar is EditTitle title) Titles.Remove(title);
        else if (bar is EditEffect effect) Effects.Remove(effect);
        else if (bar is EditPicture picture) Pictures.Remove(picture);
        else if (bar is EditSound sound) Sounds.Remove(sound);
    }

    public EditAudioFx Audio { get; set; } = new();
    public EditOutput Output { get; set; } = new();
    /// <summary>When exporting from In to Out: this many seconds of the sequence drop off the front (titles move up).</summary>
    public double TitleShift { get; set; }

    /// <summary>File extension of the output.</summary>
    public string ExportExtension => Output.Gif ? "gif" : Output.AudioOnly ? "m4a" : Container;

    public bool FxNeedsEncode => Color.Active || Titles.Count > 0 || Effects.Count > 0 || Pictures.Count > 0 || Sounds.Count > 0 || Audio.Active || Output.Fps > 0 || Output.TargetMb > 0 || Output.BitrateKbps > 0 ||
                                 Output.AudioOnly || Output.Gif || Output.MixTracks || Live.Any(s => s.HasFx) || Tracks.Any(t => t.Channels != "");

    /// <summary>Video bitrate (kbit/s) for a target size: one tenth reserve, the rest after subtracting the audio.</summary>
    public int TargetBitrate(double seconds)
    {
        if (Output.Gif) return 0;  // has no data rate; the core shrinks the picture until the target size fits
        if (Output.BitrateKbps > 0) return Output.BitrateKbps;
        if (Output.TargetMb <= 0 || seconds <= 0) return 0;
        double total = Output.TargetMb * 8 * 1000 * 0.93 / seconds;  // kbit/s for everything (1 MB = 10⁶ bytes, 7 % reserve for the container)
        return (int)Math.Max(250, total - AudioShare());
    }

    /// <summary>Audio data rate (kbit/s): per enabled track, with "Mix all tracks into one" only one.</summary>
    private int AudioShare() => Output.AudioKbps * (Output.MixTracks ? 1 : Math.Max(1, Tracks.Count(t => !IsSilent(t))));

    /// <summary>Notice if the target size is not reachable (too little data rate for the picture); otherwise null. Check before export.</summary>
    public string? TargetProblem(double seconds)
    {
        if (Output.Gif)
            return seconds <= EditOutput.MaxGifSeconds + 0.05 ? null
                : L.F("Ein GIF darf höchstens {0} Sekunden lang sein, dieser Bereich hat {1}. Setz In (I) und Out (O) enger und wähl als Bereich „In bis Out“.", EditOutput.MaxGifSeconds, $"{(int)seconds / 60}:{(int)seconds % 60:00}");
        if (Output.BitrateKbps > 0 || Output.TargetMb <= 0 || seconds <= 0 || Output.AudioOnly) return null;
        double video = Output.TargetMb * 8 * 1000 * 0.93 / seconds - AudioShare();
        if (video >= 250) return null;
        string length = $"{(int)(seconds / 60)}:{(int)(seconds % 60):00}";
        return L.F("Das Ziel von {0:0.#} MB ist bei {1} Länge nicht erreichbar: Für das Bild blieben nur {2:0} kbit/s. Mische den Ton auf eine Spur (Ton-Effekte im Mischer), nimm weniger Tonspuren oder kürze den Clip.", Output.TargetMb, length, Math.Max(0, video));
    }

    /// <summary>Adds the effects to the core job. Call at the end of ToSpec.</summary>
    private void AddFxToSpec(JsonObject spec)
    {
        var segments = (JsonArray)spec["segments"]!;
        int i = 0;
        foreach (var s in Sequence)
        {
            var target = (JsonObject)segments[i++]!;
            if (s.Deleted) continue;
            foreach (var (name, value) in s.FxSpec(SourceAt(s.Start)?.Offset ?? 0)) target[name] = value?.DeepClone();
        }
        var tracks = (JsonArray)spec["tracks"]!;
        for (int t = 0; t < tracks.Count && t < Tracks.Count; t++)
            if (Tracks[t].Channels != "") ((JsonObject)tracks[t]!)["channels"] = Tracks[t].Channels;
        if (Color.Active)
            spec["color"] = new JsonObject
            {
                ["exposure"] = Color.Exposure, ["contrast"] = Color.Contrast, ["highlights"] = Color.Highlights, ["shadows"] = Color.Shadows,
                ["whites"] = Color.Whites, ["blacks"] = Color.Blacks, ["temperature"] = Color.Temperature, ["tint"] = Color.Tint,
                ["saturation"] = Color.Saturation, ["vibrance"] = Color.Vibrance, ["sharpen"] = Color.Sharpen, ["vignette"] = Color.Vignette, ["fade"] = Color.Fade,
            };
        if (Titles.Count > 0) spec["titles"] = new JsonArray(Titles.Where(t => t.Text.Length > 0).Select(t => (JsonNode)t.ToSpec(TitleShift)).ToArray());
        if (Effects.Count > 0) spec["effects"] = new JsonArray(Effects.Select(e => (JsonNode)e.ToSpec(TitleShift)).ToArray());
        if (Audio.Active)
            spec["audio"] = new JsonObject { ["normalize"] = Audio.Normalize, ["normalizeDb"] = Audio.NormalizeDb, ["noise"] = Audio.Noise, ["compressor"] = Audio.Compressor, ["limiter"] = Audio.Limiter };
        int kbps = TargetBitrate(OutputLength);
        if (kbps > 0 && Output.BitrateKbps == 0)  // with a small target size lower the resolution too (shorter side)
        {
            int cap = kbps >= 6000 ? 0 : kbps >= 2500 ? 720 : 480;
            if (cap > 0 && (MaxHeight == 0 || MaxHeight > cap)) spec["maxHeight"] = cap;
        }
        if (Output.Fps > 0 || kbps > 0 || Output.AudioOnly || Output.AudioKbps != 192 || Output.MixTracks)
            spec["output"] = new JsonObject { ["fps"] = Output.Fps, ["bitrate"] = kbps, ["audioKbps"] = Output.AudioKbps, ["audioOnly"] = Output.AudioOnly, ["mixTracks"] = Output.MixTracks };
        if (Output.Gif) spec["output"] = new JsonObject { ["gif"] = true, ["gifSize"] = Output.GifSize, ["fps"] = Output.GifFps };
        if (Output.TargetMb > 0 && (Output.BitrateKbps == 0 || Output.Gif) && !Output.AudioOnly) ((JsonObject)spec["output"]!)["maxBytes"] = (long)(Output.TargetMb * 1_000_000);  // hard limit, the core checks again
        if (FxNeedsEncode) spec["mode"] = "encode";
    }
}
