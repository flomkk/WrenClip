// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace WrenClip.Settings;

// Edit view laid out like Premiere Pro: effect settings, program monitor, tools, timeline, export.
// All work happens on a draft only (EditProject); the original stays unchanged until exported. Leaving the editor without an export
// discards the draft after a confirmation (LeaveEditor). It is only saved so that a crash costs nothing.
public partial class MainWindow
{
    private EditProject? _edit;
    private string? _editFile;               // Video that _edit belongs to
    private (long Size, long Modified)? _draftKey;
    private string? _exported;               // State of the last export; if it is still unchanged, the clip opens unedited next time
    private string _untouched = "";          // Content() of the unedited clip
    private string? _exporting;              // State that is currently being exported
    private bool _askingEdit;
    private readonly Stack<string> _undo = new(), _redo = new();
    private bool _edLoading;                 // Controls are currently being filled from the draft
    private double _editFps = 60;
    private double _jumpTo;                  // Target of the last seek
    private string? _mediaFor;               // Clip whose waveform and frames are fully loaded
    private DateTime _jumpGuard;             // after a seek the player briefly still reports the old position
    private Process? _export;
    private string? _exportTarget;
    private bool _exportCancelled;
    private double _shuttle = 1;             // Playback speed with the L key
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private bool Editing => EditToggle?.IsChecked == true;

    // ------------------------------------------------------------------ opening and closing

    private void OnEditToggled(object sender, RoutedEventArgs e)
    {
        if (EditHeader == null || EditArea == null || DialogHost == null) return;
        bool on = Editing;
        if (on) SetFullscreen(false);
        Visibility shown = on ? Visibility.Visible : Visibility.Collapsed, hidden = on ? Visibility.Collapsed : Visibility.Visible;
        EditHeader.Visibility = EditMonitorHead.Visibility = EditTransport.Visibility = EditInspector.Visibility = EditArea.Visibility = shown;
        PlayerHeader.Visibility = PlayerBar.Visibility = hidden;
        PlayerView.Margin = on ? new Thickness(0) : new Thickness(18, 14, 18, 16);
        UpdateSheet();
        VideoFrame.Margin = new Thickness(0);  // in the edit view flush with the area of the monitor
        if (on)
        {
            StartEditing();
        }
        else
        {
            _editRun++;
            HideLoading(immediately: true);
            if (_currentRow?.FilePath == _currentPath) LoadSeekPreview();  // The player's filmstrip, if it is still missing
            CropArea.Set(new Rect(0, 0, 1, 1), false);
            FadeShade.Opacity = 0;
            HideEffects();
            CloseEditAudio();
            Player.SpeedRatio = CurrentSpeed();
            Player.Volume = VolumeBar.Value;
        }
        LayoutPlayer();
        UpdateVideoCorners();
        UpdateBigPlay();
        ShowPlayerBar();
    }

    /// <summary>Edited and neither exported nor currently exporting.</summary>
    private bool EditDirty => _edit?.ToJson() is { } now && now != _exported && now != _exporting && _edit.Content() != _untouched;

    /// <summary>Before every way out of the editor. Asks if there are changes and discards them; false = stay in the editor.</summary>
    private bool LeaveEditor()
    {
        if (!Editing || _edit == null) return true;
        if (EditDirty)
        {
            if (_askingEdit || AppDialog.IsOpen) return false;
            _askingEdit = true;
            try
            {
                PausePlayback();
                if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                if (!AppDialog.Confirm(this, L.T("Änderungen verwerfen?"), L.T("Du hast diesen Clip bearbeitet, aber nicht exportiert. Der Clip selbst bleibt, wie er war."), L.T("Verwerfen"), danger: true)) return false;
            }
            finally
            {
                _askingEdit = false;
            }
            DebugLog.Write("ACTION", "Edit discarded");
            DropDraft();
        }
        else if (_edit.Content() == _untouched && _exported == null) DropDraft();  // everything undone again
        else return true;
        // Forget it in memory too: the editor starts fresh on the next opening
        _edit = null;
        _editFile = _mediaFor = null;
        return true;
    }

    private void DropDraft()
    {
        if (_draftKey is not { } key) return;
        try
        {
            Db.Write(() => Db.Exec("DELETE FROM edits WHERE size = ? AND modified = ?", key.Size, key.Modified), durable: false);
        }
        catch (DbException ex)
        {
            DebugLog.Write("ERROR", "Draft not discarded: " + ex.Message);
        }
    }

    /// <summary>Another video or back to the gallery.</summary>
    private void ResetEdit()
    {
        _edit = null;
        _editFile = _mediaFor = null;
        _draftKey = null;
        _exported = null;
        HideEffects();
        ReleaseGapless();  // Agent 3: release the second player (seamless boundaries)
        CloseEditAudio();
        _undo.Clear();
        _redo.Clear();
        if (EditToggle == null || Timeline == null) return;
        EditToggle.IsChecked = false;
        Timeline.Project = null;
        Timeline.SetFilmstrip(null, 0);
        Timeline.SetWaves([]);
    }

    private readonly LoadingOverlay _loadingScreen = new();  // is in the window from WirePlayer on
    private TaskCompletionSource _mediaReady = new();        // completes once the video is opened or cannot be opened
    private int _editRun;                                    // invalidates a running StartEditing

    /// <summary>Blocks the program and shows the loading screen. Always call HideLoading afterwards.</summary>
    private void ShowLoading(string text, string detail, int steps, Action? cancel)
    {
        SearchBox.IsEnabled = false;  // sits in the title bar and is therefore outside the blocked area
        PlayerView.Focus();
        _loadingScreen.Open(text, detail, steps, cancel);
    }

    private async void HideLoading(bool immediately = false)
    {
        if (!_loadingScreen.IsOpen) return;
        await _loadingScreen.CloseAsync(immediately);
        if (!_loadingScreen.IsOpen) SearchBox.IsEnabled = true;
    }

    /// <summary>Esc on the loading screen: back to the player. What WrenClipEncoder.exe has already started still ends up in the cache.</summary>
    private void CancelEditing(bool play)
    {
        EditToggle.IsChecked = false;
        if (!play || Player.Source == null) return;
        Player.Play();
        SetPlaying(true);
    }

