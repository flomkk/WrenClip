// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace WrenClip.Settings;

// "Export" tab of the edit view: presets (Premiere: Export Settings → Preset) as well as frame rate, target size, bitrate and audio.
// The UI only fills EditProject.Output and the existing fields (resolution, crop, format); the model computes the rest
// (EditOutput.Apply, EditProject.TargetBitrate) and the core carries it out.
public partial class MainWindow
{
    private bool _presetsBuilt;
    private Panel? _presetButtons;
    private TextBlock? _presetHint;
    private Panel? _fpsChoice, _audioChoice;
    private TextBox? _bitrateBox, _targetBox;
    private CheckBox? _audioOnlySwitch;
    private StackPanel? _gifRows;
    private Panel? _gifSizeChoice, _gifFpsChoice;
    private readonly List<UIElement> _videoRows = [];  // does not apply to a GIF and is hidden then

    /// <summary>Builds the controls into the export page once.</summary>
    private void InitExportPresets()
    {
        if (_presetsBuilt || PageExport == null) return;
        _presetsBuilt = true;
        int at = PageExport.Children.IndexOf(ExportNameBox) + 1;

        _presetButtons = ButtonGrid();
        foreach (var (id, name, hint) in EditOutput.Presets)
        {
            var button = new Button { Style = (Style)FindResource("EdBtn"), Content = name, Tag = id, ToolTip = hint, Margin = new Thickness(4, 0, 4, 8), Focusable = false };
            button.Click += (_, _) => ApplyPreset(id);
            _presetButtons.Children.Add(button);
        }
        _presetHint = new TextBlock { Style = (Style)FindResource("EdHint"), Margin = new Thickness(0, 0, 0, 14), TextWrapping = TextWrapping.Wrap };
        var heading = Head(L.T("Voreinstellung"));
        heading.FontSize = 14;
        heading.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        PageExport.Children.Insert(at++, heading);
        PageExport.Children.Insert(at++, _presetButtons);
        PageExport.Children.Insert(at++, _presetHint);
        var line = new Border { Height = 1, Margin = new Thickness(0, 0, 0, 4) };  // separates the presets from the details
        line.SetResourceReference(Border.BackgroundProperty, "StrokeBrush");
        PageExport.Children.Insert(at++, line);

        _gifRows = new StackPanel();
        _gifRows.Children.Add(Head(L.T("Größe (längere Seite)")));
        var gifSize = OutputSegments("OutGifSize", [("320", "320"), ("480", "480"), ("640", "640"), ("800", "800")]);
        _gifSizeChoice = (Panel)gifSize.Child;
        _gifRows.Children.Add(gifSize);
        _gifRows.Children.Add(Head(L.T("Bilder pro Sekunde")));
        var gifFps = OutputSegments("OutGifFps", [("10", "10"), ("15", "15"), ("20", "20"), ("25", "25")]);
        _gifFpsChoice = (Panel)gifFps.Child;
        _gifRows.Children.Add(gifFps);
        PageExport.Children.Insert(at, _gifRows);
        int range = PageExport.Children.OfType<Border>().ToList().FindIndex(b => ReferenceEquals(b.Child, RangeChoice)) is >= 0 and var n
            ? PageExport.Children.IndexOf(PageExport.Children.OfType<Border>().ElementAt(n)) : PageExport.Children.Count;
        for (int i = range + 1; i < PageExport.Children.Count; i++)
            if (!ReferenceEquals(PageExport.Children[i], ExportInfo)) _videoRows.Add(PageExport.Children[i]);

        // Frame rate, target size, bitrate, audio: before the summary at the very bottom
        var rows = new StackPanel();
        rows.Children.Add(Head(L.T("Bildrate")));
        var fps = OutputSegments("OutFps", [(L.T("Quelle"), "0"), ("30", "30"), ("60", "60")]);
        _fpsChoice = (Panel)fps.Child;
        rows.Children.Add(fps);
        rows.Children.Add(Head(L.T("Zielgröße")));
        _targetBox = NumberField(L.T("Zielgröße in MB; 0 = nach Qualität. Die Bitrate wird aus der Länge berechnet."), L.T("Zielgröße in MB"), text =>
        {
            double.TryParse(text.Replace("MB", "").Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double mb);
            mb = Math.Clamp(mb, 0, 2000);
            if (Math.Abs(mb - _edit!.Output.TargetMb) > 0.01) ChangeOutput(o => { o.TargetMb = mb; if (mb > 0) o.BitrateKbps = 0; });
        });
        rows.Children.Add(_targetBox);
        rows.Children.Add(Head(L.T("Bitrate")));
        _bitrateBox = NumberField(L.T("Ziel-Bitrate des Bildes in kbit/s; leer oder 0 = automatisch (Qualität)"), L.T("Bitrate in kbit/s"), text =>
        {
            int.TryParse(text.Replace("kbit/s", "").Trim(), out int kbps);
            kbps = Math.Clamp(kbps, 0, 100000);
            if (kbps != _edit!.Output.BitrateKbps && !(kbps == 0 && _edit.Output.TargetMb > 0)) ChangeOutput(o => { o.BitrateKbps = kbps; if (kbps > 0) o.TargetMb = 0; });
        });
        rows.Children.Add(_bitrateBox);
        rows.Children.Add(Head(L.T("Ton")));
        var audio = OutputSegments("OutAudio", [(L.F("{0} kbit/s", 96), "96"), (L.F("{0} kbit/s", 128), "128"), (L.F("{0} kbit/s", 192), "192"), (L.F("{0} kbit/s", 256), "256")]);
        _audioChoice = (Panel)audio.Child;
        rows.Children.Add(audio);
        _audioOnlySwitch = new CheckBox { Style = (Style)FindResource("Switch") };
        System.Windows.Automation.AutomationProperties.SetName(_audioOnlySwitch, L.T("Nur Ton exportieren"));
        _audioOnlySwitch.Click += (_, _) => ChangeOutput(o => o.AudioOnly = _audioOnlySwitch.IsChecked == true);
        rows.Children.Add(SwitchRow(L.T("Nur Ton exportieren"), _audioOnlySwitch));
        int target = rows.Children.IndexOf(_targetBox);
        for (int i = 0; i < rows.Children.Count; i++)
            if (i != target && i != target - 1) _videoRows.Add(rows.Children[i]);  // the target size also exists for GIF
        PageExport.Children.Insert(PageExport.Children.IndexOf(ExportInfo), rows);
    }

