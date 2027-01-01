// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace WrenClip.Settings;

// Right side of the edit view: what is selected and how it is set. Picture, motion, speed, sound and color belong to the segment or the
// whole video; if a text or effect is selected, only its page is there (MainWindow.Titles.cs). Everything is built in code on first use.
public partial class MainWindow
{
    private List<Action> _fxRefresh = [];                                              // the page being built
    private readonly Dictionary<FrameworkElement, List<Action>> _fxPages = [];         // page -> read the draft back into its controls
    private readonly List<FrameworkElement> _segmentParts = [];                        // only usable with a segment
    private CheckBox? _fxPreviewSwitch;
    private TextBlock? _fxKeyInfo;
    private Button? _fxKeyClear, _channelButton;
    private StackPanel? _trackRows;
    private ComboBox? _transitionBox;
    private Panel AspectChoice = null!, SpeedChoice = null!;
    private Button CropCenter = null!;
    private FrameworkElement _rampRow = null!;

    private Style Res(string key) => (Style)FindResource(key);

    private void BuildInspector()
    {
        void Page(StackPanel page, Action<StackPanel> build)
        {
            _fxPages[page] = _fxRefresh = [];
            build(page);
        }
        Page(EditPicturePage, BuildPicturePage);
        Page(EditMotionPage, BuildMotionPage);
        Page(EditSpeedPage, BuildSpeedPage);
        Page(EditSoundPage, BuildSoundPage);
        Page(EditColorPage, BuildColorPage);
    }

    // ------------------------------------------------------------------ parts

    /// <summary>Heading of a group; the first one on a page has no line above it.</summary>
    private Grid Section(Panel host, string text, FrameworkElement? right = null)
    {
        var head = new ContentControl { Style = Res("EdFx"), Content = text, Tag = host.Children.Count == 0 && host is StackPanel { Name.Length: > 0 } ? "first" : null };
        var row = new Grid { Children = { head } };  // the separator of the heading runs across the whole width
        if (right != null)
        {
            right.HorizontalAlignment = HorizontalAlignment.Right;
            right.VerticalAlignment = VerticalAlignment.Bottom;
            if (right is TextBlock) right.Margin = new Thickness(0, 0, 0, 5);  // on the line of the heading
            row.Children.Add(right);
        }
        if (head.Tag != null) row.Margin = new Thickness(0, 9, 0, 0);
        host.Children.Add(row);
        return row;
    }

    private void Line(Panel host) => host.Children.Add(new Border { Height = 1, Margin = new Thickness(0, 9, 0, 7), Background = (Brush)FindResource("StrokeBrush") });

    /// <summary>Name on the left, control on the right edge.</summary>
    private DockPanel OptionRow(Panel host, string label, FrameworkElement control, string? tip = null, double height = 36)
    {
        var row = new DockPanel { LastChildFill = false, Height = height, Background = Brushes.Transparent };
        if (tip != null) row.ToolTip = tip;
        control.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(control, Dock.Right);
        row.Children.Add(new TextBlock { Text = label, Style = Res("EdLabel") });
        row.Children.Add(control);
        host.Children.Add(row);
        return row;
    }

    private Button FxButton(string text, RoutedEventHandler click, string? tip = null, bool remove = false)
    {
        var button = new Button { Style = Res(remove ? "EdBtnRemove" : "EdBtn"), Content = text };
        if (tip != null) button.ToolTip = tip;
        button.Click += click;
        return button;
    }

    private TextBlock Muted(string text = "")
    {
        var block = new TextBlock { Text = text, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, Foreground = (Brush)FindResource("MutedBrush") };
        System.Windows.Documents.Typography.SetNumeralAlignment(block, FontNumeralAlignment.Tabular);
        return block;
    }