    /// <summary>Fills the edit view. Until everything is there, the loading screen blocks the program and the video stands still.</summary>
    private async void StartEditing()
    {
        if (_currentRow is not { } row) return;
        string path = row.FilePath;
        if (!File.Exists(path))
        {
            EditToggle.IsChecked = false;
            Fail(L.T("Dieser Clip ist nicht mehr da. Er wurde gelöscht oder verschoben, oder das Laufwerk fehlt."));
            return;
        }
        bool wasPlaying = _isPlaying, opening = _duration == null;  // opening: "Edit" on the tile, the video is still loading
        double at = Player.Position.TotalSeconds;
        PausePlayback();
        if (_tagPopup != null) _tagPopup.IsOpen = false;  // would otherwise lie above the loading screen and catch Esc
        if (_editFile == path && _exported != null && _edit?.ToJson() == _exported)  // fully exported: start fresh
        {
            _edit = null;
            _editFile = _mediaFor = null;
        }
        if (_editFile == path)
        {
            LoadInspector();
            EdSeek(at);
            if (_mediaFor == path) return;  // otherwise the view was left while loading: catch up
        }
        else
        {
            EditTitle.Text = MonitorTitle.Text = row.DisplayTitle;
            if (TabProject.IsChecked == true) ShowProjectList();
            SuggestExportName(row);
            if (_duration is { } known) CreateProject(path, known.TotalSeconds);
        }

        int run = ++_editRun;
        bool Stale() => run != _editRun || !Editing || _currentRow?.FilePath != path;
        var watch = Stopwatch.StartNew();
        ShowLoading(L.T("Clip wird geladen …"), row.DisplayTitle, 3, () => CancelEditing(wasPlaying));
        try
        {
            var facts = LoadFactsAsync(path);  // already runs while Windows opens the video
            await Task.WhenAny(_mediaReady.Task, Task.Delay(TimeSpan.FromSeconds(15)));
            if (Stale()) return;
            if (_edit == null && _duration is { } length) CreateProject(path, length.TotalSeconds);

            _loadingScreen.Step(L.T("Tonspuren werden gelesen …"), 1);
            var info = await facts;
            if (Stale()) return;
            if (info == null)
            {
                if (_edit != null) return;
                EditToggle.IsChecked = false;
                ShowToast(L.T("Die Länge des Videos ist unbekannt, es lässt sich nicht bearbeiten."));
                return;
            }
            _editFps = info["fps"]?.GetValue<double>() is > 1 and var fps ? fps : 60;
            if (_edit == null) CreateProject(path, info["duration"]!.GetValue<double>());
            int width = info["width"]!.GetValue<int>(), height = info["height"]!.GetValue<int>();
            CropArea.VideoAspect = (double)width / Math.Max(1, height);
            VideoInfoText.Text = $"{width}×{height}, {_editFps:0.##} fps";
            var waves = WavesOf(info);
            while (_edit!.Tracks.Count < waves.Count) _edit.Tracks.Add(new EditTrack());
            Timeline.SetWaves(waves);
            FitTimelineHeight();
            BuildTrackRows();
            LoadInspector();
            if (opening) EdSeekSeq(_edit.StartOf(_edit.Live.First()));
            else EdSeek(at);

            // Frames and waveform take quite a few seconds for long clips (the whole file is read): they arrive later
            FillTimelineLater(path, info);
            OpenScrub();
            _loadingScreen.Step(L.T("Editor wird vorbereitet …"), 2);
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);  // Timeline fully drawn
            if (Stale()) return;
            _mediaFor = path;
            DebugLog.Write("VIEW", $"Edit view ready after {watch.ElapsedMilliseconds} ms");
        }
        catch (Exception ex)
        {
            DebugLog.Write("ERROR", "Edit view: " + DebugLog.Msg(ex));
            if (Stale()) return;
            if (_edit == null) EditToggle.IsChecked = false;  // without a length there is nothing to cut
            ShowToast(L.T("Vorschaubilder und Wellenform konnten nicht geladen werden."));
        }
        finally
        {
            if (run == _editRun) HideLoading();
        }
    }

    private static List<WaveTrack> WavesOf(JsonObject info) => info["tracks"]!.AsArray().Select((t, i) => new WaveTrack(
        t!["name"]!.GetValue<string>() is { Length: > 0 } name ? ShortName(name) : L.F("Ton {0}", i + 1),
        t["peaks"]!.AsArray().Select(p => p!.GetValue<int>()).ToArray())).ToList();

    /// <summary>Images and audio curves in the timeline; you can already cut before they are there.</summary>
    private async void FillTimelineLater(string path, JsonObject facts)
    {
        var film = LoadFilmstripAsync(path);
        try
        {
            bool complete = facts["tracks"]!.AsArray().All(t => t!["peaks"]!.AsArray().Count > 0);
            if (!complete && await LoadWaveformAsync(path) is { } info && Editing && _editFile == path) Timeline.SetWaves(WavesOf(info));
        }
        catch (Exception ex)
        {
            DebugLog.Write("ERROR", "Waveform: " + DebugLog.Msg(ex));  // the tracks stay without a curve
        }
        try
        {
            await film;
        }
        catch (Exception ex)
        {
            DebugLog.Write("ERROR", "Filmstrip: " + DebugLog.Msg(ex));
        }
    }

    /// <summary>"System (TC-HELICON GoXLR Mini)" → "System"; the timeline only has room for the first word.</summary>
    private static string ShortName(string name) => name.IndexOf(" (", StringComparison.Ordinal) is > 0 and var at ? name[..at] : name;

    // Up to 0.6.8 every draft stayed, even without an export. Older ones therefore open like an exported one: unedited, with "Undo"
    private static readonly long DiscardedSince = new DateTimeOffset(2026, 12, 23, 22, 38, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

    private void CreateProject(string path, double duration)
    {
        _editFile = path;
        _draftKey = DraftKey(path);
        EditProject? draft = null;
        try
        {
            string? text = null;
            long changed = 0;
            Db.Query("SELECT data, changed_at FROM edits WHERE size = ? AND modified = ?", r => (text, changed) = (r.Text(0), r.Int(1)), _draftKey.Value.Size, _draftKey.Value.Modified);
            if (text != null) draft = EditProject.FromJson(text, duration);
            if (draft != null && changed < DiscardedSince) draft.Exported = true;
        }
        catch (DbException ex)
        {
            DebugLog.Write("WARN", "Draft not readable: " + ex.Message);
        }  // then just without the old state
        _exported = null;
        if (draft is { Exported: true })
        {
            draft.Exported = false;
            _exported = draft.ToJson();
            draft = null;
        }
        string container = Path.GetExtension(path).Equals(".mp4", StringComparison.OrdinalIgnoreCase) ? "mp4" : "mkv";
        var untouched = EditProject.Create(duration);
        untouched.Container = container;
        _untouched = untouched.Content();
        _edit = draft ?? EditProject.Create(duration);
        double oldDuration = _edit.Duration;
        _edit.Duration = duration;
        foreach (var segment in _edit.Segments.Where(x => !x.Deleted && x.End >= oldDuration - 0.01)) segment.End = Math.Max(duration, segment.Start + 0.05);  // End of file follows the measured length
        if (draft == null) _edit.Container = container;
        DraftText.Text = _exported != null ? L.T("Unbearbeitet geöffnet. „Rückgängig“ holt die letzte Bearbeitung zurück")
            : draft != null ? L.T("Nicht exportierte Bearbeitung wiederhergestellt") : "";
        _undo.Clear();
        _redo.Clear();
        if (_exported != null) _undo.Push(_exported);
        Timeline.Zoom = 1;
        Timeline.Project = _edit;
        LoadInspector();
    }

    /// <summary>The draft belongs to size and modification time, not to the path: that way it survives any renaming and moving.</summary>
    private static (long, long) DraftKey(string path)
    {
        var info = new FileInfo(path);
        return (info.Length, info.LastWriteTimeUtc.ToFileTimeUtc());
    }

    private static string AsExported(string json)
    {
        var project = System.Text.Json.JsonSerializer.Deserialize<EditProject>(json)!;
        project.Exported = true;
        return project.ToJson();
    }

    /// <summary>The export is in the new clip. On the original the state remains only as the last step for "Undo", unless it has been edited further in the meantime.</summary>
    private void DraftExported((long Size, long Modified)? key, string state, long startedAt)
    {
        if (key is not { } k) return;
        if (_draftKey == key)
        {
            _exported = state;
            if (!EditDirty) DraftText.Text = L.T("Exportiert");
        }
        try
        {
            Db.Write(() => Db.Exec("UPDATE edits SET data = ? WHERE size = ? AND modified = ? AND changed_at <= ?", AsExported(state), k.Size, k.Modified, startedAt), durable: false);
        }
        catch (DbException ex)
        {
            DebugLog.Write("ERROR", "Draft not marked as exported: " + ex.Message);
        }
    }

    private void SaveDraft()
    {
        if (_edit == null || _draftKey is not { } key) return;
        try
        {
            string data = _edit.ToJson();
            if (data == _exported) data = AsExported(data);
            Db.Write(() => Db.Exec("INSERT OR REPLACE INTO edits(size, modified, changed_at, data) VALUES(?, ?, ?, ?)",
                                   key.Size, key.Modified, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), data), durable: false);
            DraftText.Text = EditDirty ? L.T("Noch nicht exportiert") : "";
        }
        catch (DbException ex)
        {
            DebugLog.Write("ERROR", "Draft not saved: " + ex.Message);
            DraftText.Text = L.T("Entwurf konnte nicht gespeichert werden");
        }
    }

    // ------------------------------------------------------------------ waveform and frames (cached)

    private static string CacheKey(string path, string extra)
    {
        var info = new FileInfo(path);
        return Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(
            Encoding.UTF8.GetBytes($"{path}|{info.LastWriteTimeUtc.Ticks}|{info.Length}|{extra}")));
    }

    private readonly Dictionary<string, Task<JsonObject?>> _waveJobs = new();  // running jobs per video

    /// <summary>Length, frame size and audio tracks; with waveform if it has been computed before.</summary>
    private async Task<JsonObject?> LoadFactsAsync(string path)
    {
        if (File.Exists(WaveCache(path))) return await LoadWaveformAsync(path);
        var facts = await RunCoreJsonAsync(["--waveform", path, "0"]);
        return facts?["ok"]?.GetValue<bool>() == true ? facts : await LoadWaveformAsync(path);  // older core: everything at once
    }

    private static string WaveCache(string path) => Path.Combine(Core.LocalDir, "filmstrips", CacheKey(path, "wave") + ".json");

    private async Task<JsonObject?> LoadWaveformAsync(string path)
    {
        // Reopened right after a cancel: wait for the running job
        if (_waveJobs.TryGetValue(path, out var running)) return await running;
        var job = CreateWaveformAsync(path);
        _waveJobs[path] = job;
        try { return await job; }
        finally { _waveJobs.Remove(path); }
    }

    private static async Task<JsonObject?> CreateWaveformAsync(string path)
    {
        string cache = WaveCache(path);
        Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
        if (File.Exists(cache))
        {
            try { return JsonNode.Parse(await File.ReadAllTextAsync(cache)) as JsonObject; }
            catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException)
            {
                DebugLog.Write("WARN", $"Waveform cache unreadable, rebuilding: {DebugLog.Msg(ex)}");
            }
        }
        var result = await RunCoreJsonAsync(["--waveform", path, "4000"]);
        if (result?["ok"]?.GetValue<bool>() != true) return null;
        // Write completely into a temp file first, then replace: a cancel leaves no half file behind
        string temp = cache + ".tmp";
        await File.WriteAllTextAsync(temp, result.ToJsonString());
        File.Move(temp, cache, overwrite: true);
        return result;
    }

    private const int StripCount = 60, StripHeight = 112;  // Frames per video, for the timeline and the player's preview images

    private static string StripFile(string path) => Path.Combine(Core.LocalDir, "filmstrips", CacheKey(path, $"v4|{StripCount}|{StripHeight}") + ".bmp");

    private static bool HasFilmstrip(string path)
    {
        try { return File.Exists(StripFile(path)); }
        catch (IOException) { return false; }  // the video has just disappeared
    }

    // ---- ahead of time: for the newest clips in the gallery the frames are created before they are opened

    private const int StripsAhead = 24;
    private readonly DispatcherTimer _stripTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1.5) };
    private readonly HashSet<(string Path, DateTime Modified)> _stripsSeen = [];  // present or already tried

    /// <summary>Once, in the constructor.</summary>
    private void WireFilmstrips()
    {
        _stripTimer.Tick += (_, _) => PrepareNextFilmstrip();
        Activated += (_, _) => _stripTimer.Start();
        Deactivated += (_, _) => _stripTimer.Stop();  // a game may be running in the background
        Closed += (_, _) =>
        {
            _stripTimer.Stop();
            foreach (var job in _stripJobs.Values.ToList())  // otherwise the helper process would keep working without us
            {
                StopReaders(job.Path);
                DeleteQuietly(job.File + ".part");
                DeleteQuietly(job.File + ".early");
            }
        };
    }

    /// <summary>At most one at a time, at low priority and only while the window is in front.</summary>
    private async void PrepareNextFilmstrip()
    {
        if (Editing || _stripJobs.Count > 0 || WindowState == WindowState.Minimized) return;
        try
        {
            // Very fresh files may still be written by someone
            var row = _viewRows.Take(StripsAhead).FirstOrDefault(r => !_stripsSeen.Contains((r.FilePath, r.Modified)) && DateTime.Now - r.Modified > TimeSpan.FromSeconds(5));
            if (row == null) return;
            _stripsSeen.Add((row.FilePath, row.Modified));
            if (File.Exists(row.FilePath) && !File.Exists(StripFile(row.FilePath))) await FilmstripAsync(row.FilePath);
        }
        catch (Exception ex)
        {
            DebugLog.Write("WARN", "Filmstrip not prepared: " + DebugLog.Msg(ex));  // is then created on opening
        }
    }

    private async Task LoadFilmstripAsync(string path)
    {
        Show(await FilmstripAsync(path, Show));  // null: the track stays a single color

        void Show(BitmapImage? image)
        {
            if (image != null && _editFile == path) Timeline.SetFilmstrip(image, StripCount);
        }
    }

    /// <summary>A running job. Early: approximate images until the exact ones are done.</summary>
    private sealed class StripJob
    {
        public required string Path;
        public string File = "";
        public Task<BitmapImage?> Done = Task.FromResult<BitmapImage?>(null);
        public BitmapImage? Early;
        public Action<BitmapImage>? EarlyReady;
    }

    private readonly Dictionary<string, StripJob> _stripJobs = new();  // running jobs per video

    /// <summary>
    /// Frames side by side in one image; null if the video cannot be read. early gets approximate images in advance
    /// if the exact ones take longer.
    /// </summary>
    private async Task<BitmapImage?> FilmstripAsync(string path, Action<BitmapImage>? early = null)
    {
        // Player and edit view often want the same thing shortly after each other: create it only once
        if (_stripJobs.TryGetValue(path, out var running))
        {
            if (running.Early != null) early?.Invoke(running.Early);
            else running.EarlyReady += early;
            return await running.Done;
        }
        var job = new StripJob { Path = path, EarlyReady = early };
        _stripJobs[path] = job;
        try { return await (job.Done = CreateFilmstripAsync(job)); }
        finally { _stripJobs.Remove(path); }
    }

    private static async Task<BitmapImage?> CreateFilmstripAsync(StripJob job)
    {
        string path = job.Path, strip = job.File = StripFile(path), folder = Path.GetDirectoryName(strip)!;
        Directory.CreateDirectory(folder);
        if (File.Exists(strip))
        {
            try { return await Task.Run(() => LoadBitmap(strip)); }
            catch (Exception ex) when (ex is IOException or NotSupportedException or FileFormatException or ArgumentException or UnauthorizedAccessException)
            {
                DebugLog.Write("WARN", "Damaged filmstrip, creating it again: " + DebugLog.Msg(ex));
                DeleteQuietly(strip);
            }
        }
        if (!File.Exists(strip))
        {
            string part = strip + ".part", first = strip + ".early";  // finish it first, then rename, otherwise a half image would count as done
            var result = await RunCoreJsonAsync(["--filmstrip", path, part, $"{StripCount}", "0", $"{StripHeight}", first], line =>  // 0 = width matching the video
            {
                if (line != "EARLY") return false;
                try
                {
                    job.Early = LoadBitmap(first);
                    job.EarlyReady?.Invoke(job.Early);
                }
                catch (Exception ex) when (ex is IOException or NotSupportedException or UnauthorizedAccessException)
                {
                    DebugLog.Write("WARN", "Early filmstrip: " + DebugLog.Msg(ex));  // the exact images are coming shortly
                }
                return true;
            });
            DeleteQuietly(first);
            if (result?["ok"]?.GetValue<bool>() != true)
            {
                DeleteQuietly(part);
                return null;
            }
            File.Move(part, strip, true);
            CleanOldCache(folder);
        }
        return await Task.Run(() => LoadBitmap(strip));
    }

    private static void DeleteQuietly(string file)
    {
        try { File.Delete(file); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }  // CleanOldCache removes it later
    }

    private static BitmapImage LoadBitmap(string path)
    {
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;  // Read the file right away and release it again
        image.UriSource = new Uri(path);
        image.EndInit();
        image.Freeze();
        return image;
    }

    /// <summary>Deletes cached images and waveforms that have not been needed for two weeks.</summary>
    private static void CleanOldCache(string folder)
    {
        try
        {
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles())
                if (file.LastAccessTimeUtc < DateTime.UtcNow.AddDays(-14) && file.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-14)) file.Delete();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // no big deal, the file then just stays there
        }
    }

    /// <summary>Starts "WrenClipEncoder.exe" with the arguments and reads the JSON response from stdout.</summary>
    /// <summary>Running helper processes and the video each one is reading.</summary>
    internal static readonly Dictionary<Process, string> CoreReaders = new();

    /// <summary>
    /// Cancels filmstrip, waveform and thumbnail for this video. While they are reading, it cannot be renamed or
    /// deleted; on the next opening they are created again.
    /// </summary>
    private static void StopReaders(string path)
    {
        foreach (var process in CoreReaders.Where(r => string.Equals(r.Value, path, StringComparison.OrdinalIgnoreCase)).Select(r => r.Key).ToList())
        {
            try
            {
                process.Kill();
                process.WaitForExit(2000);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // just finished by itself
            }
        }
    }

    /// <summary>arguments: command, video, further details. message gets every line and takes out interim messages (true). Call from the UI thread only.</summary>
    private static async Task<JsonObject?> RunCoreJsonAsync(string[] arguments, Func<string, bool>? message = null)
    {
        using var process = StartCore(arguments);
        CoreReaders[process] = arguments[1];
        string output;
        try
        {
            if (message == null) output = await process.StandardOutput.ReadToEndAsync();
            else
            {
                var rest = new StringBuilder();
                while (await process.StandardOutput.ReadLineAsync() is { } line)
                    if (!message(line)) rest.AppendLine(line);
                output = rest.ToString();
            }
            await process.WaitForExitAsync();
        }
        finally
        {
            CoreReaders.Remove(process);
        }
        if (string.IsNullOrWhiteSpace(output)) return null;  // older core without the command: no exception
        try { return JsonNode.Parse(output) as JsonObject; }
        catch (System.Text.Json.JsonException) { return null; }
    }

    /// <summary>input: the command reads instructions from standard input.</summary>
    internal static Process StartCore(IEnumerable<string> arguments, bool input = false)
    {
        var info = new ProcessStartInfo(Core.Exe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardInput = input,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (string argument in arguments) info.ArgumentList.Add(argument);  // quotes paths with spaces correctly
        var process = Process.Start(info) ?? throw new InvalidOperationException(L.T("WrenClipEncoder.exe konnte nicht gestartet werden."));
        DebugLog.CoreHelpers[process.Id] = info.ArgumentList.FirstOrDefault() ?? "";
        return process;
    }

    // ------------------------------------------------------------------ changes, undo

    /// <summary>Runs a change, remembers the state before it and updates everything.</summary>
    private void Change(Func<EditProject, bool> action)
    {
        if (_edit == null) return;
        string before = _edit.ToJson();
        if (!action(_edit)) return;
        _edit.KeepInside();
        _undo.Push(before);
        _redo.Clear();
        AfterChange();
    }

    private bool _titleRowShown;

    private void AfterChange()
    {
        if (_edit != null && _titleRowShown != _edit.Titles.Count > 0)  // the "Graphics" row appears or disappears: the audio tracks should stay visible
        {
            _titleRowShown = !_titleRowShown;
            FitTimelineHeight();
        }
        Timeline.Redraw();
        UpdateZoomControls();
        LoadInspector();
        SaveDraft();
    }

    private void Restore(Stack<string> from, Stack<string> to)
    {
        if (_edit == null || from.Count == 0) return;
        var project = EditProject.FromJson(from.Pop(), _edit.Duration);
        if (project == null) return;
        to.Push(_edit.ToJson());
        Show(project);
    }

    private void Show(EditProject project)
    {
        while (project.Tracks.Count < Timeline.Waves.Count) project.Tracks.Add(new EditTrack());  // State from before the audio tracks were loaded
        _edit = project;
        Timeline.Project = project;
        BuildTrackRows();
        AfterChange();
    }

    private void OnUndo(object sender, RoutedEventArgs e) => Restore(_undo, _redo);
    private void OnRedo(object sender, RoutedEventArgs e) => Restore(_redo, _undo);

    private void OnDirectEditStarting()
    {
        if (_edit == null) return;
        PausePlayback();
        _undo.Push(_edit.ToJson());
        _redoBefore = _redo.Reverse().ToArray();
        _redo.Clear();
    }

    /// <summary>The drag changed nothing after all: "Redo" stays valid.</summary>
    private void BringBackRedo()
    {
        foreach (string redo in _redoBefore) _redo.Push(redo);
        _redoBefore = [];
        UndoButton.IsEnabled = _undo.Count > 0;
        RedoButton.IsEnabled = _redo.Count > 0;
    }

    private void OnDragCancelled()
    {
        if (_edit == null || _undo.Count == 0 || EditProject.FromJson(_undo.Pop(), _edit.Duration) is not { } project) return;
        double at = Timeline.SeqPosition;
        Show(project);
        BringBackRedo();
        EdSeekSeq(at);
    }

    private void OnCropEdited()
    {
        if (_edit == null) return;
        Rect c = CropArea.Crop;
        (_edit.CropX, _edit.CropY, _edit.CropW, _edit.CropH) = (c.X, c.Y, c.Width, c.Height);
        AfterChange();
    }

    /// <summary>Once at startup: events of timeline and crop.</summary>
    private void WireEditor()
    {
        SetKeyToolTips();
        Timeline.Seek += time => EdSeekSeq(time);
        Timeline.LostMouseCapture += (_, _) => FinishVideoSeek();
        Timeline.SelectionChanged += LoadInspector;
        Timeline.EditStarting += OnDirectEditStarting;
        Timeline.Edited += AfterChange;
        Timeline.EditUndone += () => { if (_undo.Count > 0) _undo.Pop(); BringBackRedo(); };
        Timeline.EditCancelled += OnDragCancelled;
        Timeline.Notice += text => ShowToast(text);
        Timeline.Cut += SplitAt;
        Timeline.TrackToggled += OnTrackToggled;
        Timeline.MarkContext += OnMarkContext;
        Timeline.ViewChanged += UpdateZoomControls;
        Timeline.SizeChanged += (_, _) => UpdateZoomControls();
        // Timeline and picture take no focus: otherwise, after typing in the export name, the hotkeys would keep going into the text box.
        // Do not give it to the window: that passes it on to the last used text box (e.g. the search)
        EditArea.PreviewMouseDown += (_, _) => PlayerView.Focus();
        VideoFrame.PreviewMouseDown += (_, _) => PlayerView.Focus();
        CropArea.EditStarting += OnDirectEditStarting;
        CropArea.Edited += OnCropEdited;
        VolumeRange.AddHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler((_, _) => OnSliderGrabbed()), true);
        VolumeRange.AddHandler(Mouse.PreviewMouseUpEvent, new MouseButtonEventHandler((_, _) => SaveDraft()), true);
        AddHandler(Mouse.PreviewMouseUpEvent, new MouseButtonEventHandler((_, _) => OnSliderReleased()), true);  // for all sliders of the edit view, before their own SaveDraft
        BuildEffectsUi();  // Agent 3: color, transitions, motion, audio (MainWindow.Effects.cs)
    }

    /// <summary>A slider produces many values while dragging, but only one step for "Undo".</summary>
    private void OnSliderGrabbed()
    {
        if (_edit == null) return;
        _sliderBefore = _edit.ToJson();
        _redoBefore = _redo.Reverse().ToArray();
        _undo.Push(_sliderBefore);
        _redo.Clear();
    }

    private string? _sliderBefore;      // State when a slider was grabbed
    private string[] _redoBefore = [];

    /// <summary>On release: if nothing changed, no step for "Undo" is created (and "Redo" is kept).</summary>
    private void OnSliderReleased()
    {
        if (_sliderBefore == null) return;
        string before = _sliderBefore;
        _sliderBefore = null;
        if (_edit == null || _edit.ToJson() != before || _undo.Count == 0 || _undo.Peek() != before) return;
        _undo.Pop();
        foreach (string redo in _redoBefore) _redo.Push(redo);
        UndoButton.IsEnabled = _undo.Count > 0;
        RedoButton.IsEnabled = _redo.Count > 0;
    }

    // ------------------------------------------------------------------ tools (names and keys as in Premiere Pro)

    private void OnTool(object sender, RoutedEventArgs e)
    {
        if (Timeline != null && sender is FrameworkElement { Tag: string name }) Timeline.Tool = Enum.Parse<EditTool>(name);
    }

    private void OnSplit(object sender, RoutedEventArgs e) => SplitAt(Timeline.SeqPosition);

    /// <summary>Locked track: cutting tools, delete and trim are blocked (mute and solo are not).</summary>
    private bool EditsLocked()
    {
        if (_edit?.Tracks.Any(t => t.Locked) != true) return false;
        ShowToast(L.T("Die Spur ist gesperrt."));
        return true;
    }

    private void SplitAt(double at)
    {
        if (EditsLocked()) return;
        bool done = false;
        Change(p => done = p.SplitAt(at));
        if (done) Timeline.Select(_edit!.SegmentAtSequence(at + 0.001));
        else ShowToast(L.T("Hier lässt sich nicht teilen: Die Stelle liegt an einer Kante oder in einer Lücke."));
    }

    /// <summary>Del: lift out the segment, the gap stays. A selected gap closes.</summary>
    private void OnLiftSelection(object sender, RoutedEventArgs e) => DeleteSelection(gap: Timeline.Selected is not { Deleted: true });

    /// <summary>Shift+Del: delete and close up.</summary>
    private void OnRippleDelete(object sender, RoutedEventArgs e) => DeleteSelection(gap: false);

    private void DeleteSelection(bool gap)
    {
        if (Timeline is { TitleHasFocus: true, SelectedTitle: { } title } && _edit!.Titles.Contains(title))
        {
            OnDeleteTitle(title);
            Timeline.Select(Timeline.Selected);
            return;
        }
        if (Timeline.SelectedMark is { } mark)
        {
            Change(p => p.Marks.Remove(mark));
            Timeline.Select(Timeline.Selected);
            return;
        }
        if (EditsLocked()) return;
        var items = Timeline.SelectedAll.ToList();
        if (items.Count == 0)
        {
            ShowToast(L.T("Wähle zuerst ein Segment in der Zeitleiste aus."));
            return;
        }
        double at = _edit!.StartOf(items[0]);
        bool done = false;
        Change(p => done = p.Remove(items, gap));  // only one step for "Undo", even with a multi-selection
        if (!done)
        {
            ShowToast(L.T("Das geht nicht: Es würde nichts übrig bleiben."));
            return;
        }
        Timeline.Select(_edit.SegmentAtSequence(at) ?? _edit.Live.Last());
        EdSeekSeq(at);
    }

    /// <summary>Removes a range of the sequence (lift/extract with In and Out).</summary>
    private bool DeleteRange(double from, double to, bool gap)
    {
        bool done = false;
        Change(p => done = p.DeleteSeq(from, to, gap));
        if (!done)
        {
            ShowToast(L.T("Das geht nicht: Es würde nichts übrig bleiben."));
            return false;
        }
        Timeline.Select(_edit!.SegmentAtSequence(from) ?? _edit.Live.Last());
        EdSeekSeq(from);
        return true;
    }

    private void OnSetIn(object sender, RoutedEventArgs e) => SetRange(Timeline.SeqPosition, null);
    private void OnSetOut(object sender, RoutedEventArgs e) => SetRange(null, Timeline.SeqPosition);

    private void SetRange(double? from, double? to) => Change(p =>
    {
        if (from != null)
        {
            p.InPoint = from;
            if (p.OutPoint <= from) p.OutPoint = null;
        }
        if (to != null)
        {
            p.OutPoint = to;
            if (p.InPoint >= to) p.InPoint = null;
        }
        return true;
    });

    private void OnGoToIn(object sender, RoutedEventArgs e) => EdSeekSeq(_edit?.InPoint ?? 0);
    private void OnGoToOut(object sender, RoutedEventArgs e) => EdSeekSeq(_edit?.OutPoint ?? _edit?.OutputLength ?? 0);

    private void OnLift(object sender, RoutedEventArgs e) => CutRange(gap: true);
    private void OnExtract(object sender, RoutedEventArgs e) => CutRange(gap: false);

    private void CutRange(bool gap)
    {
        if (EditsLocked()) return;
        if (_edit is not { HasRange: true } p)
        {
            ShowToast(L.T("Setze zuerst In (I) und Out (O), um einen Bereich zu entfernen."));
            return;
        }
        if (!DeleteRange(p.InPoint ?? 0, p.OutPoint ?? p.OutputLength, gap)) return;
        _edit.InPoint = _edit.OutPoint = null;  // belongs to the same "Undo" step
        AfterChange();
    }

    /// <summary>Q and W: trim the start or end of the segment up to the playhead, the rest moves up.</summary>
    private void TrimToHead(bool start)
    {
        if (_edit == null || EditsLocked()) return;
        if (_edit.Head is not { Deleted: false } segment) return;
        double at = segment.Freeze ? segment.Start + (Timeline.SeqPosition - _edit.StartOf(segment)) * segment.Speed : Timeline.Position;  // Source time under the playhead
        if (at - segment.Start < 0.05 || segment.End - at < 0.05) return;
        Change(p =>
        {
            p.MoveEdge(segment, start, at, ripple: true);
            p.Normalize();
            return true;
        });
        double first = _edit.StartOf(segment);
        EdSeekSeq(start ? first : first + segment.OutputLength - 1 / _editFps);
    }

    private void OnAddMark(object sender, RoutedEventArgs e)
    {
        double at = Timeline.SeqPosition;
        Change(p =>
        {
            if (p.Marks.Any(m => Math.Abs(m.Time - at) < 0.05)) return false;
            p.Marks.Add(new EditMark { Time = at, Name = L.F("Marke {0}", p.Marks.Count + 1) });
            p.Marks.Sort((a, b) => a.Time.CompareTo(b.Time));
            return true;
        });
    }

    // ------------------------------------------------------------------ Agent 2: marker list, color, name

    /// <summary>Shift+M / Ctrl+Shift+M: to the next or previous marker.</summary>
    private void GoToMark(int direction)
    {
        if (_edit == null) return;
        var marks = _edit.Marks.Select(m => m.Time).OrderBy(t => t).ToList();
        double at = Timeline.SeqPosition;
        double? target = direction > 0 ? marks.Where(t => t > at + 0.01).Select(t => (double?)t).FirstOrDefault() : marks.Where(t => t < at - 0.01).Select(t => (double?)t).LastOrDefault();
        if (target is { } to) EdSeekSeq(to);
    }

    private void OnMarkList(object sender, RoutedEventArgs e)
    {
        if (_edit == null || sender is not FrameworkElement target) return;
        var menu = new ContextMenu();
        DropDown.Attach(menu, target, "Above");
        foreach (var mark in _edit.Marks.OrderBy(m => m.Time))
        {
            var item = new MenuItem { Header = $"{MarkTime(mark.Time)}   {mark.Name}", Icon = new System.Windows.Shapes.Ellipse { Width = 10, Height = 10, Fill = MarkBrush(mark) } };
            double time = mark.Time;
            item.Click += (_, _) => EdSeekSeq(time);
            menu.Items.Add(item);
        }
        if (menu.Items.Count == 0) menu.Items.Add(new MenuItem { Header = L.T("Noch keine Marken (M setzt eine)"), IsEnabled = false });
        menu.IsOpen = true;
    }

    /// <summary>mm:ss.f, from one hour on h:mm:ss.f.</summary>
    private static string MarkTime(double seconds)
    {
        var t = TimeSpan.FromSeconds(seconds);
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t:mm\\:ss\\.f}" : $"{t:mm\\:ss\\.f}";
    }

    private static Brush MarkBrush(EditMark mark) => (Brush)new BrushConverter().ConvertFromString(EditMark.Colors[Math.Clamp(mark.Color, 0, EditMark.Colors.Length - 1)])!;

    /// <summary>Right-click on a marker: rename, color, delete.</summary>
    private void OnMarkContext(EditMark mark)
    {
        var menu = new ContextMenu();
        var rename = new MenuItem { Header = L.T("Umbenennen …") };
        rename.Click += (_, _) =>
        {
            string? name = PromptDialog.Show(this, L.T("Marke umbenennen"), L.T("Name der Marke:"), mark.Name);
            if (!string.IsNullOrWhiteSpace(name)) Change(p => { mark.Name = name.Trim(); return true; });
        };
        menu.Items.Add(rename);
        var colours = new MenuItem { Header = L.T("Farbe") };
        for (int i = 0; i < EditMark.Colors.Length; i++)
        {
            int index = i;
            var item = new MenuItem { Header = ColourName(i), Icon = new System.Windows.Shapes.Ellipse { Width = 10, Height = 10, Fill = (Brush)new BrushConverter().ConvertFromString(EditMark.Colors[i])! }, IsChecked = mark.Color == i };
            item.Click += (_, _) => Change(p => { mark.Color = index; return true; });
            colours.Items.Add(item);
        }
        menu.Items.Add(colours);
        var delete = new MenuItem { Header = L.T("Löschen"), Style = (Style)FindResource("MenuItemDanger") };
        delete.Click += (_, _) => { Change(p => p.Marks.Remove(mark)); Timeline.Select(Timeline.Selected); };
        menu.Items.Add(delete);
        menu.IsOpen = true;
    }

    private static string ColourName(int i) => i switch { 0 => L.T("Gelb"), 1 => L.T("Blau"), 2 => L.T("Rot"), 3 => L.T("Grün"), 4 => L.T("Violett"), _ => L.T("Rosa") };

    private void OnToggleSnap(object sender, RoutedEventArgs e)
    {
        if (!_edLoading) Change(p => { p.Snap = SnapToggle.IsChecked == true; return true; });
    }

    private void OnTrackToggled(int track, int kind)
    {
        Change(p =>
        {
            var t = p.Tracks[track];
            if (kind == 2) t.Locked = !t.Locked;
            else if (kind == 3) t.Hidden = !t.Hidden;
            else if (kind == 1) t.Solo = !t.Solo;
            else t.Mute = !t.Mute;
            return true;
        });
        Timeline.InvalidateMeasure();
        BuildTrackRows();
    }

    private void OnZoomToSelection(object sender, RoutedEventArgs e) => Timeline.ZoomToSelection();
    private void OnZoomFit(object sender, RoutedEventArgs e) => Timeline.Zoom = 1;

    private void OnZoomChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        // Slider 0 … 1 logarithmic: each step enlarges by the same factor
        if (!_edLoading && Timeline != null) Timeline.Zoom = Math.Pow(Timeline.MaxZoom, ZoomRange.Value);
    }

    private void OnTimelineScroll(object sender, System.Windows.Controls.Primitives.ScrollEventArgs e) => Timeline.Offset = e.NewValue;

    private void UpdateZoomControls()
    {
        bool before = _edLoading;
        _edLoading = true;
        ZoomRange.Value = Math.Log(Timeline.Zoom) / Math.Log(Timeline.MaxZoom);
        double hidden = Math.Max(0, Timeline.ViewLength - Timeline.VisibleSeconds);
        TimelineScroll.Visibility = hidden > 0.01 ? Visibility.Visible : Visibility.Hidden;
        TimelineScroll.Maximum = hidden;
        TimelineScroll.ViewportSize = Timeline.VisibleSeconds;
        TimelineScroll.LargeChange = Timeline.VisibleSeconds * 0.8;
        TimelineScroll.Value = Timeline.Offset;
        _edLoading = before;
    }

    private void OnInspectorResize(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e) =>
        EditInspector.Width = Math.Clamp(EditInspector.ActualWidth + e.HorizontalChange, 360, 440);

    private bool _timelineSized;  // the user has set the height themselves

    /// <summary>Show all audio tracks, as far as there is room next to the picture.</summary>
    private void FitTimelineHeight()
    {
        if (_timelineSized || PlayerView.ActualHeight < 1) return;
        Timeline.Measure(new Size(Math.Max(300, Timeline.ActualWidth), double.PositiveInfinity));
        EditArea.Height = Math.Clamp(Timeline.DesiredSize.Height + 68, 288, Math.Max(288, PlayerView.ActualHeight - 350));  // 68: margins, header, scroll bar
    }

    private void OnTimelineResize(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e)
    {
        _timelineSized = true;
        EditArea.Height = Math.Clamp(EditArea.ActualHeight - e.VerticalChange, 190, Math.Max(190, PlayerView.ActualHeight - 350));
    }

    // ------------------------------------------------------------------ effect settings, mixer, export, project

    /// <summary>Mouse wheel over the tab strip moves it horizontally if not all tabs fit.</summary>
    private void OnInspectorTabWheel(object sender, MouseWheelEventArgs e)
    {
        SmoothScroll.By(InspectorTabScroll, -e.Delta, () => InspectorTabScroll.HorizontalOffset, InspectorTabScroll.ScrollToHorizontalOffset, () => InspectorTabScroll.ScrollableWidth);
        e.Handled = true;
    }

    /// <summary>A tab was selected (also by keyboard or from the timeline): bring it into view.</summary>
    private RadioButton? _lastInspectorTab;

    private void OnInspectorTabShown(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not RadioButton tab) return;
        // The bar under the tab glides from the previous to the new one; it sits in the tab and therefore scrolls along with the strip
        var previous = _lastInspectorTab;
        _lastInspectorTab = tab;
        if (previous != null && !ReferenceEquals(previous, tab) && VisualTreeHelper.GetParent(tab) is Visual panel)
        {
            tab.ApplyTemplate();
            Motion.Glide(tab.Template.FindName("Bar", tab) as FrameworkElement, previous, tab, panel, true, 16, 220, tab, Control.ForegroundProperty);  // 16 = margin of the bar left + right
        }
        Dispatcher.BeginInvoke(new Action(() => tab.BringIntoView()), DispatcherPriority.Loaded);
    }

    private void OnInspectorTab(object sender, RoutedEventArgs e)
    {
        if (PageExport == null || PageProject == null || PageSegment == null || PageAudio == null || DialogHost == null) return;
        static Visibility On(RadioButton tab) => tab.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageProject.Visibility = On(TabProject);
        PageSegment.Visibility = On(TabSegment);
        PageAudio.Visibility = On(TabAudio);
        PageExport.Visibility = On(TabExport);
        if (PageTitles != null) PageTitles.Visibility = On(TabTitles);
        if (TabProject.IsChecked == true) ShowProjectList();
    }

    /// <summary>"Project": all recordings and clips, one click opens them in the edit view.</summary>
    private void ShowProjectList()
    {
        bool before = _edLoading;
        _edLoading = true;
        ProjectList.ItemsSource = _allRecordings.OrderByDescending(r => r.Modified).ToList();
        ProjectList.SelectedItem = _allRecordings.FirstOrDefault(r => r.FilePath == _currentRow?.FilePath);
        _edLoading = before;
    }

    private void OnProjectPicked(object sender, SelectionChangedEventArgs e)
    {
        if (_edLoading || ProjectList.SelectedItem is not RecordingRow row || row.FilePath == _currentRow?.FilePath) return;
        if (_export != null)
        {
            ShowToast(L.T("Während des Exports lässt sich kein anderer Clip öffnen."));
            ShowProjectList();
            return;
        }
        if (!LeaveEditor())
        {
            ShowProjectList();
            return;
        }
        OpenPlayer(row);
        EditToggle.IsChecked = true;
    }

    private static IEnumerable<RadioButton> Choices(Panel panel) => panel.Children.OfType<RadioButton>();

    private static void Choose(Panel panel, string value)
    {
        foreach (var button in Choices(panel)) button.IsChecked = (string)button.Tag == value;
    }

    /// <summary>Shows the draft in all controls.</summary>
    private void LoadInspector()
    {
        if (_edit == null || ExportInfo == null) return;
        bool before = _edLoading;
        _edLoading = true;
        var s = Timeline.Selected;
        bool live = s is { Deleted: false };
        if (s == null)
        {
            SegmentTitle.Text = L.T("Kein Segment ausgewählt");
        }
        else
        {
            double start = _edit.StartOf(s);
            string range = $"{FormatTime(TimeSpan.FromSeconds(start))} – {FormatTime(TimeSpan.FromSeconds(start + s.OutputLength))}";
            SegmentTitle.Text = live ? L.F("Segment {0}, {1}", _edit.Live.ToList().IndexOf(s) + 1, range) : L.F("Lücke, {0}", range);
        }
        if (Timeline.SelectedAll.Count(x => !x.Deleted) is > 1 and var many) SegmentTitle.Text = L.F("{0} Segmente gewählt", many);
        SegmentOptions.IsEnabled = live;
        if (s != null)
        {
            Choose(SpeedChoice, s.Speed.ToString("0.##", Inv));
            SpeedText.Text = L.F("{0:0} %", s.Speed * 100);
            Choose(FadeInChoice, s.FadeIn.ToString("0.##", Inv));
            Choose(FadeOutChoice, s.FadeOut.ToString("0.##", Inv));
            VolumeRange.Value = s.Volume;
            RampSwitch.IsChecked = s.Ramp;
            RampRow.IsEnabled = Math.Abs(s.Speed - 1) > 0.001;
        }
        VolumeText.Text = Decibel(VolumeRange.Value);
        Choose(AspectChoice, _edit.Aspect);
        CropCenter.IsEnabled = _edit.IsCropped;

        var part = _edit.ForExport();  // null: nothing lies between In and Out
        var output = part ?? _edit;
        Choose(RangeChoice, _edit.HasRange && _edit.RangeOnly ? "range" : "all");
        foreach (var button in Choices(RangeChoice)) button.IsEnabled = (string)button.Tag == "all" || _edit.HasRange;
        Choose(HeightChoice, _edit.MaxHeight.ToString(Inv));
        Choose(ContainerChoice, _edit.Container);
        Choose(CodecChoice, _edit.Codec);
        Choose(QualityChoice, _edit.Quality.ToString(Inv));
        Choose(ModeChoice, output.WillEncode ? "encode" : "copy");
        foreach (var button in Choices(ModeChoice)) button.IsEnabled = (string)button.Tag == "encode" || !output.NeedsEncode;
        EdCodecRow.IsEnabled = EdQualityRow.IsEnabled = output.WillEncode;
        ModeHint.Text = output.NeedsEncode ? L.T("Effekte, Lücken, Bildausschnitt oder eine kleinere Auflösung brauchen eine Neukodierung.")
            : output.WillEncode ? L.T("Schneidet auf das Bild genau. Dauert länger, weil das Video neu kodiert wird.")
            : L.T("In Sekunden fertig und ohne Qualitätsverlust. Der Anfang jedes Segments rastet bis zu einige Sekunden früher ein.");
        int count = output.Live.Count();
        if (_export == null) ExportButton.Content = _edit.Output.Gif ? L.T("GIF erstellen") : L.T("Exportieren");
        ExportInfo.Text = L.F(count == 1 ? "{0} Segment, Länge {1}" : "{0} Segmente, Länge {1}", count, FormatTime(TimeSpan.FromSeconds(Math.Round(output.OutputLength))));
        if (part == null) ExportInfo.Text = L.T("Zwischen In und Out liegt nichts");
        OutputText.Text = Timecode(_edit.OutputLength);
        SnapToggle.IsChecked = _edit.Snap;
        UndoButton.IsEnabled = _undo.Count > 0;
        RedoButton.IsEnabled = _redo.Count > 0;
        CropArea.Set(new Rect(_edit.CropX, _edit.CropY, _edit.CropW, _edit.CropH), _edit.Aspect == "free");
        _edLoading = before;
        RefreshTitles();       // Graphics and export presets: own files
        RefreshExportState();
        ShowSeq(Timeline.SeqPosition);  // the timecode depends on the cuts before it
    }

    private static string Decibel(double value) => Math.Abs(value) < 0.05 ? "0 dB" : $"{value:+0;−0} dB";

    /// <summary>Hours:minutes:seconds:frames, as in Premiere.</summary>
    private string Timecode(double seconds)
    {
        int rate = Math.Max(1, (int)Math.Round(_editFps));
        long frames = (long)(Math.Max(0, seconds) * rate + 0.01), whole = frames / rate;
        return $"{whole / 3600:00}:{whole / 60 % 60:00}:{whole % 60:00}:{frames % rate:00}";
    }

    /// <summary>Shared handler of all selection bars; the name of the bar says what changes, the Tag gives the value.</summary>
    private void OnEditChoice(object sender, RoutedEventArgs e)
    {
        if (_edLoading || _edit == null || sender is not RadioButton { Parent: Panel panel, Tag: string value }) return;
        double Number() => double.Parse(value, Inv);
        Change(p =>
        {
            var chosen = SelectedLive();
            switch (panel.Name)
            {
                case nameof(SpeedChoice): foreach (var s in chosen) { s.Speed = Number(); s.ResetRamp(); } break;
                case nameof(FadeInChoice): foreach (var s in chosen) s.FadeIn = Number(); break;
                case nameof(FadeOutChoice): foreach (var s in chosen) s.FadeOut = Number(); break;
                case nameof(AspectChoice): SetAspect(p, value); break;
                case nameof(HeightChoice): p.MaxHeight = (int)Number(); break;
                case nameof(ContainerChoice): p.Container = value; break;
                case nameof(CodecChoice): p.Codec = value; break;
                case nameof(QualityChoice): p.Quality = (int)Number(); break;
                case nameof(ModeChoice): p.Mode = value; break;
                case nameof(RangeChoice): p.RangeOnly = value == "range"; break;
                default: return false;
            }
            return true;
        });
    }

    /// <summary>Speed, fades and volume apply to all selected segments.</summary>
    private List<EditSegment> SelectedLive() => Timeline.SelectedAll.Where(s => !s.Deleted).ToList();

    private void SetAspect(EditProject p, string aspect)
    {
        p.Aspect = aspect;
        if (aspect == "source")
        {
            (p.CropX, p.CropY, p.CropW, p.CropH) = (0, 0, 1, 1);
            return;
        }
        if (aspect == "free")
        {
            if (!p.IsCropped) (p.CropX, p.CropY, p.CropW, p.CropH) = (0.1, 0.1, 0.8, 0.8);
            return;
        }
        double target = aspect switch { "9:16" => 9 / 16.0, "1:1" => 1, _ => 16 / 9.0 }, video = CropArea.VideoAspect;
        p.CropW = Math.Min(1, target / video);
        p.CropH = Math.Min(1, video / target);
        if (p.CropW > 0.99) p.CropW = 1;
        if (p.CropH > 0.99) p.CropH = 1;
        p.CropX = (1 - p.CropW) / 2;
        p.CropY = (1 - p.CropH) / 2;
    }

    private void OnCenterCrop(object sender, RoutedEventArgs e) =>
        Change(p => { p.CropX = (1 - p.CropW) / 2; p.CropY = (1 - p.CropH) / 2; return true; });

    private void OnSegmentVolume(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_edLoading || _edit == null || Timeline.Selected == null) return;
        foreach (var s in SelectedLive()) s.Volume = VolumeRange.Value;
        Timeline.Redraw();
        LoadInspector();
    }

    private void OnRamp(object sender, RoutedEventArgs e)
    {
        if (!_edLoading && Timeline.Selected != null) Change(_ => { foreach (var s in SelectedLive()) { s.Ramp = RampSwitch.IsChecked == true; s.ResetRamp(); } return true; });
    }

    /// <summary>Per audio track: name, switches and volume.</summary>
    private void BuildTrackRows()
    {
        TrackRows.Children.Clear();
        if (_edit == null) return;
        for (int i = 0; i < Math.Min(Timeline.Waves.Count, _edit.Tracks.Count); i++)
        {
            int index = i;
            var track = _edit.Tracks[i];
            var name = new TextBlock { Text = Timeline.Waves[i].Name, FontSize = 13, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            var use = new CheckBox { Style = (Style)FindResource("Switch"), IsChecked = !track.Mute, ToolTip = L.T("Spur in den fertigen Clip übernehmen") };
            var head = new DockPanel { MinHeight = 24, Margin = new Thickness(0, i == 0 ? 0 : 14, 0, 8) };
            DockPanel.SetDock(use, Dock.Right);
            head.Children.Add(use);
            head.Children.Add(name);
            var value = new TextBlock { Text = Decibel(track.Gain), Width = 56, TextAlignment = TextAlignment.Right, FontSize = 13, FontFamily = (FontFamily)FindResource("UiFont"), VerticalAlignment = VerticalAlignment.Center };
            System.Windows.Documents.Typography.SetNumeralAlignment(value, FontNumeralAlignment.Tabular);
            var range = new Slider { Style = (Style)FindResource("Range"), Minimum = -24, Maximum = 12, TickFrequency = 1, IsSnapToTickEnabled = true, Value = track.Gain, IsEnabled = !track.Mute && !track.Locked, Focusable = false };
            var line = new DockPanel { Height = 34 };
            DockPanel.SetDock(value, Dock.Right);
            line.Children.Add(value);
            line.Children.Add(range);
            System.Windows.Automation.AutomationProperties.SetName(range, L.F("Lautstärke {0}", name.Text));

            range.AddHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler((_, _) => OnSliderGrabbed()), true);
            range.AddHandler(Mouse.PreviewMouseUpEvent, new MouseButtonEventHandler((_, _) => SaveDraft()), true);
            range.ValueChanged += (_, _) =>
            {
                if (_edit == null) return;
                _edit.Tracks[index].Gain = range.Value;
                value.Text = Decibel(range.Value);
                LoadInspector();
            };
            use.Click += (_, _) =>
            {
                range.IsEnabled = use.IsChecked == true;
                Change(p => { p.Tracks[index].Mute = use.IsChecked != true; return true; });
            };
            TrackRows.Children.Add(head);
            TrackRows.Children.Add(line);
        }
        TrackHint.Text = Timeline.Waves.Count switch
        {
            0 => L.T("Dieses Video hat keine Tonspur."),
            1 => L.T("Lautstärke der ganzen Spur. Zusätzlich lässt sich jedes Segment einzeln anpassen."),
            _ => L.T("Du hörst alle eingeschalteten Spuren zusammen. Ist der Mix an, hörst du nur ihn, denn er enthält die anderen schon. Der fertige Clip enthält alle eingeschalteten Spuren."),
        };
    }

    // ------------------------------------------------------------------ preview

    private void PausePlayback()
    {
        if (!_isPlaying) return;
        EndGapless(keepPosition: true);
        _inGap = false;
        Player.Pause();
        _editAudio?.Follow(0, 1, false, []);
        SetPlaying(false);
    }

    /// <summary>Seeks in the sequence; the video follows to the source position of the segment at that point.</summary>
    private void EdSeekSeq(double seq)
    {
        if (_edit == null) return;
        PausePlayback();
        seq = Math.Clamp(seq, 0, _edit.OutputLength);
        Timeline.SeqPosition = seq;  // also determines the segment under the playhead
        if (_edit.Head is { Deleted: false })
        {
            double source = Math.Clamp(_edit.ToSource(seq), 0, Math.Max(0, _edit.Duration - 0.01));
            _jumpGuard = DateTime.UtcNow.AddMilliseconds(250);
            _jumpTo = source;
            if (Player.Source != null) SeekVideo(source);
        }
        else
        {
            Scrub.Hide();
        }
        ShowSeq(seq);
    }

    private double? _videoSeek;  // while dragging: position the video only jumps to after release

    /// <summary>
    /// Show the picture at the source position. The frame reader is there instantly; the video itself seeks sluggishly and
    /// therefore follows only after release while dragging (FinishVideoSeek).
    /// </summary>
    private void SeekVideo(double source)
    {
        OpenScrub();
        Scrub.Show(source);
        if (Timeline.IsMouseCaptured && Scrub.IsReady)
        {
            _videoSeek = source;
            if (_fxImage != null) _fxImage.Visibility = Visibility.Collapsed;  // the rendered still belongs to the old position
            return;
        }
        _videoSeek = null;
        Player.Position = TimeSpan.FromSeconds(source);
        ReleaseScrub(source);
    }

    private void FinishVideoSeek()
    {
        if (_videoSeek is not { } source) return;
        _videoSeek = null;
        if (Player.Source == null || !Editing) return;
        _jumpGuard = DateTime.UtcNow.AddMilliseconds(250);
        Player.Position = TimeSpan.FromSeconds(source);
        ReleaseScrub(source);
        RequestFxPreview();
    }

    /// <summary>Source time of the original (applies to the first matching segment, with copies the one under the playhead).</summary>
    private void EdSeek(double source)
    {
        if (_edit != null) EdSeekSeq(_edit.ToSequence(source));
    }

    private void ShowSeq(double seq)
    {
        if (_edit == null) return;
        Timeline.SeqPosition = seq;
        EditTime.Text = SequenceTime.Text = Timecode(seq);
        ApplyPreview(Timeline.Position);
        FxPositionChanged();  // Agent 3: update sliders, effect preview image
    }

    /// <summary>Apply speed, volume and fades of the segment under the playhead to the player (time: source time there).</summary>
    private void ApplyPreview(double time)
    {
        if (_edit == null || !Editing || _edit.Head is not { } s) return;
        double speed = Math.Clamp(Math.Round(s.SpeedAt(time) * 20) / 20 * _shuttle, 0.25, 8);
        if (Math.Abs(Player.SpeedRatio - speed) > 0.01) Player.SpeedRatio = speed;
        double fade = s.Deleted ? (s.Gap ? 0 : 1) : s.FadeAt(time);
        FadeShade.Opacity = 1 - fade;
        var track = _edit.Tracks.FirstOrDefault();
        double gain = track == null ? 1 : _edit.IsSilent(track) ? 0 : Math.Pow(10, (track.Gain + (s.Deleted ? 0 : s.Volume)) / 20);
        bool mixed = MixTracks(time, VolumeBar.Value * fade, s.Deleted ? 0 : s.Volume);
        Player.Volume = mixed ? 0 : Math.Clamp(VolumeBar.Value * gain * fade, 0, 1);
        GaplessMirrorVolume();  // Agent 3: during the seamless switch the second player plays
        double level = 0;
        if (_isPlaying)
            foreach (int i in AudibleTracks())
            {
                int[] peaks = Timeline.Waves[i].Peaks;
                if (peaks.Length == 0) continue;
                double own = Math.Pow(10, (_edit.Tracks[i].Gain + (s.Deleted ? 0 : s.Volume)) / 20);
                level = Math.Max(level, peaks[Math.Clamp((int)(time / _edit.Duration * peaks.Length), 0, peaks.Length - 1)] / 100.0 * own * fade);
            }
        Meter.Level = level;
    }

    private EditAudio? _editAudio;

    /// <summary>
    /// The tracks to be heard. The mix is always the first track and already contains the others: while it is on, only it plays,
    /// otherwise everything would sound twice. Without it all tracks that are on play together.
    /// </summary>
    private List<int> AudibleTracks()
    {
        if (_edit == null) return [];
        var on = Enumerable.Range(0, Math.Min(Timeline.Waves.Count, _edit.Tracks.Count)).Where(i => !_edit.IsSilent(_edit.Tracks[i])).ToList();
        return on.Count > 1 && on[0] == 0 && (Timeline.Waves[0].Name + " ").StartsWith("Mix ", StringComparison.Ordinal) ? [0] : on;
    }

    /// <summary>Plays the tracks the player of Windows can't: anything but the first one alone. False = the player's own sound counts.</summary>
    private bool MixTracks(double time, double volume, double segmentGain)
    {
        var tracks = AudibleTracks();
        bool needed = tracks.Count > 1 || (tracks.Count == 1 && tracks[0] > 0);
        if (needed && _currentPath != null && (_editAudio == null || _editAudio.FilePath != _currentPath))
        {
            CloseEditAudio();
            try
            {
                _editAudio = new EditAudio(_currentPath);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                DebugLog.Write("WARN", "Edit audio: " + DebugLog.Msg(ex));
                return false;
            }
        }
        if (_editAudio is not { } audio) return false;
        var gains = new float[_edit!.Tracks.Count];
        if (needed && !Player.IsMuted)
            foreach (int i in tracks) gains[i] = (float)(volume * Math.Pow(10, (_edit.Tracks[i].Gain + segmentGain) / 20));
        audio.Follow(Player.Position.TotalSeconds, Player.SpeedRatio, needed && _isPlaying && !_inGap, gains);
        return needed && audio.Ready;
    }

    private void CloseEditAudio()
    {
        _editAudio?.Dispose();
        _editAudio = null;
    }

    private bool _inGap;                                   // Gap: time runs on without video
    private double _gapFrom;                               // Sequence time on entering the gap
    private readonly Stopwatch _gapClock = new();

    /// <summary>From the playback timer: show the position and jump to the right source position at segment boundaries.</summary>
    private void EditTick(double time)
    {
        if (_edit == null) return;
        if (!_isPlaying)
        {
            Meter.Level = 0;
            _editAudio?.Follow(time, 1, false, []);
            return;
        }
        if (_inGap)
        {
            TickGap();
            return;
        }
        if (_bufShowing)  // Agent 3: seamless boundary, the second player is in front (MainWindow.Gapless.cs)
        {
            GaplessFront();
            return;
        }
        if (_edit.Head is not { } seg) return;
        if (seg.Deleted)  // playback started in a gap
        {
            EnterGap(seg, Timeline.SeqPosition);
            return;
        }
        bool arrived = time >= _jumpTo - 0.05 && time <= _jumpTo + 0.25 * Player.SpeedRatio + 0.1;
        if (arrived && _jumpClock.IsRunning)
        {
            DebugLog.Write("VIEW", $"Cut boundary with jump: {_jumpClock.ElapsedMilliseconds} ms until the new frame");
            _jumpClock.Reset();
        }
        if (DateTime.UtcNow < _jumpGuard && !arrived) return;
        GaplessPrepare(seg, time);
        // Jump slightly before the end so that the gap caused by seeking in the video stays short
        if (time >= seg.End - 0.03 * Player.SpeedRatio || time < seg.Start - 0.5)
        {
            if (!GaplessSwap(seg)) NextSegment(seg);
            return;
        }
        ShowSeq(_edit.StartOf(seg) + seg.PlayOutput(Math.Clamp(time, seg.Start, seg.End)));
        Timeline.Follow();
    }

    /// <summary>On to the next segment of the sequence: seamlessly if it continues in the original, otherwise with a jump; gaps run without video.</summary>
    private void NextSegment(EditSegment seg)
    {
        if (_edit == null) return;
        double seqEnd = _edit.StartOf(seg) + seg.OutputLength;
        var next = _edit.Segments.Skip(_edit.Segments.IndexOf(seg) + 1).FirstOrDefault(x => x.InSequence);
        if (next == null)
        {
            PausePlayback();
            ShowSeq(_edit.OutputLength);
            return;
        }
        if (next.Deleted)
        {
            ShowSeq(seqEnd + 1e-4);
            EnterGap(next, seqEnd);
            return;
        }
        ShowSeq(seqEnd + 1e-4);
        if (Math.Abs(next.Start - seg.End) > 0.03 || Math.Abs(next.Speed - seg.Speed) > 0.001)
        {
            _jumpClock.Restart();
            _jumpGuard = DateTime.UtcNow.AddMilliseconds(250);
            _jumpTo = next.Start;
            Player.Position = TimeSpan.FromSeconds(next.Start);
        }
    }

    private void EnterGap(EditSegment gap, double from)
    {
        _inGap = true;
        _gapFrom = from;
        _gapClock.Restart();
        Player.Pause();
        _editAudio?.Follow(0, 1, false, []);
        ShowSeq(from);
    }

    private void TickGap()
    {
        if (_edit?.Head is not { Deleted: true } gap)
        {
            _inGap = false;
            return;
        }
        double seq = _gapFrom + _gapClock.Elapsed.TotalSeconds * _shuttle, end = _edit.StartOf(gap) + gap.OutputLength;
        if (seq < end)
        {
            ShowSeq(seq);
            Timeline.Follow();
            return;
        }
        _inGap = false;
        var next = _edit.Segments.Skip(_edit.Segments.IndexOf(gap) + 1).FirstOrDefault(x => x.InSequence);
        if (next == null)
        {
            PausePlayback();
            ShowSeq(_edit.OutputLength);
            return;
        }
        ShowSeq(end + 1e-4);
        if (next.Deleted)
        {
            EnterGap(next, end);
            return;
        }
        _jumpGuard = DateTime.UtcNow.AddMilliseconds(250);
        _jumpTo = next.Start;
        Player.Position = TimeSpan.FromSeconds(next.Start);
        Player.Play();
    }

    /// <summary>Play from the timeline position; from the end it starts over.</summary>
    private void OnEditPlay(object sender, RoutedEventArgs e)
    {
        _shuttle = 1;
        if (_edit != null && !_isPlaying && Player.Source != null && Timeline.SeqPosition >= _edit.OutputLength - 0.1) EdSeekSeq(0);
        OnPlayPause(sender, e);
    }

    /// <summary>L: play, each further press twice as fast (up to 4x).</summary>
    private void ShuttleForward(RoutedEventArgs e)
    {
        if (!_isPlaying) OnEditPlay(this, e);
        else _shuttle = Math.Min(4, _shuttle * 2);
    }

    private void OnFrameBack(object sender, RoutedEventArgs e) => Step(-1 / _editFps);
    private void OnFrameForward(object sender, RoutedEventArgs e) => Step(1 / _editFps);

    /// <summary>Step in the sequence.</summary>
    private void Step(double seconds)
    {
        if (_edit != null) EdSeekSeq(Timeline.SeqPosition + seconds);
    }

    private void JumpToCut(int direction)
    {
        if (_edit == null) return;
        double at = Timeline.SeqPosition, running = 0;
        var cuts = new List<double>();
        foreach (var s in _edit.Sequence)
        {
            cuts.Add(running);
            running += s.OutputLength;
        }
        cuts.Add(running);
        EdSeekSeq(direction < 0 ? cuts.LastOrDefault(c => c < at - 0.01) : cuts.FirstOrDefault(c => c > at + 0.01, _edit.OutputLength));
    }

    // ------------------------------------------------------------------ Agent 2: copy, cut, paste, duplicate

    private List<EditSegment> _clipboard = [];
    private string? _clipboardFile;  // Source file of the copied segments: their times only apply there

    private void OnCopySegments(bool cut)
    {
        if (_edit == null) return;
        var items = Timeline.SelectedAll.Where(s => !s.Deleted).ToList();
        if (items.Count == 0)
        {
            ShowToast(L.T("Wähle zuerst ein Segment in der Zeitleiste aus."));
            return;
        }
        if (cut && EditsLocked()) return;
        _clipboard = items.Select(s => s.Clone()).ToList();
        _clipboardFile = _editFile;
        ShowToast(items.Count == 1 ? L.T("Segment kopiert") : L.F("{0} Segmente kopiert", items.Count), done: true);
        if (cut) DeleteSelection(gap: true);  // as in Premiere: cut leaves a gap
    }

    private void OnPasteSegments()
    {
        if (_edit == null || EditsLocked()) return;
        if (_clipboard.Count == 0)
        {
            ShowToast(L.T("Die Zwischenablage der Zeitleiste ist leer (Strg+C kopiert Segmente)."));
            return;
        }
        if (_clipboardFile != _editFile)
        {
            ShowToast(L.T("Die kopierten Segmente stammen aus einem anderen Clip und lassen sich hier nicht einfügen."));
            return;
        }
        double at = Timeline.SeqPosition;
        List<EditSegment> placed = [];
        Change(p => (placed = p.Paste(_clipboard, at)).Count > 0);
        if (placed.Count == 0) return;
        Timeline.SelectSegments(placed);
        EdSeekSeq(_edit.StartOf(placed[0]));
    }

    private void OnDuplicateSegments()
    {
        if (_edit == null || EditsLocked()) return;
        var items = Timeline.SelectedAll.Where(s => !s.Deleted).ToList();
        if (items.Count == 0)
        {
            ShowToast(L.T("Wähle zuerst ein Segment in der Zeitleiste aus."));
            return;
        }
        List<EditSegment> copies = [];
        Change(p => (copies = p.DuplicateAfter(items)).Count > 0);
        if (copies.Count == 0) return;
        Timeline.SelectSegments(copies);
        EdSeekSeq(_edit.StartOf(copies[0]));
    }

    private bool HandleEditKey(KeyEventArgs e)
    {
        var modifiers = Keyboard.Modifiers;
        bool shift = modifiers.HasFlag(ModifierKeys.Shift);
        if (modifiers.HasFlag(ModifierKeys.Alt)) return false;
        if (Timeline.IsMouseCaptured && e.Key == Key.Escape)
        {
            Timeline.CancelDrag();
            return true;
        }
        if (Timeline.IsMouseCaptured || CropArea.IsMouseCaptured) return true;  // change nothing else in the middle of a drag
        if (e.IsRepeat && e.Key is (Key.Space or Key.L)) return true;
        if (modifiers.HasFlag(ModifierKeys.Control))
        {
            switch (e.Key)
            {
                case Key.A: Timeline.SelectAllSegments(); return true;
                case Key.C: OnCopySegments(cut: false); return true;
                case Key.X when !shift: OnCopySegments(cut: true); return true;
                case Key.V: OnPasteSegments(); return true;
                case Key.D: OnDuplicateSegments(); return true;
                case Key.Z when !shift: OnUndo(this, e); return true;
                case Key.Y or Key.Z: OnRedo(this, e); return true;
                case Key.K: OnSplit(this, e); return true;
                case Key.M when shift: GoToMark(-1); return true;
                case Key.M: if (_export == null) OnExport(this, e); return true;
                case Key.X when shift: Change(p => { bool had = p.HasRange; p.InPoint = p.OutPoint = null; return had; }); return true;
                case Key.E: OnScreenshot(this, e); return true;
                default: return false;
            }
        }
        double step = (shift ? 5 : 1) / _editFps;
        switch (e.Key)
        {
            case Key.Escape: if (LeaveEditor()) EditToggle.IsChecked = false; return true;
            case Key.Space: OnEditPlay(this, e); return true;
            case Key.J: Step(-1); return true;
            case Key.K: PausePlayback(); return true;
            case Key.L: ShuttleForward(e); return true;
            case Key.Left: Step(-step); return true;
            case Key.Right: Step(step); return true;
            case Key.Up: JumpToCut(-1); return true;
            case Key.Down: JumpToCut(1); return true;
            case Key.Home: EdSeekSeq(0); return true;  // Sequence time: reordered or duplicated segments have no unique source time
            case Key.End: EdSeekSeq(_edit?.OutputLength ?? 0); return true;
            case Key.I: if (shift) OnGoToIn(this, e); else OnSetIn(this, e); return true;
            case Key.O: if (shift) OnGoToOut(this, e); else OnSetOut(this, e); return true;
            case Key.Q: TrimToHead(start: true); return true;
            case Key.W: TrimToHead(start: false); return true;
            case Key.M: if (shift) GoToMark(1); else OnAddMark(this, e); return true;
            case Key.N: ToolRoll.IsChecked = true; return true;
            case Key.Y: ToolSlip.IsChecked = true; return true;
            case Key.U: ToolSlide.IsChecked = true; return true;
            case Key.S: SnapToggle.IsChecked = SnapToggle.IsChecked != true; OnToggleSnap(this, e); return true;
            case Key.Delete or Key.Back: if (shift) OnRippleDelete(this, e); else OnLiftSelection(this, e); return true;
            case Key.OemPlus or Key.Add: Timeline.Zoom *= 1.5; return true;
            case Key.OemMinus or Key.Subtract: Timeline.Zoom /= 1.5; return true;
            case Key.V: ToolSelect.IsChecked = true; return true;
            case Key.B: ToolRipple.IsChecked = true; return true;
            case Key.C: ToolRazor.IsChecked = true; return true;
            case Key.R: ToolRate.IsChecked = true; return true;
            case Key.H: ToolHand.IsChecked = true; return true;
            case Key.Z: ToolZoom.IsChecked = true; return true;
        }
        uint key = (uint)KeyInterop.VirtualKeyFromKey(e.Key), place = MapVirtualKey(key, 0);
        if (place == LiftKey) OnLift(this, e);
        else if (place == ExtractKey) OnExtract(this, e);
        else if (place == FitKey || MapVirtualKey(key, 2) == '\\') OnZoomFit(this, e);  // US keyboards lack the key next to the left Shift key
        else return false;
        return true;
    }

    // Three hotkeys depend on the key's position (scan code), not on the character: right of L are Ö and Ä or ; and ' (as in Premiere too),
    // fit to window uses < or \
    private const uint LiftKey = 0x27, ExtractKey = 0x28, FitKey = 0x56;

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "MapVirtualKeyW")]
    private static extern uint MapVirtualKey(uint code, uint mapType);  // 0 = key → scan code, 1 = scan code → key, 2 = key → character

    /// <summary>Label of the key on the current keyboard.</summary>
    private static string KeyLabel(uint place) => char.ToUpperInvariant((char)(MapVirtualKey(MapVirtualKey(place, 1), 2) & 0xFFFF)).ToString();

    private void SetKeyToolTips()
    {
        LiftButton.ToolTip = L.F("Herausnehmen: Bereich von In bis Out entfernen, Lücke bleibt ({0})", KeyLabel(LiftKey));
        ExtractButton.ToolTip = L.F("Herauslösen: Bereich von In bis Out entfernen und zusammenrücken ({0})", KeyLabel(ExtractKey));
        ZoomFitButton.ToolTip = L.F("Einpassen: ganze Sequenz zeigen ({0})", KeyLabel(FitKey));
    }

    // ------------------------------------------------------------------ export

    private async void OnExport(object sender, RoutedEventArgs e)
    {
        if (_export != null)
        {
            CancelExport();
            return;
        }
        if (_exporting != null || _edit == null || _currentRow is not { } row) return;  // _exporting: a second click before the helper has started
        if (_edit.ForExport() is not { } project)
        {
            Fail(L.T("Zwischen In und Out liegt nichts, was sich exportieren lässt."));
            return;
        }
        if (project.TargetProblem(project.OutputLength) is { } problem)
        {
            Fail(problem);  // Target size not reachable: say so beforehand, don't create a file that is too large first
            return;
        }
        string extension = "." + project.ExportExtension;
        string name = ExportNameBox.Text.Trim().TrimEnd('.');
        if (name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) name = name[..^extension.Length];
        bool suggested = name.Length == 0 || name == _exportName;
        if (suggested) name = _edit.Output.Gif ? row.Title : NextName(row);  // a clip may have been created since the suggestion
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            Fail(L.T("Der Name enthält ungültige Zeichen (\\ / : * ? \" < > |)."));
            return;
        }
        bool gif = project.Output.Gif;
        // A GIF is a picture: it lives with the screenshots and can be seen there in the program
        string source = row.FilePath, target = UniquePath(gif ? Core.ScreenshotDir : Path.GetDirectoryName(source)!, name, extension);
        // The "Screenshots" tab must not show a half GIF: move it there only when done
        string output = gif ? Path.Combine(Core.TempDir, $"export-{Environment.ProcessId}.gif") : target;
        string spec = Path.Combine(Core.TempDir, $"export-{Environment.ProcessId}.json");
        bool keepOriginal = gif || KeepOriginal.IsChecked == true, done = false;
        var draftKey = _draftKey;
        string state = _exporting = _edit.ToJson();
        long startedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        PausePlayback();
        ExportButton.Content = L.T("Abbrechen");
        _exportCancelled = false;
        ExportBar.Value = 0;
        ExportProgress.Visibility = Visibility.Visible;
        ExportStatus.Text = project.WillEncode ? L.F("Wird exportiert … {0:0} %", 0) : L.T("Wird geschnitten …");
        var watch = Stopwatch.StartNew();
        _exportHold = new ClipHold(source);  // the storage limit must not clear away the original, even if the player is closed
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(spec)!);
            await File.WriteAllTextAsync(spec, project.ToSpec().ToJsonString());
            if (gif)  // Leftovers of earlier crashes; the window exists only once, so none of them belongs to a running export
                foreach (string old in Directory.GetFiles(Path.GetDirectoryName(output)!, "export-*.gif")) File.Delete(old);
            _exportTarget = output;
            DebugLog.Write("ACTION", $"Export: {project.ToSpec().ToJsonString()} -> {target}");
            _export = StartCore(["--edit", source, output, spec]);
            JsonObject? result = null;
            while (await _export.StandardOutput.ReadLineAsync() is { } line)
            {
                if (line.StartsWith("P ", StringComparison.Ordinal) && double.TryParse(line.AsSpan(2), NumberStyles.Float, Inv, out double part))
                {
                    ExportBar.Value = part;
                    ExportStatus.Text = part <= 0.03 ? L.F("Wird exportiert … {0:0} %", part * 100)
                        : L.F("Wird exportiert … {0:0} %, noch {1}", part * 100, FormatTime(TimeSpan.FromSeconds(watch.Elapsed.TotalSeconds * (1 - part) / part)));
                }
                else if (line.StartsWith('{'))
                {
                    result = JsonNode.Parse(line) as JsonObject;
                }
            }
            await _export.WaitForExitAsync();
            if (_exportCancelled)
            {
                File.Delete(output);  // incomplete file, created by us
                ShowToast(L.T("Export abgebrochen."));
                return;
            }
            if (result?["ok"]?.GetValue<bool>() != true)
            {
                Lang.NoteForLog(result?["error"]?.GetValue<string>(), result?["errorLog"]?.GetValue<string>());
                DebugLog.Write("ERROR", "Export failed: " + (result?["errorLog"]?.GetValue<string>() ?? result?["error"]?.GetValue<string>() ?? "no response from WrenClipEncoder.exe (exit code " + _export.ExitCode + ")"));
                Fail(L.F("Export fehlgeschlagen: {0}", result?["error"]?.GetValue<string>() ?? L.F("WrenClipEncoder.exe antwortete nicht (Exitcode {0}).", _export.ExitCode)));
                return;
            }
            if (gif)
            {
                Directory.CreateDirectory(Core.ScreenshotDir);
                target = UniquePath(Core.ScreenshotDir, name, extension);
                File.Move(output, target);
            }
            done = true;
            if (!gif) InheritTags(source, target);  // the new clip gets the tags of the original
            if (!gif && !project.Output.AudioOnly && suggested) InheritName(row, target);
            if (!gif && !project.Output.AudioOnly)
            {
                Library.InheritGame(source, target);
                Library.MarkEdited(target);
            }
            DraftExported(draftKey, state, startedAt);
            if (result["warnings"] is JsonArray warnings)
                foreach (var warning in (result["warningsLog"] as JsonArray ?? warnings)) DebugLog.Write("WARN", "Export: " + warning);  // e.g. segment shortened because it lay past the end of the file
            double length = result["duration"]?.GetValue<double>() ?? project.OutputLength;
            var loggedResult = result.DeepClone().AsObject();  // the warnings are already in the log individually (in English)
            loggedResult.Remove("warnings");
            loggedResult.Remove("warningsLog");
            DebugLog.Write("ACTION", $"Export finished after {watch.Elapsed.TotalSeconds:0.0} s: {loggedResult.ToJsonString()}");
            ShowToast(gif ? L.F("GIF gespeichert ({0} × {1}, {2}). Du findest es unter „Screenshots“.", result["width"]?.GetValue<int>() ?? 0, result["height"]?.GetValue<int>() ?? 0, (new FileInfo(target).Length / 1e6).ToString(new FileInfo(target).Length < 1e7 ? "0.0" : "0", Lang.Culture) + " MB")
                : project.Output.AudioOnly ? L.F("Ton gespeichert als „{0}“ im Ordner deiner Clips.", Path.GetFileName(target))
                : L.F("Neuer Clip gespeichert ({0})", FormatTime(TimeSpan.FromSeconds(length))), done: true);
        }
        catch (Exception ex)
        {
            Fail(L.F("Export fehlgeschlagen: {0}", ex.Message));
        }
        finally
        {
            if (!done) DeletePartialExport(output);
            _export?.Dispose();
            _export = null;
            _exportHold?.Dispose();
            _exportHold = null;
            _exportTarget = null;
            _exporting = null;
            ExportButton.Content = _edit?.Output.Gif == true ? L.T("GIF erstellen") : L.T("Exportieren");
            ExportProgress.Visibility = Visibility.Collapsed;
            try { File.Delete(spec); } catch (IOException) { }
        }
        if (!done) return;
        if (!keepOriginal && _currentRow?.FilePath == source)
        {
            var (title, favorite) = (row.CustomName, row.IsFavorite);
            ShowLibrary();  // releases the file; deleting asks once more
            if (await DeleteRowAsync(row) && !project.Output.AudioOnly) TakePlace(row, target, title, favorite, suggested);
        }
        await RefreshRecordingsAsync();  // the new clip appears in the gallery
        if (suggested && _editFile == source && _currentRow != null) SuggestExportName(row);
        if (_currentRow?.FilePath == source) _currentRow = _allRecordings.FirstOrDefault(r => r.FilePath == source) ?? _currentRow;
        UpdateNavButtons();
    }

    /// <summary>Clean up a half file after an error or a crash of the helper. The name was free before, so it is ours.</summary>
    private void DeletePartialExport(string target)
    {
        try
        {
            if (_export is { HasExited: false }) _export.Kill();
            _export?.WaitForExit(3000);
            File.Delete(target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            DebugLog.Write("WARN", "Unfinished export not removed: " + DebugLog.Msg(ex));
        }
    }

    private void CancelExport()
    {
        _exportCancelled = true;
        try { _export?.Kill(); }
        catch (InvalidOperationException) { }  // just finished by itself
    }
}
