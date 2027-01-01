// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace WrenClip.Settings;

// Effects and transitions while the edit view plays. The shaders sit on wrappers around the video, one per effect; without an effect
// at the playhead the wrappers are empty and cost nothing. A transition also needs the last picture of the previous segment: the core
// renders it a few seconds ahead.
public partial class MainWindow
{
    private readonly PictureFxEffect?[] _liveEffects = new PictureFxEffect?[3];
    private PictureFxEffect? _liveCut;
    private bool _liveRunning;
    private double _liveSequence, _liveRate;
    private TimeSpan _liveSince;
    private readonly System.Diagnostics.Stopwatch _liveClock = System.Diagnostics.Stopwatch.StartNew();
    private (string Key, ImageBrush? Picture) _before;
    private string _beforeWanted = "";

    private Grid[] EffectLayers => [PictureFx1, PictureFx2, PictureFx3];

    /// <summary>Where the picture lies in the video area; next to it are black bars.</summary>
    private Rect PictureRect()
    {
        double aspect = Math.Max(0.01, CropArea.VideoAspect), w = Math.Min(VideoContent.ActualWidth, VideoContent.ActualHeight * aspect), h = w / aspect;
        return new Rect((VideoContent.ActualWidth - w) / 2, (VideoContent.ActualHeight - h) / 2, w, h);
    }

    /// <summary>In the edit view the wrappers of the shaders are exactly as large as the picture.</summary>
    private void FitPicture()
    {
        var (w, h) = Editing && VideoContent.ActualWidth > 1 && VideoContent.ActualHeight > 1 ? (PictureRect().Width, PictureRect().Height) : (double.NaN, double.NaN);
        if (!PictureFx3.Width.Equals(w)) PictureFx3.Width = w;
        if (!PictureFx3.Height.Equals(h)) PictureFx3.Height = h;
    }

    /// <summary>From ApplyLiveFx: the playhead has moved or something has changed.</summary>
    private void ApplyLivePicture()
    {
        FitPicture();
        if (_edit == null || !Editing || _fxPreviewSwitch?.IsChecked != true || !PictureFxEffect.Supported)
        {
            ClearLivePicture();
            return;
        }
        (_liveSequence, _liveSince) = (Timeline.SeqPosition, _liveClock.Elapsed);
        _liveRate = _isPlaying && _edit.Head is { Deleted: false } head ? Front.View.SpeedRatio / Math.Max(0.1, head.SpeedAt(Timeline.Position)) : 1;
        if (_isPlaying) PrepareBefore();
        bool busy = ShowLivePicture(_liveSequence);
        bool run = busy && _isPlaying;
        if (run == _liveRunning) return;
        _liveRunning = run;
        if (run) CompositionTarget.Rendering += OnLiveFrame;
        else CompositionTarget.Rendering -= OnLiveFrame;
    }

    /// <summary>Between two ticks of the player: the movement goes on with every picture of the screen.</summary>
    private void OnLiveFrame(object? sender, EventArgs e)
    {
        if (_edit == null || !_isPlaying || !Editing) ApplyLivePicture();
        else ShowLivePicture(_liveSequence + Math.Min(0.2, (_liveClock.Elapsed - _liveSince).TotalSeconds) * _liveRate);
    }

    /// <summary>True while something is moving at this position.</summary>
    private bool ShowLivePicture(double sequence)
    {
        var crop = new Rect(_edit!.CropX, _edit.CropY, _edit.CropW, _edit.CropH);
        var active = _edit.Effects.Where(e => e.At(sequence)).ToList();
        var layers = EffectLayers;
        for (int i = 0; i < layers.Length; i++)
        {
            if (i >= active.Count)
            {
                if (layers[i].Effect != null) layers[i].Effect = null;
                continue;
            }
            var effect = _liveEffects[i] ??= new PictureFxEffect();
            effect.Frame(crop, CropArea.VideoAspect);
            effect.Set(active[i], sequence - active[i].Start);
            if (!ReferenceEquals(layers[i].Effect, effect)) layers[i].Effect = effect;
        }
        bool texts = ShowTitles(sequence) | ShowPictures(sequence), cut = ShowLiveCut(sequence, crop);
        return texts || cut || active.Count > 0;
    }

