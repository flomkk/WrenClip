// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace WrenClip.Settings;

// Export window of the edit view: presets on the left, everything that can be set on the right.
// The UI only fills EditProject and EditProject.Output; the model computes the rest (EditOutput.Apply, EditProject.TargetBitrate)
// and the core carries it out.
public partial class MainWindow
{
    private bool _presetsBuilt;
    private bool _presetCrop;  // the 9:16 crop came from the portrait preset, not from the user
    private StackPanel _presetTiles = null!;
    private Panel RangeChoice = null!, ModeChoice = null!, ContainerChoice = null!, CodecChoice = null!, QualityChoice = null!, HeightChoice = null!;
    private Panel _fpsChoice = null!, _gifSizeChoice = null!, _gifFpsChoice = null!;
    private TextBox ExportNameBox = null!, _bitrateBox = null!, _targetBox = null!;
    private ComboBox _audioChoice = null!;
    private CheckBox KeepOriginal = null!, _mixSwitch = null!;
    private Button _exportGo = null!;
    private TextBlock ExportInfo = null!;
    private readonly List<FrameworkElement> _gifRows = [], _videoRows = [], _encodeRows = [], _pictureRows = [];  // shown or usable depending on the preset
    private string _sourceInfo = "";  // "2560 × 1440, 60 fps"

    private bool ExportOpen => ExportRoot.Visibility == Visibility.Visible;

    private void OnExportButton(object sender, RoutedEventArgs e)
    {
        if (_export != null || _exporting != null) CancelExport();
        else OpenExport();
    }

    private void OpenExport()
    {
        if (_edit == null || ExportOpen) return;
        PausePlayback();
        InitExportPresets();
        LoadInspector();
        ExportBox.MaxHeight = Math.Max(400, ActualHeight - 80);
        ExportRoot.Visibility = Visibility.Visible;
        _exportGo.Focus();
    }

    private void CloseExport()
    {
        if (!ExportOpen) return;
        PlayerView.Focus();  // a field being typed in applies its value on leaving
        ExportRoot.Visibility = Visibility.Collapsed;
    }

    private void OnExportShade(object sender, MouseButtonEventArgs e) => CloseExport();

    /// <summary>Starts the export; the window only closes if nothing was in the way.</summary>
    private void OnExportGo(object sender, RoutedEventArgs e)
    {
        PlayerView.Focus();
        OnExport(sender, e);
        if (_exporting != null) CloseExport();
    }

    /// <summary>Builds the window once.</summary>
    private void InitExportPresets()
    {
        if (_presetsBuilt) return;
        _presetsBuilt = true;
        KeyboardNavigation.SetDirectionalNavigation(ExportContent, KeyboardNavigationMode.Contained);

        // foot
        ExportInfo = Muted();
        ExportInfo.TextTrimming = TextTrimming.CharacterEllipsis;
        var cancel = new Button { Style = Res("Btn"), Content = L.T("Abbrechen"), Height = 34, MinHeight = 34, Margin = new Thickness(12, 0, 8, 0) };
        cancel.Click += (_, _) => CloseExport();
        _exportGo = new Button { Style = Res("BtnPrimary"), Height = 34, MinHeight = 34, Padding = new Thickness(18, 0, 18, 0) };
        _exportGo.Click += OnExportGo;
        DockPanel.SetDock(_exportGo, Dock.Right);
        DockPanel.SetDock(cancel, Dock.Right);
        var foot = new DockPanel { Height = 62, Margin = new Thickness(24, 0, 20, 0), Children = { _exportGo, cancel, ExportInfo } };
        DockPanel.SetDock(foot, Dock.Bottom);
        ExportContent.Children.Add(foot);

        // head
        var close = new Button { Style = Res("BtnIcon"), Content = "\uE8BB", FontSize = 12, Width = 32, Height = 32, MinHeight = 32, ToolTip = L.T("Schließen (Esc)") };
        close.Click += (_, _) => CloseExport();
        DockPanel.SetDock(close, Dock.Right);
        var head = new DockPanel { Height = 56, Margin = new Thickness(24, 0, 14, 0), Children = { close, new TextBlock { Text = L.T("Exportieren"), FontSize = 18, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center } } };
        DockPanel.SetDock(head, Dock.Top);
        ExportContent.Children.Add(head);

        // presets
        _presetTiles = new StackPanel { Width = 224, Margin = new Thickness(24, 2, 0, 0) };
        foreach (var (id, name, tip) in EditOutput.Presets)
        {
            var tile = new ToggleButton { Style = Res("EdPreset"), Content = name, Uid = id, ToolTip = tip };
            tile.Click += (_, _) => ApplyPreset(id);
            _presetTiles.Children.Add(tile);
        }
        var left = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false, Content = _presetTiles };
        DockPanel.SetDock(left, Dock.Left);
        ExportContent.Children.Add(left);

