// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace WrenClip.Settings;

public sealed record WaveTrack(string Name, int[] Peaks);

public enum EditTool { Select, Ripple, Roll, Slip, Slide, Razor, Rate, Hand, Zoom }

/// <summary>
/// Timeline of the editor view: ruler with markers and In/Out, video track with frames, audio tracks with waveform,
/// volume line, mute and solo. It is drawn in sequence time (what is removed is missing), externally, source time applies.
/// </summary>
public sealed class EditTimeline : FrameworkElement
{
    private const double LabelWidth = 158, RulerHeight = 27, VideoHeight = 68, AudioHeight = 34, EdgeGrip = 7;
    private const double ClipHead = 18;  // name of the clip above its pictures
    private const double MinDecibel = -24, MaxDecibel = 12;

    private static readonly Brush LockedBrush = Freeze(new DrawingBrush(new GeometryDrawing(null, new Pen(new SolidColorBrush(Color.FromArgb(60, 255, 255, 255)), 1), Geometry.Parse("M0,8 L8,0"))) { TileMode = TileMode.Tile, Viewport = new Rect(0, 0, 8, 8), ViewportUnits = BrushMappingMode.Absolute });
    private static T Freeze<T>(T brush) where T : Freezable { brush.Freeze(); return brush; }

    private readonly DrawingVisual _content = new(), _head = new();
    private readonly List<BitmapSource> _frames = [];
    private EditProject? _project;
    private EditTool _tool;
    private double _seq, _zoom = 1, _offset;  // _seq: playback position in sequence time

    private enum Drag { None, Scrub, Edge, Roll, Slip, Slide, Rate, Volume, Hand, Marquee, Title, Move, Fade }
    private Drag _drag;
    private EditSegment? _dragSegment;
    private bool _dragStart, _changed;
    private double _fadeBefore;
    private EditSegment? _overSegment;  // the handles for fades also show on the segment under the mouse
    private Point _grabbed;
    private double _edgeSource, _edgeSequence, _lengthBefore, _speedBefore, _offsetBefore, _volumeBefore, _viewBefore, _grabbedSequence;
    private double[] _snapPoints = [];
    private List<EditSegment> _marqueeBase = [];
    // moving with the mouse: selection in sequence order, distance of the mouse from the block start, mouse position in sequence time
    private List<EditSegment> _moveItems = [];
    private EditSegment? _moveCollapse;
    private double _moveGrab, _moveSeq;
    private bool _moveActive;
    private bool _marqueeToggle;
    private double _marqueeFrom, _marqueeTo;  // selection box in sequence time (only for drawing)
    private Action _restore = () => { };  // restores the edit as it was when an edge was grabbed

    public EditTimeline()
    {
        AddVisualChild(_content);
        AddVisualChild(_head);
        ClipToBounds = true;
        SizeChanged += (_, _) => Redraw();
        Accent.Watch(this);
        _edgeTimer.Tick += (_, _) => EdgeTick(_edgeTimer.Interval.TotalSeconds);
    }

    /// <summary>Click or drag in the ruler: new position in source time.</summary>
    public event Action<double>? Seek;
    /// <summary>Click with the razor blade, source time.</summary>
    public event Action<double>? Cut;
    public event Action? SelectionChanged;
    /// <summary>Before the first change by dragging (for "Undo") and after.</summary>
    public event Action? EditStarting, Edited;
    public event Action? ViewChanged;
    /// <summary>The drag changed nothing: the "Undo" step created for it is removed again.</summary>
    public event Action? EditUndone;
    /// <summary>Drag canceled with Esc after something had already changed: the state before applies again.</summary>
    public event Action? EditCancelled;
    /// <summary>Short hint for the user (e.g. locked track, no leeway).</summary>
    public event Action<string>? Notice;
    private string? _jsonBefore;  // state before dragging, to detect drags that change nothing
    private bool AnyLocked => _project?.Tracks.Any(t => t.Locked) == true;
    /// <summary>Right click on a marker in the ruler (marker, position on the screen).</summary>
    public event Action<EditMark>? MarkContext;
    /// <summary>Button in the track header clicked: 0 mute, 1 solo, 2 lock, 3 collapse.</summary>
    public event Action<int, int>? TrackToggled;

    public IReadOnlyList<WaveTrack> Waves { get; private set; } = [];
    public EditSegment? Selected { get; private set; }

    // --- rows with the time ranges of texts and effects (only if there are any)
    private const double TitleLane = 27, MaxTitleLanes = 4;
    private Dictionary<EditBar, int> _lanes = [];   // sub-row per title (like V2/V3), frozen while dragging
    private int _laneCount, _laneScroll, _textLanes;  // _textLanes: as many of them belong to texts and effects, the rest to the second picture track
    private double TitleHeight => _project?.Overlays.Any() == true ? Math.Clamp(_laneCount, 1, MaxTitleLanes) * TitleLane : 0;

    /// <summary>Distribute overlapping titles onto sub-rows: each into the first row where the previous one has already ended.</summary>
    private void ComputeLanes()
    {
        _lanes = [];
        int Spread(IEnumerable<EditBar> bars, int first)
        {
            var ends = new List<double>();
            foreach (var t in bars.OrderBy(t => t.Start))
            {
                int lane = ends.FindIndex(end => end <= t.Start + 1e-6);
                if (lane < 0) { ends.Add(t.End); lane = ends.Count - 1; }
                else ends[lane] = t.End;
                _lanes[t] = first + lane;
            }
            return ends.Count;
        }
        var all = _project?.Overlays.ToList() ?? [];
        _textLanes = Spread(all.Where(t => t is not EditPicture), 0);
        _laneCount = Math.Max(1, _textLanes + Spread(all.Where(t => t is EditPicture), _textLanes));
        _soundLanes = Spread(_project?.Sounds ?? [], 0);
        _laneScroll = Math.Clamp(_laneScroll, 0, Math.Max(0, _laneCount - (int)MaxTitleLanes));
    }

    // --- music track: the last row, below the tracks of the clip
    private const double SoundLane = 24;
    private int _soundLanes;
    private bool HasMusic => _project?.Sounds.Count > 0;
    private int Rows => Waves.Count + (HasMusic ? 1 : 0);
    private double MusicTop => AudioTop(Waves.Count);
    /// <summary>Waveform of a sound, empty as long as it is not known.</summary>
    internal Func<EditSound, int[]>? PeaksOf { get; set; }
    /// <summary>Click with the razor blade on a sound (sequence time).</summary>
    public event Action<EditSound, double>? SoundCut;

    private Rect SoundBox(EditSound s)
    {
        bool one = _soundLanes <= 1;
        double x0 = X(s.Start), high = one ? AudioHeight : SoundLane;
        return new(x0, MusicTop + (one ? 0 : _lanes.GetValueOrDefault(s) * SoundLane) + 1.5, Math.Max(3, X(s.End) - x0 - 1), high - 3);
    }

    private (EditBar? Sound, int Mode) SoundHitAt(Point p)
    {
        if (!HasMusic || Folded(Waves.Count) || p.X < LabelWidth || p.Y < MusicTop) return (null, 0);
        foreach (var s in _project!.Sounds.AsEnumerable().Reverse())
        {
            var box = SoundBox(s);
            double grip = Math.Min(EdgeGrip, box.Width / 3);
            if (p.X < box.X - 2 || p.X > box.Right + 2 || p.Y < box.Y || p.Y > box.Bottom) continue;
            return (s, p.X <= box.X + grip ? 1 : p.X >= box.Right - grip ? 2 : 0);
        }
        return (null, 0);
    }

    private void DrawMusic(DrawingContext dc)
    {
        if (!HasMusic) return;
        bool folded = Folded(Waves.Count), silent = _project!.IsSilent(_project.MusicTrack);
        foreach (var s in _project.Sounds)
        {
            var box = SoundBox(s);
            if (box.Right < LabelWidth - 10 || box.X > ActualWidth) continue;
            if (folded)
            {
                dc.DrawRoundedRectangle(MusicBrush, null, new Rect(box.X, MusicTop + 5, box.Width, FoldedHeight - 10), 3, 3);
                continue;
            }
            dc.DrawRoundedRectangle(MusicBrush, null, box, 3, 3);
            int[] peaks = PeaksOf?.Invoke(s) ?? [];
            double top = peaks.Length > 0 ? Math.Max(1, peaks.Max()) : 1, gain = Math.Min(1.3, Math.Pow(10, s.Gain / 60)), middle = box.Y + box.Height / 2;  // the shape matters more than the real height
            for (double x = Math.Max(box.X + 1, LabelWidth); peaks.Length > 0 && x < Math.Min(ActualWidth, box.Right - 2); x += 3)
            {
                double at = SequenceAt(x), file = at - s.Start + s.From;
                int first = Math.Clamp((int)(file / s.Length * peaks.Length), 0, peaks.Length - 1), last = Math.Clamp((int)((file + 3 / Scale) / s.Length * peaks.Length), first, peaks.Length - 1), peak = 0;
                for (int i = first; i <= last; i++) peak = Math.Max(peak, peaks[i]);
                double bar = Math.Max(1, Math.Clamp(peak / top * gain * s.FadeAt(at), 0, 1) * (box.Height - 6));
                dc.DrawRectangle(silent ? DimWave : MusicWave, null, new Rect(x, middle - bar / 2, 2, bar));
            }
            DrawFades(dc, s.FadeIn * Scale, s.FadeOut * Scale, box.X, box.Right, box.Y, box.Bottom);
            double left = Math.Max(box.X, LabelWidth) + 5, room = box.Right - left - 12;
            if (room > 24)
            {
                var label = Text(s.Name, 11.5, BarTextBrush);
                (label.MaxTextWidth, label.MaxLineCount, label.Trimming) = (room, 1, TextTrimming.CharacterEllipsis);
                dc.DrawRoundedRectangle(MusicPlate, null, new Rect(left - 2, box.Y + 2, label.Width + 8, label.Height + 1), 3, 3);
                dc.DrawText(label, new Point(left + 2, box.Y + 2));
            }
            if (s == SelectedBar) Outline(dc, box);
        }
        if (!folded && Locked(Waves.Count)) dc.DrawRectangle(LockedBrush, null, new Rect(LabelWidth, MusicTop + 1.5, Math.Max(0, ActualWidth - LabelWidth), RowHeight(Waves.Count) - 3));
    }

    private static readonly Brush MusicBrush = Solid(255, 0x2A, 0x2D, 0x5E), MusicPlate = Solid(205, 0x2A, 0x2D, 0x5E);
    internal static readonly Brush MusicWave = Solid(255, 0x8A, 0x91, 0xDE);

    private double LaneTop(EditBar t) => RulerHeight + (_lanes.GetValueOrDefault(t) - _laneScroll) * TitleLane;
    private double VideoTop => RulerHeight + TitleHeight;
    private double _titleMeasured = -1;
    private EditBar? _dragTitle;
    private int _titleMode;                       // 0 move, 1 start, 2 end
    private double _titleStart0, _titleEnd0, _soundFrom0;
    /// <summary>The selected text or effect. As long as there is one, Del and the settings apply to it, not to the selected segment.</summary>
    public EditBar? SelectedBar { get; private set; }

