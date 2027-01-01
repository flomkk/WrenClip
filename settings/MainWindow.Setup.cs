// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;

namespace WrenClip.Settings;

// Setup of the first start (SetupView): opens it, saves the choice at the end and starts the replay.
// The recorder creates the row "setup" in a new database (DataStore.cpp); as long as it exists, no replay starts by itself.
public partial class MainWindow : ISetupHost
{
    private const string SetupRow = "setup";
    private bool _setupOpen;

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
        _setupOpen = true;
        SearchBox.Clear();
        foreach (var view in new UIElement[] { GalleryRoot, SettingsRoot, UploadsView, ScreenshotsView }) view.Visibility = Visibility.Collapsed;
        ShowSetupFrame(true);
        Setup.Visibility = Visibility.Visible;
        Setup.Open(this, !again, capture, test ? null : CollectFromUi().Section("audio")["sources"] as JsonArray, test ? 120 : _replaySeconds, HkSave.Value.Length == 0 && test ? "Ctrl+Alt+F10" : HkSave.Value);
        if (_devices != null) Setup.SetDevices(_devices);
        Motion.Enter(Setup, 0, 240);
    }

    /// <summary>During the setup the title bar only has the name and the window buttons.</summary>
    private void ShowSetupFrame(bool on)
    {
        var rest = on ? Visibility.Collapsed : Visibility.Visible;
        foreach (var part in new UIElement[] { StatusPill, RecordTools }) part.Visibility = rest;
        Wordmark.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        ShowSideBar();
        LayoutHeader();
    }

    // ------------------------------------------------------------------ choice

    /// <summary>The choice as settings. Further sources and the details of the existing ones stay.</summary>
    private JsonObject SetupValues()
    {
        var sources = (CollectFromUi().Section("audio")["sources"] as JsonArray)?.OfType<JsonObject>().Select(s => (JsonObject)s.DeepClone()).ToList() ?? [];
        Take("output", Setup.Pc, 0);
        Take("input", Setup.Mic, sources.Count);
        return new JsonObject
        {
            ["capture"] = Setup.Capture,
            ["audio"] = new JsonObject { ["sources"] = new JsonArray([.. sources]) },
            ["replay"] = new JsonObject { ["seconds"] = Setup.Seconds },
            ["hotkeys"] = new JsonObject { ["saveReplay"] = Setup.SaveKey },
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

    double ISetupHost.Gigabytes(int seconds) => ReplayBytes(seconds) / 1073741824;

    string? ISetupHost.KeyProblem(string value)
    {
        var twin = HotkeyRows.FirstOrDefault(r => r.Action != CoreAction.SaveReplay && r.Box.Value == value);
        if (twin.Box != null) return L.F("Diese Kombination hat schon „{0}“.", twin.Row.Title);
        // The own recorder holds the current one, unless another program was faster
        bool free = value == HkSave.Value ? CoreWindow.FailedHotkeys()?.Contains(CoreAction.SaveReplay) != true : HotkeyBox.IsFree(value);
        return free ? null : L.T("Diese Kombination belegt schon ein anderes Programm.");
    }

    // ------------------------------------------------------------------ end

    void ISetupHost.Cancel()
    {
        // From the settings: nothing was changed. At the first start: what was already confirmed counts, the rest keeps its default
        if (Setup.First && !_setupTest) _ = StartAfterSetupAsync(Setup.Step > 0 ? new JsonObject { ["capture"] = Setup.Capture } : null);
        bool test = _setupTest;
        LeaveSetup();
        ShowView(false);
        if (test) ShowTestEnd();
    }

    void ISetupHost.Finish()
    {
        bool test = _setupTest;
        if (!test) _ = StartAfterSetupAsync(SetupValues());
        LeaveSetup();
        ShowView(false);
        if (test) ShowTestEnd();
    }

    /// <summary>Saves the choice, the setup is over. After the first start the replay goes on; opened from the settings it stays as it was.</summary>
    private async Task StartAfterSetupAsync(JsonObject? values)
    {
        bool start = Setup.First && _cfg.Section("general").Get("startReplayOnLaunch", true);
        bool runs = !start || await ReplayRunsAsync();
        if (values != null) StoreReset(values);
        EndSetupRow();
        if (!runs) SendAction(CoreAction.ToggleReplay);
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
        if (Setup.First && !_setupTest) CreateClipFolder();
        _setupTest = false;
        Setup.Close();
        Setup.Visibility = Visibility.Collapsed;
        ShowSetupFrame(false);
        WatchFolder(EffectiveOutputFolder());
    }

    /// <summary>The recorder would only create it with the first clip, and until then the gallery could not watch it.</summary>
    private void CreateClipFolder()
    {
        try
        {
            Directory.CreateDirectory(EffectiveOutputFolder());
        }
        catch (Exception ex)
        {
            DebugLog.Write("FILE", "Setup: folder not created: " + DebugLog.Msg(ex));
        }
    }

    /// <summary>Window closed during the last step: everything is chosen, so the setup counts as finished.</summary>
    private void CloseSetup()
    {
        if (!_setupOpen) return;
        if (Setup is { First: true, Step: 2 } && !_setupTest)
        {
            bool runs = CoreWindow.Query() is not { Running: true, Hung: false, Replay: false, Waiting: false };
            StoreReset(SetupValues());
            EndSetupRow();
            if (!runs && _cfg.Section("general").Get("startReplayOnLaunch", true)) SendAction(CoreAction.ToggleReplay);
        }
        Setup.Close();
    }
}
