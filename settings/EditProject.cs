// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Nodes;

namespace WrenClip.Settings;

/// <summary>A section of the original. Times in seconds of the original ("source time").</summary>
public sealed partial class EditSegment
{
    public const double MinSpeed = 0.25, MaxSpeed = 4;

    public double Start { get; set; }
    public double End { get; set; }
    /// <summary>Seconds of its end that lie under the next segment: both run, one fades into the other (EditProject.FitUnder keeps it possible).</summary>
    public double Under { get; set; }
    public double Speed { get; set; } = 1;
    public double Volume { get; set; }  // dB
    public double FadeIn { get; set; }
    public double FadeOut { get; set; }
    public bool Ramp { get; set; }
    /// <summary>
    /// After splitting: where the ramp begins or ends in source time. That way each piece continues exactly as before the cut.
    /// Null = at its own edge.
    /// </summary>
    public double? RampStart { get; set; }
    public double? RampEnd { get; set; }
    public bool Deleted { get; set; }
    /// <summary>Only with Deleted: the spot stays in the sequence as a black gap ("Lift").</summary>
    public bool Gap { get; set; }

    public double Length => End - Start;
    /// <summary>Plays backwards (a freeze frame stands still and a gap is black).</summary>
    public bool Backwards => Reverse && !Freeze && !Deleted;
    public bool InSequence => !Deleted || Gap;
    public bool HasEffects => Math.Abs(Speed - 1) > 0.001 || Curve.Count > 0 || Math.Abs(Volume) > 0.05 || FadeIn > 0 || FadeOut > 0;
    public EditSegment Clone() { var c = (EditSegment)MemberwiseClone(); c.CloneFx(); return c; }  // effects: EditEffectsModel.cs

    // there is no ramp backwards or as a freeze frame (like MakePlan in the core)
    public bool HasCurve => Curve.Count > 0 && !Reverse && !Freeze && !Deleted;
    public bool HasRamp => Ramp && Curve.Count == 0 && !Reverse && !Freeze && !Deleted && Math.Abs(Speed - 1) > 0.01;
    public double RampFrom => Math.Min(RampStart ?? Start, Start);
    public double RampTo => Math.Max(RampEnd ?? End, End);
    private double RampLength => HasRamp ? Math.Min(0.5, (RampTo - RampFrom) / 4) : 0;

    /// <summary>The ramp applies at the own edges again.</summary>
    public void ResetRamp() => RampStart = RampEnd = null;

    // same computation as TimeMap in src/output/ClipEditor.cpp
    public double SpeedAt(double time)
    {
        if (HasCurve) return CurveAt(time);
        double ramp = RampLength;
        return ramp <= 0 ? Speed : 1 + (Speed - 1) * Math.Clamp(Math.Min(time - RampFrom, RampTo - time) / ramp, 0, 1);
    }

    /// <summary>Source time → seconds since the start of the segment in the sequence.</summary>
    public double ToOutput(double time)
    {
        double ramp = RampLength, whole = RampTo - RampFrom;
        time = Limit(time, Start, End);
        if (HasCurve) return CurveOutput(time);
        if (ramp <= 0) return (time - Start) / Speed;
        return Whole(time - RampFrom) - Whole(Start - RampFrom);
        double Part(double v) => ramp / (Speed - 1) * Math.Log(1 + (Speed - 1) * v / ramp);
        double Whole(double u) => u < ramp ? Part(u)
            : u <= whole - ramp ? Part(ramp) + (u - ramp) / Speed
            : 2 * Part(ramp) + (whole - 2 * ramp) / Speed - Part(whole - u);
    }

    private (double Time, double Speed)[] _dense = [];
    private int _denseFor;

    /// <summary>The curve with its soft course between the points, as 12 straight pieces each (the same in the core, MakePlan).</summary>
    private (double Time, double Speed)[] Dense()
    {
        var key = new HashCode();
        foreach (var c in Curve) { key.Add(c.Time); key.Add(c.Speed); }
        int now = key.ToHashCode();
        if (_dense.Length > 0 && now == _denseFor) return _dense;
        var dense = new List<(double, double)> { (Curve[0].Time, Curve[0].Speed) };
        for (int i = 1; i < Curve.Count; i++)
        {
            var (a, b) = (Curve[i - 1], Curve[i]);
            if (b.Time - a.Time < 1e-6) continue;
            for (int k = 1; k <= 12; k++)
            {
                double f = k / 12.0;
                dense.Add((a.Time + (b.Time - a.Time) * f, a.Speed + (b.Speed - a.Speed) * f * f * (3 - 2 * f)));
            }
        }
        (_dense, _denseFor) = ([.. dense], now);
        return _dense;
    }

    private double CurveAt(double time)
    {
        var c0 = Dense();
        if (time <= c0[0].Time) return c0[0].Speed;
        for (int i = 1; i < c0.Length; i++)
            if (time < c0[i].Time) return c0[i - 1].Speed + (c0[i].Speed - c0[i - 1].Speed) * (time - c0[i - 1].Time) / (c0[i].Time - c0[i - 1].Time);
        return c0[^1].Speed;
    }

    private double CurveOutput(double time)
    {
        double sum = 0, from = Start, speed = CurveAt(Start);
        foreach (var c in Dense())
        {
            if (c.Time <= Start) continue;
            if (c.Time >= time) break;
            Add(c.Time, c.Speed);
        }
        Add(time, CurveAt(time));
        return sum;
        void Add(double to, double then)
        {
            sum += Math.Abs(then - speed) < 1e-6 ? (to - from) / speed : (to - from) * Math.Log(then / speed) / (then - speed);
            (from, speed) = (to, then);
        }
    }

    /// <summary>The curve was changed: Speed is its average, for everything that only estimates.</summary>
    public void CurveChanged()
    {
        Curve.Sort((a, b) => a.Time.CompareTo(b.Time));
        if (HasCurve) Speed = Math.Clamp(Length / Math.Max(0.01, OutputLength), MinSpeed, MaxSpeed);
    }