    private bool ShowLiveCut(double sequence, Rect crop)
    {
        double level = 0;
        bool white = false, busy = false;
        PictureFxEffect? cut = null;
        EditSegment? previous = null;
        double start = 0;
        foreach (var s in _edit!.Sequence)
        {
            double length = s.OutputLength;
            if (previous is { Under: > 0 } && sequence >= start && sequence < start + previous.Under)
            {
                (cut, level, white) = LiveOverlap(s, previous, sequence - start, crop);
                busy = true;
            }
            else if (s is { HasTransition: true, Deleted: false } && Math.Abs(sequence - start) <= s.TransitionLen)
            {
                double whole = Math.Min(s.TransitionLen, length);
                bool alone = previous is not { Deleted: false }, dip = s.Transition is "dipBlack" or "dipWhite";
                if (alone || dip)  // out of black or white; with a previous segment that one goes there first
                {
                    double half = alone ? Math.Min(whole, length / 2) : Math.Min(whole / 2, Math.Min(length, previous!.OutputLength) / 2), away = sequence - start;
                    if (away >= (alone ? 0 : -half) && away < half && half > 0) (level, white, busy) = (1 - Math.Abs(away) / half, s.Transition == "dipWhite", true);
                }
                else if (sequence >= start && sequence < start + whole && _before.Picture != null && _before.Key == BeforeKey(previous!))
                {
                    cut = _liveCut ??= new PictureFxEffect();
                    cut.Frame(crop, CropArea.VideoAspect);
                    if (!ReferenceEquals(cut.Before, _before.Picture)) cut.Before = _before.Picture;
                    cut.Set(s.Transition, (sequence - start) / whole);
                    busy = true;
                }
            }
            previous = s;
            start += s.SeqLength;
            if (start > sequence + 60) break;
        }
        if (!ReferenceEquals(PictureCut.Effect, cut)) PictureCut.Effect = cut;
        DipShade.Fill = white ? Brushes.White : Brushes.Black;
        DipShade.Opacity = level;
        return busy;
    }

    private void ClearLivePicture()
    {
        if (_liveRunning) CompositionTarget.Rendering -= OnLiveFrame;
        _liveRunning = false;
        foreach (var layer in EffectLayers) if (layer.Effect != null) layer.Effect = null;
        if (PictureCut.Effect != null) PictureCut.Effect = null;
        DipShade.Opacity = 0;
        FitPicture();
    }

    private string BeforeKey(EditSegment previous) => $"{_currentPath}|{JsonSerializer.Serialize(previous)}|{JsonSerializer.Serialize(_edit!.Color)}";

    /// <summary>A transition is coming up: have the last picture of the segment before it rendered, with its color and motion.</summary>
    private async void PrepareBefore()
    {
        double start = 0;
        EditSegment? previous = null, wanted = null;
        foreach (var s in _edit!.Sequence)
        {
            if (start > _liveSequence + 4) break;
            if (s is { HasTransition: true, Deleted: false } && s.Transition is not ("dipBlack" or "dipWhite") && previous is { Deleted: false } && (previous.Under <= 0 || !CanTail(previous)) && start + s.TransitionLen > _liveSequence)
            {
                wanted = previous;
                break;
            }
            previous = s;
            start += s.SeqLength;
        }
        if (wanted == null || _currentRow is not { } row) return;
        string key = BeforeKey(wanted);
        if (key == _before.Key || key == _beforeWanted) return;
        _beforeWanted = key;
        string name = System.IO.Path.Combine(Core.TempDir, $"cut-{Environment.ProcessId}-{Guid.NewGuid():N}");
        ImageBrush? picture = null;
        try
        {
            var spec = _edit.ToSpec();
            spec["crop"] = new JsonArray(0, 0, 1, 1);
            spec["maxHeight"] = 0;
            spec["mode"] = "encode";
            spec.Remove("titles");
            spec.Remove("effects");
            foreach (var s in (JsonArray)spec["segments"]!) s!["transition"] = "";
            Directory.CreateDirectory(Core.TempDir);
            await File.WriteAllTextAsync(name + ".json", spec.ToJsonString());
            double at = Math.Max(0, start - 0.5 / Math.Max(_editFps, 1));
            var result = await RunCoreJsonAsync(["--edit-still", row.FilePath, name + ".bmp", name + ".json", at.ToString("0.####", Inv), "1280"]);
            if (result?["ok"]?.GetValue<bool>() == true && LoadBitmap(name + ".bmp") is { } bitmap) picture = new ImageBrush(bitmap);
            else DebugLog.Write("WARN", "Transition preview: " + (result?["errorLog"]?.GetValue<string>() ?? "no picture"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException or NotSupportedException)
        {
            DebugLog.Write("WARN", "Transition preview: " + DebugLog.Msg(ex));
        }
        finally
        {
            try
            {
                File.Delete(name + ".bmp");
                File.Delete(name + ".json");
            }
            catch (IOException) { }
        }
        if (_beforeWanted != key) return;  // something else is needed by now
        _before = (key, picture);          // without a picture too: otherwise every tick would try again
    }
}
