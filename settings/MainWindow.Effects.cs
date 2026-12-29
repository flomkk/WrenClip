// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace WrenClip.Settings;

// Effects of the edit view (Agent 3): "Color" tab (Lumetri), in the "Effects" tab transition, motion with keyframes,
// reverse and still frame, in the "Mixer" tab the audio ("Essential Sound") and the single preview frame with all effects.
// The UI is built in code and attaches to the existing pages; the model is in EditEffectsModel.cs.
public partial class MainWindow
{
    private readonly List<Action> _fxRefresh = [];  // read the draft back into the sliders
    private StackPanel? _fxColorPage, _fxSegmentBox, _fxToneBox, _fxChannels;
    private RadioButton? _tabColor;
    private Image? _fxImage;
    private TextBlock? _fxKeyInfo, _fxStatus;
    private CheckBox? _fxPreviewSwitch;
    private Button? _fxKeyAdd, _fxKeyClear;
    private readonly DispatcherTimer _fxTimer = new() { Interval = TimeSpan.FromMilliseconds(320) };
    private int _fxToken, _fxChannelCount = -1;
    private bool _fxBuilt;

    private Style Res(string key) => (Style)FindResource(key);

    // ------------------------------------------------------------------ setup

    private void BuildEffectsUi()
    {
        if (_fxBuilt) return;
        _fxBuilt = true;
        _fxTimer.Tick += (_, _) =>
        {
            _fxTimer.Stop();
            RunFxPreview();
        };

        // --- "Color" tab between "Effects" and "Mixer"
        _tabColor = new RadioButton { GroupName = "edtab", Style = Res("EdTab"), Content = L.T("Farbe"), ToolTip = L.T("Lumetri-Farbe: Belichtung, Kontrast, Farbton, Looks") };
        var tabs = (Panel)TabSegment.Parent;
        tabs.Children.Insert(tabs.Children.IndexOf(TabSegment) + 1, _tabColor);
        _fxColorPage = new StackPanel { Visibility = Visibility.Collapsed };
        ((Panel)PageSegment.Parent).Children.Add(_fxColorPage);
        _tabColor.Checked += (_, _) => ShowFxPage(true);
        _tabColor.Unchecked += (_, _) => ShowFxPage(false);
        BuildColorPage(_fxColorPage);

        // --- segment: transition, motion, time
        _fxSegmentBox = new StackPanel();
        PageSegment.Children.Add(_fxSegmentBox);
        BuildSegmentFx(_fxSegmentBox);

        // --- mixer: audio effects
        _fxToneBox = new StackPanel();
        PageAudio.Children.Add(_fxToneBox);
        BuildToneFx(_fxToneBox);

        // --- single preview frame over the video
        _fxImage = new Image { Stretch = Stretch.Uniform, IsHitTestVisible = false, Visibility = Visibility.Collapsed };
        RenderOptions.SetBitmapScalingMode(_fxImage, BitmapScalingMode.HighQuality);
        VideoContent.Children.Insert(VideoContent.Children.IndexOf(CropArea), _fxImage);
    }

    private void ShowFxPage(bool color)
    {
        if (_fxColorPage == null) return;
        _fxColorPage.Visibility = color ? Visibility.Visible : Visibility.Collapsed;
        if (!color) return;
        PageProject.Visibility = PageSegment.Visibility = PageAudio.Visibility = PageTitles.Visibility = PageExport.Visibility = Visibility.Collapsed;
    }

    private FrameworkElement Section(string german) => new ContentControl { Style = Res("EdFx"), Content = german };

    private TextBlock Hint(string german, double top = 4) => new() { Style = Res("EdHint"), Text = german, Margin = new Thickness(0, top, 0, 14) };

    /// <summary>Buttons in two columns of equal width, flush on the outside with the other rows.</summary>
    private static UniformGrid ButtonGrid() => new() { Columns = 2, Margin = new Thickness(-4, 0, -4, 6) };

