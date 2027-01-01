// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace WrenClip.Settings;

// Music track: the page in the library (noises, own music, spoken comment), the settings of the selected sound and the playback.
// Each sound is played by its own helper (EditAudio) that follows the playhead; the export mixes the same files with the same volume.
public partial class MainWindow
{
    private static readonly string[] MusicFiles = [".mp3", ".wav", ".m4a", ".aac", ".flac", ".ogg", ".opus", ".wma"];
    private readonly Dictionary<string, (double Length, int[] Peaks)> _soundFacts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, EditAudio> _soundPlayers = [];
    private List<string>? _myMusic;
    private Action? _musicChanged;

    private List<string> MyMusic
    {
        get
        {
            if (_myMusic != null) return _myMusic;
            try { _myMusic = Db.Get("editorMusic") is { } text ? JsonSerializer.Deserialize<List<string>>(text) : null; }
            catch (Exception ex) when (ex is JsonException or DbException) { DebugLog.Write("WARN", "Editor music: " + DebugLog.Msg(ex)); }
            return _myMusic ??= [];
        }
    }

    private void SaveMyMusic() => Db.Set("editorMusic", JsonSerializer.Serialize(MyMusic), durable: false);

    /// <summary>Length and waveform; null if it has no sound or cannot be read.</summary>
    private async Task<(double Length, int[] Peaks)?> SoundFacts(string file)
    {
        if (_soundFacts.TryGetValue(file, out var known)) return known;
        try
        {
            if (!File.Exists(file) || await LoadWaveformAsync(file) is not { } info || WavesOf(info) is not { Count: > 0 } waves) return null;
            return _soundFacts[file] = (info["duration"]!.GetValue<double>(), waves[0].Peaks);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            DebugLog.Write("WARN", "Sound not readable: " + DebugLog.Msg(ex));
            return null;
        }
    }

    /// <summary>For the timeline: the waveform, as soon as it is known.</summary>
    private int[] SoundPeaks(EditSound sound)
    {
        string file = sound.Path;
        if (_soundFacts.TryGetValue(file, out var known)) return known.Peaks;
        if (_soundAsked.Add(file)) _ = Ask();
        return [];

        async Task Ask()
        {
            if (await SoundFacts(file) != null) Timeline.Redraw();
        }
    }
    private readonly HashSet<string> _soundAsked = new(StringComparer.OrdinalIgnoreCase);

    // ------------------------------------------------------------------ library

