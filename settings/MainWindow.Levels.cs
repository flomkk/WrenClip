// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace WrenClip.Settings;

// Level meters of the audio devices and reloading the device and monitor lists
public partial class MainWindow
{
    private readonly DispatcherTimer _levelTimer = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(50) };
    private AudioMeters? _meters;
    private bool _reloadingDevices, _reloadWanted;
    private long _devicesLoadedAt;
    private readonly Waveform _mixWave = new();

    internal Waveform MixWave => _mixWave;

    /// <summary>Once, in the constructor.</summary>
    private void WireLevels()
    {
        _levelTimer.Tick += (_, _) => ShowLevels();
        Tabs.SelectionChanged += (_, e) =>
        {
            if (ReferenceEquals(e.OriginalSource, Tabs)) UpdateMeters();
        };
        SettingsRoot.IsVisibleChanged += (_, _) => UpdateMeters();
        StateChanged += (_, _) => UpdateMeters();
        Closed += (_, _) => StopMeters();
    }

    /// <summary>Measured only while the audio page is visible.</summary>
    private void UpdateMeters()
    {
        if (!SettingsRoot.IsVisible || WindowState == WindowState.Minimized || !ReferenceEquals(Tabs.SelectedItem, AudioTab))
        {
            StopMeters();
            return;
        }
        _meters ??= new AudioMeters();
        _levelTimer.Start();
    }

    private void StopMeters()
    {
        _levelTimer.Stop();
        _meters?.Dispose();
        _meters = null;
        _reloadWanted = false;
        ClearLevels();
    }

    private void ClearLevels()
    {
        foreach (var row in _audioRows)
        {
            row.Wave.Clear();
            (row.Heard, row.Quiet, row.Hot, row.NotRunning) = (false, false, false, false);
            (row.SilentTicks, row.GateHold, row.HotUntil) = (0, 0, 0);
            row.Noise = new NoiseFloor();
        }
        _mixWave.Clear();
    }

    private void ShowLevels()
    {
        if (_meters == null) return;
        _meters.SetSources(_audioRows.Select(r => (r.Kind, r.IsApp ? r.App : r.DeviceId)).ToList());
        // "Lower while talking": is someone speaking into a microphone right now?
        double power = 0, ducked = 0;
        bool talking = false;
        foreach (var row in _audioRows)
        {
            float? level = _meters.Level(row.Kind, row.IsApp ? row.App : row.DeviceId);
            if (row.IsApp) row.NotRunning = _meters.Running(row.App) == false;
            else
            {
                // Device disappeared or came back while the page is open: fetch the list again so the marking is right
                bool heard = level != null;
                if (heard != row.Heard && heard == row.Missing) _reloadWanted = true;
                row.Heard = heard;
            }
            double amplitude = Audible(row, level ?? 0);
            // As in the core: above the noise gate, without a gate clearly above the noise floor (before the volume)
            bool overNoise = row.IsInput && row.Noise.Over(level ?? 0);
            if (row.IsInput && !row.Muted && (row.GateDb > AudioSourceRow.GateOff ? row.GateHold > 0 : overNoise)) talking = true;
            if (row.Duck && !row.IsInput) ducked += amplitude * amplitude;
            else power += amplitude * amplitude;
            double shown = Position(amplitude);
            row.Wave.Push(shown);
            row.SilentTicks = shown > 0 ? 0 : row.SilentTicks + 1;
            row.Quiet = row.SilentTicks >= 50;  // 2,5 s
            if (shown > 55 / 60.0) row.HotUntil = Environment.TickCount64 + 1500;
            row.Hot = Environment.TickCount64 < row.HotUntil;
        }
        _mixWave.Push(Position(Math.Sqrt(power + ducked * (talking ? 0.063 : 1))));  // −12 dB
        if (_reloadWanted && CanReloadDevices)  // within the cooldown: try again on the next tick
        {
            _reloadWanted = false;
            _ = ReloadDevicesAsync();
        }
    }

    /// <summary>Level as it arrives in the recording after noise gate, mute and volume.</summary>
    private static double Audible(AudioSourceRow row, float raw)
    {
        if (row.IsInput && row.GateDb > AudioSourceRow.GateOff)
        {
            if (raw > 0 && 20 * Math.Log10(raw) >= row.GateDb) row.GateHold = 4;  // 200 ms
            else if (row.GateHold > 0) row.GateHold--;
            if (row.GateHold == 0) return 0;
        }
        return row.Muted ? 0 : raw * Math.Pow(10, row.GainDb / 20.0);
    }

    /// <summary>−60 … 0 dB to 0 … 1.</summary>
    internal static double Position(double amplitude) => amplitude > 0 ? Math.Clamp((20 * Math.Log10(amplitude) + 60) / 60, 0, 1) : 0;

    // _devicesLoadedAt = 0: the first query at startup is still running
    private bool CanReloadDevices => !_reloadingDevices && _devicesLoadedAt != 0 && Environment.TickCount64 - _devicesLoadedAt >= 3000;

    private async Task ReloadDevicesAsync()
    {
        if (!CanReloadDevices) return;
        _reloadingDevices = true;
        try
        {
            var (code, output) = await Core.RunAsync(["--list-devices"], TimeSpan.FromSeconds(30));
            if (code != 0 || JsonNode.Parse(output) is not JsonObject fresh) return;
            bool first = _devices == null;  // the query at startup had failed: take over everything now, including the encoders
            _devices ??= new JsonObject();
            // Replace only what has changed (no flicker). The encoders stay from the first check: during
            // a recording a probe can fail wrongly.
            var changed = new[] { "monitors", "outputs", "inputs", "apps", "encoders" }
                .Where(k => (first || k != "encoders") && !JsonNode.DeepEquals(fresh[k], _devices[k])).ToList();
            if (changed.Count == 0) return;
            foreach (string key in changed) _devices[key] = fresh[key]?.DeepClone();
            RebaseDevices(() =>
            {
                if (changed.Contains("monitors"))
                {
                    BuildScreens();
                    MarkScreen();
                }
                if (changed.Contains("outputs") || changed.Contains("inputs") || changed.Contains("apps")) RefreshAudioNames();
            });
            if (first)
            {
                MarkMissingEncoders();
                UpdateEncoderHints();
                StatusText.Text = "";
            }
            UpdatePresets();
        }
        catch (Exception ex)
        {
            DebugLog.Write("WARN", "Device list not reloaded: " + DebugLog.Msg(ex));
        }
        finally
        {
            _devicesLoadedAt = Environment.TickCount64;
            _reloadingDevices = false;
        }
    }

    /// <summary>
    /// Fill lists without it counting as a change by the user: what was unchanged before (device names, monitor ID)
    /// stays that way.
    /// </summary>
    private void RebaseDevices(Action fill)
    {
        JsonObject before = CollectFromUi();
        bool was = _loading;
        _loading = true;
        try
        {
            fill();
        }
        finally
        {
            _loading = was;
        }
        foreach (var (name, node) in CollectFromUi())
            foreach (var (key, value) in (JsonObject)node!)
                if (JsonNode.DeepEquals(before.Section(name)[key], _uiState.Section(name)[key]) && !JsonNode.DeepEquals(value, before.Section(name)[key]))
                    _uiState.Section(name)[key] = value?.DeepClone();
    }
}
