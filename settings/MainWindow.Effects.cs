// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;

namespace WrenClip.Settings;

// Effects of the edit view: keyframes, the live approximation while playing and the exact still picture on pause.
// The controls are in MainWindow.Inspector.cs, the model in EditEffectsModel.cs.
public partial class MainWindow
{
    private Image? _fxImage;
    private readonly DispatcherTimer _fxTimer = new() { Interval = TimeSpan.FromMilliseconds(320) };
    private int _fxToken;
    private bool _fxBuilt;

    private void BuildEffectsUi()
    {
        if (_fxBuilt) return;
        _fxBuilt = true;
        _fxTimer.Tick += (_, _) =>
        {
            _fxTimer.Stop();
            RunFxPreview();
        };
        BuildInspector();
        // single preview frame over the video
        _fxImage = new Image { Stretch = Stretch.Uniform, IsHitTestVisible = false, Visibility = Visibility.Collapsed };
        RenderOptions.SetBitmapScalingMode(_fxImage, BitmapScalingMode.HighQuality);
        VideoContent.Children.Insert(VideoContent.Children.IndexOf(CropArea), _fxImage);
    }

    /// <summary>Playhead position as source time of the selected segment; if the playhead is before or after it, its start or end applies.</summary>
    private double FxTime(EditSegment s) => Math.Clamp(s.ToSource(Math.Clamp(Timeline.SeqPosition - _edit!.StartOf(s), 0, s.OutputLength)), s.Start, s.End);

    private EditKey MotionNow() => FxSegment is { } s ? s.ValuesAt(FxTime(s)) : new EditKey();

    /// <summary>Changes a motion value: without keyframes the fixed value, otherwise the keyframe at the playhead (created if needed).</summary>
    private void SetMotion(Action<EditSegment> fixedValue, Action<EditKey> keyValue)
    {
        if (FxSegment is not { } s) return;
        if (s.Keys.Count == 0) fixedValue(s);
        else keyValue(KeyAtPlayhead(s));
    }

    private EditKey? KeyHere(EditSegment s)
    {
        double time = FxTime(s), epsilon = 0.5 / Math.Max(_editFps, 1);
        return s.Keys.FirstOrDefault(k => Math.Abs(k.Time - time) < epsilon);
    }

    private EditKey KeyAtPlayhead(EditSegment s)
    {
        if (KeyHere(s) is { } key) return key;
        double time = FxTime(s);
        var now = s.ValuesAt(time);
        key = new EditKey { Time = time, PosX = now.PosX, PosY = now.PosY, Scale = now.Scale, Rotation = now.Rotation, Opacity = now.Opacity, VolumeDb = now.VolumeDb };
        s.Keys.Add(key);
        return key;
    }

    private void AddKeyframe() => Change(_ =>
    {
        if (FxSegment is not { } s) return false;
        if (s.Keys.Count == 0)  // the first keyframe holds the previous fixed values
        {
            double time = FxTime(s);
            s.Smooth = true;
            s.Keys.Add(new EditKey { Time = time, PosX = s.PosX, PosY = s.PosY, Scale = s.Scale, Rotation = s.Rotation, Opacity = s.Opacity });
        }
        else
        {
            KeyAtPlayhead(s);
        }
        return true;
    });

    // ------------------------------------------------------------------ live preview during playback (approximation)

    private ColorGradeEffect? _liveColor;
    private readonly Pose _pose = new(), _tailPose = new();

    /// <summary>Place, size and rotation of the picture on a player.</summary>
    private sealed class Pose
    {
        private readonly TranslateTransform _move = new();
        private readonly ScaleTransform _scale = new();
        private readonly RotateTransform _turn = new();
        private readonly TransformGroup _all = new();
        private double _opacity = 1;
        private bool _still = true;  // nothing moved: the picture goes without a transform

        public Pose()
        {
            _all.Children.Add(_scale);
            _all.Children.Add(_turn);
            _all.Children.Add(_move);
        }

        public void Set(EditKey? v, Size picture)
        {
            _still = v == null;
            _scale.ScaleX = _scale.ScaleY = Math.Max(0.01, v?.Scale ?? 1);
            _turn.Angle = v?.Rotation ?? 0;
            (_move.X, _move.Y) = ((v?.PosX ?? 0) * picture.Width, (v?.PosY ?? 0) * picture.Height);
            _opacity = Math.Clamp(v?.Opacity ?? 1, 0, 1);
        }

        public void PutOn(FrameworkElement e, Effect? color)
        {
            if (!ReferenceEquals(e.Effect, color)) e.Effect = color;
            var place = _still ? Transform.Identity : _all;
            if (!ReferenceEquals(e.RenderTransform, place)) (e.RenderTransformOrigin, e.RenderTransform) = (new Point(0.5, 0.5), place);
            if (e.Opacity != _opacity) e.Opacity = _opacity;
        }
    }

    private void Dress(Effect? color)
    {
        foreach (var e in new FrameworkElement[] { Front.View, PlayerPoster, Scrub }) _pose.PutOn(e, color);
        if (_tail is { } tail) _tailPose.PutOn(tail.Deck.View, color);
    }

    /// <summary>Color as a pixel shader, motion as a transform on the video. Both are an approximation (sharpening and reverse are missing); effects and transitions: MainWindow.LiveFx.cs.</summary>
    private void ApplyLiveFx()
    {
        ApplyLiveFxCore();
        ApplyLivePicture();
    }