    public void SelectBar(EditBar? title)
    {
        SelectedBar = title;
        SelectedMark = null;
        Redraw();
        SelectionChanged?.Invoke();
    }
    /// <summary>Bar clicked.</summary>
    public event Action<EditBar>? BarClicked;
    /// <summary>While dragging a bar: update preview and card.</summary>
    public event Action? BarsChanging;

    private (EditBar? Title, int Mode) TitleHitAt(Point p)
    {
        if (_project == null || p.X < LabelWidth || p.Y < RulerHeight || p.Y >= VideoTop) return (null, 0);
        foreach (var t in _project.Overlays.Reverse())
        {
            double x0 = X(t.Start), x1 = Math.Max(x0 + 4, X(t.End)), grip = Math.Min(EdgeGrip, (x1 - x0) / 3), top = LaneTop(t);
            if (p.X < x0 - 2 || p.X > x1 + 2 || p.Y < top || p.Y >= top + TitleLane) continue;
            return (t, p.X <= x0 + grip ? 1 : p.X >= x1 - grip ? 2 : 0);
        }
        return (null, 0);
    }

    private void DrawTitleBars(DrawingContext dc)
    {
        if (TitleHeight <= 0) return;
        foreach (var t in _project!.Overlays)
        {
            double x0 = X(t.Start), x1 = Math.Max(x0 + 4, X(t.End));
            if (x1 < LabelWidth - 10 || x0 > ActualWidth) continue;
            double top = LaneTop(t);
            if (top < RulerHeight || top + TitleLane > VideoTop) continue;  // sub-row is scrolled out of view
            var (brush, sign, name) = t switch
            {
                EditPicture p => (PictureBarBrush, PictureSign, p.Name),
                EditEffect e => (EffectBarBrush, EffectSign, EditEffect.NameOf(e.Kind)),
                EditTitle { Text: var text } => (TextBarBrush, TextSign, string.IsNullOrWhiteSpace(text) ? "…" : text.Replace('\n', ' ')),
                _ => (TextBarBrush, TextSign, ""),
            };
            DrawBar(dc, new Rect(x0, top + 1.5, x1 - x0, TitleLane - 3), brush, sign, name, t == SelectedBar);
        }
    }

    /// <summary>Bar of something that lies over the video: sign and name on its color, framed in the accent when selected.</summary>
    private void DrawBar(DrawingContext dc, Rect box, Brush fill, Geometry sign, string name, bool selected)
    {
        dc.DrawRoundedRectangle(fill, null, box, 3, 3);
        double left = Math.Max(box.X, LabelWidth) + 8, room = box.Right - left - 6;
        if (room > 12)
        {
            dc.PushTransform(new TranslateTransform(left, box.Y + (box.Height - 12) / 2));
            dc.DrawGeometry(null, BarPen, sign);
            dc.Pop();
        }
        if (room > 30)
        {
            var label = Text(name, 12, BarTextBrush);
            label.MaxTextWidth = room - 18;
            label.MaxLineCount = 1;
            label.Trimming = TextTrimming.CharacterEllipsis;
            dc.DrawText(label, new Point(left + 18, box.Y + (box.Height - label.Height) / 2));
        }
        if (!selected) return;
        box.Inflate(-0.75, -0.75);
        if (box is { Width: > 2 }) dc.DrawRoundedRectangle(null, new Pen(Res("AccentBrush"), 1.5), box, 3, 3);
    }