    /// <summary>Clamp without an exception when the bounds cross (pieces too short): the lower one then applies.</summary>
    internal static double Limit(double value, double low, double high) => high < low ? low : Math.Clamp(value, low, high);

    /// <summary>Source time → seconds in the segment as it is played: backwards runs mirrored, a freeze frame stays at the start.</summary>
    public double PlayOutput(double time) => Deleted ? ToOutput(time) : Freeze ? 0 : Backwards ? ToOutput(Start + End - time) : ToOutput(time);

    /// <summary>Seconds in the segment (sequence) → source time of playback: backwards from end to start, freeze frame always the start.</summary>
    public double ToSource(double output)
    {
        if (Deleted) return SplitSource(output);
        if (Freeze) return Start;
        double forward = SplitSource(output);
        return Backwards ? Start + End - forward : forward;
    }

    /// <summary>Inverse of ToOutput (source time in forward direction, without reverse/freeze frame): used for splitting.</summary>
    public double SplitSource(double output)
    {
        if (RampLength <= 0 && !HasCurve) return Limit(Start + output * Speed, Start, End);
        double low = Start, high = End;
        for (int i = 0; i < 30; i++)
        {
            double middle = (low + high) / 2;
            if (ToOutput(middle) < output) low = middle; else high = middle;
        }
        return high;
    }

    public double OutputLength => ToOutput(End);
    /// <summary>How much room it takes in the sequence: what lies under the next segment does not count.</summary>
    public double SeqLength => Deleted ? OutputLength : Math.Max(0.01, OutputLength - Under);

    /// <summary>A fade lasts at most half the segment, otherwise the picture would never become fully bright.</summary>
    public double Fitting(double fade) => Math.Min(fade, OutputLength / 2);

    public double FadeAt(double time)
    {
        double at = ToOutput(time), level = 1;
        if (FadeIn > 0) level = Math.Min(level, at / Fitting(FadeIn));
        if (FadeOut > 0) level = Math.Min(level, (OutputLength - at) / Fitting(FadeOut));
        level = Math.Clamp(level, 0, 1);
        return level * level * (3 - 2 * level);  // soft at both ends, like the core (ClipEditor.cpp, FadeAt)
    }
}

/// <summary>
/// Another clip in the same video. Its seconds follow those of the clip that was opened, with a distance: that way a source time
/// says by itself which clip it belongs to, and cutting, trimming and speed work the same for all.
/// </summary>
public sealed class EditSource
{
    public string Path { get; set; } = "";
    public double Offset { get; set; }
    public double Length { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
}

public sealed class EditMark
{
    public double Time { get; set; }
    public string Name { get; set; } = "";
    // --- Agent 2: color of the marker (index in EditMark.Colors); older drafts have 0
    public int Color { get; set; }
    public static readonly string[] Colors = ["#F2B01E", "#4DA3FF", "#FF5C5C", "#4FD18B", "#C07CFF", "#FF8FD0"];
}

public sealed partial class EditTrack
{
    public double Gain { get; set; }  // dB
    public bool Mute { get; set; }
    public bool Solo { get; set; }
    // --- Agent 2: lock track (then reacts to no tool) and collapse (view only, is still exported)
    public bool Locked { get; set; }
    public bool Hidden { get; set; }
}

/// <summary>
/// Everything set in the editor view. The segments are in sequence order (source range per segment, see
/// section "Sequence"); markers, In/Out and titles are in sequence time.
/// </summary>
public sealed partial class EditProject
{
    private const double MinLength = 0.05;

    public double Duration { get; set; }
    /// <summary>Further clips; the one that was opened is not in here.</summary>
    public List<EditSource> Sources { get; set; } = [];

    /// <summary>The further clip a source time belongs to; null = the clip that was opened.</summary>
    public EditSource? SourceAt(double time)
    {
        if (time < Duration + 5 || Sources.Count == 0) return null;
        return Sources.FirstOrDefault(s => time >= s.Offset - 1 && time <= s.Offset + s.Length + 1);
    }

    /// <summary>Source times the segment may reach: its clip from beginning to end.</summary>
    private (double From, double To) Bounds(EditSegment s) => !s.Deleted && SourceAt(s.Start) is { } other ? (other.Offset, other.Offset + other.Length) : (0, Duration);

    public EditSource AddSource(string path, double length, int width, int height)
    {
        if (Sources.FirstOrDefault(s => s.Path.Equals(path, StringComparison.OrdinalIgnoreCase)) is { } known) return known;
        double last = Sources.Count > 0 ? Sources.Max(s => s.Offset + s.Length) : Duration;
        var source = new EditSource { Path = path, Offset = Math.Ceiling(last) + 10, Length = length, Width = width, Height = height };
        Sources.Add(source);
        return source;
    }

    /// <summary>Puts a whole clip behind the last one. source null = the clip that was opened.</summary>
    public EditSegment Append(EditSource? source)
    {
        var added = new EditSegment { Start = source?.Offset ?? 0, End = source == null ? Duration : source.Offset + source.Length };
        Segments[^1].Under = 0;
        Segments.Add(added);
        Normalize();
        return added;
    }

    /// <summary>The segment before in the sequence; null at the start and after a gap.</summary>
    public EditSegment? Previous(EditSegment s) => Segments.IndexOf(s) is > 0 and var i && Segments[i - 1] is { Deleted: false } before ? before : null;

    /// <summary>The longest time two neighbours can overlap: half of either.</summary>
    public static double MostUnder(EditSegment a, EditSegment b) => Math.Min(a.OutputLength, b.OutputLength) / 2;

    /// <summary>Lets the segment begin this many seconds before the one in front of it ends. 0 = they touch.</summary>
    public void Overlap(EditSegment segment, double seconds)
    {
        if (Previous(segment) is not { } before) return;
        before.Under = seconds < 0.1 ? 0 : Math.Round(Math.Min(seconds, MostUnder(before, segment)), 2);
        if (before.Under <= 0) return;
        if (segment.Transition == "") segment.Transition = "dissolve";
        segment.TransitionLen = before.Under;
    }