    private Button FxButton(string german, RoutedEventHandler click, string? tip = null)
    {
        var button = new Button { Style = Res("EdBtn"), Content = german, Margin = new Thickness(4, 0, 4, 8) };
        if (tip != null) button.ToolTip = tip;
        button.Click += click;
        return button;
    }

    /// <summary>Slider with name and value. get/set work on the draft; the slider itself gives one step for "Undo".</summary>
    private void AddSlider(Panel host, string label, double min, double max, double tick, Func<double> get, Action<double> set, Func<double, string> format, string? tip = null)
    {
        var name = new TextBlock { Text = label, Style = Res("EdLabel"), Width = 120, TextTrimming = TextTrimming.CharacterEllipsis };
        var value = new TextBlock { Width = 56, TextAlignment = TextAlignment.Right, FontFamily = (FontFamily)FindResource("UiFont"), FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
        System.Windows.Documents.Typography.SetNumeralAlignment(value, FontNumeralAlignment.Tabular);
        value.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        var slider = new Slider { Style = Res("Range"), Minimum = min, Maximum = max, TickFrequency = tick, IsSnapToTickEnabled = true, Focusable = false };
        if (tip != null) name.ToolTip = tip;
        System.Windows.Automation.AutomationProperties.SetName(slider, label);
        var line = new DockPanel { Height = 34, Margin = new Thickness(0, 0, 0, 4) };
        DockPanel.SetDock(name, Dock.Left);
        DockPanel.SetDock(value, Dock.Right);
        line.Children.Add(name);
        line.Children.Add(value);
        line.Children.Add(slider);
        host.Children.Add(line);
        slider.AddHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler((_, _) => OnSliderGrabbed()), true);
        slider.AddHandler(Mouse.PreviewMouseUpEvent, new MouseButtonEventHandler((_, _) => SaveDraft()), true);
        slider.ValueChanged += (_, _) =>
        {
            if (_edLoading || _edit == null) return;
            set(slider.Value);
            value.Text = format(slider.Value);
            LoadInspector();
        };
        _fxRefresh.Add(() =>
        {
            double v = Math.Clamp(get(), min, max);
            if (Math.Abs(slider.Value - v) > 1e-9) slider.Value = v;
            value.Text = format(v);
        });
    }

    private void AddSwitch(Panel host, string label, Func<bool> get, Action<bool> set, string? tip = null)
    {
        var row = new DockPanel { LastChildFill = false, Background = Brushes.Transparent, MinHeight = 34, Margin = new Thickness(0, 0, 0, 8) };
        var name = new TextBlock { Text = label, Style = Res("EdLabel") };
        var box = new CheckBox { Style = Res("Switch") };
        System.Windows.Automation.AutomationProperties.SetName(box, label);
        if (tip != null) row.ToolTip = tip;
        DockPanel.SetDock(box, Dock.Right);
        row.Children.Add(name);
        row.Children.Add(box);
        host.Children.Add(row);
        box.Click += (_, _) => { if (!_edLoading) Change(_ => { set(box.IsChecked == true); return true; }); };
        _fxRefresh.Add(() => box.IsChecked = get());
    }

    /// <summary>Selection bar with a label; Tag and text per entry.</summary>
    private void AddChoice(Panel host, string label, (string Tag, string Text)[] items, Func<string> get, Action<string> set, double width = 190)
    {
        var row = new DockPanel { Margin = new Thickness(0, 0, 0, 14), LastChildFill = label.Length == 0 };
        var group = "fx" + Guid.NewGuid().ToString("N");
        var grid = new UniformGrid { Rows = 1 };
        var radios = new List<RadioButton>();
        foreach (var (tag, text) in items)
        {
            var radio = new RadioButton { GroupName = group, Style = Res("EdSeg"), Tag = tag, Content = text };
            radio.Checked += (_, _) => { if (!_edLoading) Change(_ => { set(tag); return true; }); };
            radios.Add(radio);
            grid.Children.Add(radio);
        }
        var box = new Border { Style = Res("EdSegBox"), Child = grid };
        if (label.Length > 0)
        {
            box.Width = width;
            DockPanel.SetDock(box, Dock.Right);
        }  // without a label the bar fills the width of the column
        if (label.Length > 0) row.Children.Add(new TextBlock { Text = label, Style = Res("EdLabel") });
        row.Children.Add(box);
        host.Children.Add(row);
        _fxRefresh.Add(() =>
        {
            string current = get();
            foreach (var radio in radios) radio.IsChecked = (string)radio.Tag == current;
        });
    }