    private static readonly Geometry TextSign = Freeze(Geometry.Parse("M2,3.2 V1.5 H10 V3.2 M6,1.5 V10.5 M4.4,10.5 H7.6").CloneCurrentValue());
    private static readonly Geometry EffectSign = Freeze(Geometry.Parse("M6,1 C6.4,4 7.8,5.5 11,6 C7.8,6.5 6.4,8 6,11 C5.6,8 4.2,6.5 1,6 C4.2,5.5 5.6,4 6,1 Z").CloneCurrentValue());
    private static readonly Geometry PictureSign = Freeze(Geometry.Parse("M1,2 H11 V10 H1 Z M1,8.6 L4.4,5.4 L6.8,7.8 L8.4,6.4 L11,8.8").CloneCurrentValue());
    private static readonly Geometry CutSign = Freeze(Geometry.Parse("M2,2.5 L6,6 L2,9.5 Z M10,2.5 L6,6 L10,9.5 Z").CloneCurrentValue());
    private static readonly Brush TextBarBrush = Solid(255, 0x4D, 0x3A, 0x63), EffectBarBrush = Solid(255, 0x6B, 0x4A, 0x2C), PictureBarBrush = Solid(255, 0x34, 0x5A, 0x63), BarTextBrush = Solid(235, 255, 255, 255), ClipBrush = Solid(255, 0x2C, 0x43, 0x56), LaneBrush = Solid(255, 0x1E, 0x1E, 0x1E),
        ToneBrush = Solid(255, 0x1E, 0x3B, 0x33), ToneWave = Solid(255, 0x4F, 0x9E, 0x86);
    private static readonly Pen BarPen = Freeze(new Pen(Solid(235, 255, 255, 255), 1.3) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round });
    private List<EditSegment> _multi = [];  // multi-selection (then also contains Selected); empty = only Selected

    /// <summary>All selected segments in sequence order.</summary>
    public IReadOnlyList<EditSegment> SelectedAll => _multi.Count > 0 ? _multi : Selected is { } one ? [one] : [];
    private bool IsSelected(EditSegment s) => s == Selected || _multi.Contains(s);
    private bool IsFramed(EditSegment s) => SelectedBar == null && IsSelected(s);

    private void SetMulti(IEnumerable<EditSegment> set)
    {
        var list = _project == null ? [] : _project.Sequence.Where(s => set.Contains(s)).ToList();
        _multi = list.Count > 1 ? list : [];
        Selected = list.Count > 0 ? list[^1] : null;
        SelectedBar = null;
        SelectedMark = null;
        Redraw();
        SelectionChanged?.Invoke();
    }
    public EditMark? SelectedMark { get; private set; }

    public EditTool Tool
    {
        get => _tool;
        set
        {
            _tool = value;
            Cursor = null;
        }
    }

    public EditProject? Project
    {
        get => _project;
        set
        {
            // after "Undo" it is a new object: restore the selection at the same position
            int at = Selected is { } s && _project != null ? _project.Segments.IndexOf(s) : -1;
            var (kind, bar) = SelectedBar is { } t && _project != null ? (t.GetType(), _project.Bars.Where(b => b.GetType() == t.GetType()).ToList().IndexOf(t)) : (null, -1);
            _project = value;
            SelectedBar = bar < 0 ? null : value?.Bars.Where(b => b.GetType() == kind).ElementAtOrDefault(bar);
            SelectedMark = null;
            _multi = [];
            Selected = value == null ? null : at >= 0 && at < value.Segments.Count && value.Segments[at] is { InSequence: true } same ? same : value.Live.FirstOrDefault();
            SeqPosition = _seq;  // adjust to the new length and determine the segment under the head again
            InvalidateMeasure();
            Redraw();
            SelectionChanged?.Invoke();
        }
    }

    public double Zoom
    {
        get => _zoom;
        set => ZoomAround(_seq, value);  // around the playback position, as in Premiere
    }

    /// <summary>Maximum zoom: about 600 pixels per second (at 60 fps one frame per 10 pixels), at least eightfold.</summary>
    public double MaxZoom => Math.Max(8, ViewLength * 600 / TrackWidth);

    public double Offset
    {
        get => _offset;
        set
        {
            _offset = Math.Clamp(value, 0, Math.Max(0, ViewLength - VisibleSeconds));
            Redraw();
            ViewChanged?.Invoke();
        }
    }

    /// <summary>The scale stays the same while cutting: the bar is as long as the original or the longer sequence.</summary>
    /// <remarks>Fixed while dragging an edge, otherwise it drifts away from under the mouse.</remarks>
    public double ViewLength => _project == null ? 0 : _drag is Drag.Edge or Drag.Roll or Drag.Slip or Drag.Slide or Drag.Rate ? _viewBefore : Math.Max(_project.Duration, _project.OutputLength);
    public double VisibleSeconds => ViewLength / _zoom;
    private double TrackWidth => Math.Max(50, ActualWidth - LabelWidth - 10);
    private double Scale => ViewLength > 0 ? TrackWidth * _zoom / ViewLength : 1;

    /// <summary>Playback position in sequence time.</summary>
    public double SeqPosition
    {
        get => _seq;
        set
        {
            _seq = _project == null ? 0 : Math.Clamp(value, 0, _project.OutputLength);
            if (_project != null) _project.Head = _project.SegmentAtSequence(_seq) is { Deleted: false } live ? live : _project.SegmentAtSequence(_seq) ?? _project.Live.LastOrDefault();
            DrawHead();
        }
    }

    /// <summary>Playback position as source time of the segment under the head (for effects and keyframes of this segment).</summary>
    public double Position => _project == null ? 0 : _project.ToSource(_seq);

    /// <summary>Keeps the playback position in the visible range during playback.</summary>
    public void Follow()
    {
        if (_project == null || _zoom <= 1.001 || _drag != Drag.None) return;
        double at = _seq;
        if (at < _offset || at > _offset + VisibleSeconds * 0.95) Offset = at - VisibleSeconds * 0.1;
    }

    public void SetWaves(IReadOnlyList<WaveTrack> waves)
    {
        Waves = waves;
        InvalidateMeasure();
        Redraw();
    }

    public void SetFilmstrip(BitmapSource? strip, int count)
    {
        _frames.Clear();
        Slice(strip, count, _frames);
        Redraw();
    }

    private static void Slice(BitmapSource? strip, int count, List<BitmapSource> frames)
    {
        if (strip == null) return;
        for (int i = 0, width = strip.PixelWidth / count; i < count; i++)
        {
            var frame = new CroppedBitmap(strip, new Int32Rect(i * width, 0, width, strip.PixelHeight));
            frame.Freeze();
            frames.Add(frame);
        }
    }

    // ---- further clips in the same video

    private sealed class Media
    {
        public readonly List<BitmapSource> Frames = [];
        public IReadOnlyList<WaveTrack> Waves = [];
        public string Name = "";
    }

    private readonly Dictionary<string, Media> _media = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Name, pictures and sound of a further clip; what is null stays as it is.</summary>
    public void SetMedia(string path, string? name, IReadOnlyList<WaveTrack>? waves, BitmapSource? strip = null, int count = 1)
    {
        if (!_media.TryGetValue(path, out var media)) _media[path] = media = new Media();
        if (name != null) media.Name = name;
        if (waves != null) media.Waves = waves;
        if (strip != null)
        {
            media.Frames.Clear();
            Slice(strip, count, media.Frames);
        }
        Redraw();
    }

    public IReadOnlyList<WaveTrack> WavesOf(string path) => _media.TryGetValue(path, out var media) ? media.Waves : [];

    public void ForgetMedia() => _media.Clear();
    public bool HasMedia(string path) => _media.ContainsKey(path);

    /// <summary>Name of the clip that was opened; shown as soon as there is more than one.</summary>
    public string ClipName { get; set; } = "";

    private string NameOf(EditSegment s) => _project?.SourceAt(s.Start) is { } other ? _media.GetValueOrDefault(other.Path)?.Name ?? "" : ClipName;

    private (List<BitmapSource> Frames, IReadOnlyList<WaveTrack> Waves, double Offset, double Length) MediaAt(double time)
    {
        if (_project!.SourceAt(time) is not { } other) return (_frames, Waves, 0, Math.Max(0.01, _project.Duration));
        return _media.TryGetValue(other.Path, out var media) ? (media.Frames, media.Waves, other.Offset, other.Length) : ([], [], other.Offset, other.Length);
    }

    private BitmapSource? FrameAt(double time)
    {
        var (frames, _, offset, length) = MediaAt(time);
        return frames.Count == 0 ? null : frames[Math.Clamp((int)((time - offset) / length * frames.Count), 0, frames.Count - 1)];
    }

    /// <summary>Loudest value (0 to 100) of a track between two source times.</summary>
    public int LevelAt(int track, double from, double to)
    {
        if (_project == null) return 0;
        var (_, waves, offset, length) = MediaAt(from);
        if (track >= waves.Count || waves[track].Peaks is not { Length: > 0 } peaks) return 0;
        if (to < from) (from, to) = (to, from);
        int first = Math.Clamp((int)((from - offset) / length * peaks.Length), 0, peaks.Length - 1), last = Math.Clamp((int)((to - offset) / length * peaks.Length), first, peaks.Length - 1);
        int peak = 0;
        for (int i = first; i <= last; i++) peak = Math.Max(peak, peaks[i]);
        return peak;
    }

    /// <summary>Picture under the playhead and the one before the selected segment, for the tiles of the library.</summary>
    public ImageSource? PictureNow() => _project == null ? null : FrameAt(Position);

    public ImageSource? PictureBefore()
    {
        if (_project == null || _frames.Count == 0) return null;
        double start = Selected is { } s ? _project.StartOf(s) : 0;
        double at = start > 0.05 ? _project.ToSource(start - 0.05) : (Position + _project.Duration * 0.35) % Math.Max(0.01, _project.Duration);
        return FrameAt(at);
    }

    public void Select(EditSegment? segment)
    {
        Selected = segment is { InSequence: true } ? segment : null;
        SelectedBar = null;
        _multi = [];
        SelectedMark = null;
        Redraw();
        SelectionChanged?.Invoke();
    }

    public void SelectSegments(IEnumerable<EditSegment> segments) => SetMulti(segments);

    public void SelectAllSegments() { if (_project != null) SetMulti(_project.Live); }

    public void ZoomToSelection()
    {
        if (_project == null || Selected is not { } s) return;
        _zoom = Math.Clamp(ViewLength / Math.Max(0.1, s.OutputLength * 1.1), 1, MaxZoom);
        Offset = _project.StartOf(s) - s.SeqLength * 0.05;
    }

    private void ZoomAround(double sequence, double zoom)
    {
        double part = VisibleSeconds > 0 ? (sequence - _offset) / VisibleSeconds : 0.5;
        if (part is < 0 or > 1) part = 0.5;
        _zoom = Math.Clamp(zoom, 1, MaxZoom);
        Offset = sequence - part * VisibleSeconds;
    }

    protected override int VisualChildrenCount => 2;
    protected override Visual GetVisualChild(int index) => index == 0 ? _content : _head;
    protected override Size MeasureOverride(Size available) =>
        new(double.IsInfinity(available.Width) ? 600 : available.Width, VideoTop + VideoHeight + AudioTotal() + (HasMusic ? RowHeight(Waves.Count) : 0) + 2);

    // ------------------------------------------------------------------ Drawing

    private Brush Res(string key) => (Brush)FindResource(key);
    private static Brush Solid(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }
    private static readonly Brush TickBrush = Solid(71, 255, 255, 255), DimWave = Solid(46, 255, 255, 255),
        PlateBrush = Solid(180, 16, 16, 18), GapBrush = Solid(18, 255, 255, 255), VolumeBrush = Solid(200, 255, 255, 255);

    private FormattedText Text(string text, double size, Brush brush, bool bold = false) =>
        new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface((FontFamily)FindResource("UiFont"), FontStyles.Normal, bold ? FontWeights.SemiBold : FontWeights.Normal, FontStretches.Normal),
            size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);

    private double X(double sequence) => LabelWidth + (sequence - _offset) * Scale;
    private double SequenceAt(double x) => (x - LabelWidth) / Scale + _offset;
    private double SourceAt(double x) => _project!.ToSource(Math.Max(0, SequenceAt(x)));
    private static string Inv(FormattableString text) => FormattableString.Invariant(text);
    private const double FoldedHeight = 20;
    private EditTrack? TrackAt(int track) => HasMusic && track == Waves.Count ? _project!.MusicTrack : _project != null && track < _project.Tracks.Count ? _project.Tracks[track] : null;
    private bool Folded(int track) => TrackAt(track)?.Hidden == true;
    private bool Locked(int track) => TrackAt(track)?.Locked == true;
    private double RowHeight(int track) => Folded(track) ? FoldedHeight : track == Waves.Count && _soundLanes > 1 ? _soundLanes * SoundLane : AudioHeight;
    private double AudioTop(int track) { double y = VideoTop + VideoHeight; for (int i = 0; i < track; i++) y += RowHeight(i); return y; }
    private double AudioTotal() { double h = 0; for (int i = 0; i < Waves.Count; i++) h += RowHeight(i); return h; }
    private double VolumeY(int track, double decibel) => AudioTop(track) + 6 + (MaxDecibel - decibel) / (MaxDecibel - MinDecibel) * (AudioHeight - 12);
    /// <summary>Buttons in the track header from left to right: 0 mute, 1 solo, 2 lock, 3 collapse. Collapsed, only the last one remains.</summary>
    private Rect TrackButton(int track, int kind) => Folded(track) && kind != 3
        ? Rect.Empty
        : new(LabelWidth - 5 - 20 * (4 - kind), AudioTop(track) + RowHeight(track) / 2 - 10, 20, 20);

    private IEnumerable<(EditSegment Segment, double Start, double End)> Placed()
    {
        double at = 0;
        foreach (var s in _project!.Sequence)
        {
            double length = s.SeqLength;
            yield return (s, at, at + length);
            at += length;
        }
    }

    public void Redraw()
    {
        if (_drag != Drag.Title) ComputeLanes();
        double rows = TitleHeight + (HasMusic ? RowHeight(Waves.Count) : 0);
        if (Math.Abs(rows - _titleMeasured) > 0.1)
        {
            _titleMeasured = rows;
            InvalidateMeasure();  // the text row was added or removed
        }
        _offset = Math.Clamp(_offset, 0, Math.Max(0, ViewLength - VisibleSeconds));  // the sequence may have become shorter
        using (var dc = _content.RenderOpen())
        {
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));  // so that empty spots accept mouse clicks
            if (_project != null && ViewLength > 0 && ActualWidth > LabelWidth + 50)
            {
                DrawHeaders(dc);
                dc.PushClip(new RectangleGeometry(new Rect(LabelWidth - 1, 0, ActualWidth - LabelWidth + 1, ActualHeight)));
                DrawRuler(dc);
                DrawTitleBars(dc);
                int number = 0;
                _handles.Clear();
                foreach (var (segment, start, end) in Placed())
                {
                    if (!segment.Deleted) number++;
                    double left = X(start), right = X(segment.Deleted ? end : start + segment.OutputLength);
                    if (right < LabelWidth - 10 || left > ActualWidth) continue;
                    if (segment.Deleted) DrawGap(dc, segment, left, right);
                    else DrawSegment(dc, segment, number, start, left, right);
                }
                foreach (var (segment, _, end) in Placed())
                    if (segment.Under > 0 && X(end + segment.Under) > LabelWidth && X(end) < ActualWidth) DrawOverlap(dc, X(end), X(end + segment.Under), segment.Under);
                foreach (var (segment, start, _) in Placed())  // the overlap covered the frame of the selection
                    if (!segment.Deleted && IsFramed(segment) && (segment.Under > 0 || _project!.Previous(segment) is { Under: > 0 })) OutlineAll(dc, X(start), X(start + segment.OutputLength));
                foreach (var (segment, left, right) in _handles) DrawFadeHandles(dc, segment, left, right);  // above the neighbours
                dc.Pop();
                dc.PushClip(new RectangleGeometry(new Rect(LabelWidth - 1, 0, ActualWidth - LabelWidth + 1, ActualHeight)));
                DrawMusic(dc);
                dc.Pop();
                DrawMove(dc);
                if (_drag == Drag.Marquee && _marqueeTo > _marqueeFrom)
                    dc.DrawRectangle(Res("AccentSoftBrush"), new Pen(Res("AccentBrush"), 1), new Rect(X(_marqueeFrom), RulerHeight + 2, Math.Max(1, X(_marqueeTo) - X(_marqueeFrom)), ActualHeight - RulerHeight - 4));
            }
        }
        DrawHead();
    }

    private const double HeadLeft = 14;

    private void DrawHeaders(DrawingContext dc)
    {
        void Name(string name, double y, double height, double width)
        {
            var label = Text(name, 12.5, Res("TextBrush"), bold: true);
            label.MaxTextWidth = width;
            label.MaxLineCount = 1;
            label.Trimming = TextTrimming.CharacterEllipsis;
            dc.DrawText(label, new Point(HeadLeft, y + (height - label.Height) / 2));
        }
        void Lane(double y, double height) => dc.DrawRectangle(LaneBrush, null, new Rect(LabelWidth, y, Math.Max(0, ActualWidth - LabelWidth), Math.Max(0, height)));
        if (TitleHeight > 0)
        {
            for (int i = 0; i < Math.Clamp(_laneCount, 1, MaxTitleLanes); i++) Lane(RulerHeight + i * TitleLane + 1.5, TitleLane - 3);
            double pictures = RulerHeight + Math.Max(0, _textLanes - _laneScroll) * TitleLane;
            if (_textLanes > _laneScroll) Name(_project!.Effects.Count == 0 ? L.T("Text") : _project.Titles.Count == 0 ? L.T("Effekte") : L.T("Text, Effekte"), RulerHeight, TitleLane, 100);
            if (_laneCount > _textLanes && pictures < VideoTop - 1) Name(L.T("Bild 2"), pictures, TitleLane, 100);
            if (_laneCount > MaxTitleLanes)
            {
                var more = Text(L.F("{0} Zeilen", _laneCount), 12, Res("MutedBrush"));
                dc.DrawText(more, new Point(HeadLeft, RulerHeight + (Math.Abs(pictures - RulerHeight - TitleLane) < 1 ? 2 : 1) * TitleLane + 4));
            }
        }
        Lane(VideoTop + 2, VideoHeight - 4);
        Name("Video", VideoTop, VideoHeight, 100);
        for (int i = 0; i < Rows; i++)
        {
            double rowHeight = RowHeight(i);
            Lane(AudioTop(i) + 1.5, rowHeight - 3);
            Name(i < Waves.Count ? Waves[i].Name : L.T("Musik"), AudioTop(i), rowHeight, LabelWidth - HeadLeft - (Folded(i) ? 26 : 86));
            if (TrackAt(i) is not { } track) continue;
            for (int kind = 0; kind < 4; kind++)
            {
                var box = TrackButton(i, kind);
                if (box.IsEmpty) continue;
                bool on = kind switch { 0 => track.Mute, 1 => track.Solo, 2 => track.Locked, _ => track.Hidden };
                // off: only the glyph; on: filled surface
                if (on) dc.DrawRoundedRectangle(Res(kind switch { 0 => "DangerBrush", 2 => "TextBrush", _ => "AccentBrush" }), null, box, 5, 5);
                var ink = on ? Res("OnAccentBrush") : Res("MutedBrush");
                var pen = new Pen(ink, 1.9) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
                if (kind < 2)
                {
                    var letter = Text(kind == 0 ? "M" : "S", 12, ink, bold: true);
                    dc.DrawText(letter, new Point(box.X + (box.Width - letter.Width) / 2, box.Y + (box.Height - letter.Height) / 2));
                }
                else if (kind == 2)  // lock
                {
                    dc.DrawRoundedRectangle(ink, null, new Rect(box.X + 4.8, box.Y + 8.8, 10.4, 7.8), 1.8, 1.8);
                    dc.DrawGeometry(null, pen, Geometry.Parse(Inv($"M{box.X + 7.5},{box.Y + 9.5} V{box.Y + 7} A2.5,2.5 0 0 1 {box.X + 12.5},{box.Y + 7} V{box.Y + 9.5}")));
                }
                else  // arrow: collapse or expand
                    dc.DrawGeometry(null, pen, Geometry.Parse(track.Hidden ? Inv($"M{box.X + 6},{box.Y + 8} L{box.X + 10},{box.Y + 12} L{box.X + 14},{box.Y + 8}") : Inv($"M{box.X + 6},{box.Y + 12} L{box.X + 10},{box.Y + 8} L{box.X + 14},{box.Y + 12}")));
            }
        }
    }

    private void DrawRuler(DrawingContext dc)
    {
        var p = _project!;
        if (p.HasRange)
        {
            double from = X(p.InPoint ?? 0), to = X(p.OutPoint ?? p.OutputLength);
            if (to > from) dc.DrawRectangle(Res("AccentSelectedBrush"), null, new Rect(from, 0, to - from, RulerHeight - 1));
            if (p.InPoint != null) dc.DrawRectangle(Res("AccentBrush"), null, new Rect(from, 0, 2, RulerHeight - 1));
            if (p.OutPoint != null) dc.DrawRectangle(Res("AccentBrush"), null, new Rect(to - 2, 0, 2, RulerHeight - 1));
        }
        double[] steps = [0.1, 0.5, 1, 2, 5, 10, 30, 60, 120, 300, 600, 1800];
        double step = steps.FirstOrDefault(s => s * Scale >= 70, 3600);
        for (int i = (int)(_offset / step * 5); i * step / 5 <= _offset + VisibleSeconds + 0.001; i++)
        {
            double time = i * step / 5, x = X(time);
            bool major = i % 5 == 0;
            dc.DrawRectangle(TickBrush, null, new Rect(x, major ? 16 : 22, 1, RulerHeight - (major ? 17 : 23)));
            if (!major) continue;
            var span = TimeSpan.FromSeconds(time);
            string text = $"{(int)span.TotalMinutes}:{span.Seconds:00}" + (step < 1 ? $"{Lang.Culture.NumberFormat.NumberDecimalSeparator}{span.Milliseconds / 100}" : "");
            var label = Text(text, 12, Res("MutedBrush"));
            if (x + 4 + label.Width <= ActualWidth) dc.DrawText(label, new Point(x + 4, 2));
        }
        foreach (var mark in p.Marks)
        {
            double x = X(mark.Time);
            var flag = new StreamGeometry();
            using (var g = flag.Open())
            {
                g.BeginFigure(new Point(x - 5, 14), true, true);
                g.PolyLineTo([new Point(x + 5, 14), new Point(x + 5, 21), new Point(x, 27), new Point(x - 5, 21)], false, false);
            }
            bool selected = mark == SelectedMark;
            var colour = (Brush)new BrushConverter().ConvertFromString(EditMark.Colors[Math.Clamp(mark.Color, 0, EditMark.Colors.Length - 1)])!;
            dc.DrawGeometry(selected ? Res("TextBrush") : colour, selected ? new Pen(colour, 1.5) : null, flag);
            if (!selected) continue;
            var label = Text(mark.Name, 12, Res("TextBrush"), bold: true);
            dc.DrawRoundedRectangle(PlateBrush, null, new Rect(x + 8, 12, label.Width + 10, 17), 4, 4);
            dc.DrawText(label, new Point(x + 13, 12.5));
        }
    }

    private void DrawGap(DrawingContext dc, EditSegment s, double left, double right)
    {
        var box = new Rect(left, VideoTop + 5, Math.Max(2, right - left - 1), VideoHeight - 10 + AudioTotal());
        dc.DrawRectangle(GapBrush, IsFramed(s) ? new Pen(Res("AccentBrush"), 1.5) { DashStyle = DashStyles.Dash } : null, box);
        var label = Text(L.T("Lücke"), 12, Res("MutedBrush"));
        if (label.Width + 12 < box.Width) dc.DrawText(label, new Point(Math.Max(left, LabelWidth) + 8, VideoTop + 10));
    }

    private void DrawSegment(DrawingContext dc, EditSegment s, int number, double start, double left, double right)
    {
        double top = VideoTop + 2, height = VideoHeight - 4, pictures = top + ClipHead;
        bool selected = IsFramed(s);
        var box = new Rect(left, top, Math.Max(2, right - left - 1), height);
        dc.PushClip(new RectangleGeometry(box, 3, 3));
        dc.DrawRectangle(ClipBrush, null, box);
        double pictureHeight = height - ClipHead, frameWidth = FrameAt(s.Start) is { } sample ? pictureHeight * sample.Width / sample.Height : 0;
        if (frameWidth > 4)
        {
            for (double x = left + Math.Max(0, Math.Floor((LabelWidth - left) / frameWidth)) * frameWidth; x < Math.Min(right, ActualWidth); x += frameWidth)
            {
                double time = s.ToSource(SequenceAt(x + frameWidth / 2) - start);
                if (FrameAt(time) is { } frame) dc.DrawImage(frame, new Rect(x, pictures, frameWidth, pictureHeight));
            }
        }
        // name bar: number, length, speed and "fx" if effects are set
        string name = (_project!.Sources.Count > 0 && NameOf(s) is { Length: > 0 } clip ? clip : $"{number}") + ", " + Short(s.OutputLength) + (s.HasCurve ? ", " + L.T("Kurve") : Math.Abs(s.Speed - 1) > 0.001 ? ", " + L.F("{0:0} %", s.Speed * 100) : "") + (s.HasEffects || s.HasFx ? ", fx" : "");
        var label = Text(name, 11.5, BarTextBrush);
        double grip = selected && right - left > 90 ? 26 : 0;  // and beside the handles of the fades
        double free = right - Math.Max(s.Under * Scale, grip);  // the name stands beside the overlaps, they have their own
        double textLeft = Math.Max(left + Math.Max((_project.Previous(s)?.Under ?? 0) * Scale, grip), LabelWidth) + (grip > 0 ? 2 : 7);
        if ((_project.Sources.Count > 0 || s.Under > 0) && free - textLeft > 46)
        {
            (label.MaxTextWidth, label.MaxLineCount, label.Trimming) = (free - textLeft - 6, 1, TextTrimming.CharacterEllipsis);
            dc.DrawText(label, new Point(textLeft, top + (ClipHead - label.Height) / 2));
        }
        else if (textLeft + label.Width + 4 < free) dc.DrawText(label, new Point(textLeft, top + (ClipHead - label.Height) / 2));
        dc.Pop();
        DrawFades(dc, s, left, right, top, top + height);
        if (selected) Outline(dc, box);
        if (s.HasTransition && _project.Previous(s) is not { Under: > 0 }) DrawCut(dc, left, pictures + pictureHeight / 2);
        if (ShowsHandles(s, left, right)) _handles.Add((s, left, right));

        for (int t = 0; t < Waves.Count; t++)
        {
            if (Folded(t))
            {
                dc.DrawRoundedRectangle(ToneBrush, null, new Rect(left, AudioTop(t) + 5, box.Width, FoldedHeight - 10), 3, 3);
                continue;
            }
            var row = new Rect(left, AudioTop(t) + 1.5, box.Width, AudioHeight - 3);
            bool silent = t < _project!.Tracks.Count && _project.IsSilent(_project.Tracks[t]);
            dc.DrawRoundedRectangle(ToneBrush, null, row, 3, 3);
            Brush wave = silent ? DimWave : ToneWave;
            double middle = row.Y + row.Height / 2, gain = Math.Pow(10, s.Volume / 20);
            for (double x = Math.Max(left + 1, LabelWidth); x < Math.Min(ActualWidth, right - 2); x += 3)
            {
                double from = s.ToSource(SequenceAt(x) - start), to = s.ToSource(SequenceAt(x + 3) - start);
                int peak = LevelAt(t, from, to);
                double bar = Math.Clamp(peak / 100.0 * gain * s.FadeAt(from), 0, 1) * (row.Height - 6);
                dc.DrawRectangle(wave, null, new Rect(x, middle - Math.Max(1, bar) / 2, 2, Math.Max(1, bar)));
            }
            double y = VolumeY(t, s.Volume);
            dc.DrawRectangle(VolumeBrush, null, new Rect(left + 2, y - 0.5, Math.Max(0, box.Width - 4), 1));
            DrawFades(dc, s, left, right, row.Top, row.Bottom);
            if (selected) Outline(dc, row);
            if (Locked(t)) dc.DrawRoundedRectangle(LockedBrush, null, row, 3, 3);
        }
    }

    private void OutlineAll(DrawingContext dc, double left, double right)
    {
        double width = Math.Max(1, right - left - 1);
        Outline(dc, new Rect(left, VideoTop + 2, width, VideoHeight - 4));
        for (int t = 0; t < Waves.Count; t++)
            if (!Folded(t)) Outline(dc, new Rect(left, AudioTop(t) + 1.5, width, AudioHeight - 3));
    }

    private void Outline(DrawingContext dc, Rect box)
    {
        var pen = new Pen(Res("AccentBrush"), 1.5);
        box.Inflate(-0.75, -0.75);
        if (box is { Width: > 2, Height: > 2 }) dc.DrawRoundedRectangle(null, pen, box, 3, 3);
    }

    /// <summary>Two clips lie over each other: one curve goes down, the other up, in the picture and in every track.</summary>
    private void DrawOverlap(DrawingContext dc, double left, double right, double seconds)
    {
        double top = VideoTop + 2, height = VideoHeight - 4;
        Cross(top + ClipHead, top + height);
        for (int t = 0; t < Waves.Count; t++)
            if (!Folded(t)) Cross(AudioTop(t) + 1.5, AudioTop(t) + AudioHeight - 1.5);
        dc.DrawRectangle(ClipBrush, null, new Rect(left, top, Math.Max(1, right - left - 1), ClipHead));
        foreach (string text in new[] { L.F("Überblenden {0:0.0} s", seconds), Short(seconds) })
        {
            var label = Text(text, 11.5, BarTextBrush);
            if (label.Width + 6 > right - left) continue;
            dc.DrawText(label, new Point((left + right - label.Width) / 2, top + (ClipHead - label.Height) / 2));
            break;
        }

        void Cross(double from, double to)
        {
            dc.DrawRectangle(CrossShade, null, new Rect(left, from, Math.Max(1, right - left - 1), to - from));
            double middle = (left + right) / 2;
            foreach (var (a, b) in new[] { (from + 1, to - 1), (to - 1, from + 1) })
            {
                var line = new StreamGeometry();
                using (var g = line.Open())
                {
                    g.BeginFigure(new Point(left, a), false, false);
                    g.BezierTo(new Point(middle, a), new Point(middle, b), new Point(right - 1, b), true, true);
                }
                line.Freeze();
                dc.DrawGeometry(null, FadePen, line);
            }
        }
    }

    private static readonly Brush CrossShade = Solid(95, 0, 0, 0);

    /// <summary>Sign on the cut point: there is a transition here.</summary>
    private void DrawCut(DrawingContext dc, double x, double y)
    {
        dc.DrawRoundedRectangle(Res("BgBrush"), BadgePen, new Rect(x - 10, y - 10, 20, 20), 4, 4);
        dc.PushTransform(new TranslateTransform(x - 6, y - 6));
        dc.DrawGeometry(null, BarPen, CutSign);
        dc.Pop();
    }

    private static readonly Pen BadgePen = Freeze(new Pen(Solid(90, 255, 255, 255), 1));

    private void DrawFades(DrawingContext dc, EditSegment s, double left, double right, double top, double bottom)
    {
        DrawFades(dc, s.Fitting(s.FadeIn) * Scale, s.Fitting(s.FadeOut) * Scale, left, right, top, bottom);
    }

    private void DrawFades(DrawingContext dc, double inWidth, double outWidth, double left, double right, double top, double bottom)
    {
        if (inWidth > 2) Curve(left, left + inWidth);
        if (outWidth > 2) Curve(right - 1, right - 1 - outWidth);

        // dark above the curve: what is missing of picture and sound
        void Curve(double dark, double bright)
        {
            double middle = (dark + bright) / 2;
            var start = new Point(dark, bottom);
            Point a = new(middle, bottom), b = new(middle, top), end = new(bright, top);
            StreamGeometry area = new(), line = new();
            using (var g = area.Open())
            {
                g.BeginFigure(new Point(dark, top), true, true);
                g.LineTo(start, false, false);
                g.BezierTo(a, b, end, false, false);
            }
            using (var g = line.Open())
            {
                g.BeginFigure(start, false, false);
                g.BezierTo(a, b, end, true, true);
            }
            area.Freeze();
            line.Freeze();
            dc.DrawGeometry(FadeShade, null, area);
            dc.DrawGeometry(null, FadePen, line);
        }
    }

    private static readonly Brush FadeShade = Solid(140, 0, 0, 0);
    private static readonly Pen FadePen = Freeze(new Pen(Solid(230, 255, 255, 255), 1.5));
    private readonly List<(EditSegment Segment, double Left, double Right)> _handles = [];

    /// <summary>Dots in the upper corners: dragging inwards fades in or out. While dragging, the time is next to them.</summary>
    private void DrawFadeHandles(DrawingContext dc, EditSegment s, double left, double right)
    {
        foreach (bool start in new[] { true, false })
        {
            var at = FadeHandle(s, left, right, start);
            dc.DrawEllipse(HandleRim, null, at, 7, 7);
            dc.DrawEllipse(Brushes.White, null, at, 5, 5);
            if (_drag != Drag.Fade || start != _dragStart || !ReferenceEquals(s, _dragSegment)) continue;
            double time = s.Fitting(start ? s.FadeIn : s.FadeOut);
            var label = Text(start ? L.F("Einblenden {0:0.0} s", time) : L.F("Ausblenden {0:0.0} s", time), 12, Brushes.White, bold: true);
            var plate = new Rect(start ? at.X + 9 : at.X - label.Width - 25, VideoTop + 24, label.Width + 16, 22);
            if (plate.Right > ActualWidth - 4) plate.X = ActualWidth - 4 - plate.Width;
            if (plate.X < LabelWidth + 2) plate.X = LabelWidth + 2;
            dc.DrawRoundedRectangle(HandleRim, null, plate, 4, 4);
            dc.DrawText(label, new Point(plate.X + 8, plate.Y + (22 - label.Height) / 2));
        }
    }

    private static readonly Brush HandleRim = Solid(235, 0, 0, 0);

    private static string Short(double seconds) => seconds < 10 ? $"{seconds:0.0} s" : $"{(int)seconds / 60}:{(int)seconds % 60:00}";

    private void DrawHead()
    {
        using var dc = _head.RenderOpen();
        if (_project == null || ViewLength <= 0 || ActualWidth <= LabelWidth) return;
        double x = X(_seq);
        if (x < LabelWidth - 1 || x > ActualWidth) return;
        dc.DrawRectangle(Res("TextBrush"), null, new Rect(x - 0.75, 10, 1.5, Math.Max(0, ActualHeight - 10)));
        var head = new StreamGeometry();
        using (var g = head.Open())
        {
            g.BeginFigure(new Point(x - 7, 0), true, true);
            g.PolyLineTo([new Point(x + 7, 0), new Point(x + 7, 8), new Point(x, 14), new Point(x - 7, 8)], false, false);
        }
        dc.DrawGeometry(Res("TextBrush"), null, head);
    }

    // ------------------------------------------------------------------ Mouse

    private EditSegment? SegmentAt(double x)
    {
        double at = SequenceAt(x);
        foreach (var (segment, start, end) in Placed())
            if (at >= start && at < end) return segment;
        return null;
    }

    private (EditSegment Segment, bool Start)? EdgeAt(Point p)
    {
        if (_project == null || p.X < LabelWidth - EdgeGrip || p.Y < VideoTop || p.Y >= MusicTop) return null;
        (EditSegment, bool)? best = null;
        double bestDistance = EdgeGrip + 0.1;
        foreach (var (segment, from, to) in Placed())
            foreach (bool start in new[] { true, false })
            {
                if (segment.Deleted) continue;
                // with two adjacent segments the side of the mouse decides
                double inside = start ? p.X - X(from) : X(to) - p.X;
                double distance = inside >= 0 ? inside : -inside + 3;
                if (distance >= bestDistance || inside > (X(to) - X(from)) / 3) continue;
                best = (segment, start);
                bestDistance = distance;
            }
        return best;
    }

    /// <summary>Handle of a fade: in the upper corner of the clip, or where the fade ends.</summary>
    private Point FadeHandle(EditSegment s, double left, double right, bool start)
    {
        double fade = s.Fitting(start ? s.FadeIn : s.FadeOut) * Scale;
        return new(start ? left + Math.Max(fade, 11) : right - 1 - Math.Max(fade, 11), VideoTop + 5);
    }

    private bool ShowsHandles(EditSegment s, double left, double right) =>
        _tool == EditTool.Select && right - left > 44 && (IsFramed(s) || ReferenceEquals(s, _overSegment) || _drag == Drag.Fade && ReferenceEquals(s, _dragSegment));

    private (EditSegment Segment, bool Start)? FadeHandleAt(Point p)
    {
        if (_project == null || _tool != EditTool.Select || p.X < LabelWidth || p.Y < VideoTop - 2 || p.Y > VideoTop + 14) return null;
        foreach (var (segment, from, to) in Placed())
        {
            double left = X(from), right = X(to);
            if (segment.Deleted || p.X < left || p.X > right || right - left <= 44) continue;
            foreach (bool start in new[] { true, false })
                if (Math.Abs(FadeHandle(segment, left, right, start).X - p.X) <= 7) return (segment, start);
        }
        return null;
    }

    /// <summary>Audio track whose volume line is under the mouse; -1 = none.</summary>
    private int VolumeLineAt(Point p)
    {
        if (p.X < LabelWidth || SegmentAt(p.X) is not { Deleted: false } segment) return -1;
        for (int t = 0; t < Waves.Count; t++)
            if (!Folded(t) && !Locked(t) && p.Y >= AudioTop(t) && p.Y < AudioTop(t) + AudioHeight && Math.Abs(p.Y - VolumeY(t, segment.Volume)) <= 4) return t;
        return -1;
    }

    private double Snapped(double sequence)
    {
        if (_project is not { Snap: true } || _snapPoints.Length == 0) return sequence;
        double nearest = _snapPoints.MinBy(t => Math.Abs(t - sequence));
        return Math.Abs(nearest - sequence) * Scale <= 8 ? nearest : sequence;
    }

    private void CollectSnapPoints(bool withHead, double? except = null)
    {
        var points = Placed().SelectMany(s => new[] { s.Start, s.End }).Concat(_project!.Marks.Select(m => m.Time));
        if (withHead) points = points.Append(_seq);
        _snapPoints = points.Where(t => except is not { } e || Math.Abs(t - e) > 0.001).ToArray();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Point p = Pointer(e);
        if (_project == null || ViewLength <= 0) return;
        e.Handled = true;
        _grabbed = p;
        _changed = false;
        if (p.X < LabelWidth - EdgeGrip)
        {
            for (int t = 0; t < Rows; t++)
                for (int kind = 0; kind < 4; kind++)
                    if (TrackButton(t, kind).Contains(p)) TrackToggled?.Invoke(t, kind);
            return;
        }
        if (_tool == EditTool.Zoom)
        {
            ZoomAround(SequenceAt(p.X), _zoom * (Keyboard.Modifiers == ModifierKeys.Alt ? 0.6 : 1.6));
            return;
        }
        if (_tool == EditTool.Hand)
        {
            _offsetBefore = _offset;
            Begin(Drag.Hand);
            return;
        }
        if (p.Y < RulerHeight)
        {
            var mark = _project.Marks.LastOrDefault(m => Math.Abs(X(m.Time) - p.X) <= 6 && p.Y >= 12);
            SelectedMark = mark;
            if (mark != null) SelectedBar = null;
            Redraw();
            SelectionChanged?.Invoke();
            CollectSnapPoints(withHead: false);
            Begin(Drag.Scrub);
            Seek?.Invoke(mark?.Time ?? Snapped(Math.Max(0, SequenceAt(p.X))));
            return;
        }
        if (p.Y < VideoTop || HasMusic && p.Y >= MusicTop)  // text row or music track
        {
            var (title, mode) = p.Y < VideoTop ? TitleHitAt(p) : SoundHitAt(p);
            if (title == null)
            {
                if (SelectedBar != null) SelectBar(null);
                return;
            }
            SelectedBar = title;
            SelectedMark = null;
            Redraw();
            BarClicked?.Invoke(title);
            if (title is EditSound ? _project.MusicTrack.Locked : AnyLocked)
            {
                Notice?.Invoke(L.T("Die Spur ist gesperrt."));
                return;
            }
            CollectSnapPoints(withHead: true);
            if (title is EditSound sound && _tool == EditTool.Razor)
            {
                SoundCut?.Invoke(sound, Snapped(SequenceAt(p.X)));
                return;
            }
            _snapPoints = _snapPoints.Concat(_project.Bars.Where(t => t != title).SelectMany(t => new[] { t.Start, t.End })).ToArray();
            (_dragTitle, _titleMode, _titleStart0, _titleEnd0, _soundFrom0) = (title, mode, title.Start, title.End, (title as EditSound)?.From ?? 0);
            _grabbedSequence = SequenceAt(p.X);
            Begin(Drag.Title);
            return;
        }
        // locked track: no editing tool may change anything
        if (AnyLocked && (_tool is EditTool.Razor or EditTool.Slip or EditTool.Slide or EditTool.Roll or EditTool.Ripple or EditTool.Rate || EdgeAt(p) != null || FadeHandleAt(p) != null))
        {
            Notice?.Invoke(L.T("Die Spur ist gesperrt."));
            if (SegmentAt(p.X) is { } lockedSegment) Select(lockedSegment);
            return;
        }
        if (_tool == EditTool.Razor)
        {
            CollectSnapPoints(withHead: true);
            if (SegmentAt(p.X) is { Deleted: false }) Cut?.Invoke(Snapped(SequenceAt(p.X)));
            return;
        }
        if (FadeHandleAt(p) is { } fade)
        {
            (_dragSegment, _dragStart) = fade;
            if (!IsSelected(_dragSegment)) Select(_dragSegment);
            _fadeBefore = _dragSegment.Fitting(_dragStart ? _dragSegment.FadeIn : _dragSegment.FadeOut);
            _grabbedSequence = SequenceAt(p.X);
            CollectSnapPoints(withHead: true);
            Begin(Drag.Fade);
            Redraw();  // the time appears at the handle
            return;
        }
        if (_tool == EditTool.Slide && EdgeAt(p) == null && SegmentAt(p.X) is { Deleted: false } sliding && p.Y >= VideoTop)
        {
            if (!_project.SlideRange(sliding, out _, out _))
            {
                Select(sliding);
                Notice?.Invoke(L.T("Slide braucht rechts und links ein Nachbarsegment oder eine Lücke."));
                return;
            }
            _dragSegment = sliding;
            _viewBefore = ViewLength;
            _grabbedSequence = SequenceAt(p.X);
            _edgeSequence = _project.StartOf(sliding);
            _speedBefore = sliding.Speed;
            _restore = _project.Snapshot();
            CollectSnapPoints(withHead: true, except: _edgeSequence);
            Select(sliding);
            Begin(Drag.Slide);
            return;
        }
        if (_tool == EditTool.Slip && EdgeAt(p) == null && SegmentAt(p.X) is { Deleted: false } slipping && p.Y >= VideoTop)
        {
            if (!_project.SlipRange(slipping, out _, out _))
            {
                Select(slipping);
                Notice?.Invoke(L.T("Slip braucht Spielraum: Neben dem Ausschnitt muss entferntes Material liegen."));
                return;
            }
            _dragSegment = slipping;
            _viewBefore = ViewLength;
            _grabbedSequence = SequenceAt(p.X);
            _edgeSequence = 0;
            _speedBefore = slipping.Speed;
            _restore = _project.Snapshot();
            _snapPoints = [];
            Select(slipping);
            Begin(Drag.Slip);
            return;
        }
        if (EdgeAt(p) is { } edge)
        {
            (_dragSegment, _dragStart) = edge;
            _edgeSource = _dragStart != _dragSegment.Backwards ? _dragSegment.Start : _dragSegment.End;  // backwards: the left edge is the end in the original
            _lengthBefore = _dragSegment.OutputLength;
            _speedBefore = _dragSegment.Speed;
            _viewBefore = ViewLength;
            _grabbedSequence = SequenceAt(p.X);
            _edgeSequence = _project.StartOf(_dragSegment) + (_dragStart ? 0 : _dragSegment.SeqLength);
            _restore = _project.Snapshot();
            CollectSnapPoints(withHead: true, except: _edgeSequence);
            Select(_dragSegment);
            // rolling edit: if there is another segment at the edge (not a gap), the shared cut point moves
            int index = _project.Segments.IndexOf(_dragSegment), other = _dragStart ? index - 1 : index + 1;
            bool rolling = _tool == EditTool.Roll && other >= 0 && other < _project.Segments.Count && !_project.Segments[other].Deleted;
            if (rolling && !_project.RollRange(_dragStart ? _project.Segments[other] : _dragSegment, out _, out _))
            {
                Notice?.Invoke(L.T("Hier ist kein Spielraum: Die Nachbarn sind zu kurz oder reichen bis an das Ende der Quelle."));
                return;
            }
            Begin(_tool == EditTool.Rate ? Drag.Rate : rolling ? Drag.Roll : Drag.Edge);
            return;
        }
        bool volume = _tool == EditTool.Select && VolumeLineAt(p) >= 0;
        var clicked = SegmentAt(p.X);
        var keys = Mods;
        _marqueeBase = [];
        bool locked = AnyLocked;  // on a locked track there is no box or multi-selection
        if (_tool == EditTool.Select && !volume && !locked && clicked != null && (keys.HasFlag(ModifierKeys.Control) || keys.HasFlag(ModifierKeys.Shift)))
        {
            // Ctrl/Shift: extend the selection or deselect single ones; dragging draws a selection box
            var set = SelectedAll.ToList();
            _marqueeBase = [.. set];
            _marqueeToggle = !set.Remove(clicked);
            if (_marqueeToggle) set.Add(clicked);
            SetMulti(set);
            _grabbedSequence = SequenceAt(p.X);
            Begin(Drag.Marquee);
            return;
        }
        if (_tool == EditTool.Select && !volume && !locked && clicked is { Deleted: false })
        {
            // Dragging moves the selection (insert; Ctrl on release = overwrite, Alt = duplicate). Without dragging the click applies to the selection.
            bool inside = IsSelected(clicked) && SelectedAll.Count > 1;
            if (!inside) Select(clicked);
            _moveItems = SelectedAll.Where(x => !x.Deleted).ToList();
            _moveCollapse = inside ? clicked : null;
            _moveActive = false;
            _grabbedSequence = _moveSeq = SequenceAt(p.X);
            double before = 0;
            foreach (var x in _moveItems)
            {
                if (ReferenceEquals(x, clicked)) break;
                before += x.SeqLength;
            }
            _moveGrab = before + (_grabbedSequence - _project.StartOf(clicked));
            CollectSnapPoints(withHead: true);
            Begin(Drag.Move);
            return;
        }
        if (volume && clicked != null && IsSelected(clicked) && SelectedAll.Count > 1)  // the line applies to the whole selection
        {
            _dragSegment = clicked;
            _volumeBefore = clicked.Volume;
            Begin(Drag.Volume);
            return;
        }
        Select(clicked);  // as in Premiere: selects without moving the playback position
        if (_tool == EditTool.Select && !volume && !locked && clicked != null)
        {
            _grabbedSequence = SequenceAt(p.X);
            Begin(Drag.Marquee);  // dragging on a gap draws a selection box (Ctrl/Shift before: extends)
            _marqueeToggle = true;
            return;
        }
        if (!volume) return;
        _dragSegment = Selected;
        _volumeBefore = _dragSegment?.Volume ?? 0;
        Begin(Drag.Volume);
    }

    /// <summary>Mouse position; tests can supply it, because an invisible window has no real mouse.</summary>
    internal Point? PointerOverride { get; set; }
    internal ModifierKeys? ModifierOverride { get; set; }
    private ModifierKeys Mods => ModifierOverride ?? Keyboard.Modifiers;
    private Point Pointer(MouseEventArgs e) => PointerOverride ?? e.GetPosition(this);

    private void SeekEdge(EditSegment s, bool start)
    {
        if (_project == null) return;
        double at = _project.StartOf(s);
        Seek?.Invoke(start ? at : Math.Max(at, at + s.SeqLength - 0.02));
    }

    private void Begin(Drag drag)
    {
        _drag = drag;
        _pointer = _grabbed;
        _pointerOffset = _offset;
        _pointerMods = Mods;
        CaptureMouse();
        if (_drag != Drag.None && EdgeScrolls) _edgeTimer.Start();
    }

    // ------------------------------------------------------------------ Auto-scroll at the edge

    private const double EdgeZone = 24;
    private readonly DispatcherTimer _edgeTimer = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(16) };
    private Point _pointer;               // last mouse position while dragging
    private double _pointerOffset;        // visible range it was evaluated for
    private ModifierKeys _pointerMods;

    /// <summary>Slip moves the content, hand the visible range itself, volume goes vertically: nothing auto-scrolls there.</summary>
    private bool EdgeScrolls => _drag is Drag.Scrub or Drag.Edge or Drag.Roll or Drag.Slide or Drag.Rate or Drag.Marquee or Drag.Title or Drag.Move;

    /// <summary>
    /// While dragging, the mouse only counts within the tracks: what is being dragged stops at the edge, and the view scrolls along.
    /// </summary>
    private Point Held(Point p) => EdgeScrolls
        ? new(Math.Clamp(p.X, Math.Min(LabelWidth, _grabbed.X), Math.Max(LabelWidth + TrackWidth, _grabbed.X)), p.Y)
        : p;

    /// <summary>Scrolls the view while the mouse is at or beyond the edge during a drag; the further out, the faster.</summary>
    internal void EdgeTick(double seconds)
    {
        if (_drag == Drag.None || !EdgeScrolls || _project == null)
        {
            _edgeTimer.Stop();
            return;
        }
        double left = LabelWidth + EdgeZone - _pointer.X, right = _pointer.X - (LabelWidth + TrackWidth - EdgeZone);
        // only in the direction dragged: whoever grabs at the edge and drags inward does not want to scroll
        double depth = left > 0 && _pointer.X < _grabbed.X - 3 ? -left : right > 0 && _pointer.X > _grabbed.X + 3 ? right : 0;
        if (depth != 0) Offset = _offset + Math.Sign(depth) * Math.Min(1800, 120 + Math.Abs(depth) * 12) * seconds / Scale;
        // Even if only scrolled (mouse wheel) or Ctrl/Alt pressed, the display must match the mouse
        if (Math.Abs(_offset - _pointerOffset) > 1e-9 || Mods != _pointerMods) DragTo(_pointer);
    }

    /// <summary>Esc while dragging: nothing is applied.</summary>
    public void CancelDrag()
    {
        if (_drag == Drag.None) return;
        bool edited = _changed;
        _changed = false;
        _jsonBefore = null;
        EndDrag();
        Redraw();
        if (edited) EditCancelled?.Invoke();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        Point p = Pointer(e);
        if (_project == null) return;
        if (_drag == Drag.None)
        {
            Cursor = CursorAt(p);
            var over = p.Y >= VideoTop && p.Y < MusicTop && p.X >= LabelWidth - EdgeGrip && SegmentAt(p.X) is { Deleted: false } hit ? hit : null;
            if (!ReferenceEquals(over, _overSegment))
            {
                _overSegment = over;
                Redraw();
            }
            return;
        }
        DragTo(p);
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (_overSegment == null || _drag != Drag.None) return;
        _overSegment = null;
        Redraw();
    }

    private void DragTo(Point p)
    {
        if (_project == null) return;
        _pointer = p;
        _pointerOffset = _offset;
        _pointerMods = Mods;
        p = Held(p);
        if (_drag == Drag.Scrub)
        {
            Seek?.Invoke(Snapped(Math.Max(0, SequenceAt(p.X))));
            return;
        }
        if (_drag == Drag.Hand)
        {
            Offset = _offsetBefore - (p.X - _grabbed.X) / Scale;
            return;
        }
        if (_drag == Drag.Marquee)
        {
            if ((p - _grabbed).Length < 4 && _marqueeFrom == _marqueeTo) return;
            (_marqueeFrom, _marqueeTo) = (Math.Min(_grabbedSequence, SequenceAt(p.X)), Math.Max(_grabbedSequence, SequenceAt(p.X)));
            var inside = Placed().Where(x => !x.Segment.Deleted && x.End > _marqueeFrom && x.Start < _marqueeTo).Select(x => x.Segment);
            SetMulti(_marqueeBase.Concat(inside).Distinct());
            return;
        }
        if (_drag == Drag.Move)
        {
            if (!_moveActive && (p - _grabbed).Length < 5) return;
            _moveActive = true;
            _moveSeq = SequenceAt(p.X);
            Redraw();
            return;
        }
        if (_drag == Drag.Title && _dragTitle is { } title)
        {
            if (!_changed)
            {
                if ((p - _grabbed).Length < 3) return;
                _jsonBefore = _project.ToJson();
                EditStarting?.Invoke();
                _changed = true;
            }
            double moved = SequenceAt(p.X) - _grabbedSequence, total = _project.OutputLength, length = _titleEnd0 - _titleStart0;
            if (_titleMode == 0)
            {
                double raw = _titleStart0 + moved, byStart = Snapped(raw), byEnd = Snapped(raw + length) - length;
                double jumpStart = Math.Abs(byStart - raw), jumpEnd = Math.Abs(byEnd - raw);  // only an actual snap counts
                double start = jumpStart < 1e-9 ? (jumpEnd < 1e-9 ? raw : byEnd) : jumpEnd < 1e-9 ? byStart : jumpStart <= jumpEnd ? byStart : byEnd;
                title.Start = Math.Clamp(start, 0, Math.Max(0, total - length));
                title.End = title.Start + length;
            }
            else if (_titleMode == 1)
            {
                title.Start = _titleStart0;  // always from the state at the beginning, otherwise the way of the mouse counts
                if (title is EditSound sound) sound.From = _soundFrom0;
                title.TrimStart(Math.Clamp(Snapped(_titleStart0 + moved), 0, Math.Max(0, _titleEnd0 - 0.1)));
            }
            else title.End = Math.Clamp(Snapped(_titleEnd0 + moved), _titleStart0 + 0.1, Math.Max(Math.Min(total, _titleStart0 + title.MaxLength), _titleStart0 + 0.1));
            Redraw();
            BarsChanging?.Invoke();
            return;
        }
        if (_dragSegment is not { } s) return;
        if (!_changed)
        {
            if ((p - _grabbed).Length < 3) return;
            _jsonBefore = _project.ToJson();
            EditStarting?.Invoke();
            _changed = true;
        }
        if (_drag == Drag.Fade)
        {
            double at = _project.StartOf(s), length = s.OutputLength, moved = SequenceAt(p.X) - _grabbedSequence;
            double corner = Snapped(_dragStart ? at + _fadeBefore + moved : at + length - _fadeBefore + moved);
            double time = Math.Round(Math.Clamp(_dragStart ? corner - at : at + length - corner, 0, length / 2), 2);
            if (time < 0.04) time = 0;  // back in the corner: no fade
            foreach (var other in SelectedAll.Where(x => !x.Deleted).Append(s).Distinct())
                if (_dragStart) other.FadeIn = time; else other.FadeOut = time;
            Redraw();
            SelectionChanged?.Invoke();
            return;
        }
        double delta = (_drag == Drag.Slip ? _edgeSequence + SequenceAt(p.X) - _grabbedSequence : Snapped(_edgeSequence + SequenceAt(p.X) - _grabbedSequence)) - _edgeSequence;
        switch (_drag)
        {
            case Drag.Edge:
                // Always compute from the state at grab time, otherwise the result depends on the path of the mouse
                _restore();
                _project.MoveEdge(s, _dragStart, _edgeSource + (s.Backwards ? -1 : 1) * delta * _speedBefore, _tool == EditTool.Ripple);
                SeekEdge(s, _dragStart);
                break;
            case Drag.Roll:
                _restore();
                {
                    int index = _project.Segments.IndexOf(s);
                    var left = _dragStart ? _project.Segments[index - 1] : s;
                    _project.Roll(left, delta);  // the cut point follows the mouse in the sequence
                }
                SeekEdge(s, _dragStart);
                break;
            case Drag.Slip:
                _restore();
                _project.Slip(s, (s.Backwards ? 1 : -1) * (SequenceAt(p.X) - _grabbedSequence) * _speedBefore);  // dragging right pushes the content right, the range moves toward the start of the original
                Seek?.Invoke(_project.StartOf(s));
                break;
            case Drag.Slide:
                _restore();
                _project.Slide(s, delta);  // the segment moves, the neighbors give way
                Seek?.Invoke(_project.StartOf(s));
                break;
            case Drag.Rate:
                s.Ramp = false;
                s.Curve = [];
                s.Speed = Math.Clamp(s.Length / Math.Max(0.02, _lengthBefore + (_dragStart ? -delta : delta)), EditSegment.MinSpeed, EditSegment.MaxSpeed);
                break;
            case Drag.Volume:
                double level = Math.Round(Math.Clamp(_volumeBefore + _grabbed.Y - p.Y, MinDecibel, MaxDecibel));
                s.Volume = level;
                foreach (var other in SelectedAll.Where(x => !x.Deleted)) other.Volume = level;
                break;
        }
        _project.FitUnder();
        Redraw();
        SelectionChanged?.Invoke();  // the effect settings follow along
    }

    private Cursor? CursorAt(Point p)
    {
        if (p.X < LabelWidth - EdgeGrip)
        {
            string? tip = null;
            for (int t = 0; t < Rows && tip == null; t++)
                for (int kind = 0; kind < 4; kind++)
                    if (TrackButton(t, kind).Contains(p) && TrackAt(t) is { } track)
                    {
                        tip = kind switch { 0 => L.T("Stumm"), 1 => L.T("Solo"), 2 => track.Locked ? L.T("Spur entsperren") : L.T("Spur sperren"), _ => track.Hidden ? L.T("Spur ausklappen") : L.T("Spur einklappen") };
                    }
            if (!Equals(ToolTip, tip)) ToolTip = tip;
            return tip != null ? Cursors.Hand : null;
        }
        if (ToolTip != null) ToolTip = null;
        if (_tool == EditTool.Hand) return Cursors.ScrollAll;
        if (_tool == EditTool.Zoom || (_tool == EditTool.Razor && p.Y >= VideoTop)) return Cursors.Cross;
        if (p.Y < RulerHeight) return Cursors.Hand;
        if (p.Y < VideoTop) return TitleHitAt(p) is { Title: not null } hit ? (hit.Mode == 0 ? Cursors.SizeAll : Cursors.SizeWE) : null;
        if (HasMusic && p.Y >= MusicTop) return SoundHitAt(p) is { Sound: { } } sound ? (_tool == EditTool.Razor ? Cursors.Cross : sound.Mode == 0 ? Cursors.SizeAll : Cursors.SizeWE) : null;
        if (FadeHandleAt(p) is { } handle)
        {
            ToolTip = handle.Start ? L.T("Ziehen: einblenden, Bild und Ton") : L.T("Ziehen: ausblenden, Bild und Ton");
            return Cursors.Hand;
        }
        if (EdgeAt(p) != null) return Cursors.SizeWE;
        if (_tool is EditTool.Slip or EditTool.Slide && SegmentAt(p.X) is { Deleted: false }) return Cursors.ScrollWE;
        if (_tool == EditTool.Select && SegmentAt(p.X) is { Deleted: false } && VolumeLineAt(p) < 0) return Cursors.SizeAll;  // dragging moves the segment
        return _tool == EditTool.Select && VolumeLineAt(p) >= 0 ? Cursors.SizeNS : null;
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        Point p = Pointer(e);
        if (_project == null || p.Y >= RulerHeight || p.Y < 12) return;
        var mark = _project.Marks.LastOrDefault(m => Math.Abs(X(m.Time) - p.X) <= 6);
        if (mark == null) return;
        e.Handled = true;
        SelectedMark = mark;
        Redraw();
        MarkContext?.Invoke(mark);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_drag == Drag.Move) CommitMove();
        EndDrag();
    }

    /// <summary>Drop: insert (default), with Ctrl overwrite, with Alt copies. One drag is one "Undo" step.</summary>
    private void CommitMove()
    {
        if (_project == null) return;
        if (!_moveActive)
        {
            if (_moveCollapse != null) Select(_moveCollapse);  // click without dragging in a multi-selection: only this segment
            return;
        }
        var keys = Mods;
        bool overwrite = keys.HasFlag(ModifierKeys.Control), duplicate = keys.HasFlag(ModifierKeys.Alt);
        double at = overwrite ? Snapped(Math.Max(0, _moveSeq - _moveGrab)) : _moveSeq;
        _jsonBefore = _project.ToJson();
        EditStarting?.Invoke();
        if (Overlapping() is { } blend)
        {
            var moving = _moveItems[0];
            _project.Overlap(moving, blend.Before);
            if (_project.Segments.IndexOf(moving) is var at2 && at2 + 1 < _project.Segments.Count && !_project.Segments[at2 + 1].Deleted) _project.Overlap(_project.Segments[at2 + 1], blend.After);
            _project.KeepInside();
            _changed = true;
            _moveActive = false;
            SetMulti([moving]);
            Seek?.Invoke(blend.Before > 0 ? _project.StartOf(moving) + blend.Before / 2 : blend.After > 0 ? _project.StartOf(moving) + moving.SeqLength + blend.After / 2 : _project.StartOf(moving));
            return;
        }
        var placed = _project.Place(_moveItems, at, overwrite, duplicate);
        _changed = true;  // EndDrag reports the change or takes back the step if nothing is different
        if (placed == null) return;
        _moveActive = false;
        SetMulti(placed);
        Seek?.Invoke(_project.StartOf(placed[0]));
    }

    /// <summary>
    /// Pulled only a little: the clip keeps its place in the order and slides over the end of the one before it, or the next one over its own end.
    /// Returns the new overlaps (before, after); null = it is being moved somewhere else.
    /// </summary>
    private (double Before, double After)? Overlapping()
    {
        if (_project == null || Mods.HasFlag(ModifierKeys.Control) || Mods.HasFlag(ModifierKeys.Alt) || _moveItems is not [{ Deleted: false } s]) return null;
        int i = _project.Segments.IndexOf(s);
        var previous = _project.Previous(s);
        var next = i >= 0 && i + 1 < _project.Segments.Count && _project.Segments[i + 1] is { Deleted: false } n ? n : null;
        double before = previous?.Under ?? 0, after = s.Under, moved = _moveSeq - _grabbedSequence;
        if (Math.Abs(moved) * Scale < 6) return null;
        if (moved < 0)  // first it leaves the next one, then it covers the one before
        {
            double free = Math.Min(after, -moved);
            after -= free;
            if (-moved > free && previous == null) return null;
            before += -moved - free;
        }
        else
        {
            double free = Math.Min(before, moved);
            before -= free;
            if (moved > free && next == null) return null;
            after += moved - free;
        }
        double slack = 8 / Scale;
        if (previous != null && before > EditProject.MostUnder(previous, s) + slack || next != null && after > EditProject.MostUnder(s, next) + slack) return null;
        return (before < 0.1 ? 0 : Math.Min(before, previous == null ? 0 : EditProject.MostUnder(previous, s)), after < 0.1 ? 0 : Math.Min(after, next == null ? 0 : EditProject.MostUnder(s, next)));
    }

    private void DrawMove(DrawingContext dc)
    {
        if (_project == null || !_moveActive) return;
        dc.PushClip(new RectangleGeometry(new Rect(LabelWidth - 1, 0, Math.Max(0, ActualWidth - LabelWidth + 1), ActualHeight)));
        var keys = Mods;
        bool overwrite = keys.HasFlag(ModifierKeys.Control), duplicate = keys.HasFlag(ModifierKeys.Alt);
        double length = _moveItems.Sum(x => x.SeqLength), top = VideoTop + 3, height = VideoHeight - 6 + AudioTotal();
        var accent = Res("AccentBrush");
        if (overwrite)
        {
            double start = Snapped(Math.Max(0, _moveSeq - _moveGrab));
            dc.DrawRectangle(Res("AccentSoftBrush"), new Pen(accent, 1.5) { DashStyle = DashStyles.Dash }, new Rect(X(start), top, Math.Max(2, X(start + length) - X(start)), height));
        }
        else if (Overlapping() is { } blend)
        {
            double from = _project.StartOf(_moveItems[0]) + _moveSeq - _grabbedSequence, to = from + _moveItems[0].OutputLength;
            foreach (var (x, seconds) in new[] { (from, blend.Before), (to - blend.After, blend.After) })
            {
                if (seconds <= 0) continue;
                dc.DrawRectangle(Res("AccentSoftBrush"), new Pen(accent, 1.5), new Rect(X(x), top, Math.Max(2, seconds * Scale), height));
                var label = Text(L.F("Überblenden {0:0.0} s", seconds), 12, Brushes.White, bold: true);
                var plate = new Rect(Math.Clamp(X(x + seconds / 2) - label.Width / 2 - 8, LabelWidth + 2, Math.Max(LabelWidth + 2, ActualWidth - label.Width - 20)), top + VideoHeight + 4, label.Width + 16, 22);
                dc.DrawRoundedRectangle(HandleRim, null, plate, 4, 4);
                dc.DrawText(label, new Point(plate.X + 8, plate.Y + (22 - label.Height) / 2));
            }
        }
        else
        {
            double edge = 0, best = double.MaxValue, at = 0;
            var edges = new List<double> { 0 };
            foreach (var s in _project.Sequence) edges.Add(at += s.SeqLength);
            foreach (double e in edges)
                if (Math.Abs(e - _moveSeq) < best) (best, edge) = (Math.Abs(e - _moveSeq), e);
            double x = X(edge);
            dc.DrawRectangle(accent, null, new Rect(x - 1.5, top - 2, 3, height + 4));
            var arrow = new StreamGeometry();
            using (var g = arrow.Open())
            {
                g.BeginFigure(new Point(x - 6, top - 3), true, true);
                g.PolyLineTo([new Point(x + 6, top - 3), new Point(x, top + 5)], false, false);
            }
            dc.DrawGeometry(accent, null, arrow);
        }
        // ghost image of the moved segments at the mouse
        double left = Math.Max(0, _moveSeq - _moveGrab);  // there is nothing before the start of the sequence
        foreach (var s in _moveItems)
        {
            double w = s.OutputLength * Scale, x = X(left);
            var ghost = new Rect(x, VideoTop + 5, Math.Max(3, w - 1), VideoHeight - 10);
            dc.DrawRoundedRectangle(Res("AccentSelectedBrush"), new Pen(accent, 1), ghost, 4, 4);
            if (duplicate && w > 18)
            {
                var plus = Text("+", 15, Res("TextBrush"), bold: true);
                dc.DrawText(plus, new Point(x + 6, ghost.Y + (ghost.Height - plus.Height) / 2));
            }
            left += s.SeqLength;
        }
        dc.Pop();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e) => EndDrag();

    private void EndDrag()
    {
        _edgeTimer.Stop();
        bool edited = _changed;
        _marqueeFrom = _marqueeTo = 0;
        _moveActive = false;
        _moveCollapse = null;
        _dragTitle = null;
        _drag = Drag.None;
        _dragSegment = null;
        _changed = false;
        if (IsMouseCaptured) ReleaseMouseCapture();
        if (!edited) return;
        _project?.Normalize();
        _project?.KeepInside();
        Redraw();
        if (_project != null && _jsonBefore != null && _project.ToJson() == _jsonBefore)
        {
            EditUndone?.Invoke();  // nothing changed: no "Undo" step
            _jsonBefore = null;
            return;
        }
        _jsonBefore = null;
        Edited?.Invoke();
    }

    /// <summary>Alt or Ctrl + mouse wheel zooms at the mouse position, the wheel alone shifts the visible range.</summary>
    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (ViewLength <= 0) return;
        Point at = Pointer(e);
        // Over the track headers, or when the whole sequence is visible, the mouse wheel scrolls the tracks vertically
        if (Keyboard.Modifiers == ModifierKeys.None && _laneCount <= MaxTitleLanes && (at.X < LabelWidth || _zoom <= 1.001)) return;
        e.Handled = true;
        if (Keyboard.Modifiers == ModifierKeys.None && _laneCount > MaxTitleLanes && at.Y >= RulerHeight && at.Y < VideoTop)
        {
            _laneScroll = Math.Clamp(_laneScroll - Math.Sign(e.Delta), 0, _laneCount - (int)MaxTitleLanes);  // more than four sub-rows: the row scrolls
            Redraw();
            return;
        }
        if (Keyboard.Modifiers is ModifierKeys.Control or ModifierKeys.Alt) ZoomAround(SequenceAt(e.GetPosition(this).X), _zoom * (e.Delta > 0 ? 1.25 : 0.8));
        else SmoothScroll.By(this, -e.Delta / 120.0 * VisibleSeconds * 0.1, () => Offset, v => Offset = v, () => ViewLength - VisibleSeconds, Math.Max(1, ActualWidth - LabelWidth) / VisibleSeconds);
    }
}

