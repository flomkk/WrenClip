// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace WrenClip.Settings;

// Setup of the first start (SetupView): opens it, saves the choice, runs the practice clip and hands over to the gallery.
// The recorder creates the row "setup" in a new database (DataStore.cpp); as long as it exists, no replay starts by itself.
public partial class MainWindow : ISetupHost
{
    private const string SetupRow = "setup";
    private FileSystemWatcher? _setupWatcher;
    private DispatcherTimer? _setupStatus;
    private JsonObject? _setupCapture;  // real source while the practice clip records the screen
    private bool _setupOpen;

    CoreStatus ISetupHost.Status => _setupTest ? TestStatus() : _status;
    int ISetupHost.GameCount => Games.All.Count;

    private static bool SetupIsOpen()
    {
        try
        {
            return Db.Get(SetupRow) != null;
        }
        catch (Exception ex)
        {
            DebugLog.Write("ERROR", "Setup: state not readable: " + DebugLog.Msg(ex));
            return false;
        }
    }

    private void OnOpenSetup(object sender, RoutedEventArgs e) => Leave(() => BeginSetup(again: true));

    /// <summary>again = from the settings; test = like on a new installation, but only played (MainWindow.Test.cs).</summary>
    private void BeginSetup(bool again = false, bool test = false)
    {
        if (_setupOpen) return;
        DebugLog.Write("ACTION", test ? "Setup opened as a test, nothing is saved" : again ? "Setup opened from the settings" : "First start: setup opened");
        _setupTest = test;
        var capture = test ? new JsonObject() : (JsonObject)_cfg.Section("capture").DeepClone();
        // Ended in the middle of the practice clip: the real choice is in the row
        if (!again && !test && Db.Get(SetupRow) is { } row && ParseObject(row) is { } chosen)
            foreach (var (key, value) in chosen) capture[key] = value?.DeepClone();
        _setupOpen = true;
        SearchBox.Clear();
        foreach (var view in new UIElement[] { GalleryRoot, SettingsRoot, UploadsView, ScreenshotsView }) view.Visibility = Visibility.Collapsed;
        ShowSetupFrame(true);
        Setup.Visibility = Visibility.Visible;
        Setup.Open(this, !again, capture, test ? null : CollectFromUi().Section("audio")["sources"] as JsonArray, test ? 120 : _replaySeconds, HkSave.Value.Length == 0 && test ? "Ctrl+Alt+F10" : HkSave.Value);
        if (_devices != null) Setup.SetDevices(_devices);
        Motion.Enter(Setup, 0, 240);
    }

    private static JsonObject? ParseObject(string json)
    {
        try { return JsonNode.Parse(json) as JsonObject; }
        catch (JsonException) { return null; }
    }

    /// <summary>During the setup the title bar only has the name and the window buttons.</summary>
    private void ShowSetupFrame(bool on)
    {
        var rest = on ? Visibility.Collapsed : Visibility.Visible;
        foreach (var part in new UIElement[] { TabRow, TitleSearch, UpdateReveal, StatusReveal }) part.Visibility = rest;
        UpdateStatusPill();
    }

    // ------------------------------------------------------------------ choice

    /// <summary>The choice as settings. Further sources and the details of the existing ones stay.</summary>
    private JsonObject SetupValues(JsonObject capture)
    {
        var sources = (CollectFromUi().Section("audio")["sources"] as JsonArray)?.OfType<JsonObject>().Select(s => (JsonObject)s.DeepClone()).ToList() ?? [];
        Take("output", Setup.Pc, 0);
        Take("input", Setup.Mic, sources.Count);
        return new JsonObject
        {
            ["capture"] = capture.DeepClone(),
            ["audio"] = new JsonObject { ["sources"] = new JsonArray([.. sources]) },
            ["replay"] = new JsonObject { ["seconds"] = Setup.Seconds },
        };

        void Take(string kind, (bool On, string Id, string Name) wanted, int at)
        {
            var row = sources.FirstOrDefault(s => s.Get("kind", "output") == kind);
            if (!wanted.On)
            {
                sources.RemoveAll(s => s.Get("kind", "output") == kind);
                return;
            }
            if (row == null)
            {
                int track = Enumerable.Range(1, AudioSourceRow.MaxTrack).FirstOrDefault(t => sources.All(s => s.Get("track", 1) != t), AudioSourceRow.MaxTrack);
                row = new JsonObject { ["kind"] = kind, ["track"] = track };
                sources.Insert(Math.Min(at, sources.Count), row);
            }
            row["deviceId"] = wanted.Id;
            row["name"] = wanted.Name;
        }
    }