    private void BuildMusicPage()
    {
        string filter = "";
        var list = new StackPanel { Margin = new Thickness(-8, 0, 4, 0) };
        var none = new TextBlock { Style = Res("EdHint"), Text = L.T("Hier erscheint deine eigene Musik. Hol sie mit dem Knopf unten vom PC."), Margin = new Thickness(0, 4, 12, 0) };
        void Show()
        {
            StopListening();
            list.Children.Clear();
            if (filter == "")
                foreach (var (id, name) in Noises.All) list.Children.Add(SoundRow(name, () => Noises.FileOf(id), () => AddSound(new EditSound { Noise = id })));
            else
                foreach (string file in MyMusic)
                {
                    var row = SoundRow(Path.GetFileNameWithoutExtension(file), () => file, () => AddSound(new EditSound { File = file, Gain = -12 }));
                    bool there = File.Exists(file);
                    (row.ToolTip, row.IsEnabled) = (there ? file : L.F("Nicht mehr da: {0}", file), there);
                    ToolTipService.SetShowOnDisabled(row, true);
                    var forget = new MenuItem { Header = L.T("Aus der Liste entfernen") };
                    forget.Click += (_, _) => { MyMusic.Remove(file); SaveMyMusic(); Show(); };
                    row.ContextMenu = new ContextMenu { Items = { forget } };
                    ContextMenuService.SetShowOnDisabled(row, true);
                    list.Children.Add(row);
                }
            none.Visibility = list.Children.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        var chips = ChipRow(PageMusic, [("", L.T("Geräusche")), ("mine", L.T("Deine Musik"))], id => { filter = id; Show(); });
        var content = new StackPanel { Children = { none, list } };
        PageMusic.Children.Add(Scrolling(content, LibraryPages, 92));
        var pick = FxButton(L.T("Musik vom PC"), (_, _) => { if (PickMusic()) ((RadioButton)chips.Children[1]).IsChecked = true; });
        _voiceButton = FxButton("", (_, _) => ToggleVoice(), L.T("Spricht dein Mikrofon zum Video ein: Der Clip läuft ab der Abspielposition, und was du sagst, kommt auf die Musikspur."));
        ShowVoiceButton();
        var both = new Grid { Margin = new Thickness(0, 10, 12, 0) };
        both.ColumnDefinitions.Add(new ColumnDefinition());
        both.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        both.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.35, GridUnitType.Star) });
        Grid.SetColumn(_voiceButton, 2);
        both.Children.Add(pick);
        both.Children.Add(_voiceButton);
        PageMusic.Children.Add(both);
        PageMusic.IsVisibleChanged += (_, _) => { if (!PageMusic.IsVisible) StopListening(); };
        Show();
        _musicChanged = Show;
    }

    /// <summary>Row of the list: listen, name, waveform, length. A click puts it at the playhead.</summary>
    private Button SoundRow(string name, Func<string> file, Action add)
    {
        var listen = new Button { Style = Res("EdIconBtn"), Content = "\uE768", FontSize = 13, ToolTip = L.T("Anhören") };
        System.Windows.Automation.AutomationProperties.SetName(listen, L.F("{0} anhören", name));
        var wave = new WaveThumb { Width = 84, Height = 18, VerticalAlignment = VerticalAlignment.Center };
        var length = Muted();
        (length.Width, length.TextAlignment) = (42, TextAlignment.Right);
        var line = new DockPanel { Children = { listen, length, wave, new TextBlock { Text = name, Style = Res("EdLabel"), Margin = new Thickness(6, 0, 10, 0), TextTrimming = TextTrimming.CharacterEllipsis } } };
        DockPanel.SetDock(length, Dock.Right);
        DockPanel.SetDock(wave, Dock.Right);
        var row = new Button { Style = Res("EdRow"), Content = line };
        System.Windows.Automation.AutomationProperties.SetName(row, name);
        row.Click += (_, _) => add();
        listen.Click += (_, e) => { e.Handled = true; Listen(listen, file()); };
        _ = Fill();
        return row;

        async Task Fill()
        {
            if (await SoundFacts(file()) is not { } facts) return;
            wave.Show(facts.Peaks);
            length.Text = FormatTime(TimeSpan.FromSeconds(Math.Max(1, Math.Round(facts.Length))));
        }
    }

    private sealed class WaveThumb : FrameworkElement
    {
        private int[] _peaks = [];
        public void Show(int[] peaks)
        {
            _peaks = peaks;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            if (_peaks.Length == 0) return;
            int count = (int)(ActualWidth / 3);
            double top = Math.Max(1, _peaks.Max());
            for (int i = 0; i < count; i++)
            {
                int first = i * _peaks.Length / count, last = Math.Max(first + 1, (i + 1) * _peaks.Length / count);
                double h = Math.Max(1.5, _peaks.AsSpan(first, Math.Min(last, _peaks.Length) - first).ToArray().Max() / top * ActualHeight);
                dc.DrawRectangle(EditTimeline.MusicWave, null, new Rect(i * 3, (ActualHeight - h) / 2, 2, h));
            }
        }
    }

    // --- listening in the library

    private EditAudio? _listening;
    private Button? _listenButton;
    private DispatcherTimer? _listenTimer;

    private void Listen(Button button, string file)
    {
        bool same = ReferenceEquals(button, _listenButton);
        StopListening();
        if (same) return;
        PausePlayback();
        double length = _soundFacts.TryGetValue(file, out var facts) ? facts.Length : 600;
        try { _listening = new EditAudio(file); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            DebugLog.Write("WARN", "Listening: " + DebugLog.Msg(ex));
            return;
        }
        (_listenButton, button.Content) = (button, "\uE769");
        var clock = new Stopwatch();
        _listenTimer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(30) };
        _listenTimer.Tick += (_, _) =>
        {
            if (_listening is not { } audio || audio.Broken || clock.Elapsed.TotalSeconds > length + 0.1 || _isPlaying)
            {
                StopListening();
                return;
            }
            if (audio.Ready && !clock.IsRunning) clock.Start();
            audio.Follow(clock.Elapsed.TotalSeconds, 1, clock.IsRunning, [(float)VolumeBar.Value]);
        };
        _listenTimer.Start();
    }

    private void StopListening()
    {
        _listenTimer?.Stop();
        _listening?.Dispose();
        if (_listenButton != null) _listenButton.Content = "\uE768";
        (_listenTimer, _listening, _listenButton) = (null, null, null);
    }

    // --- adding

    private bool PickMusic()
    {
        var dialog = new OpenFileDialog
        {
            Title = L.T("Musik wählen"), Multiselect = true,
            Filter = L.T("Musik und Videos") + "|" + string.Join(";", MusicFiles.Concat(EditPicture.VideoFiles).Select(e => "*" + e)),
        };
        if (dialog.ShowDialog(this) != true) return false;
        foreach (string file in dialog.FileNames)
        {
            MyMusic.Remove(file);
            MyMusic.Insert(0, file);
        }
        if (MyMusic.Count > 100) MyMusic.RemoveRange(100, MyMusic.Count - 100);
        SaveMyMusic();
        _musicChanged?.Invoke();
        return true;
    }

    private async void AddSound(EditSound sound)
    {
        StopListening();
        if (await SoundFacts(sound.Path) is not { } facts)
        {
            Fail(L.F("„{0}“ hat keinen Ton oder lässt sich nicht öffnen.", sound.Name));
            return;
        }
        if (_edit == null || !Editing) return;
        (sound.Length, sound.End) = (facts.Length, facts.Length);
        if (sound.IsMusic) sound.FadeOut = Math.Min(2, facts.Length / 4);
        AddBar(sound, p => p.Sounds.Add(sound));
    }

    // ------------------------------------------------------------------ spoken comment

    private Button? _voiceButton;
    private VoiceRecorder? _voice;
    private double _voiceStart, _voiceLead;     // where the playhead was, and what was recorded before the picture ran
    private readonly Stopwatch _voiceClock = new();

    private void ShowVoiceButton()
    {
        if (_voiceButton == null) return;
        var line = new StackPanel { Orientation = Orientation.Horizontal };
        if (_voice != null)
        {
            var dot = new System.Windows.Shapes.Ellipse { Width = 9, Height = 9, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            dot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "DangerBrush");
            line.Children.Add(dot);
        }
        else
        {
            var sign = new System.Windows.Shapes.Path { Style = Res("EdLine"), Data = Geometry.Parse("M8,1.8 A2.2,2.2 0 0 1 10.2,4 V7.5 A2.2,2.2 0 0 1 5.8,7.5 V4 A2.2,2.2 0 0 1 8,1.8 Z M3.5,7.5 A4.5,4.5 0 0 0 12.5,7.5 M8,12 V14.2"), Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            line.Children.Add(sign);
        }
        line.Children.Add(new TextBlock { Text = _voice != null ? L.T("Aufnahme beenden") : L.T("Kommentar aufnehmen"), VerticalAlignment = VerticalAlignment.Center });
        _voiceButton.Content = line;
    }

    private void ToggleVoice()
    {
        if (_voice != null)
        {
            PausePlayback();
            FinishVoice();
            return;
        }
        if (_edit == null || !Editing || Player.Source == null) return;
        StopListening();
        PausePlayback();
        if (Timeline.SeqPosition >= _edit.OutputLength - 0.2) EdSeekSeq(0);
        try
        {
            Directory.CreateDirectory(Core.TempDir);
            string file = Path.Combine(Core.TempDir, $"fx-voice-{Guid.NewGuid():N}.wav");  // "fx-": the recorder clears it away after a day
            _voice = new VoiceRecorder(file, _audioRows.FirstOrDefault(r => r.Kind == "input")?.DeviceId ?? "");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            DebugLog.Write("WARN", "Comment: " + DebugLog.Msg(ex));
            Fail(L.T("Das Mikrofon lässt sich nicht öffnen. Prüf, ob es angeschlossen ist und Windows den Zugriff erlaubt."));
            return;
        }
        (_voiceStart, _voiceLead) = (Timeline.SeqPosition, -1);
        _voiceClock.Restart();
        ShowVoiceButton();
        DebugLog.Write("ACTION", "Comment: recording");
        OnEditPlay(this, new RoutedEventArgs());
    }

    private async void FinishVoice()
    {
        if (_voice is not { } voice) return;
        _voice = null;
        voice.Dispose();
        ShowVoiceButton();
        double lead = Math.Max(0, _voiceLead), length = voice.Seconds;
        DebugLog.Write("ACTION", $"Comment: {length:0.0} s recorded, {lead:0.00} s before the picture");
        if (_edit == null || !Editing || _voiceLead < 0 || length - lead < 0.3 || await SoundFacts(voice.FilePath) is not { } facts || _edit == null)
        {
            try { File.Delete(voice.FilePath); } catch (IOException) { }
            return;
        }
        var sound = new EditSound { File = voice.FilePath, Voice = true, Length = facts.Length, From = lead };
        (sound.Start, sound.End) = (_voiceStart, Math.Min(_edit.OutputLength, _voiceStart + sound.MaxLength));
        Change(p => { p.Sounds.Add(sound); return true; });
        Timeline.SelectBar(sound);
        FitTimelineHeight();
    }

    // ------------------------------------------------------------------ settings

    private void BuildSoundBarPage(StackPanel page, EditSound s)
    {
        bool before = _edLoading;
        _edLoading = true;
        var heading = Section(page, s.Name);
        if (s.File != "" && !s.Voice) heading.ToolTip = s.File;
        if (s.File != "" && !File.Exists(s.File)) page.Children.Add(new TextBlock { Style = Res("EdHint"), Text = L.T("Diese Datei ist nicht mehr da. Lösch den Ton oder leg die Datei wieder an ihren Platz.") });
        page.Children.Add(Slide(L.T("Lautstärke"), -40, 12, s.Gain, v => Decibel(Math.Round(v)), v => s.Gain = Math.Round(v)));
        double half = Math.Min(10, (s.End - s.Start) / 2);
        page.Children.Add(Slide(L.T("Einblenden"), 0, half, Math.Min(s.FadeIn, half), v => v < 0.05 ? L.T("Aus") : L.F("{0:0.0} s", v), v => s.FadeIn = v < 0.05 ? 0 : Math.Round(v, 1)));
        page.Children.Add(Slide(L.T("Ausblenden##Blende"), 0, half, Math.Min(s.FadeOut, half), v => v < 0.05 ? L.T("Aus") : L.F("{0:0.0} s", v), v => s.FadeOut = v < 0.05 ? 0 : Math.Round(v, 1)));
        BarTimes(page, s);
        BarRemove(page, s, s.Voice ? L.T("Kommentar löschen") : s.Noise != "" ? L.T("Geräusch löschen") : L.T("Musik löschen"));
        _edLoading = before;
    }

    // ------------------------------------------------------------------ playing along

    private double SoundVolume(EditSound s, double at) => _edit == null || _edit.IsSilent(_edit.MusicTrack) ? 0
        : Math.Pow(10, (s.Gain + _edit.MusicTrack.Gain + (_edit.Audio.Duck && s.IsMusic ? DuckAt(at) : 0)) / 20) * s.FadeAt(at);

    /// <summary>After each step of the playback: every sound at the playhead runs along, the ones coming up are opened ahead.</summary>
    private void FollowSounds()
    {
        if (_voice != null)
        {
            if (!_isPlaying) FinishVoice();
            else if (_voiceLead < 0 && Timeline.SeqPosition > _voiceStart + 0.02) _voiceLead = Math.Max(0, _voiceClock.Elapsed.TotalSeconds - (Timeline.SeqPosition - _voiceStart));
        }
        if (_edit == null || !Editing || _edit.Sounds.Count == 0)
        {
            CloseSounds();
            return;
        }
        double at = Timeline.SeqPosition, level = _isPlaying ? _clipLevel : 0;
        var wanted = new HashSet<string>();
        foreach (var s in _edit.Sounds)
        {
            if (!(at > s.Start - 2 && at < s.End)) continue;
            string key = s.Path;
            for (int i = 2; !wanted.Add(key); i++) key = s.Path + "|" + i.ToString(Inv);
            if (!_soundPlayers.TryGetValue(key, out var player))
            {
                if (_isPlaying) OpenSound(key, s.Path);
                continue;
            }
            bool runs = _isPlaying && s.At(at) && at < s.Start + s.MaxLength;
            double volume = Player.IsMuted || !runs ? 0 : VolumeBar.Value * SoundVolume(s, at);
            player.Follow(Math.Max(0, at - s.Start + s.From), _shuttle, runs, [(float)volume]);
            if (runs && _soundFacts.TryGetValue(s.Path, out var facts) && facts.Peaks.Length > 0)
                level = Math.Max(level, facts.Peaks[Math.Clamp((int)((at - s.Start + s.From) / facts.Length * facts.Peaks.Length), 0, facts.Peaks.Length - 1)] / 100.0 * SoundVolume(s, at));
        }
        if (level > _clipLevel) Meter.Level = level;
        foreach (string key in _soundPlayers.Keys.Where(k => !wanted.Contains(k)).ToList())
        {
            _soundPlayers[key].Dispose();
            _soundPlayers.Remove(key);
        }
    }

    private readonly HashSet<string> _soundsOpening = [];
    private int _soundsRun;  // another clip: what is still being opened is no longer wanted

    /// <summary>Starting the helper takes a moment; not on the thread that moves the picture.</summary>
    private async void OpenSound(string key, string file)
    {
        if (!_soundsOpening.Add(key)) return;
        int run = _soundsRun;
        try
        {
            var process = await Task.Run(() => File.Exists(file) ? EditAudio.Start(file) : null);
            if (process == null) return;
            var player = new EditAudio(file, process);
            if (run == _soundsRun && !_soundPlayers.ContainsKey(key)) _soundPlayers[key] = player;
            else player.Dispose();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            DebugLog.Write("WARN", "Music track: " + DebugLog.Msg(ex));
        }
        finally
        {
            _soundsOpening.Remove(key);
        }
    }

    private void CloseSounds()
    {
        _soundsRun++;
        foreach (var player in _soundPlayers.Values) player.Dispose();
        _soundPlayers.Clear();
    }

    // ------------------------------------------------------------------ quieter while someone speaks

    private const double DuckDepth = -12, DuckIn = 0.2, DuckOut = 0.6;
    private List<(double Time, double Db)>? _duck;  // null = compute again

    /// <summary>
    /// How much quieter the music is, as points over the finished clip. It listens to the microphone track; without one, to the first
    /// track, where only loud passages count. Comments on the music track count as well. The export gets the same points.
    /// </summary>
    private List<(double Time, double Db)> DuckLevels()
    {
        if (_duck != null) return _duck;
        var result = _duck = [];
        if (_edit == null) return result;
        int index = Timeline.Waves.ToList().FindIndex(w => w.Name.Contains("mic", StringComparison.OrdinalIgnoreCase) || w.Name.Contains("mik", StringComparison.OrdinalIgnoreCase));
        bool voice = index >= 0;
        int[] peaks = Timeline.Waves.Count > 0 ? Timeline.Waves[Math.Max(0, index)].Peaks : [];
        var loud = _edit.Sounds.Where(s => s.Voice).Select(s => (From: s.Start, To: s.End)).ToList();
        double begin = 0;
        foreach (var s in _edit.Sequence)
        {
            double length = s.OutputLength;
            for (double u = 0; !s.Deleted && !s.Freeze && peaks.Length > 0 && u < length; u += 0.05)
                if (peaks[Math.Clamp((int)(s.ToSource(u) / _edit.Duration * peaks.Length), 0, peaks.Length - 1)] >= (voice ? 8 : 35)) loud.Add((begin + u, begin + u + 0.05));
            begin += length;
        }
        loud.Sort();
        for (int i = 0; i < loud.Count;)
        {
            var (from, to) = loud[i++];
            while (i < loud.Count && loud[i].From < to + DuckIn + DuckOut + 0.3) to = Math.Max(to, loud[i++].To);  // short pauses: stays quiet
            if (to - from < 0.12) continue;  // only a click
            result.AddRange([(from - DuckIn, 0), (from, DuckDepth), (to + 0.2, DuckDepth), (to + 0.2 + DuckOut, 0)]);
        }
        return result;
    }

    private double DuckAt(double at)
    {
        var levels = DuckLevels();
        int next = levels.FindIndex(l => l.Time > at);
        if (next <= 0) return 0;  // before the first or after the last one
        var (a, b) = (levels[next - 1], levels[next]);
        return a.Db + (b.Db - a.Db) * (at - a.Time) / Math.Max(b.Time - a.Time, 1e-6);
    }

    /// <summary>For the export. Throws if a file is missing.</summary>
    private void AttachSounds(EditProject project, JsonObject spec)
    {
        if (project.Sounds.Count == 0 || project.IsSilent(project.MusicTrack)) return;
        foreach (var s in project.Sounds)
            if (!File.Exists(s.Path)) throw new FileNotFoundException(L.F("„{0}“ ist nicht mehr da.", s.Name));
        spec["sounds"] = new JsonArray(project.Sounds.Select(s => (JsonNode)s.ToSpec(project.TitleShift, project.MusicTrack.Gain, project.Audio.Duck)).ToArray());
        if (project.Audio.Duck) spec["duck"] = new JsonArray(DuckLevels().Select(l => (JsonNode)new JsonArray(l.Time - project.TitleShift, l.Db)).ToArray());
    }

    private void CutSound(EditSound sound, double at)
    {
        if (at < sound.Start + 0.1 || at > sound.End - 0.1) return;
        EditSound? second = null;
        Change(p => { p.Sounds.Insert(p.Sounds.IndexOf(sound) + 1, second = sound.Cut(at)); return true; });
        Timeline.SelectBar(second);
    }
}