    /// <summary>After every change: an overlap needs a neighbour that is long enough.</summary>
    public void FitUnder()
    {
        for (int i = 0; i < Segments.Count; i++)
        {
            var s = Segments[i];
            if (s.Under <= 0) continue;
            var next = i + 1 < Segments.Count ? Segments[i + 1] : null;
            if (s.Deleted || next == null) s.Under = 0;
            else if (next.Deleted)  // the gap begins where the next one began
            {
                next.End -= Math.Min(s.Under * next.Speed, Math.Max(0, next.Length - 0.01));
                s.Under = 0;
            }
            else
            {
                s.Under = Math.Min(s.Under, MostUnder(s, next));
                if (s.Under < 0.1) s.Under = 0;
                else next.TransitionLen = s.Under;
            }
        }
    }
    public List<EditSegment> Segments { get; set; } = [];
    public List<EditMark> Marks { get; set; } = [];
    public List<EditTrack> Tracks { get; set; } = [];
    public double? InPoint { get; set; }
    public double? OutPoint { get; set; }
    public bool RangeOnly { get; set; } = true;  // export: only from In to Out, if set
    public bool Snap { get; set; } = true;
    public string Aspect { get; set; } = "source";  // source (whole picture) | 16:9 | 9:16 | 1:1 | free
    public double CropX { get; set; }
    public double CropY { get; set; }
    public double CropW { get; set; } = 1;
    public double CropH { get; set; } = 1;
    public int MaxHeight { get; set; }
    public string Container { get; set; } = "mkv";
    public string Codec { get; set; } = "h264";
    public int Quality { get; set; } = 1;
    public string Mode { get; set; } = "";  // "" = automatic, "copy" or "encode"

    /// <summary>Only in the saved draft: exactly this state has already been exported, so the original opens unedited again.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Exported { get; set; }

    public static EditProject Create(double duration) =>
        new() { Duration = duration, Segments = [new EditSegment { End = duration }], Layout = 2 };

    public string ToJson() => JsonSerializer.Serialize(this);

    /// <summary>The state without what only concerns the view (snapping, locked, collapsed and untouched tracks): this shows whether anything was edited.</summary>
    public string Content()
    {
        var p = JsonSerializer.Deserialize<EditProject>(ToJson())!;
        p.Snap = true;
        p.Exported = false;
        foreach (var track in p.Tracks) track.Locked = track.Hidden = false;
        string untouched = JsonSerializer.Serialize(new EditTrack());
        while (p.Tracks.Count > 0 && JsonSerializer.Serialize(p.Tracks[^1]) == untouched) p.Tracks.RemoveAt(p.Tracks.Count - 1);
        return p.ToJson();
    }

    /// <summary>Reads a saved state; null if it does not fit the video or is damaged.</summary>
    public static EditProject? FromJson(string json, double duration)
    {
        EditProject? p;
        try { p = JsonSerializer.Deserialize<EditProject>(json); }
        catch (JsonException) { return null; }
        // The file can be damaged or changed from outside: only take over what the rest of the program relies on
        bool basic = p is { Segments.Count: > 0, Marks: not null, Tracks: not null, Container: "mkv" or "mp4", Aspect: not null, Codec: "h264" or "hevc", Mode: not null } &&
                     p.Segments.All(s => s is { Length: > 0, Speed: >= 0.1 and <= 10 }) && p.Segments.Any(s => !s.Deleted) &&
                     !p.Marks.Contains(null!) && !p.Tracks.Contains(null!) && p.Sources != null! && Math.Abs(p.Duration - duration) < 0.5 && p.CropW > 0 && p.CropH > 0;
        if (!basic) return null;
        if (p!.Aspect == "16:9" && !p.IsCropped) p.Aspect = "source";  // older drafts did not know "Original"
        if (p!.Layout < 2)  // old chain in source order: gapless, from 0
        {
            bool chain = Math.Abs(p.Segments[0].Start) < 0.01 && p.Segments.Zip(p.Segments.Skip(1)).All(x => Math.Abs(x.First.End - x.Second.Start) < 0.01);
            if (!chain) return null;
            p.MigrateChain();
        }
        p.Sources!.RemoveAll(s => s is not { Path.Length: > 0, Length: > 0 });
        return p.Segments.Where(s => !s.Deleted).All(s => p.Bounds(s) is var (from, to) && s.Start >= from - 0.01 && s.End <= to + 0.5) && p.Segments.Any(s => !s.Deleted) ? p : null;
    }

    /// <summary>Converts the old chain (source time, deleted parts marked) into the sequence: deleted parts vanish, gaps stay, markers and In/Out move into sequence time.</summary>
    private void MigrateChain()
    {
        var chain = Segments;
        double ToSeq(double source)
        {
            double start = 0;
            foreach (var s in chain)
            {
                if (source < s.End) return start + (s.InSequence ? s.ToOutput(source) : 0);
                if (s.InSequence) start += s.OutputLength;
            }
            return start;
        }
        Marks = Marks.Where(m => chain.FirstOrDefault(s => m.Time < s.End) is not { InSequence: false }).ToList();
        foreach (var m in Marks) m.Time = ToSeq(m.Time);
        Marks.Sort((x, y) => x.Time.CompareTo(y.Time));
        if (InPoint is { } i) InPoint = ToSeq(i);
        if (OutPoint is { } o) OutPoint = ToSeq(o);
        Segments = chain.Where(s => s.InSequence).ToList();
        Layout = 2;
        Normalize();
    }

    /// <summary>Source ranges not in ascending order (reordered or duplicated): only possible by re-encoding.</summary>
    public bool IsReordered
    {
        get
        {
            double end = -1;
            foreach (var s in Live)
            {
                if (s.Start < end - 0.01) return true;
                end = s.End;
            }
            return false;
        }
    }

