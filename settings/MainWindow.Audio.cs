// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace WrenClip.Settings;

// "Audio" page: sources and tracks, mix, audio quality
public partial class MainWindow
{
    private bool _mixOn = true;

    private void WireAudio()
    {
        AudioView.Attach(this);
        _audioRows.CollectionChanged += (_, _) => AudioChanged();
        Closed += (_, _) => AudioView.ResetTest();
    }

    // ------------------------------------------------------------------ tracks

    internal IReadOnlyList<AudioSourceRow> AudioRows => _audioRows;

    /// <summary>The tracks in order, as they appear in the file (without the mix).</summary>
    internal List<List<AudioSourceRow>> AudioTracks() =>
        _audioRows.GroupBy(r => r.Track).OrderBy(g => g.Key).Select(g => g.ToList()).ToList();

    internal bool MixOn
    {
        get => _mixOn;
        set
        {
            if (_mixOn == value) return;
            _mixOn = value;
            AudioChanged();
        }
    }

    /// <summary>The mix track is only created if it differs from a single track (2 devices or more).</summary>
    private bool HasMixTrack => _mixOn && _audioRows.Count >= 2;

    private int DistinctAudioTracks => _audioRows.Select(r => r.Track).Distinct().Count() + (HasMixTrack ? 1 : 0);

    internal int AudioTrackTotal => DistinctAudioTracks;

    /// <summary>Track number, as it appears in the file.</summary>
    private int TrackNumber(AudioSourceRow row) =>
        AudioTracks().FindIndex(t => t.Contains(row)) + 1 + (HasMixTrack ? 1 : 0);

    /// <summary>Redo everything that depends on sources, tracks or audio quality.</summary>
    private void AudioChanged()
    {
        foreach (var row in _audioRows) row.Problem = "";
        AudioView.Rebuild();
        UpdateReplayHint();
        if (!_loading) UpdatePresets();
    }

    internal void AddAudioSource(string kind, string deviceId, string app, string name)
    {
        if (_audioRows.Count >= AudioSourceRow.MaxSources)
        {
            Fail(L.F("Es sind höchstens {0} Audioquellen möglich.", AudioSourceRow.MaxSources));
            return;
        }
        // A track of its own, as long as one is still free
        var tracks = AudioTracks();
        double track = tracks.Count == 0 ? 1 : tracks[^1][0].Track + (tracks.Count < AudioSourceRow.MaxTrack ? 1 : 0);
        _audioRows.Add(new AudioSourceRow { Kind = kind, DeviceId = deviceId, App = app, Name = name, Track = track, Home = track });
        RefreshAudioNames();
    }

    internal void RemoveAudioSource(AudioSourceRow row)
    {
        if (AppDialog.Confirm(this, L.T("Aufnahmegerät entfernen?"), L.F("„{0}“ wird aus der Liste entfernt und nach dem Speichern nicht mehr aufgenommen.", row.Title),
                L.T("Entfernen"), danger: true))
            _audioRows.Remove(row);
    }

    internal void MoveToTrack(AudioSourceRow row, double track)
    {
        if (row.Track == track || !_audioRows.Contains(row)) return;
        row.Track = track;
        AudioChanged();
        AudioView.FocusRow(row);
    }

    internal void MoveToOwnTrack(AudioSourceRow row)
    {
        var tracks = AudioTracks();
        if (tracks.Count >= AudioSourceRow.MaxTrack || !_audioRows.Any(r => r != row && r.Track == row.Track)) return;
        // Back to the old place, otherwise right after the track it left
        double next = tracks.Select(t => t[0].Track).Where(t => t > row.Track).DefaultIfEmpty(row.Track + 1).First();
        double track = _audioRows.Any(r => r != row && r.Track == row.Home) ? (row.Track + next) / 2 : row.Home;
        row.Home = track;
        MoveToTrack(row, track);
    }

    // ------------------------------------------------------------------ audio quality

    internal int AudioKbps =>
        AudioQuality.Children.OfType<RadioButton>().FirstOrDefault(b => b.IsChecked == true)?.Tag is int kbps ? kbps : 160;