        // details
        var rows = new StackPanel { Margin = new Thickness(28, 0, 24, 0) };
        ExportContent.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false, Content = rows });
        ExportNameBox = new TextBox { Style = Res("EdInput"), Width = 300 };
        System.Windows.Automation.AutomationProperties.SetName(ExportNameBox, L.T("Name des neuen Clips"));
        ExportNameBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; OnExportGo(ExportNameBox, e); } };
        ExportRow(rows, L.T("Name##Clip"), ExportNameBox);
        RangeChoice = ExportChoice(rows, L.T("Bereich"), [("all", L.T("Ganzes Video")), ("range", L.T("In bis Out"))], v => Change(p => { p.RangeOnly = v == "range"; return true; }));
        ModeChoice = ExportChoice(rows, L.T("Verfahren"), [("copy", L.T("Verlustfrei")), ("encode", L.T("Bildgenau"))], v => Change(p => { p.Mode = v; return true; }), _videoRows);
        ContainerChoice = ExportChoice(rows, L.T("Dateiformat"), [("mkv", "MKV"), ("mp4", "MP4")], v => Change(p => { p.Container = v; return true; }), _videoRows, _pictureRows);
        CodecChoice = ExportChoice(rows, "Codec", [("h264", "H.264"), ("hevc", "HEVC")], v => Change(p => { p.Codec = v; return true; }), _videoRows, _encodeRows, _pictureRows);
        HeightChoice = ExportChoice(rows, L.T("Auflösung"), [("0", "Original"), ("1080", "1080p"), ("720", "720p")], v => Change(p => { p.MaxHeight = int.Parse(v, Inv); return true; }), _videoRows, _pictureRows);
        ((FrameworkElement)rows.Children[^1]).ToolTip = L.T("Kleinere Videos lassen sich leichter verschicken. Vergrößert wird nie.");
        _fpsChoice = ExportChoice(rows, L.T("Bildrate"), [("0", "Original"), ("30", "30"), ("60", "60")], v => ChangeOutput(o => o.Fps = int.Parse(v, Inv)), _videoRows, _pictureRows);
        QualityChoice = ExportChoice(rows, L.T("Qualität"), [("0", L.T("Hoch")), ("1", L.T("Mittel")), ("2", L.T("Klein"))], v => Change(p => { p.Quality = int.Parse(v, Inv); return true; }), _videoRows, _encodeRows, _pictureRows);

        _targetBox = NumberField(L.T("Zielgröße in MB; 0 = nach Qualität. Die Bitrate wird aus der Länge berechnet."), L.T("Zielgröße in MB"), text =>
        {
            double.TryParse(text.Replace("MB", "").Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double mb);
            mb = Math.Clamp(mb, 0, 2000);
            if (Math.Abs(mb - _edit!.Output.TargetMb) > 0.01) ChangeOutput(o => { o.TargetMb = mb; if (mb > 0) o.BitrateKbps = 0; });
        });
        _bitrateBox = NumberField(L.T("Ziel-Bitrate des Bildes in kbit/s; leer oder 0 = automatisch (Qualität)"), L.T("Bitrate in kbit/s"), text =>
        {
            int.TryParse(text.Replace("kbit/s", "").Trim(), out int kbps);
            kbps = Math.Clamp(kbps, 0, 100000);
            if (kbps != _edit!.Output.BitrateKbps && !(kbps == 0 && _edit.Output.TargetMb > 0)) ChangeOutput(o => { o.BitrateKbps = kbps; if (kbps > 0) o.TargetMb = 0; });
        });
        _targetBox.Width = 90;
        (_bitrateBox.Width, _bitrateBox.Margin) = (150, new Thickness(8, 0, 0, 0));
        _videoRows.Add(_bitrateBox);
        ExportRow(rows, L.T("Zielgröße"), new StackPanel { Orientation = Orientation.Horizontal, Children = { _targetBox, _bitrateBox } }, _pictureRows);  // the target size also exists for a GIF

        _gifSizeChoice = ExportChoice(rows, L.T("Breite"), [("320", "320"), ("480", "480"), ("640", "640"), ("800", "800")], v => Change(p => { p.Output.GifSize = int.Parse(v, Inv); return true; }), _gifRows);
        ((FrameworkElement)rows.Children[^1]).ToolTip = L.T("Längere Seite in Pixeln");
        _gifFpsChoice = ExportChoice(rows, L.T("Bilder pro Sekunde"), [("10", "10"), ("15", "15"), ("20", "20"), ("25", "25")], v => Change(p => { p.Output.GifFps = int.Parse(v, Inv); return true; }), _gifRows);

        _audioChoice = new ComboBox { Width = 120, Height = 30, MinHeight = 30, ItemsSource = new[] { 96, 128, 192, 256 }.Select(k => L.F("{0} kbit/s", k)).ToArray() };
        System.Windows.Automation.AutomationProperties.SetName(_audioChoice, L.T("Ton"));
        _audioChoice.SelectionChanged += (_, _) => { if (!_edLoading && _audioChoice.SelectedItem is string text) ChangeOutput(o => o.AudioKbps = int.Parse(text.Split(' ')[0], Inv)); };
        _mixSwitch = new CheckBox { Style = Res("Switch"), VerticalAlignment = VerticalAlignment.Center };
        System.Windows.Automation.AutomationProperties.SetName(_mixSwitch, L.T("Spuren mischen"));
        _mixSwitch.Click += (_, _) => Change(p => { p.Output.MixTracks = _mixSwitch.IsChecked == true; return true; });
        var mix = new TextBlock { Text = L.T("Spuren mischen"), Style = Res("EdLabel"), Margin = new Thickness(0, 0, 10, 0), ToolTip = L.T("Eine Tonspur statt mehrerer: spart Datenrate, wichtig für Discord-Größenlimits.") };
        _audioChoice.Margin = new Thickness(16, 0, 0, 0);
        ExportRow(rows, L.T("Ton"), new StackPanel { Orientation = Orientation.Horizontal, Children = { mix, _mixSwitch, _audioChoice } }, _videoRows);

        KeepOriginal = new CheckBox { Style = Res("Switch"), IsChecked = true };
        KeepOriginal.Checked += OnKeepOriginal;
        KeepOriginal.Unchecked += OnKeepOriginal;
        System.Windows.Automation.AutomationProperties.SetName(KeepOriginal, L.T("Original behalten"));
        ExportRow(rows, L.T("Original behalten"), KeepOriginal, _videoRows).ToolTip = L.T("Ausgeschaltet: Der bearbeitete Clip ersetzt das Original. Das Original kommt nach einer Rückfrage in den Papierkorb.");
    }

    private DockPanel ExportRow(Panel rows, string label, FrameworkElement control, params List<FrameworkElement>[] groups)
    {
        var row = OptionRow(rows, label, control, height: 38);
        foreach (var group in groups) group.Add(row);
        return row;
    }

    private Panel ExportChoice(Panel rows, string label, (string Tag, string Text)[] items, Action<string> set, params List<FrameworkElement>[] groups)
    {
        var panel = Segments(items, out var box);
        foreach (var radio in Choices(panel)) radio.Checked += (_, _) => { if (!_edLoading && _edit != null) set((string)radio.Tag); };
        ExportRow(rows, label, box, groups);
        return panel;
    }

    /// <summary>Number box: applies on leaving it or with Enter.</summary>
    private TextBox NumberField(string tip, string name, Action<string> commit)
    {
        var box = new TextBox { Style = Res("EdInput"), ToolTip = tip };
        System.Windows.Automation.AutomationProperties.SetName(box, name);
        box.GotKeyboardFocus += (_, _) => { if (!double.TryParse(box.Text.Split(' ')[0], NumberStyles.Float, CultureInfo.CurrentCulture, out double v) || v == 0) box.Clear(); else box.SelectAll(); };
        box.LostKeyboardFocus += (_, _) => { if (_edit != null) commit(box.Text); RefreshExportState(); };
        box.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; _exportGo.Focus(); } };
        return box;
    }

    /// <summary>Own change: the preset then no longer counts as chosen.</summary>
    private void ChangeOutput(Action<EditOutput> change)
    {
        Change(p => { change(p.Output); p.Output.Preset = "custom"; if (p.Output.TargetMb > 0 || p.Output.BitrateKbps > 0 || p.Output.Fps > 0 || p.Output.AudioOnly) p.Mode = "encode"; return true; });
    }

    private void ApplyPreset(string id)
    {
        if (_edit == null) return;
        string before = _edit.Output.Preset;
        Change(p =>
        {
            string? aspect = EditOutput.Apply(p, id);
            // The portrait preset brings its crop and takes it away again; a crop chosen under "Picture" stays. Never crop to 16:9 without asking (21:9)
            if (aspect != null)
            {
                _presetCrop = p.Aspect != aspect || _presetCrop;
                SetAspect(p, aspect);
            }
            else if ((before == "vertical" || _presetCrop) && id != "audio")
            {
                if (p.Aspect == "9:16") SetAspect(p, "source");
                _presetCrop = false;
            }
            return true;
        });
    }

    /// <summary>Fills the controls from the draft; called by LoadInspector.</summary>
    private void RefreshExportState()
    {
        InitExportPresets();
        if (_edit == null) return;
        bool before = _edLoading;
        _edLoading = true;
        var o = _edit.Output;
        var part = _edit.ForExport();  // null: nothing lies between In and Out
        var output = part ?? _edit;
        Choose(RangeChoice, _edit.HasRange && _edit.RangeOnly ? "range" : "all");
        foreach (var button in Choices(RangeChoice)) button.IsEnabled = (string)button.Tag == "all" || _edit.HasRange;
        ((FrameworkElement)((FrameworkElement)RangeChoice.Parent).Parent).ToolTip = _edit.HasRange ? null : L.T("Setz In (I) und Out (O) in der Zeitleiste, um nur einen Teil zu exportieren.");
        Choose(HeightChoice, _edit.MaxHeight.ToString(Inv));
        Choose(ContainerChoice, _edit.Container);
        Choose(CodecChoice, _edit.Codec);
        Choose(QualityChoice, _edit.Quality.ToString(Inv));
        Choose(ModeChoice, output.WillEncode ? "encode" : "copy");
        foreach (var button in Choices(ModeChoice)) button.IsEnabled = (string)button.Tag == "encode" || !output.NeedsEncode;
        ((FrameworkElement)((FrameworkElement)ModeChoice.Parent).Parent).ToolTip =
            output.NeedsEncode ? L.T("Effekte, Lücken, Bildausschnitt oder eine kleinere Auflösung brauchen eine Neukodierung.")
            : output.WillEncode ? L.T("Schneidet auf das Bild genau. Dauert länger, weil das Video neu kodiert wird.")
            : L.T("In Sekunden fertig und ohne Qualitätsverlust. Der Anfang jedes Segments rastet bis zu einige Sekunden früher ein.");
        Choose(_fpsChoice, ((int)Math.Round(o.Fps)).ToString(Inv));
        _audioChoice.SelectedItem = L.F("{0} kbit/s", o.AudioKbps);
        _mixSwitch.IsChecked = o.MixTracks;
        double length = Math.Max(1, output.OutputLength);
        int calculated = o.BitrateKbps == 0 && o.TargetMb > 0 ? _edit.TargetBitrate(length) : 0;
        if (!_bitrateBox.IsKeyboardFocused)
            _bitrateBox.Text = o.BitrateKbps > 0 ? $"{o.BitrateKbps} kbit/s" : calculated > 0 ? L.F("{0} kbit/s", calculated) : L.T("Automatisch");
        if (!_targetBox.IsKeyboardFocused) _targetBox.Text = o.TargetMb > 0 ? $"{o.TargetMb:0.#} MB" : L.T("Aus");
        foreach (var tile in _presetTiles.Children.OfType<ToggleButton>())
        {
            tile.IsChecked = tile.Uid == o.Preset;
            tile.Tag = PresetLine(tile.Uid);
        }
        Choose(_gifSizeChoice, o.GifSize.ToString(Inv));
        Choose(_gifFpsChoice, o.GifFps.ToString(Inv));
        foreach (var row in _gifRows) row.Visibility = o.Gif ? Visibility.Visible : Visibility.Collapsed;  // a GIF never replaces the clip and has no sound
        foreach (var row in _videoRows) row.Visibility = o.Gif ? Visibility.Collapsed : Visibility.Visible;
        foreach (var row in _pictureRows) row.IsEnabled = !o.AudioOnly && (output.WillEncode || !_encodeRows.Contains(row));
        _exportGo.Content = o.Gif ? L.T("GIF erstellen") : L.T("Exportieren");
        ExportInfo.Text = ExportSummary(part, output, calculated);
        RefreshExportName();
        _edLoading = before;
    }

    /// <summary>What a preset does, in a few words; the whole sentence is its tooltip.</summary>
    private string PresetLine(string id) => id switch
    {
        "youtube" => L.T("1080p, 60 Bilder"),
        "discord25" => L.T("höchstens 25 MB"),
        "discord10" => L.T("höchstens 10 MB"),
        "vertical" => L.T("9:16 für TikTok und Shorts"),
        "audio" => "M4A",
        "gif" => L.F("bis {0} Sekunden", (int)EditOutput.MaxGifSeconds),
        _ => _sourceInfo.Length > 0 ? _sourceInfo : "Original",
    };

    /// <summary>"0:34 long, at most 25 MB, in Videos\WrenClip". The size is only there if it is certain or the video is copied.</summary>
    private string ExportSummary(EditProject? part, EditProject output, int calculated)
    {
        if (part == null) return L.T("Zwischen In und Out liegt nichts");
        string text = L.F("{0} lang", FormatTime(TimeSpan.FromSeconds(Math.Round(output.OutputLength))));
        var o = output.Output;
        if (o.TargetMb > 0) text += ", " + L.F("höchstens {0:0.#} MB", o.TargetMb);
        else if (!output.WillEncode && _currentRow is { } row && output.Duration > 0) text += ", " + L.F("ca. {0}", RecordingRow.TextOf((long)(row.Size * Math.Min(1, output.OutputLength / output.Duration))));
        string folder = o.Gif ? Core.ScreenshotDir : Path.GetDirectoryName(_currentRow?.FilePath) ?? "";
        string name = Path.GetFileName(folder), above = Path.GetFileName(Path.GetDirectoryName(folder) ?? "");
        text += ", " + L.F("in {0}", above.Length > 0 ? above + "\\" + name : folder);
        if (calculated is > 0 and <= 300) text += ". " + L.T("Der Clip ist dafür sehr lang; die Qualität wird schlecht. Kürzer schneiden hilft.");
        return text;
    }
}