    private static string Signed(double v, string unit = "") => (Math.Abs(v) < 0.005 ? "0" : v.ToString("+0.##;−0.##", Inv)) + unit;

    // ------------------------------------------------------------------ color (Lumetri)

    private void BuildColorPage(StackPanel page)
    {
        page.Children.Add(new TextBlock { Text = L.T("Lumetri-Farbe"), Style = Res("EdHead"), Margin = new Thickness(0, 16, 0, 8) });
        page.Children.Add(Hint(L.T("Gilt für die ganze Sequenz. Das Standbild im Monitor zeigt das Ergebnis, sobald du pausierst."), 0));
        _fxPreviewSwitch = new CheckBox { Style = Res("Switch"), IsChecked = true };
        var previewRow = new DockPanel { LastChildFill = false, MinHeight = 34, Margin = new Thickness(0, 0, 0, 14) };
        DockPanel.SetDock(_fxPreviewSwitch, Dock.Right);
        previewRow.Children.Add(new TextBlock { Text = L.T("Effekt-Vorschau"), Style = Res("EdLabel"), ToolTip = L.T("Vorschau: Beim Abspielen eine Näherung der Farbe und Bewegung. Das Standbild bei Pause und der Export rechnen genau.") });
        previewRow.Children.Add(_fxPreviewSwitch);
        _fxPreviewSwitch.Click += (_, _) => RequestFxPreview();
        page.Children.Add(previewRow);

        page.Children.Add(Section(L.T("Looks")));
        var looks = ButtonGrid();
        foreach (var (id, name, values) in EditColor.Looks)
        {
            string lookId = id;
            var captured = values;
            looks.Children.Add(FxButton(name, (_, _) => Change(p => { p.Color.CopyFrom(captured); p.Color.Look = lookId; return true; })));
        }
        page.Children.Add(looks);

        page.Children.Add(Section(L.T("Grundkorrektur")));
        AddSlider(page, L.T("Belichtung"), -3, 3, 0.1, () => _edit!.Color.Exposure, v => _edit!.Color.Exposure = v, v => Signed(v, " EV"));
        AddSlider(page, L.T("Kontrast"), -100, 100, 1, () => _edit!.Color.Contrast, v => _edit!.Color.Contrast = v, v => Signed(v));
        AddSlider(page, L.T("Lichter"), -100, 100, 1, () => _edit!.Color.Highlights, v => _edit!.Color.Highlights = v, v => Signed(v));
        AddSlider(page, L.T("Tiefen"), -100, 100, 1, () => _edit!.Color.Shadows, v => _edit!.Color.Shadows = v, v => Signed(v));
        AddSlider(page, L.T("Weiß"), -100, 100, 1, () => _edit!.Color.Whites, v => _edit!.Color.Whites = v, v => Signed(v));
        AddSlider(page, L.T("Schwarz"), -100, 100, 1, () => _edit!.Color.Blacks, v => _edit!.Color.Blacks = v, v => Signed(v));

        page.Children.Add(Section(L.T("Farbe")));
        AddSlider(page, L.T("Temperatur"), -100, 100, 1, () => _edit!.Color.Temperature, v => _edit!.Color.Temperature = v, v => Signed(v), L.T("Minus = kühler (blau), Plus = wärmer (gelb)"));
        AddSlider(page, L.T("Tönung"), -100, 100, 1, () => _edit!.Color.Tint, v => _edit!.Color.Tint = v, v => Signed(v), L.T("Minus = grün, Plus = magenta"));
        AddSlider(page, L.T("Sättigung"), 0, 200, 1, () => _edit!.Color.Saturation, v => _edit!.Color.Saturation = v, v => $"{v:0} %");
        AddSlider(page, L.T("Dynamik"), -100, 100, 1, () => _edit!.Color.Vibrance, v => _edit!.Color.Vibrance = v, v => Signed(v), L.T("Hebt blasse Farben an, ohne kräftige zu übersteuern"));

        page.Children.Add(Section(L.T("Kreativ")));
        AddSlider(page, L.T("Verblassen"), 0, 100, 1, () => _edit!.Color.Fade, v => _edit!.Color.Fade = v, v => $"{v:0}");
        AddSlider(page, L.T("Schärfen"), 0, 100, 1, () => _edit!.Color.Sharpen, v => _edit!.Color.Sharpen = v, v => $"{v:0}");
        AddSlider(page, L.T("Vignette"), -100, 100, 1, () => _edit!.Color.Vignette, v => _edit!.Color.Vignette = v, v => Signed(v), L.T("Plus = dunkle Ränder, Minus = helle Ränder"));
        var reset = FxButton(L.T("Zurücksetzen"), (_, _) => Change(p => { if (!p.Color.Active) return false; p.Color.Reset(); return true; }));
        reset.Margin = new Thickness(0, 10, 0, 0);
        reset.HorizontalAlignment = HorizontalAlignment.Left;
        page.Children.Add(reset);
        _fxStatus = new TextBlock { Style = Res("EdHint"), Margin = new Thickness(0, 10, 0, 0), TextWrapping = TextWrapping.Wrap };
        page.Children.Add(_fxStatus);
    }