    /// <summary>The usual values; a different saved value (e.g. 320) is added and kept.</summary>
    private void ShowAudioQuality(int kbps)
    {
        AudioQuality.Children.Clear();
        foreach (int value in new[] { 128, 160, 192, 256, kbps }.Distinct().OrderBy(v => v))
        {
            var choice = new RadioButton
            {
                Style = (Style)FindResource("Seg"),
                GroupName = "AudioQuality",
                Content = L.F("{0} kbit/s", value),
                Tag = value,
                IsChecked = value == kbps,
            };
            choice.Checked += (_, _) =>
            {
                AudioView.UpdateSummary();
                UpdateReplayHint();
                if (!_loading) UpdatePresets();
            };
            AudioQuality.Children.Add(choice);
        }
    }

    // ------------------------------------------------------------------ loading and saving

    private void LoadAudio(JsonObject audio)
    {
        AudioView.CloseFine();
        _mixOn = audio.Get("mixTrack", true);
        ShowAudioQuality(audio.Get("bitrateKbps", 160));
        _audioRows.Clear();
        if (audio["sources"] is JsonArray sources)
        {
            foreach (var src in sources.OfType<JsonObject>()) _audioRows.Add(AudioSourceRow.FromJson(src));
        }
        else
        {
            // Convert older configurations without "sources" the same way the core does
            bool system = audio.Get("system", true);
            bool separate = audio.Get("separateTracks", true);
            if (system) _audioRows.Add(new AudioSourceRow { Kind = "output" });
            if (audio.Get("microphone", false))
            {
                int track = system && separate ? 2 : 1;
                _audioRows.Add(new AudioSourceRow { Kind = "input", DeviceId = audio.Get("microphoneDeviceId", ""), Track = track, Home = track });
            }
        }
        RefreshAudioNames();
        AudioView.Rebuild();
    }

    private void CollectAudio(JsonObject audio)
    {
        var order = _audioRows.Select(r => r.Track).Distinct().OrderBy(t => t).ToList();
        audio["sources"] = new JsonArray(_audioRows.Select(r => (JsonNode)r.ToJson(Math.Min(order.IndexOf(r.Track) + 1, AudioSourceRow.MaxTrack))).ToArray());
        audio["mixTrack"] = _mixOn;
        audio["bitrateKbps"] = AudioKbps;
    }

    /// <summary>What rebuilds the recording. Volume, mute, names etc. take effect immediately.</summary>
    private static string AudioPipelineKey(JsonObject audio)
    {
        var sources = (audio["sources"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(s => $"{s.Get("kind", "")}|{s.Get("deviceId", "")}|{s.Get("app", "")}|{s.Get("track", 1)}");
        return $"{string.Join(';', sources)};{audio.Get("mixTrack", true)};{audio.Get("bitrateKbps", 160)}";
    }

    /// <summary>Matches the names of the chosen devices and programs against those currently present.</summary>
    private void RefreshAudioNames()
    {
        foreach (var row in _audioRows)
        {
            if (row.IsApp)
            {
                var app = (_devices?["apps"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(a => a.Get("exe", "") == row.App);
                if (app != null) row.Name = app.Get("name", row.Name);
                continue;
            }
            if (row.DeviceId.Length == 0 || _devices == null)  // Default device, or list not loaded yet
            {
                row.Missing = false;
                continue;
            }
            var match = (_devices[row.IsInput ? "inputs" : "outputs"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(d => d.Get("id", "") == row.DeviceId);
            row.Missing = match == null;
            if (match != null) row.Name = match.Get("name", row.Name);
            else if (row.Name.Length == 0) row.Name = L.T("Unbekanntes Gerät");
        }
    }

    /// <summary>Fetch the device and program list again, without the usual cooldown (the "Add" menu).</summary>
    internal async Task ReloadAudioListAsync()
    {
        _devicesLoadedAt = _devicesLoadedAt == 0 ? 0 : 1;
        await ReloadDevicesAsync();
    }

    internal JsonObject? DeviceList => _devices;

    internal JsonNode CurrentAudio()
    {
        var audio = new JsonObject();
        CollectAudio(audio);
        return audio;
    }

    internal void AudioTestFailed(string message) => Fail(L.F("Der Test hat nicht geklappt: {0}", message));

    /// <summary>Jump to the row with a message.</summary>
    private void ShowAudioProblem(AudioSourceRow row)
    {
        Dispatcher.BeginInvoke(() => AudioView.FocusRow(row), DispatcherPriority.Background);
    }
}