    public IEnumerable<EditSegment> Live => Segments.Where(s => !s.Deleted);
    public IEnumerable<EditSegment> Sequence => Segments.Where(s => s.InSequence);
    public bool IsCropped => CropW < 0.999 || CropH < 0.999;
    public bool HasRange => InPoint != null || OutPoint != null;
    public bool IsSilent(EditTrack track) => track.Mute || (!track.Solo && (Tracks.Any(t => t.Solo) || MusicTrack.Solo && Sounds.Count > 0));
    /// <summary>Only possible by re-encoding.</summary>
    public bool NeedsEncode => Live.Any(s => s.HasEffects) || IsCropped || MaxHeight > 0 || Segments.Any(s => s.Deleted && s.Gap) ||
                               Tracks.Any(t => !IsSilent(t) && Math.Abs(t.Gain) > 0.05) || FxNeedsEncode || IsReordered || Live.Any(s => s.Under > 0 || SourceAt(s.Start) != null);  // FxNeedsEncode: EditEffectsModel.cs
    /// <summary>Without an own choice: a single range losslessly, everything else frame-accurate.</summary>
    public bool WillEncode => NeedsEncode || Mode == "encode" || (Mode == "" && Live.Count() > 1);
    public double OutputLength => Sequence.Sum(s => s.SeqLength);

    // ------------------------------------------------------------------ Sequence (arrangement of the segments)
    // Since layout 2, Segments is the order in the sequence: every segment has a source range (Start, End) and lies where
    // it stands in the list. Source ranges may overlap and be in any order (reordering, duplicating).
    // Gaps (Deleted + Gap) are black placeholders; removed parts no longer exist. Markers, In/Out and titles are in sequence time.

    /// <summary>Layout of the segment list: 0 = old chain in source order (converted on loading), 2 = sequence.</summary>
    public int Layout { get; set; }

    /// <summary>Segment under the playhead; makes queries by source time unambiguous for copies of the same range.</summary>
    [JsonIgnore] public EditSegment? Head { get; set; }

    /// <summary>Start of the segment in the sequence.</summary>
    public double StartOf(EditSegment target)
    {
        double at = 0;
        foreach (var s in Segments)
        {
            if (ReferenceEquals(s, target)) return at;
            if (s.InSequence) at += s.SeqLength;
        }
        return at;
    }

    /// <summary>The segment playing at the sequence time; null past the end.</summary>
    public EditSegment? SegmentAtSequence(double sequence)
    {
        double at = 0;
        foreach (var s in Sequence)
        {
            double length = s.SeqLength;
            if (sequence < at + length - 1e-6) return s;
            at += length;
        }
        return null;
    }

    /// <summary>Index in Segments at the sequence time (past the end: the last segment of the sequence).</summary>
    public int IndexAtSequence(double sequence)
    {
        var s = SegmentAtSequence(Math.Max(0, sequence)) ?? Sequence.LastOrDefault() ?? Segments[^1];
        return Segments.IndexOf(s);
    }

    private EditSegment? FindBySource(double source)
    {
        if (Head is { Deleted: false } head && source >= head.Start - 1e-6 && source <= head.End + 1e-6 && Segments.Contains(head)) return head;
        foreach (var s in Live)
            if (source >= s.Start - 1e-6 && source < s.End) return s;
        return Live.MinBy(s => source < s.Start ? s.Start - source : source - s.End);
    }

    /// <summary>Source time → index (with several copies the segment under the playhead counts, otherwise the first).</summary>
    public int IndexAt(double source) => Segments.IndexOf(FindBySource(source) ?? Segments[^1]);

    public double ToSequence(double source) => FindBySource(source) is { } s ? StartOf(s) + s.PlayOutput(EditSegment.Limit(source, s.Start, s.End)) : 0;

    public double ToSequence(EditSegment segment, double source) => StartOf(segment) + segment.PlayOutput(EditSegment.Limit(source, segment.Start, segment.End));

    public double ToSource(double sequence)
    {
        EditSegment? last = null;
        foreach (var s in Sequence)
        {
            double length = s.SeqLength;
            if (sequence < length - 1e-6) return s.ToSource(Math.Max(0, sequence));
            sequence -= length;
            last = s;
        }
        return last?.End ?? 0;
    }

    // ------------------------------------------------------------------ Editing

    /// <summary>Creates a cut point at the sequence time (segments and gaps are split) and returns the index of the segment after it.</summary>
    private int CutAt(double sequence) => CutAt(Locate(sequence));

    /// <summary>Segment and position within it (without a position: exactly at its start); null past the end.</summary>
    private (EditSegment? Segment, double? Source) Locate(double sequence)
    {
        double at = 0;
        foreach (var s in Sequence)
        {
            double length = s.SeqLength;
            if (sequence <= at + 1e-6) return (s, null);
            if (sequence < at + length - 1e-6) return (s, s.Backwards ? s.Start + s.End - s.SplitSource(sequence - at) : s.SplitSource(sequence - at));
            at += length;
        }
        return (null, null);
    }

    private int CutAt((EditSegment? Segment, double? Source) place)
    {
        if (place.Segment is not { } s) return Segments.Count;
        int i = Segments.IndexOf(s);
        if (place.Source is not { } source) return i;
        var right = s.Clone();
        if (s.HasRamp) (right.RampStart, s.RampEnd) = (s.RampFrom, s.RampTo);  // the speed carries on across the cut
        if (s.Deleted) s.End = right.Start = source;
        else if (s.Freeze) { right.End = right.Start + (s.End - source); s.End = source; }  // freeze frame: both parts show the start
        else if (s.Backwards) { s.Start = source; right.End = source; }  // backwards: the rear piece plays first
        else s.End = right.Start = source;
        s.FadeOut = s.Under = 0;
        right.FadeIn = 0;
        right.Transition = "";
        Segments.Insert(i + 1, right);
        return i + 1;
    }