    private void ApplyLiveFxCore()
    {
        if (_edit == null || !Editing || _fxPreviewSwitch?.IsChecked != true)
        {
            ClearLiveFx();
            return;
        }
        Effect? color = null;
        if (_edit.Color.Active)
        {
            try
            {
                _liveColor ??= new ColorGradeEffect();
                _liveColor.Set(_edit.Color);
                color = _liveColor;
            }
            catch (Exception ex)  // no shader support: carry on without the approximation, the still stays
            {
                DebugLog.Write("WARN", "Color shader not available: " + DebugLog.Msg(ex));
            }
        }
        var s = _edit.Segments[_edit.IndexAt(Timeline.Position)];
        var size = PictureRect().Size;
        _pose.Set(s.Deleted || !s.HasMotion ? null : s.ValuesAt(Math.Clamp(Timeline.Position, s.Start, s.End)), size);
        if (_tail is { } tail)
        {
            var under = tail.Segment;
            _tailPose.Set(!under.HasMotion ? null : under.ValuesAt(Math.Clamp(tail.Deck.View.Position.TotalSeconds + tail.Deck.Offset, under.Start, under.End)), size);
        }
        Dress(color);
    }

    /// <summary>On leaving the edit view: the normal player shows the video unchanged.</summary>
    private void ClearLiveFx()
    {
        _pose.Set(null, default);
        _tailPose.Set(null, default);
        Dress(null);
        ClearLivePicture();
        ShowPictures(0);
    }

    // ------------------------------------------------------------------ reading values back, preview

    /// <summary>From showing the playhead position: update sliders (keyframes change the values over time) and request a preview image.</summary>
    private void FxPositionChanged()
    {
        if (!_fxBuilt || _edit == null) return;
        RefreshInspector();
        if (!_isPlaying && _libraryPage is ("Filters" or "Transitions" or "Effects")) RefreshLibrary();  // the tiles show the picture at the playhead
        RefreshTitlePreview();
        if (Timeline.SelectedBar is EditPicture { Keys.Count: > 0 } && !EffectArea.IsMouseCaptured && !_titleGrab)  // the place changes with the playhead
        {
            RefreshEffectArea();
            if (!_isPlaying) BuildTitlePageLater();
        }
        ApplyLiveFx();
        RequestFxPreview();
    }

    private bool FxVisible => _edit != null && Editing && _fxPreviewSwitch?.IsChecked == true &&
                              (_edit.Color.Active || _edit.Titles.Count > 0 || _edit.Effects.Count > 0 || _edit.Live.Any(s => s.HasMotion || s.HasTransition || s.Freeze));

    private void RequestFxPreview()
    {
        _fxToken++;
        _fxTimer.Stop();
        if (_fxImage == null) return;
        if (!FxVisible || _isPlaying || Timeline.IsMouseCaptured)
        {
            _fxImage.Visibility = Visibility.Collapsed;
            return;
        }
        _fxTimer.Start();
    }

    /// <summary>The normal player shows the video as it is: shader and motion removed, plus the rendered still, which would otherwise lie over every further clip.</summary>
    private void HideEffects()
    {
        ClearLiveFx();
        RequestFxPreview();
    }

    /// <summary>Renders a frame with all effects via WrenClipEncoder.exe (--edit-still) and lays it over the video.</summary>
    private async void RunFxPreview()
    {
        if (_edit == null || _currentRow is not { } row || _fxImage == null || !FxVisible || _isPlaying) return;
        int token = ++_fxToken;
        string folder = Core.TempDir, id = $"fx-{Environment.ProcessId}";
        string specFile = Path.Combine(folder, id + ".json"), bmp = Path.Combine(folder, $"{id}-{token}.bmp");
        try
        {
            var spec = _edit.ToSpec();
            spec["crop"] = new JsonArray(0, 0, 1, 1);  // the monitor shows the whole picture, the crop lies over it as a frame
            spec["maxHeight"] = 0;
            spec.Remove("titles");  // the titles are shown live by the layer above (TitleOverlay)
            spec["mode"] = "encode";
            Directory.CreateDirectory(folder);
            await File.WriteAllTextAsync(specFile, spec.ToJsonString());
            double sequence = Timeline.SeqPosition;
            var result = await RunCoreJsonAsync(["--edit-still", row.FilePath, bmp, specFile, sequence.ToString("0.###", Inv), "960"]);
            if (token != _fxToken) return;  // meanwhile the position moved on or something changed
            if (result?["ok"]?.GetValue<bool>() == true && File.Exists(bmp))
            {
                _fxImage.Source = LoadBitmap(bmp);
                _fxImage.Visibility = Visibility.Visible;
            }
            else
            {
                DebugLog.Write("ERROR", "Effect preview: " + (result?["errorLog"]?.GetValue<string>() ?? result?["error"]?.GetValue<string>() ?? "no response from WrenClipEncoder.exe"));
                _fxImage.Visibility = Visibility.Collapsed;
            }
        }
        catch (Exception ex)
        {
            DebugLog.Write("ERROR", "Effect preview: " + DebugLog.Msg(ex));
        }
        finally
        {
            try
            {
                File.Delete(bmp);
                if (token == _fxToken) File.Delete(specFile);  // otherwise the next preview is reading it right now
            }
            catch (IOException) { }
        }
    }
}