/// <summary>Level meter to the right of the timeline, −48 … 0 dB.</summary>
public sealed class AudioMeter : FrameworkElement
{
    private const double Floor = -48;
    private static readonly Brush HighBrush = Frozen(Color.FromRgb(0xF0, 0xA8, 0x1C));
    private static Brush Frozen(Color color) { var brush = new SolidColorBrush(color); brush.Freeze(); return brush; }
    private double _level, _peak;

    /// <summary>Current level, 0 … 1.</summary>
    public double Level
    {
        set
        {
            if (value <= 0 && _level == 0 && _peak == 0) return;
            _level = Math.Max(value, _level * 0.8);  // quickly up, softly down
            _peak = Math.Max(_level, _peak * 0.985);
            if (value <= 0 && _level < 0.004) _level = _peak = 0;
            InvalidateVisual();
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        const double top = 8, scaleWidth = 22;
        double height = ActualHeight - top * 2, width = ActualWidth - scaleWidth - 6;
        if (height < 30 || width < 6) return;
        double Y(double decibel) => top + height * (decibel / Floor);
        double Of(double level) => level <= 0.004 ? Floor : Math.Max(Floor, 20 * Math.Log10(level));
        double y = Y(Of(_level)), bar = (width - 2) / 2, warn = Y(-20), red = Y(-3);
        for (int i = 0; i < 2; i++)
        {
            double x = 4 + i * (bar + 2);
            dc.DrawRoundedRectangle((Brush)FindResource("ControlBrush"), null, new Rect(x, top, bar, height), 2, 2);
            if (y < top + height - 0.5)
            {
                double green = Math.Max(y, warn);
                dc.DrawRoundedRectangle((Brush)FindResource("LevelGoodBrush"), null, new Rect(x, green, bar, top + height - green), 2, 2);
                if (y < warn) dc.DrawRectangle(HighBrush, null, new Rect(x, Math.Max(y, red), bar, warn - Math.Max(y, red)));
                if (y < red) dc.DrawRectangle((Brush)FindResource("DangerBrush"), null, new Rect(x, y, bar, red - y));
            }
            if (_peak > 0.004) dc.DrawRectangle(Brushes.White, null, new Rect(x, Y(Of(_peak)), bar, 1.5));
        }
        for (int decibel = 0; decibel >= Floor; decibel -= 12)
        {
            var text = new FormattedText($"{-decibel}", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface((FontFamily)FindResource("UiFont"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
                12, (Brush)FindResource("MutedBrush"), VisualTreeHelper.GetDpi(this).PixelsPerDip);
            dc.DrawText(text, new Point(width + 8, Y(decibel) - text.Height / 2));
        }
    }
}