    /// <summary>Segmented control whose choice goes straight into EditProject.Output.</summary>
    private Border OutputSegments(string group, (string Text, string Value)[] items)
    {
        var grid = new UniformGrid { Rows = 1 };
        foreach (var (text, value) in items)
        {
            var button = new RadioButton { GroupName = group, Style = (Style)FindResource("EdSeg"), Content = text, Tag = value };
            button.Checked += (_, _) =>
            {
                if (_edLoading) return;
                int number = int.Parse(value, CultureInfo.InvariantCulture);
                if (group.StartsWith("OutGif", StringComparison.Ordinal)) Change(p => { if (group == "OutGifSize") p.Output.GifSize = number; else p.Output.GifFps = number; return true; });
                else ChangeOutput(o => { if (group == "OutFps") o.Fps = number; else o.AudioKbps = number; });
            };
            grid.Children.Add(button);
        }
        return new Border { Style = (Style)FindResource("EdSegBox"), Child = grid, Margin = new Thickness(0, 0, 0, 14) };
    }

    /// <summary>Number box: applies on leaving it or with Enter.</summary>
    private TextBox NumberField(string tip, string name, Action<string> commit)
    {
        var box = new TextBox { Style = (Style)FindResource("EdInput"), Margin = new Thickness(0, 0, 0, 14), ToolTip = tip };
        System.Windows.Automation.AutomationProperties.SetName(box, name);
        box.GotKeyboardFocus += (_, _) => { if (!double.TryParse(box.Text.Split(' ')[0], NumberStyles.Float, CultureInfo.CurrentCulture, out double v) || v == 0) box.Clear(); else box.SelectAll(); };
        box.LostKeyboardFocus += (_, _) => { if (_edit != null) commit(box.Text); RefreshExportState(); };
        box.KeyDown += (_, e) => { if (e.Key == Key.Enter) PlayerView.Focus(); };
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
        Change(p =>
        {
            string? aspect = EditOutput.Apply(p, id);
            if (id != "audio") SetAspect(p, aspect ?? "source");  // otherwise an earlier portrait crop would stay; never crop to 16:9 without asking (21:9)
            return true;
        });
    }

    /// <summary>Fills the controls from the draft; called by LoadInspector.</summary>
    private void RefreshExportState()
    {
        InitExportPresets();
        if (_edit == null || _bitrateBox == null) return;
        bool before = _edLoading;
        _edLoading = true;
        var o = _edit.Output;
        Choose(_fpsChoice!, ((int)Math.Round(o.Fps)).ToString(CultureInfo.InvariantCulture));
        Choose(_audioChoice!, o.AudioKbps.ToString(CultureInfo.InvariantCulture));
        double length = Math.Max(1, (_edit.ForExport() ?? _edit).OutputLength);
        int calculated = o.BitrateKbps == 0 && o.TargetMb > 0 ? _edit.TargetBitrate(length) : 0;
        if (!_bitrateBox.IsKeyboardFocused)
            _bitrateBox.Text = o.BitrateKbps > 0 ? $"{o.BitrateKbps} kbit/s" : calculated > 0 ? L.F("{0} kbit/s (berechnet)", calculated) : L.T("Automatisch");
        if (!_targetBox!.IsKeyboardFocused) _targetBox.Text = o.TargetMb > 0 ? $"{o.TargetMb:0.#} MB" : L.T("Aus");
        _audioOnlySwitch!.IsChecked = o.AudioOnly;
        foreach (var button in _presetButtons!.Children.OfType<Button>())
        {
            bool on = (string)button.Tag == o.Preset;
            button.SetResourceReference(BorderBrushProperty, on ? "AccentBrush" : "ControlStrokeBrush");
            button.SetResourceReference(ForegroundProperty, on ? "AccentBrush" : "TextBrush");
            button.BorderThickness = new Thickness(on ? 2 : 1);
        }
        var chosen = EditOutput.Presets.FirstOrDefault(x => x.Id == o.Preset);
        string text = chosen.Hint ?? "";  // already translated (EditOutput.Presets)
        if (calculated > 0 && calculated <= 300) text += " " + L.T("Der Clip ist dafür sehr lang; die Qualität wird schlecht. Kürzer schneiden hilft.");
        _presetHint!.Text = text;
        Choose(_gifSizeChoice!, o.GifSize.ToString(CultureInfo.InvariantCulture));
        Choose(_gifFpsChoice!, o.GifFps.ToString(CultureInfo.InvariantCulture));
        _gifRows!.Visibility = o.Gif ? Visibility.Visible : Visibility.Collapsed;
        foreach (var row in _videoRows) row.Visibility = o.Gif ? Visibility.Collapsed : Visibility.Visible;
        KeepOriginal.Visibility = o.Gif ? Visibility.Collapsed : Visibility.Visible;  // a GIF never replaces the clip
        RefreshExportName();
        _edLoading = before;
    }
}