    /// <summary>Slider with name and value. get/set work on the draft; grabbing the slider gives one step for "Undo". key = with a sign for the keyframe.</summary>
    private Slider AddSlider(Panel host, string label, double min, double max, double tick, Func<double> get, Action<double> set, Func<double, string> format, string? tip = null, double height = 32, bool key = false)
    {
        var name = new TextBlock { Text = label, Style = Res("EdLabel"), Width = 92, TextTrimming = TextTrimming.CharacterEllipsis };
        var value = Muted();
        (value.Width, value.TextAlignment) = (52, TextAlignment.Right);
        value.Foreground = (Brush)FindResource("TextBrush");
        var slider = new Slider { Style = Res("Range"), Minimum = min, Maximum = max, TickFrequency = tick, IsSnapToTickEnabled = true, Focusable = false, VerticalAlignment = VerticalAlignment.Center };
        System.Windows.Automation.AutomationProperties.SetName(slider, label);
        var line = new DockPanel { Height = height, Background = Brushes.Transparent };
        if (tip != null) line.ToolTip = tip;
        DockPanel.SetDock(name, Dock.Left);
        line.Children.Add(name);
        if (key)
        {
            var sign = KeySign(label);
            DockPanel.SetDock(sign, Dock.Right);
            line.Children.Add(sign);
        }
        DockPanel.SetDock(value, Dock.Right);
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
            Timeline.Redraw();
            LoadInspector();
        };
        // A double click puts the value back to where it is in an untouched clip
        double? neutral = null;
        line.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount != 2 || neutral is not { } back || _edit == null || Math.Abs(get() - back) < 1e-9) return;
            e.Handled = true;
            Change(_ => { set(back); return true; });
        };
        if (min < 0 && max > 0) neutral = 0;
        _fxRefresh.Add(() =>
        {
            double v = Math.Clamp(get(), slider.Minimum, slider.Maximum);
            if (Math.Abs(slider.Value - v) > 1e-9) slider.Value = v;
            value.Text = format(v);
        });
        return slider;
    }

    private CheckBox AddSwitch(Panel host, string label, Func<bool> get, Action<bool> set, string? tip = null)
    {
        var box = new CheckBox { Style = Res("Switch") };
        System.Windows.Automation.AutomationProperties.SetName(box, label);
        OptionRow(host, label, box, tip, 34);
        box.Click += (_, _) => { if (!_edLoading) Change(_ => { set(box.IsChecked == true); return true; }); };
        _fxRefresh.Add(() => box.IsChecked = get());
        return box;
    }

    /// <summary>Selection bar: with a name only as wide as its entries, without one over the whole width.</summary>
    private Panel AddChoice(Panel host, string label, (string Tag, string Text)[] items, Func<string> get, Action<string> set, string? tip = null)
    {
        var panel = Segments(items, out var box, label.Length == 0);
        foreach (var radio in Choices(panel)) radio.Checked += (_, _) => { if (!_edLoading) Change(_ => { set((string)radio.Tag); return true; }); };
        if (label.Length > 0) OptionRow(host, label, box, tip);
        else
        {
            box.Margin = new Thickness(0, 3, 0, 5);
            host.Children.Add(box);
        }
        _fxRefresh.Add(() => Choose(panel, get()));
        return panel;
    }

    private Panel Segments((string Tag, string Text)[] items, out Border box, bool wide = false)
    {
        string group = "seg" + Guid.NewGuid().ToString("N");
        Panel panel = wide ? new UniformGrid { Rows = 1 } : new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (tag, text) in items)
            panel.Children.Add(new RadioButton { GroupName = group, Style = Res("EdSeg"), Tag = tag, Content = text, Padding = new Thickness(wide ? 2 : 10, 0, wide ? 2 : 10, 0) });
        box = new Border { Style = Res("EdSegBox"), Child = panel };
        return panel;
    }

    private static string Signed(double v, string unit = "") => (Math.Abs(v) < 0.005 ? "0" : v.ToString("+0.##;−0.##", Lang.Culture)) + unit;
    private static string Seconds(double v) => v < 0.05 ? L.T("Aus") : v.ToString("0.0", Lang.Culture) + " s";

    /// <summary>A part that only works with a segment: greyed out without one.</summary>
    private StackPanel SegmentPart(Panel host)
    {
        var part = new StackPanel();
        host.Children.Add(part);
        _segmentParts.Add(part);
        return part;
    }

    // ------------------------------------------------------------------ picture

    private void BuildPicturePage(StackPanel page)
    {
        Section(page, L.T("Bildausschnitt"));
        AspectChoice = AddChoice(page, "", [("source", "Original"), ("16:9", "16:9"), ("9:16", "9:16"), ("1:1", "1:1"), ("free", L.T("Frei"))], () => _edit!.Aspect, v => SetAspect(_edit!, v));
        CropCenter = FxButton(L.T("Zentrieren"), OnCenterCrop);
        OptionRow(page, L.T("Ausschnitt"), CropCenter);
        _fxRefresh.Add(() => CropCenter.IsEnabled = _edit!.IsCropped);

        var part = SegmentPart(page);
        Section(part, L.T("Übergang"));
        _transitionBox = new ComboBox { Width = 150, Height = 30, MinHeight = 30, DisplayMemberPath = nameof(EditOffer.Name), ItemsSource = TransitionOffers };
        System.Windows.Automation.AutomationProperties.SetName(_transitionBox, L.T("Übergang"));
        _transitionBox.SelectionChanged += (_, _) =>
        {
            if (_edLoading || FxSegment is not { } s || _transitionBox.SelectedItem is not EditOffer offer) return;
            Change(p => { SetTransition(p, s, offer.Id); return true; });
        };
        string tip = L.T("Am Anfang dieses Segments, vom vorigen Segment aus. Überblenden hält das letzte Bild des vorigen Segments fest und blendet es aus; der Ton blendet mit konstanter Leistung.");
        OptionRow(part, L.T("Art"), _transitionBox, tip);
        _fxRefresh.Add(() => _transitionBox.SelectedItem = ((EditOffer[])_transitionBox.ItemsSource).FirstOrDefault(o => o.Id == (FxSegment?.Transition ?? "")));
        var length = AddChoice(part, L.T("Dauer"), [("0.5", L.T("0,5 s")), ("1", "1 s"), ("2", "2 s")],
            () => (FxSegment?.TransitionLen ?? 1).ToString("0.##", Inv), v =>
            {
                if (FxSegment is not { } s) return;
                s.TransitionLen = double.Parse(v, Inv);
                if (_edit!.Previous(s) is { Under: > 0 }) _edit.Overlap(s, s.TransitionLen);
            });
        _fxRefresh.Add(() => length.IsEnabled = FxSegment is { Transition.Length: > 0 });
        var over = AddSwitch(part, L.T("Clips überlappen"), () => FxSegment is { } s && _edit!.Previous(s) is { Under: > 0 }, on => { if (FxSegment is { } s) _edit!.Overlap(s, on ? s.TransitionLen : 0); },
            L.T("Beide Clips laufen während des Übergangs weiter, Bild und Ton. Das Video wird um diese Zeit kürzer. Oder zieh den Clip in der Zeitleiste ein Stück über den davor."));
        _fxRefresh.Add(() => over.IsEnabled = FxSegment is { } s && _edit!.Previous(s) != null);

        Section(part, L.T("Blenden"));
        AddSlider(part, L.T("Einblenden"), 0, 5, 0.1, () => FxSegment?.FadeIn ?? 0, v => { foreach (var s in SelectedLive()) s.FadeIn = v; }, Seconds, L.T("Aus Schwarz und aus der Stille. Gilt für alle gewählten Segmente."));
        AddSlider(part, L.T("Ausblenden##Blende"), 0, 5, 0.1, () => FxSegment?.FadeOut ?? 0, v => { foreach (var s in SelectedLive()) s.FadeOut = v; }, Seconds, L.T("Nach Schwarz und in die Stille. Gilt für alle gewählten Segmente."));
    }

    /// <summary>Without a transition the clips touch again.</summary>
    private static void SetTransition(EditProject project, EditSegment s, string kind)
    {
        s.Transition = kind;
        if (kind == "") project.Overlap(s, 0);
    }

    // ------------------------------------------------------------------ motion with keyframes

    private EditSegment? FxSegment => Timeline.Selected is { Deleted: false } s ? s : null;

    private void BuildMotionPage(StackPanel page)
    {
        _fxKeyInfo = Muted();
        Section(page, L.T("Bewegung"), _fxKeyInfo);
        _fxRefresh.Add(() => _fxKeyInfo.Text = FxSegment?.Keys.Count switch { null or 0 => "", 1 => L.T("1 Keyframe"), var n => L.F("{0} Keyframes", n) });
        var part = SegmentPart(page);
        string tip = L.T("Vorschau: Die Bewegung wird beim Abspielen als Näherung gezeigt. Das Standbild bei Pause und der Export rechnen genau.");
        AddSlider(part, L.T("Position X"), -100, 100, 1, () => MotionNow().PosX * 100, v => SetMotion(s => s.PosX = v / 100, k => k.PosX = v / 100), v => Signed(v, " %"), tip, key: true);
        AddSlider(part, L.T("Position Y"), -100, 100, 1, () => MotionNow().PosY * 100, v => SetMotion(s => s.PosY = v / 100, k => k.PosY = v / 100), v => Signed(v, " %"), tip, key: true);
        AddSlider(part, L.T("Größe"), 10, 300, 1, () => MotionNow().Scale * 100, v => SetMotion(s => s.Scale = v / 100, k => k.Scale = v / 100), v => $"{v:0} %", tip, key: true);
        AddSlider(part, L.T("Drehung"), -180, 180, 1, () => MotionNow().Rotation, v => SetMotion(s => s.Rotation = v, k => k.Rotation = v), v => Signed(v, "°"), tip, key: true);
        AddSlider(part, L.T("Deckkraft"), 0, 100, 1, () => MotionNow().Opacity * 100, v => SetMotion(s => s.Opacity = v / 100, k => k.Opacity = v / 100), v => $"{v:0} %", tip, key: true);
        var level = AddSlider(part, L.T("Pegel"), -24, 12, 1, () => MotionNow().VolumeDb, v => SetMotion(_ => { }, k => k.VolumeDb = v), Decibel, L.T("Nur mit Keyframe: zusätzlicher Pegel an dieser Stelle"), key: true);
        _fxRefresh.Add(() => level.IsEnabled = FxSegment is { Keys.Count: > 0 });

        var add = FxButton(L.T("Keyframe setzen"), (_, _) => AddKeyframe(), L.T("Speichert die Werte an der Abspielposition; dazwischen bewegt sich das Bild von einem zum nächsten."));
        _fxKeyClear = FxButton(L.T("Löschen"), (_, _) => Change(_ =>
        {
            if (FxSegment is not { Keys.Count: > 0 } s) return false;
            var now = s.ValuesAt(FxTime(s));
            (s.PosX, s.PosY, s.Scale, s.Rotation, s.Opacity) = (now.PosX, now.PosY, now.Scale, now.Rotation, now.Opacity);
            s.Keys.Clear();
            return true;
        }), L.T("Alle Keyframes löschen; die Werte an der Abspielposition bleiben."), remove: true);
        var both = new UniformGrid { Columns = 2, Margin = new Thickness(-4, 8, -4, 4) };
        add.Margin = _fxKeyClear.Margin = new Thickness(4, 0, 4, 0);
        both.Children.Add(add);
        both.Children.Add(_fxKeyClear);
        part.Children.Add(both);
        Line(part);
        var course = AddChoice(part, L.T("Verlauf"), [("even", L.T("Gleichmäßig")), ("soft", L.T("Weich"))], () => FxSegment?.Smooth == true ? "soft" : "even", v => { if (FxSegment is { } s) s.Smooth = v == "soft"; }, L.T("Weich: Die Bewegung läuft an jedem Keyframe sanft an und aus."));
        _fxRefresh.Add(() => course.IsEnabled = FxSegment is { Keys.Count: > 1 });
        _fxRefresh.Add(() => _fxKeyClear.IsEnabled = FxSegment is { Keys.Count: > 0 });
    }

    /// <summary>The diamond beside a value: filled if there is a keyframe at the playhead. A click sets it or takes it away.</summary>
    private ToggleButton KeySign(string label)
    {
        var shape = new System.Windows.Shapes.Path { Data = Geometry.Parse("M5.5,0.7 L10.3,5.5 L5.5,10.3 L0.7,5.5 Z"), StrokeThickness = 1.3, Width = 11, Height = 11, StrokeLineJoin = PenLineJoin.Round };
        var sign = new ToggleButton { Style = Res("EdIconCheck"), Width = 20, Height = 24, Margin = new Thickness(6, 0, -5, 0), Content = shape, ToolTip = L.T("Keyframe an der Abspielposition setzen oder entfernen. Er hält alle Werte dieser Seite.") };
        System.Windows.Automation.AutomationProperties.SetName(sign, L.F("Keyframe {0}", label));
        sign.Click += (_, _) =>
        {
            if (FxSegment is not { } s) return;
            if (KeyHere(s) is { } key) Change(_ =>
            {
                if (s.Keys.Count == 1) (s.PosX, s.PosY, s.Scale, s.Rotation, s.Opacity) = (key.PosX, key.PosY, key.Scale, key.Rotation, key.Opacity);
                return s.Keys.Remove(key);
            });
            else AddKeyframe();
            LoadInspector();
        };
        _fxRefresh.Add(() =>
        {
            bool on = FxSegment is { } s && KeyHere(s) != null;
            sign.IsChecked = on;
            shape.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, on ? "AccentBrush" : "MutedBrush");
            if (on) shape.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "AccentBrush");
            else shape.Fill = Brushes.Transparent;
        });
        return sign;
    }

    // ------------------------------------------------------------------ speed

    private void BuildSpeedPage(StackPanel page)
    {
        Section(page, L.T("Tempo"));
        var part = SegmentPart(page);
        void Set(double speed) { foreach (var s in SelectedLive()) { s.Speed = speed; s.Curve = []; s.ResetRamp(); } }
        SpeedChoice = AddChoice(part, "", [("0.25", "25 %"), ("0.5", "50 %"), ("1", "100 %"), ("2", "200 %"), ("4", "400 %")], () => FxSegment is { HasCurve: true } ? "" : (FxSegment?.Speed ?? 1).ToString("0.##", Inv), v => Set(double.Parse(v, Inv)));
        AddSlider(part, L.T("Genau"), 25, 400, 5, () => (FxSegment?.Speed ?? 1) * 100, v => Set(v / 100), v => $"{v:0} %", L.T("Unter 100 % läuft das Segment langsamer, darüber schneller."));
        AddSwitch(part, L.T("Weiche Zeitlupe"), () => FxSegment?.Ramp ?? false, v => { foreach (var s in SelectedLive()) { s.Ramp = v; s.ResetRamp(); } },
            L.T("Das Tempo ändert sich am Anfang und am Ende des Segments sanft statt auf einen Schlag."));
        _rampRow = (FrameworkElement)part.Children[^1];
        _fxRefresh.Add(() => _rampRow.IsEnabled = FxSegment is { HasCurve: false } s && Math.Abs(s.Speed - 1) > 0.001);
        var clear = FxButton(L.T("Zurücksetzen"), (_, _) => Change(_ => { if (FxSegment is not { Curve.Count: > 0 } s) return false; (s.Curve, s.Speed) = ([], 1); return true; }), L.T("Entfernt die Kurve, der Clip läuft wieder mit 100 %."));
        (clear.Style, clear.Height, clear.MinHeight, clear.Width, clear.FontSize, clear.Padding, clear.Margin) = (Res("EdIconBtn"), 22, 0, double.NaN, 13, new Thickness(6, 0, 0, 0), new Thickness(0, 0, 0, 2));
        clear.FontFamily = (FontFamily)FindResource("UiFont");
        clear.Foreground = (Brush)FindResource("MutedBrush");
        Section(part, L.T("Tempokurve"), clear);
        var curve = new SpeedCurve { ToolTip = L.T("Klick setzt einen Punkt, Ziehen ändert das Tempo an dieser Stelle, Rechtsklick entfernt ihn. Oben ist schnell, unten langsam, die Linie in der Mitte sind 100 %.") };
        System.Windows.Automation.AutomationProperties.SetName(curve, L.T("Tempokurve"));
        curve.Grabbed += OnSliderGrabbed;
        curve.Changed += () => { Timeline.Redraw(); LoadInspector(); };
        curve.Released += () => { OnSliderReleased(); SaveDraft(); };
        part.Children.Add(curve);
        _fxRefresh.Add(() => { curve.Show(FxSegment, Timeline.Position); curve.IsEnabled = FxSegment is { Reverse: false, Freeze: false }; clear.Visibility = FxSegment is { Curve.Count: > 0 } ? Visibility.Visible : Visibility.Hidden; });
        Line(part);
        AddSwitch(part, L.T("Rückwärts abspielen"), () => FxSegment?.Reverse ?? false, v => { if (FxSegment is { } s) { s.Reverse = v; if (v) s.Freeze = false; } },
            L.T("Bild und Ton laufen im fertigen Clip rückwärts. Die Vorschau spielt vorwärts."));
        AddSwitch(part, L.T("Standbild"), () => FxSegment?.Freeze ?? false, v => { if (FxSegment is { } s) { s.Freeze = v; if (v) s.Reverse = false; } },
            L.T("Das erste Bild des Segments bleibt stehen, der Ton schweigt."));
    }

    // ------------------------------------------------------------------ sound

    private void BuildSoundPage(StackPanel page)
    {
        Section(page, L.T("Clip"));
        var part = SegmentPart(page);
        AddSlider(part, L.T("Lautstärke"), -24, 12, 1, () => FxSegment?.Volume ?? 0, v => { foreach (var s in SelectedLive()) s.Volume = v; }, Decibel, L.T("Lautstärke der gewählten Segmente"));

        _channelButton = new Button { Style = Res("EdIconBtn"), Width = double.NaN, Height = 22, FontFamily = (FontFamily)FindResource("UiFont"), FontSize = 13, Foreground = (Brush)FindResource("MutedBrush"), Margin = new Thickness(0, 0, -6, 2), Padding = new Thickness(6, 0, 6, 0),
            ToolTip = L.T("Links oder Rechts spielt nur diesen Kanal auf beiden Seiten, Mono mischt beide. So lässt sich eine einseitige Aufnahme zu Stereo machen.") };
        _channelButton.Click += (_, _) => ShowChannels();
        var heading = Section(page, L.T("Spuren"), _channelButton);
        _trackRows = new StackPanel();
        page.Children.Add(_trackRows);
        _fxRefresh.Add(() =>
        {
            heading.ToolTip = TrackTip();
            var kinds = _edit!.Tracks.Take(Timeline.Waves.Count).Select(t => t.Channels).Distinct().ToList();
            _channelButton.Visibility = kinds.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            _channelButton.Content = new TextBlock { Margin = new Thickness(6, 0, 6, 0), Text = L.F("Kanäle: {0}", kinds.Count == 1 ? ChannelKinds.First(k => k.Tag == kinds[0]).Text : L.T("gemischt")) };
        });

        string tip = L.T("Wirkt auf alle eingeschalteten Spuren im fertigen Clip, nicht in der Vorschau.");
        Section(page, L.T("Verbessern")).ToolTip = tip;
        AddSlider(page, L.T("Rauschen"), 0, 100, 5, () => _edit!.Audio.Noise, v => _edit!.Audio.Noise = v, v => v < 1 ? L.T("Aus") : $"{v:0} %", L.T("Zieht gleichmäßiges Rauschen (Lüfter, Rauschen) ab. Zu viel klingt dumpf."));
        AddSwitch(page, L.T("Normalisieren"), () => _edit!.Audio.Normalize, v => _edit!.Audio.Normalize = v, L.T("Hebt jede Tonspur so an, dass die lauteste Stelle den Zielpegel erreicht."));
        var peak = AddSlider(page, L.T("Zielpegel"), -12, 0, 1, () => _edit!.Audio.NormalizeDb, v => _edit!.Audio.NormalizeDb = v, Decibel);
        _fxRefresh.Add(() => ((FrameworkElement)peak.Parent).Visibility = _edit!.Audio.Normalize ? Visibility.Visible : Visibility.Collapsed);
        AddSwitch(page, L.T("Kompressor"), () => _edit!.Audio.Compressor, v => _edit!.Audio.Compressor = v, L.T("Macht leise Stellen lauter und laute leiser (Verhältnis 3:1)."));
        AddSwitch(page, L.T("Limiter"), () => _edit!.Audio.Limiter, v => _edit!.Audio.Limiter = v, L.T("Hält den Ton unter −1 dB, damit nichts übersteuert."));
        AddSwitch(page, L.T("Musik leiser"), () => _edit!.Audio.Duck, v => _edit!.Audio.Duck = v, L.T("Senkt die Musik, solange jemand spricht. Das hörst du auch in der Vorschau."));
    }

    private static (string Tag, string Text)[] ChannelKinds => [("", L.T("Stereo")), ("left", L.T("Links")), ("right", L.T("Rechts")), ("mix", L.T("Mono"))];

    /// <summary>Per track: both channels, only one of them, or mixed.</summary>
    private void ShowChannels()
    {
        if (_edit == null || _channelButton == null) return;
        var menu = new ContextMenu();
        for (int i = 0; i < Math.Min(_edit.Tracks.Count, Timeline.Waves.Count); i++)
        {
            int index = i;
            var track = new MenuItem { Header = Timeline.Waves[i].Name };
            foreach (var (tag, text) in ChannelKinds)
            {
                var item = new MenuItem { Header = text, IsChecked = _edit.Tracks[i].Channels == tag };
                item.Click += (_, _) => Change(p => { p.Tracks[index].Channels = tag; return true; });
                track.Items.Add(item);
            }
            menu.Items.Add(track);
        }
        DropDown.Attach(menu, _channelButton, "Below");
        menu.IsOpen = true;
    }

    private string TrackTip() => Timeline.Waves.Count switch
    {
        0 => L.T("Dieses Video hat keine Tonspur."),
        1 => L.T("Lautstärke der ganzen Spur. Zusätzlich lässt sich jedes Segment einzeln anpassen."),
        _ => L.T("Du hörst alle eingeschalteten Spuren zusammen. Ist der Mix an, hörst du nur ihn, denn er enthält die anderen schon. Der fertige Clip enthält alle eingeschalteten Spuren."),
    };

    private List<Action> _trackRefresh = [];

    /// <summary>Volume per audio track; M and S are at the track in the timeline.</summary>
    private void BuildTrackRows()
    {
        if (_trackRows == null) return;
        var (page, pages) = (_fxRefresh, _fxPages[EditSoundPage]);
        foreach (var old in _trackRefresh) pages.Remove(old);
        _trackRows.Children.Clear();
        _fxRefresh = _trackRefresh = [];
        for (int i = 0; _edit != null && i < Math.Min(Timeline.Waves.Count, _edit.Tracks.Count); i++)
        {
            int index = i;
            EditTrack? Track() => index < _edit!.Tracks.Count ? _edit.Tracks[index] : null;
            var range = AddSlider(_trackRows, Timeline.Waves[i].Name, -24, 12, 1, () => Track()?.Gain ?? 0, v => { if (Track() is { } t) t.Gain = v; }, Decibel, height: 29);
            _fxRefresh.Add(() => ((FrameworkElement)range.Parent).IsEnabled = Track() is { Mute: false, Locked: false });
        }
        var music = AddSlider(_trackRows, L.T("Musik"), -24, 12, 1, () => _edit?.MusicTrack.Gain ?? 0, v => _edit!.MusicTrack.Gain = v, Decibel, height: 29);
        _fxRefresh.Add(() =>
        {
            var row = (FrameworkElement)music.Parent;
            row.Visibility = _edit?.Sounds.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            row.IsEnabled = _edit?.MusicTrack is { Mute: false, Locked: false };
        });
        pages.AddRange(_trackRefresh);
        _fxRefresh = page;
        RefreshInspector();
    }

    // ------------------------------------------------------------------ color

    private void BuildColorPage(StackPanel page)
    {
        Section(page, L.T("Farbe"), Muted(L.T("ganzes Video")));
        void Add(string label, double min, double max, double tick, Func<EditColor, double> get, Action<EditColor, double> set, Func<double, string> format, string? tip = null)
        {
            AddSlider(page, label, min, max, tick, () => get(_edit!.Color), v => { set(_edit!.Color, v); _edit.Color.Look = ""; }, format, tip, height: 21);
        }
        Add(L.T("Belichtung"), -3, 3, 0.1, c => c.Exposure, (c, v) => c.Exposure = v, v => Signed(v, " EV"));
        Add(L.T("Kontrast"), -100, 100, 1, c => c.Contrast, (c, v) => c.Contrast = v, v => Signed(v));
        Add(L.T("Lichter"), -100, 100, 1, c => c.Highlights, (c, v) => c.Highlights = v, v => Signed(v));
        Add(L.T("Tiefen"), -100, 100, 1, c => c.Shadows, (c, v) => c.Shadows = v, v => Signed(v));
        Add(L.T("Weiß"), -100, 100, 1, c => c.Whites, (c, v) => c.Whites = v, v => Signed(v));
        Add(L.T("Schwarz"), -100, 100, 1, c => c.Blacks, (c, v) => c.Blacks = v, v => Signed(v));
        Add(L.T("Temperatur"), -100, 100, 1, c => c.Temperature, (c, v) => c.Temperature = v, v => Signed(v), L.T("Minus = kühler (blau), Plus = wärmer (gelb)"));
        Add(L.T("Tönung"), -100, 100, 1, c => c.Tint, (c, v) => c.Tint = v, v => Signed(v), L.T("Minus = grün, Plus = magenta"));
        Add(L.T("Sättigung"), 0, 200, 1, c => c.Saturation, (c, v) => c.Saturation = v, v => $"{v:0} %");
        Add(L.T("Dynamik"), -100, 100, 1, c => c.Vibrance, (c, v) => c.Vibrance = v, v => Signed(v), L.T("Hebt blasse Farben an, ohne kräftige zu übersteuern"));
        Add(L.T("Verblassen"), 0, 100, 1, c => c.Fade, (c, v) => c.Fade = v, v => $"{v:0}");
        Add(L.T("Schärfen"), 0, 100, 1, c => c.Sharpen, (c, v) => c.Sharpen = v, v => $"{v:0}");
        Add(L.T("Vignette"), -100, 100, 1, c => c.Vignette, (c, v) => c.Vignette = v, v => Signed(v), L.T("Plus = dunkle Ränder, Minus = helle Ränder"));
        Line(page);
        _fxPreviewSwitch = new CheckBox { Style = Res("Switch"), IsChecked = true, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
        System.Windows.Automation.AutomationProperties.SetName(_fxPreviewSwitch, L.T("Effekt-Vorschau"));
        _fxPreviewSwitch.Click += (_, _) => { ApplyLiveFx(); RequestFxPreview(); };
        var reset = FxButton(L.T("Zurücksetzen"), (_, _) => Change(p => { if (!p.Color.Active) return false; p.Color.Reset(); return true; }));
        _fxRefresh.Add(() => reset.IsEnabled = _edit!.Color.Active);
        reset.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(reset, Dock.Right);
        page.Children.Add(new DockPanel
        {
            LastChildFill = false, Height = 32, Background = Brushes.Transparent, ToolTip = L.T("Vorschau: Beim Abspielen eine Näherung der Farbe und Bewegung. Das Standbild bei Pause und der Export rechnen genau."),
            Children = { reset, new TextBlock { Text = L.T("Vorschau"), Style = Res("EdLabel") }, _fxPreviewSwitch },
        });
    }

    // ------------------------------------------------------------------ which page is shown

    private RadioButton[] InspectorTabs => [TabPicture, TabMotion, TabSpeed, TabSound, TabColor, TabTitle];
    private StackPanel[] InspectorPages => [EditPicturePage, EditMotionPage, EditSpeedPage, EditSoundPage, EditColorPage, EditTitlePage];
    private RadioButton? _clipTab;  // the page that comes back after a text was selected

    private void OnInspectorTab(object sender, RoutedEventArgs e)
    {
        if (ExportRoot == null) return;  // the window is still being built
        if (sender != TabTitle) _clipTab = (RadioButton)sender;
        for (int i = 0; i < InspectorTabs.Length; i++) InspectorPages[i].Visibility = InspectorTabs[i].IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        InspectorScroll.ScrollToTop();
        RefreshInspector();
    }

    /// <summary>A selected text or effect shows only its own page, otherwise the pages of the clip are there.</summary>
    private void ShowInspectorTabs()
    {
        bool title = Timeline.SelectedBar != null;
        if (title) TabTitle.Content = Timeline.SelectedBar is EditEffect ? L.T("Effekt") : Timeline.SelectedBar is EditPicture p ? (p.Shape != "" ? L.T("Form") : L.T("Bild##zweite Spur")) : Timeline.SelectedBar is EditSound ? L.T("Ton") : L.T("Text");
        if (title == (TabTitle.Visibility == Visibility.Visible)) return;
        foreach (var tab in InspectorTabs) tab.Visibility = title == (tab == TabTitle) ? Visibility.Visible : Visibility.Collapsed;
        (title ? TabTitle : _clipTab ?? TabPicture).IsChecked = true;
    }

    /// <summary>Reads the draft back into the visible page; the others follow when they are opened.</summary>
    private void RefreshInspector()
    {
        if (_edit == null) return;
        bool before = _edLoading;
        _edLoading = true;
        try
        {
            bool live = FxSegment != null;
            foreach (var part in _segmentParts) part.IsEnabled = live;
            foreach (var (page, refresh) in _fxPages)
                if (page.Visibility == Visibility.Visible)
                    foreach (var action in refresh) action();
        }
        finally { _edLoading = before; }
    }

    private void OnInspectorResize(object sender, DragDeltaEventArgs e) =>
        EditInspector.Width = Math.Clamp(EditInspector.ActualWidth - e.HorizontalChange, 300, 460);
}