    /// <summary>Determine both positions before the first cut, then cut from the back.</summary>
    private (int From, int To) CutRange(double from, double to)
    {
        var (first, last) = (Locate(from), Locate(to));
        int b = CutAt(last);
        int before = Segments.Count;
        int a = CutAt(first);
        return (a, b + (Segments.Count - before));
    }

    /// <summary>Cut point nearby: leftovers shorter than MinLength cannot be handled.</summary>
    private double SnapToBoundary(double sequence)
    {
        double at = 0;
        foreach (var s in Sequence)
        {
            if (Math.Abs(at - sequence) < MinLength) return at;
            at += s.SeqLength;
        }
        return Math.Abs(at - sequence) < MinLength ? at : sequence;
    }

    /// <summary>Splits the segment at the sequence time; false if the position is too close to an edge or in a gap.</summary>
    public bool SplitAt(double sequence)
    {
        var s = SegmentAtSequence(sequence);
        if (s is not { Deleted: false }) return false;
        double start = StartOf(s);
        if (sequence - start < MinLength || start + s.SeqLength - sequence < MinLength) return false;
        CutAt(sequence);
        return true;
    }

    private static EditSegment AsGap(EditSegment s)
    {
        var gap = s.Clone();
        if (s.HasRamp || s.HasCurve || s.Under > 0) (gap.Start, gap.End, gap.Speed) = (0, s.SeqLength, 1);  // the gap stays as long as the piece with its ramp was
        (gap.Deleted, gap.Gap, gap.Ramp, gap.FadeIn, gap.FadeOut) = (true, true, false, 0, 0);
        gap.Under = 0;
        gap.ResetRamp();
        return gap;
    }

    /// <summary>Removes a range of the sequence: leave it as a gap (gap) or close up. False if nothing would remain.</summary>
    public bool DeleteSeq(double from, double to, bool gap, bool ripple = true)
    {
        double total = OutputLength;
        from = SnapToBoundary(Math.Clamp(from, 0, total));
        to = SnapToBoundary(Math.Clamp(to, 0, total));
        if (to - from < 0.001) return false;
        double left = 0, at = 0;
        foreach (var s in Sequence)
        {
            double length = s.SeqLength;
            if (!s.Deleted) left += Math.Max(0, Math.Min(at + length, from) - at) + Math.Max(0, at + length - Math.Max(at, to));
            at += length;
        }
        if (left < MinLength) return false;
        var (a, b) = CutRange(from, to);
        var removed = Segments.GetRange(a, b - a);
        Segments.RemoveRange(a, b - a);
        if (gap) Segments.InsertRange(a, removed.Select(AsGap));
        Normalize();
        if (!gap && ripple) RippleDelete(from, to);  // markers, texts, effects and In/Out after it move up
        return true;
    }

    /// <summary>Removes segments: as a gap (gap) or closing up. False if nothing visible would remain.</summary>
    public bool Remove(IEnumerable<EditSegment> items, bool gap)
    {
        var set = items.ToHashSet();
        if (set.Count == 0 || !Segments.Any(s => !s.Deleted && !set.Contains(s))) return false;
        var ranges = new List<(double From, double To)>();
        double position = 0;
        var result = new List<EditSegment>();
        foreach (var s in Segments)
        {
            if (!set.Contains(s)) result.Add(s);
            else if (gap) result.Add(AsGap(s));
            else if (s.InSequence) ranges.Add((position, position + s.SeqLength));
            if (s.InSequence) position += s.SeqLength;
        }
        Segments = result;
        Normalize();
        for (int i = ranges.Count - 1; i >= 0; i--) RippleDelete(ranges[i].From, ranges[i].To);  // from the back, so that the positions before stay correct
        return true;
    }

    /// <summary>
    /// Moves the start or end of a segment (time = new source time). With ripple the following segments move up. Without ripple
    /// shortening leaves a gap, and lengthening only uses up as much gap as is adjacent.
    /// </summary>
    public void MoveEdge(EditSegment segment, bool start, double time, bool ripple)
    {
        int i = Segments.IndexOf(segment);
        if (i < 0 || segment.Deleted) return;
        if (segment.Freeze && start)  // freeze frame: the picture is tied to the start in the original, so the left edge too only changes the duration
        {
            MoveFreezeStart(segment, time - segment.Start, ripple);
            return;
        }
        double lengthBefore = segment.SeqLength, from = StartOf(segment);
        // start = left edge in the sequence; for segments playing backwards this is the end in the original
        bool field = start != segment.Backwards;
        double old = field ? segment.Start : segment.End;
        var (first, last) = Bounds(segment);
        time = Math.Clamp(time, first, Math.Max(first, last));
        double least = Math.Min(MinLength, segment.Length);  // a shorter piece may stay that short, otherwise it extends beyond the original
        time = field ? Math.Min(time, segment.End - least) : Math.Max(time, segment.Start + least);
        double change = time - old;
        if (Math.Abs(change) < 1e-9) return;
        if (!ripple)
        {
            bool inward = field ? change > 0 : change < 0;
            int next = start ? i - 1 : i + 1;
            var neighbour = next >= 0 && next < Segments.Count ? Segments[next] : null;
            if (inward)
            {
                double size = Math.Abs(change);
                if (neighbour is { Gap: true, Deleted: true } existing && Math.Abs(existing.Speed - segment.Speed) < 0.001) existing.End += size;
                else Segments.Insert(start ? i : i + 1, new EditSegment { Start = 0, End = size, Speed = segment.Speed, Deleted = true, Gap = true });
            }
            else
            {
                if (neighbour is { Gap: true, Deleted: true } gap)
                {
                    double output = Math.Min(Math.Abs(change) / segment.Speed, gap.OutputLength);
                    if (output < 1e-6) return;
                    time = old + Math.Sign(change) * output * segment.Speed;
                    gap.End -= output * gap.Speed;
                    if (gap.Length < 0.001) Segments.Remove(gap);
                }
                else if (start || neighbour != null) return;  // there is always room after the last segment
            }
        }
        if (field) segment.Start = time; else segment.End = time;
        if (ripple)
        {
            double change2 = segment.SeqLength - lengthBefore;
            if (change2 < -1e-9) RippleDelete(from + segment.SeqLength, from + lengthBefore);
            else if (change2 > 1e-9) RippleInsert(from + lengthBefore, change2);
        }
    }