    async void ISetupHost.StartPractice(Screen? practice)
    {
        if (_setupTest)
        {
            StartTestPractice();
            return;
        }
        WatchSetupFolder();
        _setupStatus ??= new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, _) => _ = PollStatusAsync(), Dispatcher);
        _setupStatus.Start();
        try
        {
            _setupCapture = Setup.Capture;
            // First the note, then the practice source: whatever happens in between, the real choice is not lost
            if (practice != null) Db.Set(SetupRow, _setupCapture);
        }
        catch (Exception ex)
        {
            DebugLog.Write("ERROR", "Setup: choice not noted: " + DebugLog.Msg(ex));
        }
        bool runs = await ReplayRunsAsync();
        if (!_setupOpen || !StoreReset(SetupValues(practice != null ? SetupView.ScreenChoice(practice) : _setupCapture!))) return;
        if (!runs) SendAction(CoreAction.ToggleReplay);
        if (await HeldKeyAsync() is { } problem && _setupOpen) Setup.ShowKeyError(problem);
    }

    /// <summary>Is the replay on (or waiting for a game)? Asks again if the recorder is busy right now.</summary>
    private static async Task<bool> ReplayRunsAsync()
    {
        for (int i = 0; i < 8; i++)
        {
            var s = await Task.Run(CoreWindow.Query);
            if (!s.Hung) return !s.Running || s.Replay || s.Waiting;  // not running: there is nobody to switch it on
            await Task.Delay(250);
        }
        return true;
    }

    void ISetupHost.SaveClip()
    {
        if (_setupTest) _ = Setup.ClipSavedAsync(null);
        else SendAction(CoreAction.SaveReplay);
    }

    void ISetupHost.SetLength(int seconds)
    {
        if (!_setupTest) StoreReset(new JsonObject { ["replay"] = new JsonObject { ["seconds"] = seconds } });
    }

    double ISetupHost.Gigabytes(int seconds) => ReplayBytes(seconds) / 1073741824;

    async Task<string?> ISetupHost.SetKeyAsync(string value)
    {
        var twin = HotkeyRows.FirstOrDefault(r => r.Action != CoreAction.SaveReplay && r.Box.Value == value);
        if (twin.Box != null) return L.F("Diese Kombination hat schon „{0}“.", twin.Row.Title);
        if (_setupTest) return null;
        string before = HkSave.Value;
        if (!StoreReset(Key(value))) return L.T("Speichern fehlgeschlagen");
        if (await HeldKeyAsync() is not { } problem) return null;
        StoreReset(Key(before));
        return problem;

        static JsonObject Key(string key) => new() { ["hotkeys"] = new JsonObject { ["saveReplay"] = key } };
    }

    /// <summary>The recorder registers the keys right after saving, it needs a moment for that.</summary>
    private static async Task<string?> HeldKeyAsync()
    {
        await Task.Delay(700);
        var failed = await Task.Run(CoreWindow.FailedHotkeys);
        return failed?.Contains(CoreAction.SaveReplay) == true ? L.T("Diese Kombination belegt schon ein anderes Programm.") : null;
    }

    // ------------------------------------------------------------------ practice clip

    private void WatchSetupFolder()
    {
        string folder = EffectiveOutputFolder();
        if (_setupWatcher != null) return;
        try
        {
            Directory.CreateDirectory(folder);  // the recorder would only create it with the first clip
            var watcher = new FileSystemWatcher(folder) { NotifyFilter = NotifyFilters.FileName };
            void Look(object _, FileSystemEventArgs e)
            {
                if (Path.GetExtension(e.FullPath).ToLowerInvariant() is not (".mp4" or ".mkv") || Path.GetFileNameWithoutExtension(e.FullPath).EndsWith("-tmp", StringComparison.OrdinalIgnoreCase)) return;
                Dispatcher.BeginInvoke(() => { if (_setupOpen && !_status.Recording) _ = Setup.ClipSavedAsync(e.FullPath); });
            }
            watcher.Created += Look;
            watcher.Renamed += (s, e) => Look(s, e);
            watcher.EnableRaisingEvents = true;
            _setupWatcher = watcher;
        }
        catch (Exception ex)
        {
            DebugLog.Write("FILE", "Setup: folder cannot be watched: " + DebugLog.Msg(ex));
        }
    }

    void ISetupHost.Cancel()
    {
        // From the settings: nothing was changed. At the first start: what was already confirmed counts, the rest keeps its default
        if (Setup.First && !_setupTest) _ = StartAfterSetupAsync(Setup.Step > 0 ? new JsonObject { ["capture"] = Setup.Capture } : null);
        bool test = _setupTest;
        LeaveSetup();
        ShowView(false);
        if (test) ShowTestEnd();
    }

    async void ISetupHost.Finish(string? clip, ImageSource? picture, FrameworkElement? from)
    {
        bool first = Setup.First, test = _setupTest;
        if (clip != null && first && !test) _clipNames.Set(clip, L.T("Dein erster Clip"));
        // Read the position before the view goes
        Rect start = from == null ? default : from.TransformToAncestor(FlightLayer.Parent as Visual ?? this).TransformBounds(new Rect(from.RenderSize));
        if (!test) _ = StartAfterSetupAsync(new JsonObject { ["capture"] = (_setupCapture ?? Setup.Capture).DeepClone() });
        LeaveSetup();
        ShowView(false);
        if (from != null && picture != null && Motion.Enabled) await FlyInAsync(picture, start);
        if (test) ShowTestEnd();
    }

    /// <summary>The real source instead of the practice one, the setup is over, the replay is on.</summary>
    private async Task StartAfterSetupAsync(JsonObject? values)
    {
        bool runs = await ReplayRunsAsync();
        if (values != null) StoreReset(values);
        EndSetupRow();
        if (!runs && _cfg.Section("general").Get("startReplayOnLaunch", true)) SendAction(CoreAction.ToggleReplay);
    }

    private static void EndSetupRow()
    {
        try
        {
            Db.Remove(SetupRow);
        }
        catch (Exception ex)
        {
            DebugLog.Write("ERROR", "Setup: end not noted: " + DebugLog.Msg(ex));
        }
    }

    private void LeaveSetup()
    {
        DebugLog.Write("ACTION", $"Setup closed at step {Setup.Step + 1}");
        _setupOpen = false;
        EndSetupTest();
        _setupCapture = null;
        _setupStatus?.Stop();
        _setupWatcher?.Dispose();
        _setupWatcher = null;
        Setup.Close();
        Setup.Visibility = Visibility.Collapsed;
        ShowSetupFrame(false);
        WatchFolder(EffectiveOutputFolder());  // it may only exist since the first clip
    }

    /// <summary>The clip glides from the setup to its place at the top of the gallery.</summary>
    private async Task FlyInAsync(ImageSource picture, Rect start)
    {
        var flight = new Border { CornerRadius = new CornerRadius(12), Background = new ImageBrush(picture) { Stretch = Stretch.UniformToFill }, Width = start.Width, Height = start.Height };
        Canvas.SetLeft(flight, start.X);
        Canvas.SetTop(flight, start.Y);
        FlightLayer.Children.Add(flight);
        HeroCard.Opacity = 0;
        try
        {
            await RefreshRecordingsAsync(slide: false);
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
            if (!HeroCard.IsVisible || HeroCard.ActualWidth < 1) return;
            Rect end = HeroCard.TransformToAncestor((Visual)FlightLayer.Parent).TransformBounds(new Rect(HeroCard.RenderSize));
            var time = TimeSpan.FromMilliseconds(620);
            foreach (var (property, value) in new[] { (Canvas.LeftProperty, end.X), (Canvas.TopProperty, end.Y), (WidthProperty, end.Width), (HeightProperty, end.Height) })
                flight.BeginAnimation(property, new DoubleAnimation(value, time) { EasingFunction = Motion.OutStrong });
            await Task.Delay(time);
            HeroCard.Opacity = 1;
            await Motion.LeaveAsync(flight, 160);
        }
        finally
        {
            HeroCard.Opacity = 1;
            FlightLayer.Children.Remove(flight);
        }
    }

    /// <summary>Window closed during the last step: everything is chosen, so the setup counts as finished.</summary>
    private void CloseSetup()
    {
        if (!_setupOpen) return;
        if (_setupCapture != null && Setup.Step == 2)
        {
            StoreReset(new JsonObject { ["capture"] = _setupCapture.DeepClone() });
            EndSetupRow();
        }
        EndSetupTest();
        Setup.Close();
        _setupWatcher?.Dispose();
    }
}