    // ------------------------------------------------------------------ segment: transition, motion, time

    private EditSegment? FxSegment => Timeline.Selected is { Deleted: false } s ? s : null;

    private void BuildSegmentFx(StackPanel box)
    {
        box.Children.Add(Section(L.T("Übergang")));
        AddChoice(box, "", [("", L.T("Kein")), ("dissolve", L.T("Überblenden")), ("dipBlack", L.T("Schwarz")), ("dipWhite", L.T("Weiß"))],
            () => FxSegment?.Transition ?? "", v => { if (FxSegment is { } s) s.Transition = v; }, 300);
        AddChoice(box, L.T("Dauer"), [("0.5", L.T("0,5 s")), ("1", "1 s"), ("2", "2 s")],
            () => (FxSegment?.TransitionLen ?? 1).ToString("0.##", Inv), v => { if (FxSegment is { } s) s.TransitionLen = double.Parse(v, Inv); });
        box.Children.Add(Hint(L.T("Am Anfang dieses Segments, vom vorigen Segment aus. Überblenden hält das letzte Bild des vorigen Segments fest und blendet es aus; der Ton blendet mit konstanter Leistung.")));

        box.Children.Add(Section(L.T("Bewegung")));
        AddSlider(box, L.T("Position X"), -100, 100, 1, () => MotionNow().PosX * 100, v => SetMotion(s => s.PosX = v / 100, k => k.PosX = v / 100), v => Signed(v, " %"), L.T("Vorschau: Die Bewegung wird beim Abspielen als Näherung gezeigt. Das Standbild bei Pause und der Export rechnen genau."));
        AddSlider(box, L.T("Position Y"), -100, 100, 1, () => MotionNow().PosY * 100, v => SetMotion(s => s.PosY = v / 100, k => k.PosY = v / 100), v => Signed(v, " %"), L.T("Vorschau: Die Bewegung wird beim Abspielen als Näherung gezeigt. Das Standbild bei Pause und der Export rechnen genau."));
        AddSlider(box, L.T("Skalierung"), 10, 300, 1, () => MotionNow().Scale * 100, v => SetMotion(s => s.Scale = v / 100, k => k.Scale = v / 100), v => $"{v:0} %", L.T("Vorschau: Die Bewegung wird beim Abspielen als Näherung gezeigt. Das Standbild bei Pause und der Export rechnen genau."));
        AddSlider(box, L.T("Drehung"), -180, 180, 1, () => MotionNow().Rotation, v => SetMotion(s => s.Rotation = v, k => k.Rotation = v), v => Signed(v, "°"), L.T("Vorschau: Die Bewegung wird beim Abspielen als Näherung gezeigt. Das Standbild bei Pause und der Export rechnen genau."));
        AddSlider(box, L.T("Deckkraft"), 0, 100, 1, () => MotionNow().Opacity * 100, v => SetMotion(s => s.Opacity = v / 100, k => k.Opacity = v / 100), v => $"{v:0} %", L.T("Vorschau: Die Bewegung wird beim Abspielen als Näherung gezeigt. Das Standbild bei Pause und der Export rechnen genau."));
        AddSlider(box, L.T("Pegel-Keyframe"), -24, 12, 1, () => MotionNow().VolumeDb, v => SetMotion(s => { }, k => k.VolumeDb = v), v => Decibel(v), L.T("Nur mit Keyframe: zusätzlicher Pegel an dieser Stelle"));
        var keys = ButtonGrid();
        keys.Margin = new Thickness(-4, 6, -4, 0);
        _fxKeyAdd = FxButton(L.T("Keyframe setzen"), (_, _) => AddKeyframe(), L.T("Speichert die Werte an der Abspielposition; dazwischen wird linear gemischt."));
        _fxKeyClear = FxButton(L.T("Keyframes löschen"), (_, _) => Change(_ =>
        {
            if (FxSegment is not { Keys.Count: > 0 } s) return false;
            var now = s.ValuesAt(FxTime(s));
            (s.PosX, s.PosY, s.Scale, s.Rotation, s.Opacity) = (now.PosX, now.PosY, now.Scale, now.Rotation, now.Opacity);
            s.Keys.Clear();
            return true;
        }));
        _fxKeyClear.Style = Res("EdBtnRemove");
        keys.Children.Add(_fxKeyAdd);
        keys.Children.Add(_fxKeyClear);
        box.Children.Add(keys);
        _fxKeyInfo = new TextBlock { Style = Res("EdHint"), Margin = new Thickness(0, 0, 0, 14), TextWrapping = TextWrapping.Wrap };
        box.Children.Add(_fxKeyInfo);

        box.Children.Add(Section(L.T("Zeit")));
        AddSwitch(box, L.T("Rückwärts abspielen"), () => FxSegment?.Reverse ?? false, v => { if (FxSegment is { } s) { s.Reverse = v; if (v) s.Freeze = false; } },
            L.T("Bild und Ton laufen im fertigen Clip rückwärts. Die Vorschau spielt vorwärts."));
        AddSwitch(box, L.T("Standbild"), () => FxSegment?.Freeze ?? false, v => { if (FxSegment is { } s) { s.Freeze = v; if (v) s.Reverse = false; } },
            L.T("Das erste Bild des Segments bleibt stehen, der Ton schweigt."));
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

    private EditKey KeyAtPlayhead(EditSegment s)
    {
        double time = FxTime(s), epsilon = 0.5 / Math.Max(_editFps, 1);
        var key = s.Keys.FirstOrDefault(k => Math.Abs(k.Time - time) < epsilon);
        if (key != null) return key;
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
            s.Keys.Add(new EditKey { Time = time, PosX = s.PosX, PosY = s.PosY, Scale = s.Scale, Rotation = s.Rotation, Opacity = s.Opacity });
        }
        else
        {
            KeyAtPlayhead(s);
        }
        return true;
    });

    // ------------------------------------------------------------------ audio ("Essential Sound")

    private void BuildToneFx(StackPanel box)
    {
        box.Children.Add(Section(L.T("Ton-Effekte")));
        AddSwitch(box, L.T("Normalisieren"), () => _edit!.Audio.Normalize, v => _edit!.Audio.Normalize = v, L.T("Hebt jede Tonspur so an, dass die lauteste Stelle den Zielpegel erreicht."));
        AddSlider(box, L.T("Spitzenpegel"), -12, 0, 1, () => _edit!.Audio.NormalizeDb, v => _edit!.Audio.NormalizeDb = v, v => Decibel(v));
        AddSlider(box, L.T("Rauschminderung"), 0, 100, 5, () => _edit!.Audio.Noise, v => _edit!.Audio.Noise = v, v => v < 1 ? L.T("Aus") : $"{v:0} %",
            L.T("Zieht gleichmäßiges Rauschen (Lüfter, Rauschen) ab. Zu viel klingt dumpf."));
        AddSwitch(box, L.T("Kompressor"), () => _edit!.Audio.Compressor, v => _edit!.Audio.Compressor = v, L.T("Macht leise Stellen lauter und laute leiser (Verhältnis 3:1)."));
        AddSwitch(box, L.T("Alle Spuren zu einer mischen"), () => _edit!.Output.MixTracks, v => _edit!.Output.MixTracks = v, L.T("Eine Tonspur statt mehrerer: spart Datenrate, wichtig für Discord-Größenlimits."));
        AddSwitch(box, L.T("Limiter"), () => _edit!.Audio.Limiter, v => _edit!.Audio.Limiter = v, L.T("Hält den Ton unter −1 dB, damit nichts übersteuert."));
        box.Children.Add(Hint(L.T("Wirkt auf alle eingeschalteten Spuren im fertigen Clip, nicht in der Vorschau.")));
        _fxChannels = new StackPanel();
        box.Children.Add(_fxChannels);
    }

    /// <summary>Per audio track a channel selection (mono → stereo, mute one channel); rebuilds when the number of tracks changes.</summary>
    private void RebuildChannelChoices()
    {
        if (_fxChannels == null || _edit == null || _fxChannelCount == _edit.Tracks.Count) return;
        _fxChannelCount = _edit.Tracks.Count;
        _fxRefresh.RemoveAll(r => ReferenceEquals(r.Target, _fxChannels));
        _fxChannels.Children.Clear();
        if (_edit.Tracks.Count == 0) return;
        _fxChannels.Children.Add(Section(L.T("Kanäle")));
        for (int i = 0; i < _edit.Tracks.Count; i++)
        {
            int index = i;
            string name = i < Timeline.Waves.Count ? Timeline.Waves[i].Name : $"{i + 1}";
            _fxChannels.Children.Add(new TextBlock { Text = L.F("Spur {0}", name), Style = Res("EdLabel"), Margin = new Thickness(0, 0, 0, 8), TextTrimming = TextTrimming.CharacterEllipsis });
            var before = _fxRefresh.Count;
            AddChoice(_fxChannels, "", [("", L.T("Stereo")), ("left", L.T("Links")), ("right", L.T("Rechts")), ("mix", L.T("Mono"))],
                () => index < _edit!.Tracks.Count ? _edit.Tracks[index].Channels : "", v => { if (index < _edit!.Tracks.Count) _edit.Tracks[index].Channels = v; }, 300);
            // Cleanup on rebuild: this row's read-back action only remembers the state of the track
        }
        _fxChannels.Children.Add(Hint(L.T("Links oder Rechts spielt nur diesen Kanal auf beiden Seiten, Mono mischt beide. So lässt sich eine einseitige Aufnahme zu Stereo machen.")));
    }

    // ------------------------------------------------------------------ live preview during playback (approximation)

    private ColorGradeEffect? _liveColor;
    private TranslateTransform? _liveMove;
    private ScaleTransform? _liveScale;
    private RotateTransform? _liveTurn;

    /// <summary>Color as a pixel shader, motion as a transform on the video. Both are an approximation (sharpening, transitions, reverse are missing).</summary>
    private void ApplyLiveFx()
    {
        ApplyLiveFxCore();
        if (_buf != null)  // the second player (seamless boundary) shows the same color and motion
        {
            _buf.Effect = Player.Effect;
            _buf.RenderTransformOrigin = Player.RenderTransformOrigin;
            _buf.RenderTransform = Player.RenderTransform;
            _buf.Opacity = Player.Opacity;
        }
    }

    private void ApplyLiveFxCore()
    {
        if (_edit == null || !Editing || _fxPreviewSwitch?.IsChecked != true)
        {
            ClearLiveFx();
            return;
        }
        if (_edit.Color.Active)
        {
            try
            {
                _liveColor ??= new ColorGradeEffect();
                _liveColor.Set(_edit.Color);
                Player.Effect = PlayerPoster.Effect = _liveColor;
            }
            catch (Exception ex)  // no shader support: carry on without the approximation, the still stays
            {
                DebugLog.Write("WARN", "Color shader not available: " + DebugLog.Msg(ex));
                Player.Effect = PlayerPoster.Effect = null;
            }
        }
        else
        {
            Player.Effect = PlayerPoster.Effect = null;
        }
        var s = _edit.Segments[_edit.IndexAt(Timeline.Position)];
        if (s.Deleted || !s.HasMotion)
        {
            ResetLiveMotion();
            return;
        }
        var v = s.ValuesAt(Math.Clamp(Timeline.Position, s.Start, s.End));
        if (_liveMove == null)
        {
            _liveMove = new TranslateTransform();
            _liveScale = new ScaleTransform();
            _liveTurn = new RotateTransform();
            var group = new TransformGroup();
            group.Children.Add(_liveScale);
            group.Children.Add(_liveTurn);
            group.Children.Add(_liveMove);
            foreach (UIElement e in new UIElement[] { Player, PlayerPoster })
            {
                e.RenderTransformOrigin = new Point(0.5, 0.5);
                e.RenderTransform = group;
            }
        }
        _liveScale!.ScaleX = _liveScale.ScaleY = Math.Max(0.01, v.Scale);
        _liveTurn!.Angle = v.Rotation;
        _liveMove.X = v.PosX * VideoContent.ActualWidth;
        _liveMove.Y = v.PosY * VideoContent.ActualHeight;
        Player.Opacity = PlayerPoster.Opacity = Math.Clamp(v.Opacity, 0, 1);
    }

    private void ResetLiveMotion()
    {
        if (_liveMove == null) return;
        _liveScale!.ScaleX = _liveScale.ScaleY = 1;
        _liveTurn!.Angle = 0;
        _liveMove.X = _liveMove.Y = 0;
        Player.Opacity = PlayerPoster.Opacity = 1;
    }

    /// <summary>On leaving the edit view: the normal player shows the video unchanged.</summary>
    private void ClearLiveFx()
    {
        if (Player.Effect != null) Player.Effect = PlayerPoster.Effect = null;
        ResetLiveMotion();
    }

    // ------------------------------------------------------------------ reading values back, preview

    /// <summary>From showing the playhead position: update sliders (keyframes change the values over time) and request a preview image.</summary>
    private void FxPositionChanged()
    {
        if (!_fxBuilt || _edit == null) return;
        bool before = _edLoading;
        _edLoading = true;
        try
        {
            RebuildChannelChoices();
            foreach (var refresh in _fxRefresh) refresh();
            var s = FxSegment;
            _fxSegmentBox!.IsEnabled = s != null;
            if (_fxKeyInfo != null)
            {
                _fxKeyInfo.Text = s == null ? "" : s.Keys.Count == 0 ? L.T("Keine Keyframes: die Werte gelten für das ganze Segment.")
                    : L.F("{0} Keyframes: Regler ändern den Keyframe an der Abspielposition.", s.Keys.Count);
                _fxKeyClear!.IsEnabled = s is { Keys.Count: > 0 };
            }
            if (_fxStatus != null) _fxStatus.Text = _edit.Color.Active ? L.T("Der Export wendet diese Farbe auf alle Bilder an.") : "";
        }
        finally { _edLoading = before; }
        ApplyLiveFx();
        RequestFxPreview();
    }

    private bool FxVisible => _edit != null && Editing && _fxPreviewSwitch?.IsChecked == true &&
                              (_edit.Color.Active || _edit.Titles.Count > 0 || _edit.Live.Any(s => s.HasMotion || s.HasTransition || s.Freeze));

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