    private void MoveFreezeStart(EditSegment segment, double shorter, bool ripple)
    {
        int i = Segments.IndexOf(segment);
        double from = StartOf(segment), before = segment.OutputLength;
        shorter = EditSegment.Limit(shorter, segment.End - Bounds(segment).To, segment.Length - MinLength);
        if (!ripple && shorter < 0)
        {
            if (i == 0 || Segments[i - 1] is not { Gap: true, Deleted: true } gap) return;
            shorter = -Math.Min(-shorter / segment.Speed, gap.OutputLength) * segment.Speed;
            gap.End += shorter / segment.Speed * gap.Speed;
            if (gap.Length < 0.001) Segments.Remove(gap);
        }
        else if (!ripple && shorter > 0)
        {
            if (i > 0 && Segments[i - 1] is { Gap: true, Deleted: true } gap) gap.End += shorter / segment.Speed * gap.Speed;
            else Segments.Insert(i, new EditSegment { Start = 0, End = shorter, Speed = segment.Speed, Deleted = true, Gap = true });
        }
        segment.End -= shorter;
        double change = segment.OutputLength - before;
        if (ripple && change < -1e-9) RippleDelete(from, from - change);
        else if (ripple && change > 1e-9) RippleInsert(from, change);
    }

    // ------------------------------------------------------------------ Take markers, texts, effects and In/Out along on removing and inserting

    /// <summary>After shortening: markers, In/Out, texts and effects never past the end. Titles move in instead of vanishing with their text.</summary>
    public void KeepInside()
    {
        FitUnder();
        double total = OutputLength;
        foreach (var m in Marks) m.Time = EditSegment.Limit(m.Time, 0, total);
        if (OutPoint is { } o && o > total) OutPoint = total;
        if (InPoint is { } i && i > total - MinLength) InPoint = null;
        if (OutPoint is < MinLength || OutPoint <= InPoint) OutPoint = null;
        foreach (var t in Bars.Where(t => t.End > total + 1e-6))
        {
            double length = Math.Min(t.End - t.Start, total);
            if (t.Start >= total - 0.1) t.Start = total - length;
            t.End = total;
        }
        foreach (var t in Bars.Where(t => t.End - t.Start < 0.1))  // slivers could no longer be grabbed
        {
            t.End = Math.Min(total, t.Start + 0.1);
            t.Start = Math.Max(0, t.End - 0.1);
        }
    }

    /// <summary>Everything that can move along when dragging an edge. The next step starts from this state again, otherwise the steps add up.</summary>
    public Action Snapshot()
    {
        var segments = Segments.Select(s => (s, s.Start, s.End, s.Speed, s.Ramp, s.RampStart, s.RampEnd, s.Curve, s.Under, s.TransitionLen)).ToList();
        var marks = Marks.Select(m => (m, m.Time)).ToList();
        var (titles, effects, pictures, sounds) = (Titles.ToList(), Effects.ToList(), Pictures.ToList(), Sounds.ToList());
        var bars = Bars.Select(t => (t, t.Start, t.End)).ToList();
        var (from, to) = (InPoint, OutPoint);
        return () =>
        {
            Segments = segments.Select(x => x.s).ToList();
            foreach (var (s, start, end, speed, ramp, rampStart, rampEnd, curve, under, blend) in segments)
                (s.Start, s.End, s.Speed, s.Ramp, s.RampStart, s.RampEnd, s.Curve, s.Under, s.TransitionLen) = (start, end, speed, ramp, rampStart, rampEnd, curve, under, blend);
            foreach (var (m, time) in marks) m.Time = time;
            (Titles, Effects, Pictures, Sounds) = (titles.ToList(), effects.ToList(), pictures.ToList(), sounds.ToList());
            foreach (var (t, start, end) in bars) (t.Start, t.End) = (start, end);
            (InPoint, OutPoint) = (from, to);
        };
    }

    /// <summary>A piece of the sequence disappears (closing up): everything after moves earlier, what was inside lands at the cut point.</summary>
    private void RippleDelete(double from, double to)
    {
        if (to - from < 1e-6) return;
        double Map(double t) => t <= from ? t : t >= to ? t - (to - from) : from;
        foreach (var m in Marks) m.Time = Map(m.Time);
        if (InPoint is { } i) InPoint = Map(i);
        if (OutPoint is { } o) OutPoint = Map(o);
        foreach (var t in Bars.Where(t => t.Start >= from && t.End <= to).ToList()) RemoveBar(t);
        foreach (var t in Bars) (t.Start, t.End) = (Map(t.Start), Map(t.End));
    }

    /// <summary>Material is inserted: markers, texts, effects and In/Out from that position move later, a title spanning it gets longer.</summary>
    private void RippleInsert(double at, double amount)
    {
        if (amount < 1e-6) return;
        foreach (var m in Marks) if (m.Time >= at - 1e-6) m.Time += amount;
        if (InPoint is { } i && i >= at - 1e-6) InPoint = i + amount;
        if (OutPoint is { } o && o > at + 1e-6) OutPoint = o + amount;
        foreach (var t in Bars)
        {
            if (t.Start >= at - 1e-6) t.Start += amount;
            if (t.End > at + 1e-6) t.End += amount;
        }
    }

    /// <summary>Below: roll/slide move the left or right edge of a segment in the sequence. outward &gt; 0 makes the segment longer there.</summary>
    private static void Push(EditSegment s, bool atEnd, double outward)
    {
        if (s.Deleted) s.End += outward;  // a gap is just a length
        else if (atEnd != s.Backwards) s.End += outward;  // backwards: the end in the sequence is the start in the original
        else s.Start -= outward;
    }

