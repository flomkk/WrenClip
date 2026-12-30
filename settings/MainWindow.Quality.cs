// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;

namespace WrenClip.Settings;

// Recording page, picture: "Low, Good, Best" presets, size estimate, resolutions matching the monitor, missing encoders
public partial class MainWindow
{
    private readonly Dictionary<ComboBoxItem, string> _encoderNames = [];
    private int _presetLevel = -1;  // selected preset, -1 = Custom
    private bool _ownPreset;        // "Custom" clicked: stays, even if the values still match a preset

    /// <summary>Dimensions of the recorded monitor (for window recording, of the primary screen).</summary>
    private (int Width, int Height) MonitorSize()
    {
        var screen = (SrcMonitor.IsChecked != true ? null : ChosenScreen()) ?? _screens.FirstOrDefault();  // the first one is the primary screen
        return screen is { Bounds: { Width: > 0, Height: > 0 } bounds } ? (bounds.Width, bounds.Height) : (1920, 1080);
    }

    /// <summary>Smaller resolutions in the monitor's aspect ratio; wanted stays selectable even if it does not match.</summary>
    private void FillResolutions(string wanted)
    {
        bool was = _loading;
        _loading = true;
        var (width, height) = MonitorSize();
        var sizes = new List<string> { "0x0" };
        foreach (int h in new[] { 2160, 1440, 1080, 720 })
            if (h < height) sizes.Add($"{Math.Min((int)Math.Round(h * (double)width / height / 2) * 2, 7680)}x{h}");
        if (!sizes.Contains(wanted)) sizes.Add(wanted);
        while (Resolution.Items.Count > 1) Resolution.Items.RemoveAt(1);
        foreach (string size in sizes.Skip(1))
        {
            string text = size.Replace("x", " × "), lines = size[(size.IndexOf('x') + 1)..];
            Resolution.Items.Add(new ComboBoxItem { Tag = size, Content = lines switch { "2160" => $"4K, {text}", "1440" or "1080" or "720" => $"{lines}p, {text}", _ => text } });
        }
        NameOriginal();
        SelectTag(Resolution, wanted);
        _loading = was;
    }

    /// <summary>For a screen the size is shown, a window can have any.</summary>
    private void NameOriginal()
    {
        var (width, height) = MonitorSize();
        if (Resolution.Items[0] is ComboBoxItem source)
            source.Content = SrcMonitor.IsChecked != true ? L.T("Wie die Quelle") : L.F("Original, {0} × {1}", width, height);
    }

    private void OnMonitorPicked()
    {
        UpdateSourceHint();
        int level = _presetLevel;
        // Another monitor: the same height in its aspect ratio
        string[] size = TagOf(Resolution, "0x0").Split('x');
        var (width, height) = MonitorSize();
        int h = size.Length == 2 && int.TryParse(size[1], out int value) ? value : 0;
        FillResolutions(h > 0 && h < height ? $"{(int)Math.Round(h * (double)width / height / 2) * 2}x{h}" : "0x0");
        FollowPreset(level);
    }

    private List<JsonObject>? EncoderList => (_devices?["encoders"] as JsonArray)?.OfType<JsonObject>().ToList();

    private void MarkMissingEncoders()
    {
        if (EncoderList is not { } list) return;
        foreach (var item in Encoder.Items.OfType<ComboBoxItem>())
        {
            string tag = item.Tag?.ToString() ?? "";
            if (tag is "auto" or "x264") continue;
            if (!_encoderNames.TryGetValue(item, out string? name)) _encoderNames[item] = name = item.Content?.ToString() ?? tag;
            bool works = list.Any(x => x.Get("encoder", "") == tag && x.Get("available", false));
            item.IsEnabled = works;
            item.Content = works ? name : L.F("{0}, auf diesem PC nicht verfügbar", name);
        }
    }

    private bool HardwareHevc()
    {
        string wanted = TagOf(Encoder, "auto");
        return wanted != "x264" && EncoderList?.Any(x => x.Get("codec", "") == "hevc" && x.Get("available", false)
                                                        && (wanted == "auto" || x.Get("encoder", "") == wanted)) == true;
    }