    /// <summary>How much the segment can grow at the edge (sequence end or start), in sequence seconds.</summary>
    private double Room(EditSegment s, bool atEnd)
    {
        if (s.Deleted) return double.MaxValue;
        return Math.Max(0, atEnd != s.Backwards ? Bounds(s).To - s.End : s.Start - Bounds(s).From) / s.Speed;
    }

    private static double Give(EditSegment s) => Math.Max(0, (s.Length - MinLength) / s.Speed);

    // ------------------------------------------------------------------ Agent 2: rolling edit, slip, slide

    /// <summary>Rolling edit: moves the cut point between the segment and its right neighbor by delta sequence seconds.</summary>
    public bool Roll(EditSegment left, double delta)
    {
        int i = Segments.IndexOf(left);
        if (i < 0 || i + 1 >= Segments.Count || left.Deleted || Segments[i + 1].Deleted) return false;
        var right = Segments[i + 1];
        if (!RollRange(left, out double least, out double most)) return false;
        delta = Math.Clamp(delta, least, most);
        Push(left, true, delta * left.Speed);
        Push(right, false, -delta * right.Speed);
        return true;
    }

    /// <summary>How far the cut point can be moved (min ≤ 0 ≤ max, sequence seconds); false without leeway.</summary>
    public bool RollRange(EditSegment left, out double min, out double max)
    {
        (min, max) = (0, 0);
        int i = Segments.IndexOf(left);
        if (i < 0 || i + 1 >= Segments.Count || left.Deleted || Segments[i + 1].Deleted) return false;
        var right = Segments[i + 1];
        max = Math.Min(Room(left, true), Give(right));
        min = -Math.Min(Give(left), Room(right, false));
        return max > 0.001 || min < -0.001;
    }

    /// <summary>Slip: shows other material in the same range; length and place in the sequence stay. The limit is the source file.</summary>
    public bool Slip(EditSegment segment, double delta)
    {
        if (!SlipRange(segment, out double min, out double max)) return false;
        delta = EditSegment.Limit(delta, min, max);
        segment.Start += delta;
        segment.End += delta;
        segment.RampStart += delta;
        segment.RampEnd += delta;
        return true;
    }

    /// <summary>How far the range can be shifted (min ≤ 0 ≤ max, in source seconds).</summary>
    public bool SlipRange(EditSegment segment, out double min, out double max)
    {
        var (from, to) = Bounds(segment);
        (min, max) = (-Math.Max(0, segment.Start - from), Math.Max(0, to - segment.End));
        return !segment.Deleted && (max > 0.001 || min < -0.001);
    }

    /// <summary>Slide: the segment moves by delta sequence seconds, its content stays; the neighbors grow on one side and shrink on the other.</summary>
    public bool Slide(EditSegment segment, double delta)
    {
        int i = Segments.IndexOf(segment);
        if (i <= 0 || i + 1 >= Segments.Count || segment.Deleted) return false;
        var (before, after) = (Segments[i - 1], Segments[i + 1]);
        if (!SlideRange(segment, out double least, out double most)) return false;
        delta = Math.Clamp(delta, least, most);
        Push(before, true, delta * before.Speed);
        Push(after, false, -delta * after.Speed);
        if (after.Deleted && after.Length < 0.001) Segments.Remove(after);
        if (before.Deleted && before.Length < 0.001) Segments.Remove(before);
        return true;
    }

    /// <summary>How far the segment can move (in sequence seconds); false without neighbors left and right.</summary>
    public bool SlideRange(EditSegment segment, out double min, out double max)
    {
        (min, max) = (0, 0);
        int i = Segments.IndexOf(segment);
        if (i <= 0 || i + 1 >= Segments.Count || segment.Deleted) return false;
        var (before, after) = (Segments[i - 1], Segments[i + 1]);
        max = Math.Min(Room(before, true), Give(after));
        min = -Math.Min(Give(before), Room(after, false));
        return max > 0.001 || min < -0.001;
    }

    // ------------------------------------------------------------------ Agent 2: reorder, duplicate, insert

    /// <summary>
    /// Puts segments at a new place. insertAt: sequence time of the target (on insert the next cut point, on overwrite the start of the block).
    /// duplicate: insert copies, the originals stay. overwrite: the target is overwritten, nothing moves up (the old place becomes a gap).
    /// Returns the inserted segments (null if nothing happened).
    /// </summary>
    public List<EditSegment>? Place(IReadOnlyList<EditSegment> items, double insertAt, bool overwrite, bool duplicate)
    {
        var block = Segments.Where(items.Contains).Where(s => !s.Deleted).ToList();
        if (block.Count == 0) return null;
        var placed = duplicate ? block.Select(s => s.Clone()).ToList() : block;
        void Part()  // what gets another neighbour no longer overlaps
        {
            foreach (var s in Segments.Where((s, i) => i + 1 < Segments.Count && block.Contains(s) != block.Contains(Segments[i + 1])).ToList()) s.Under = 0;
            placed[^1].Under = 0;
        }
        if (!overwrite)
        {
            // next cut point in the state before moving; then insert into the list without the moved segments
            var edges = new List<(double At, int Index)>();
            double at = 0;
            for (int i = 0; i < Segments.Count; i++)
            {
                if (!Segments[i].InSequence) continue;
                edges.Add((at, i));
                at += Segments[i].SeqLength;
            }
            edges.Add((at, Segments.Count));
            int target = edges.MinBy(e => Math.Abs(e.At - insertAt)).Index;
            int before = Segments.Take(target).Count(s => !(!duplicate && block.Contains(s)));
            if (duplicate) placed[^1].Under = 0;
            else Part();
            if (!duplicate) Segments = Segments.Where(s => !block.Contains(s)).ToList();
            before = Math.Min(before, Segments.Count);
            if (before > 0) Segments[before - 1].Under = 0;
            Segments.InsertRange(before, placed);
            Normalize();
            if (duplicate) RippleInsert(StartOf(placed[0]), placed.Sum(s => s.SeqLength));  // copies push everything after them later
            return placed;
        }
        placed[^1].Under = 0;
        double length = placed.Sum(s => s.SeqLength);
        double start = Math.Max(0, insertAt);
        if (!duplicate) Segments = Segments.Select(s => block.Contains(s) ? AsGap(s) : s).ToList();
        double total = OutputLength;
        if (start > total + 1e-6) Segments.Add(new EditSegment { Start = 0, End = start - total, Deleted = true, Gap = true });
        var (a, b) = CutRange(start, start + length);
        Segments.RemoveRange(a, b - a);
        Segments.InsertRange(a, placed);
        Normalize();
        return placed;
    }

    /// <summary>Inserts copies of the segments at the sequence time (the spot is split; everything after moves later). Returns the inserted ones.</summary>
    public List<EditSegment> Paste(IEnumerable<EditSegment> clips, double sequence)
    {
        var copies = clips.Where(s => !s.Deleted).Select(s => s.Clone()).ToList();
        if (copies.Count == 0) return copies;
        int index = CutAt(Math.Clamp(sequence, 0, OutputLength));
        if (index > 0) Segments[index - 1].Under = 0;
        copies[^1].Under = 0;
        Segments.InsertRange(index, copies);
        Normalize();
        RippleInsert(StartOf(copies[0]), copies.Sum(s => s.SeqLength));
        return copies;
    }

    /// <summary>Copies directly after the last of the segments (Ctrl+D).</summary>
    public List<EditSegment> DuplicateAfter(IReadOnlyList<EditSegment> items)
    {
        var block = Segments.Where(items.Contains).Where(s => !s.Deleted).ToList();
        if (block.Count == 0) return [];
        var copies = block.Select(s => s.Clone()).ToList();
        block[^1].Under = copies[^1].Under = 0;
        Segments.InsertRange(Segments.IndexOf(block[^1]) + 1, copies);
        Normalize();
        RippleInsert(StartOf(copies[0]), copies.Sum(s => s.SeqLength));
        return copies;
    }

    /// <summary>Removes empty pieces, merges adjacent gaps; there is no gap at the end (at the start there can be: it shows black).</summary>
    public void Normalize()
    {
        Segments.RemoveAll(s => s.Length < 0.001 && Segments.Count > 1);
        for (int i = Segments.Count - 1; i > 0; i--)
        {
            var (a, b) = (Segments[i - 1], Segments[i]);
            if (!(a.Deleted && b.Deleted)) continue;
            double length = a.OutputLength + b.OutputLength;  // together as long as both, at speed 1
            (a.Start, a.End, a.Speed, a.Ramp) = (0, length, 1, false);
            Segments.RemoveAt(i);
        }
        Segments.RemoveAll(s => s.Deleted && s.OutputLength < 0.02 && Segments.Count > 1);  // shorter than a frame: only flashes black
        while (Segments.Count > 1 && Segments[^1].Deleted) Segments.RemoveAt(Segments.Count - 1);
        FitUnder();
    }

    /// <summary>What is exported: everything or, if set and wanted, only In to Out. Null if there is nothing there.</summary>
    public EditProject? ForExport()
    {
        if (!HasRange || !RangeOnly) return this;
        var part = JsonSerializer.Deserialize<EditProject>(ToJson())!;
        double total = OutputLength;
        // leftovers below MinLength cannot be cut off and stay attached
        bool ok = (OutPoint is not { } to || to >= total - MinLength || part.DeleteSeq(to, total, gap: false, ripple: false)) &&
                  (InPoint is not { } from || from <= MinLength || part.DeleteSeq(0, from, gap: false, ripple: false));
        if (ok) part.TitleShift = InPoint is > MinLength ? InPoint.Value : 0;  // titles move along with the start
        return ok ? part : null;
    }

    /// <summary>Job for "WrenClipEncoder.exe --edit" (counterpart: RunEdit in src/tools/Commands.cpp).</summary>
    public JsonObject ToSpec()
    {
        var segments = new JsonArray();
        var used = Sources.Where(x => Live.Any(s => SourceAt(s.Start) == x)).ToList();
        foreach (var s in Sequence)
        {
            var source = s.Deleted ? null : SourceAt(s.Start);
            double offset = source?.Offset ?? 0;
            segments.Add(new JsonObject
            {
                // a gap is as long as what was there before, including its speed
                ["source"] = source == null ? 0 : used.IndexOf(source) + 1, ["under"] = s.Under,
                ["start"] = s.Start - offset, ["end"] = s.Deleted ? s.Start + s.OutputLength : s.End - offset, ["speed"] = s.Deleted ? 1 : s.Speed, ["volume"] = s.Volume,
                ["fadeIn"] = s.Fitting(s.FadeIn), ["fadeOut"] = s.Fitting(s.FadeOut), ["ramp"] = s.HasRamp, ["rampStart"] = s.RampFrom - offset, ["rampEnd"] = s.RampTo - offset, ["gap"] = s.Deleted,
            });
        }
        var spec = new JsonObject
        {
            ["mode"] = WillEncode ? "encode" : "copy",
            ["segments"] = segments,
            ["tracks"] = new JsonArray(Tracks.Select(t => (JsonNode)new JsonObject { ["gain"] = t.Gain, ["mute"] = IsSilent(t) }).ToArray()),
            ["crop"] = new JsonArray(CropX, CropY, CropW, CropH),
            ["maxHeight"] = MaxHeight,
            ["codec"] = Codec,
            ["quality"] = Quality,
        };
        if (used.Count > 0) spec["sources"] = new JsonArray(used.Select(x => (JsonNode)x.Path).ToArray());
        AddFxToSpec(spec);  // effects (Agent 3, EditEffectsModel.cs)
        return spec;
    }
}