    /// <summary>0 = Low, 1 = Good, 2 = Best.</summary>
    private (string Codec, int Fps, int Mbit) Preset(int level)
    {
        var (width, height) = MonitorSize();
        string[] size = TagOf(Resolution, "0x0").Split('x');
        if (int.TryParse(size[0], out int w) && w > 0 && int.TryParse(size[^1], out int h) && h > 0) (width, height) = (w, h);
        bool hevc = HardwareHevc();
        // Reference for H.264 at 1080p60: 20 Mbit/s; the data volume grows more slowly than the pixel count
        double mbit = 20 * Math.Pow(width * (double)height / (1920 * 1080), 0.75) * (level == 0 ? 0.4 : level == 2 ? 1.75 : 1) * (hevc ? 0.7 : 1);
        return (hevc ? "hevc" : "h264", level == 0 ? 30 : 60, Math.Clamp((int)Math.Round(mbit), 1, 150));
    }

    private void OnPreset(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag }) return;
        _ownPreset = false;
        var preset = Preset(int.Parse(tag));
        SelectTag(Codec, preset.Codec);
        FpsValue = preset.Fps;
        SelectTag(RateControl, "vbr");
        Bitrate.Value = preset.Mbit;
        UpdatePresets();
    }

    private void OnOwnPreset(object sender, RoutedEventArgs e)
    {
        _ownPreset = true;
        UpdatePresets();
        ShowAdvanced(true);  // codec, rate control and bitrate are there
    }

    private void OnResolutionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        FollowPreset(_presetLevel);
        UpdateReplayHint();
    }

    /// <summary>Different picture size: a chosen preset stays and brings the matching bitrate, custom values stay untouched.</summary>
    private void FollowPreset(int level)
    {
        if (level >= 0) Bitrate.Value = Preset(level).Mbit;
        else _ownPreset = true;  // otherwise custom values might happen to match a preset at the new size
        UpdatePresets();
    }

    private void OnVideoDetailChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        UpdatePresets();
        UpdateReplayHint();
    }

    /// <summary>Which preset matches the individual values, and how large the files get with them.</summary>
    private void UpdatePresets()
    {
        if (DialogHost == null) return;
        UpdateAdvancedHint();
        Av1Row.Visibility = TagOf(Codec, "h264") == "av1" ? Visibility.Visible : Visibility.Collapsed;
        var now = (TagOf(Codec, "h264"), FpsValue, (int)Bitrate.Value);
        RadioButton[] choices = [PresetSmall, PresetGood, PresetBest];
        int match = !_ownPreset && TagOf(RateControl, "vbr") == "vbr" ? Array.FindIndex([0, 1, 2], i => Preset(i) == now) : -1;
        _presetLevel = match;
        (match < 0 ? PresetCustom : choices[match]).IsChecked = true;

        if (TagOf(RateControl, "vbr") == "cqp")
            PresetRow.Hint = L.T("Bei konstanter Qualität hängt die Größe vom Bild ab und lässt sich nicht schätzen.");
        else if (_replaySeconds is >= MinReplaySeconds and <= MaxReplaySeconds)
        {
            double perSecond = (Bitrate.Value * 1_000_000 + AudioKbps * 1000.0 * DistinctAudioTracks) / 8;
            PresetRow.Hint = L.F("{0:0} Mbit/s. Ein Clip von {1} wird ca. {2} groß, eine Stunde ca. {3}.",
                                 Bitrate.Value, SpanText(_replaySeconds), FileSize(perSecond * _replaySeconds), FileSize(perSecond * 3600));
        }
        else PresetRow.Hint = "";
    }

    private static string FileSize(double bytes) =>
        bytes >= 1073741824 ? $"{(bytes / 1073741824).ToString("0.#", Lang.Culture)}\u00A0GB" : $"{Math.Max(1, Math.Round(bytes / 1048576)):0}\u00A0MB";
}
