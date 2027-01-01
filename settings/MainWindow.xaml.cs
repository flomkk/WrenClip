// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace WrenClip.Settings;

public partial class MainWindow : Window, IDialogHost
{
    Grid IDialogHost.DialogHost => DialogHost;

    private JsonObject _cfg = new();
    private JsonObject _uiState = new();  // Values of the UI right after loading; comparison on save
    private JsonObject? _devices;          // Output of "WrenClipEncoder.exe --list-devices"
    private bool _loading;
    private readonly DispatcherTimer _uploadTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly ObservableCollection<AudioSourceRow> _audioRows = new();
    private readonly FrameTimer _playTimer = new();

    public MainWindow()
    {
        InitializeComponent();
        _openSize = new Size(Width, Height);
        Closing += OnClosingGuard;  // first of all: the other cleanups only run if the window really closes
        RestoreBoundsFromArguments();
        SetPlaying(false);  // Set the play icon
        WireAudio();
        _uploadTimer.Tick += (_, _) => RefreshUploads();
        _playTimer.Tick += (_, _) => UpdatePlayback();
        WireEditor();
        WirePlayer();
        Motion.WireSegments();
        KeyFocus.Changed += OnKeyFocusChanged;
        WireMotion();
        WireTags();
        WireSideBar();
        WireGames();
        WireAccent();
        WireChanges();
        WireStorage();
        WirePreview();
        WireHotkeys();
        WirePages();
        WireSettingsWindow();
        WireLevels();
        WireSource();
        WireFilmstrips();
        WireLayout();
        WireTest();
        WirePick();
        WireFestive();
        Closing += (_, e) =>
        {
            if (e.Cancel) return;
            CloseSetup();
            ReleasePlayer();
        };
        PreviewKeyDown += OnWindowKeyDown;
        // The slider handles clicks beside the thumb itself ("jump to the click position") and marks them as handled;
        // without handledEventsToo this handler would then not run, and the timer would reset the position.
        SeekBar.AddHandler(UIElement.PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler(OnSeekDown), true);
        SeekBar.AddHandler(UIElement.PreviewMouseLeftButtonUpEvent, new MouseButtonEventHandler(OnSeekUp), true);
        SeekBar.LostMouseCapture += (_, _) => EndSeekDrag();
    }

    // ------------------------------------------------------------------ loading

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        DebugLog.Attach(this);  // Open the debug window and start monitoring
        DebugSettings.Changed += OnDebugSettingsChanged;
        try
        {
            _cfg = Core.LoadConfig();
        }
        catch (Exception ex)
        {
            AppDialog.Notify(this, L.T("Konfiguration fehlerhaft"), L.F("Die Einstellungen sind nicht lesbar, angezeigt werden die Standardwerte. Gespeichert wird erst wieder, wenn sie sich lesen lassen. Starte WrenClip neu: Ist die Datenbank beschädigt, holt es dabei die letzte Sicherung.\n\n{0}", ex.Message));
            _cfg = new JsonObject();
        }
        ApplyToUi();
        DebugLog.Write("CONFIG", $"Configuration loaded: {_cfg.ToJsonString().Length} characters, sections: {string.Join(", ", _cfg.Select(p => p.Key))}");
        DebugLog.WatchOutputFolder(EffectiveOutputFolder());
        WatchFolder(EffectiveOutputFolder());
        // Start in the gallery. "--tab youtube" opens a settings page directly
        // (e.g. from the tray menu or after a language change), "--tab galerie" the gallery.
        bool openSettings = false;
        string[] args = Environment.GetCommandLineArgs();
        int t = Array.IndexOf(args, "--tab");
        if (t < 0) t = Array.IndexOf(args, "--page");  // this is how the core calls up the update page
        if (t >= 0 && t + 1 < args.Length && FindSettingsPage(args[t + 1]) is { } page)
        {
            Tabs.SelectedItem = page;
            openSettings = true;
        }
        ShowView(false);
        if (openSettings) ShowView(true);
        if (t < 0 && SetupIsOpen()) BeginSetup();
        // Restart after a language change: the message only appears here, in the new language
        if (args.Contains("--saved")) Okay(L.T("Einstellungen gespeichert"));
        else if (args.Contains("--reset-all")) Okay(L.T("Alles auf Standard zurückgesetzt"));
        else if (args.Contains("--reset-tab")) Okay(L.F("„{0}“ auf Standard zurückgesetzt", LookTab.Header));
        RefreshUploads();
        _uploadTimer.Start();
        StartShell();
        StartUpdates();

        // Query devices/encoders in the background (the encoder test takes 1–2 s)
        StatusText.Text = L.T("Geräte und Encoder werden geprüft …");
        try
        {
            var (code, output) = await Core.RunAsync(["--list-devices"], TimeSpan.FromSeconds(60));
            if (code == 0) _devices = JsonNode.Parse(output) as JsonObject;
            else StatusText.Text = L.F("Geräteliste nicht verfügbar: {0}", L.F("WrenClipEncoder.exe antwortete nicht (Exitcode {0}).", code));
        }
        catch (Exception ex)
        {
            StatusText.Text = L.F("Geräteliste nicht verfügbar: {0}", ex is System.ComponentModel.Win32Exception ? L.T("WrenClipEncoder.exe lässt sich nicht starten.") : ex.Message);
        }
        _devicesLoadedAt = Environment.TickCount64;
        RebaseDevices(FillDeviceLists);
        if (_setupOpen) Setup.SetDevices(_devices);
        MarkMissingEncoders();
        UpdateReplayHint();
        UpdateEncoderHints();
        UpdatePresets();
        _ = CheckHotkeyConflictsAsync(0);
        UpdateConnectionState();
        if (_devices != null) StatusText.Text = "";
    }

    /// <summary>Settings page for a name from outside (--tab). The names are fixed, so they apply in every language; the beginning is enough.</summary>
    private TabItem? FindSettingsPage(string name)
    {
        (TabItem Page, string[] Names)[] pages =
        [
            (RecordingTab, ["aufnahme", "recording", "video"]),
            (AudioTab, ["audio"]),
            (ReplayTab, ["instant replay", "replay"]),
            (StorageTab, ["speicherort", "ausgabe", "output", "storage"]),
            (ScreenshotsTab, ["screenshots"]),
            (YouTubeTab, ["youtube"]),
            (OverlayTab, ["overlay"]),
            (DebugTab, ["debug"]),
            (HotkeysTab, ["hotkeys", "tastenkürzel"]),
            (LookTab, ["allgemein", "general", "sprache und aussehen", "language and look"]),
            (AppTab, ["app"]),
            (HelpTab, ["hilfe und sicherung", "help"]),
            (UpdatesTab, ["updates"]),
        ];
        return name.Length == 0 ? null : pages.FirstOrDefault(p => (p.Page != DebugTab || DebugMode.On) && p.Names.Any(n => n.StartsWith(name, StringComparison.OrdinalIgnoreCase))).Page;
    }

    /// <summary>Show the saved settings; they are then the comparison state for changes.</summary>
    private void ApplyToUi()
    {
        ClearErrors();
        _pending = new JsonObject();
        FillUi(_cfg);
        _uiState = CollectFromUi();
        UpdateHotkeyErrors();
    }

    private void FillUi(JsonObject cfg)
    {
        _loading = true;
        try
        {
            FillUiValues(cfg);
        }
        finally
        {
            _loading = false;
        }
        OnPatternChanged(this, null!);
        UpdateOutputRows();
        UpdatePresets();
        UpdateReplayHint();
    }

    private void FillUiValues(JsonObject cfg)
    {
        var general = cfg.Section("general");
        var capture = cfg.Section("capture");
        var video = cfg.Section("video");
        var audio = cfg.Section("audio");
        var replay = cfg.Section("replay");
        var output = cfg.Section("output");
        var yt = cfg.Section("youtube");
        var hk = cfg.Section("hotkeys");
        var notif = cfg.Section("notifications");
        var ov = cfg.Section("overlay");

        // Recording
        string source = capture.Get("source", "monitor");
        (source == "window" ? SrcWindow : source == "game" ? SrcGame : SrcMonitor).IsChecked = true;
        WindowTitle.Text = capture.Get("windowTitle", "");
        _windowExe = capture.Get("windowExe", "").Trim();
        CaptureCursor.IsChecked = capture.Get("captureCursor", true);
        ChooseMonitor(new MonitorChoice(capture.Get("monitorIndex", 0), capture.Get("monitorId", "")));
        OnSourceChanged(this, new RoutedEventArgs());

        // Video
        // unknown values from the file: the first entry is the default, which the core then takes too
        Codec.SelectedIndex = Encoder.SelectedIndex = RateControl.SelectedIndex = 0;
        SelectTag(Codec, video.Get("codec", "h264"));
        SelectTag(Encoder, video.Get("encoder", "auto"));
        _ownPreset = false;
        FpsValue = video.Get("fps", 60);
        FillResolutions($"{video.Get("width", 0)}x{video.Get("height", 0)}");
        SelectTag(RateControl, video.Get("rateControl", "vbr"));
        Bitrate.Value = Math.Round(video.Get("bitrateKbps", 20000) / 1000.0);
        // The slider shows the usual range; a saved value outside it is kept
        int quality = Math.Clamp(video.Get("quality", 23), 0, 51);
        (Quality.Minimum, Quality.Maximum) = (Math.Min(15, quality), Math.Max(35, quality));
        Quality.Value = quality;
        Av1Idle.IsChecked = video.Get("av1TranscodeOnlyWhenIdle", true);
        OnRateControlChanged(this, null!);
        OnBitrateChanged(this, null!);
        OnQualityChanged(this, null!);

        LoadAudio(audio);

        // Replay
        ReplayOnLaunch.IsChecked = HomeReplayOnLaunch.IsChecked = general.Get("startReplayOnLaunch", true);
        SetReplaySeconds(replay.Get("seconds", 120));
        ReplayDir.Text = replay.Get("bufferDir", "");
        UpdateReplayHint();

        // Output
        string mode = output.Get("mode", "local");
        ModeLocal.IsChecked = mode == "local";
        ModeYouTube.IsChecked = mode == "youtube";
        ModeBoth.IsChecked = mode == "both";
        DeleteAfterUpload.IsChecked = output.Get("deleteAfterUpload", false);
        OutputFolder.Text = output.Get("folder", "");
        if (string.IsNullOrEmpty(OutputFolder.Text)) OutputFolder.Text = Core.DefaultVideoDir;
        (string.Equals(output.Get("container", "mp4"), "mkv", StringComparison.OrdinalIgnoreCase) ? FormatMkv : FormatMp4).IsChecked = true;
        FileNamePattern.Text = output.Get("fileNamePattern", "WrenClip_{type}_{date}_{time}");
        MinFree.Text = (output.Get("minFreeSpaceMB", 2048) / 1024.0).ToString("0.###", CultureInfo.CurrentCulture);
        LimitStorage.IsChecked = output.Get("limitStorage", false);
        MaxStorage.Text = output.Get("maxStorageGB", DefaultStorageGB).ToString();

        // YouTube
        ClientId.Text = yt.Get("clientId", "");
        TitleTemplate.Text = yt.Get("titleTemplate", "Clip {date} {time}");
        string description = yt.Get("description", StandardDescription);
        Description.Text = IsStandardDescription(description) ? L.T("Aufgenommen mit WrenClip") : description;
        Tags.Text = yt["tags"] is JsonArray arr ? string.Join(", ", arr.Select(t => t?.ToString())) : "";
        SelectPrivacy(yt.Get("privacy", "private"));
        SelectTag(Category, yt.Get("categoryId", 20).ToString());
        MaxUpload.Text = yt.Get("maxUploadKbps", 0).ToString();
        SecretRow.Hint = SecretHint();

        // Hotkeys
        HkRecord.Value = hk.Get("toggleRecording", "Ctrl+Alt+F9");
        HkSave.Value = hk.Get("saveReplay", "Ctrl+Alt+F10");
        HkReplay.Value = hk.Get("toggleReplay", "Ctrl+Alt+F11");

        HkOverlay.Value = hk.Get("toggleOverlay", "Ctrl+Alt+F8");
        HkScreenshot.Value = hk.Get("screenshot", "Ctrl+Alt+F7");
        HkRegion.Value = hk.Get("region", "Ctrl+Alt+F6");
        HkLastRegion.Value = hk.Get("lastRegion", "");
        HkWindow.Value = hk.Get("activeWindow", "");
        FillScreenshots(cfg.Section("screenshots"));

        // Overlay
        OvEnabled.IsChecked = ov.Get("enabled", true);
        OvAlways.IsChecked = ov.Get("alwaysShow", false);
        OvHideCapture.IsChecked = ov.Get("hideFromCapture", false);
        string style = ov.Get("style", "card");  // Unknown counts as card
        (style == "bar" ? OvStyleBar : style == "text" ? OvStyleText : OvStyleCard).IsChecked = true;
        SelectTag(OvPosition, ov.Get("position", "top-right"));
        OvOpacity.Value = Math.Clamp(ov.Get("opacity", 85), 20, 100);
        OvScale.Value = Math.Clamp(ov.Get("scale", 100), 70, 200);
        OvCpu.IsChecked = ov.Get("showCpu", true);
        ApplyCpuTemp(ov);
        OvGpu.IsChecked = ov.Get("showGpu", true);
        OvRam.IsChecked = ov.Get("showRam", true);
        OvStatus.IsChecked = ov.Get("showStatus", true);
        OvDrops.IsChecked = ov.Get("showDrops", true);
        OvGpuTemp.IsChecked = ov.Get("showGpuTemp", true);
        OvDriveTemp.IsChecked = ov.Get("showDriveTemp", false);
        OvHotkey.IsChecked = ov.Get("showHotkey", true);
        OvHistory.IsChecked = ov.Get("showHistory", false);
        OnOverlaySliderChanged(this, null!);

        // Debug
        ApplyDebugToUi(DebugSettings.From(cfg.Section("debug")));

        // Updates
        var updates = cfg.Section("updates");
        UpdCheck.IsChecked = updates.Get("check", true);
        UpdNotify.IsChecked = updates.Get("notify", true);
        UpdOff.IsChecked = updates.Get("paused", false);
        UpdBeta.IsChecked = updates.Get("beta", false);
        UpdSecurity.IsChecked = updates.Get("security", true);
        UpdPause.IsChecked = updates.Get("pauseOnVulnerability", true);

        // General
        SelectTag(LanguageBox, Lang.Normalize(general.Get("language", "")));
        ShowAccent(general.Get("accentColor", Accent.Default));
        Autostart.IsChecked = general.Get("autostart", false);
        StartMinimized.IsChecked = general.Get("startMinimized", false);
        FestiveOn.IsChecked = general.Get("festive", true);
        FestiveMoves.IsChecked = general.Get("festiveMotion", true);
        ShowFestive();
        DiscordOn.IsChecked = general.Get("discordPresence", true);
        Notifications.IsChecked = notif.Get("enabled", true);
        NotificationSound.IsChecked = notif.Get("sound", false);
        SelectTag(LogLevel, general.Get("logLevel", "info"));
    }

    private static string SecretHint() => Credentials.Exists(Credentials.ClientSecret)
        ? L.T("Gespeichert. Feld leer lassen, um es zu behalten.")
        : L.T("Steht dort direkt daneben, wird verschlüsselt gespeichert");

    private void FillDeviceLists()
    {
        UpdateSourceHint();
        RefreshAudioNames();
        string resolution = TagOf(Resolution, "0x0");
        FillResolutions(resolution);
    }

    // ------------------------------------------------------------------ saving

    /// <summary>The values of the UI in the structure of the settings (without checking them).</summary>
    private JsonObject CollectFromUi()
    {
        var ui = new JsonObject();
        var general = ui.Section("general");
        var capture = ui.Section("capture");
        var video = ui.Section("video");
        var audio = ui.Section("audio");
        var replay = ui.Section("replay");
        var output = ui.Section("output");
        var yt = ui.Section("youtube");
        var hk = ui.Section("hotkeys");
        var notif = ui.Section("notifications");
        var ov = ui.Section("overlay");

        general["language"] = TagOf(LanguageBox, "en");
        general["accentColor"] = Accent.Hex(Accent.Instance.Base);
        general["startReplayOnLaunch"] = ReplayOnLaunch.IsChecked == true;
        general["autostart"] = Autostart.IsChecked == true;
        general["startMinimized"] = StartMinimized.IsChecked == true;
        general["festive"] = FestiveOn.IsChecked == true;
        general["festiveMotion"] = FestiveMoves.IsChecked == true;
        general["discordPresence"] = DiscordOn.IsChecked == true;
        general["logLevel"] = TagOf(LogLevel, "info");

        capture["source"] = SrcWindow.IsChecked == true ? "window" : SrcGame.IsChecked == true ? "game" : "monitor";
        capture["monitorIndex"] = _monitor.Index;
        capture["monitorId"] = _monitor.Id;
        capture["windowTitle"] = WindowTitle.Text.Trim();
        capture["windowExe"] = _windowExe;
        capture["captureCursor"] = CaptureCursor.IsChecked == true;

        video["codec"] = TagOf(Codec, "h264");
        video["encoder"] = TagOf(Encoder, "auto");
        video["fps"] = FpsValue;
        var res = TagOf(Resolution, "0x0").Split('x');
        video["width"] = int.Parse(res[0]);
        video["height"] = int.Parse(res[1]);
        video["rateControl"] = TagOf(RateControl, "vbr");
        video["bitrateKbps"] = (int)Bitrate.Value * 1000;
        video["quality"] = (int)Quality.Value;
        video["av1TranscodeOnlyWhenIdle"] = Av1Idle.IsChecked == true;

        CollectAudio(audio);

        replay["seconds"] = _replaySeconds;
        replay["bufferDir"] = ReplayDir.Text.Trim();

        output["mode"] = ModeYouTube.IsChecked == true ? "youtube" : ModeBoth.IsChecked == true ? "both" : "local";
        output["deleteAfterUpload"] = DeleteAfterUpload.IsChecked == true;
        string folder = OutputFolder.Text.Trim();
        output["folder"] = string.Equals(folder, Core.DefaultVideoDir, StringComparison.OrdinalIgnoreCase) ? "" : folder;
        output["container"] = ContainerValue;
        output["fileNamePattern"] = FileNamePattern.Text.Trim();
        output["minFreeSpaceMB"] = TryGetMinFreeMB(out int minFree) ? minFree : 0;
        output["limitStorage"] = LimitStorage.IsChecked == true;
        // Invalid: with the limit switched off the old value stays, otherwise ValidateUi reports the error
        output["maxStorageGB"] = TryGetStorageGB(out int storageGB) ? storageGB
            : LimitStorage.IsChecked == true ? 0 : _cfg.Section("output").Get("maxStorageGB", DefaultStorageGB);

        yt["clientId"] = ClientId.Text.Trim();
        yt["titleTemplate"] = TitleTemplate.Text;
        yt["description"] = IsStandardDescription(Description.Text) ? StandardDescription : Description.Text;
        yt["tags"] = new JsonArray(Tags.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                                             .Select(t => (JsonNode)t!).ToArray());
        yt["privacy"] = PrivacyTag;
        yt["categoryId"] = int.Parse(TagOf(Category, "20"));
        yt["maxUploadKbps"] = int.TryParse(MaxUpload.Text, out int maxUpload) ? maxUpload : 0;

        hk["toggleRecording"] = HkRecord.Value;
        hk["saveReplay"] = HkSave.Value;
        hk["toggleReplay"] = HkReplay.Value;
        hk["toggleOverlay"] = HkOverlay.Value;
        hk["screenshot"] = HkScreenshot.Value;
        hk["region"] = HkRegion.Value;
        hk["lastRegion"] = HkLastRegion.Value;
        hk["activeWindow"] = HkWindow.Value;
        CollectScreenshots(ui.Section("screenshots"));

        CollectDebug().WriteTo(ui.Section("debug"));

        ov["enabled"] = OvEnabled.IsChecked == true;
        ov["alwaysShow"] = OvAlways.IsChecked == true;
        ov["hideFromCapture"] = OvHideCapture.IsChecked == true;
        ov["style"] = OverlayStyle;
        ov["position"] = TagOf(OvPosition, "top-right");
        ov["opacity"] = (int)OvOpacity.Value;
        ov["scale"] = (int)OvScale.Value;
        ov["showCpu"] = OvCpu.IsChecked == true;
        ov["showGpu"] = OvGpu.IsChecked == true;
        ov["showRam"] = OvRam.IsChecked == true;
        ov["showStatus"] = OvStatus.IsChecked == true;
        ov["showDrops"] = OvDrops.IsChecked == true;
        ov["showCpuTemp"] = OvCpuTemp.IsChecked == true && !_sensorBusy;  // applies only after setup
        ov["showGpuTemp"] = OvGpuTemp.IsChecked == true;
        ov["showDriveTemp"] = OvDriveTemp.IsChecked == true;
        ov["showHotkey"] = OvHotkey.IsChecked == true;
        ov["showHistory"] = OvHistory.IsChecked == true;

        notif["enabled"] = Notifications.IsChecked == true;
        notif["sound"] = NotificationSound.IsChecked == true;

        var updates = ui.Section("updates");
        updates["check"] = UpdCheck.IsChecked == true;
        updates["notify"] = UpdNotify.IsChecked == true;
        updates["paused"] = UpdOff.IsChecked == true;
        updates["beta"] = UpdBeta.IsChecked == true;
        updates["security"] = UpdSecurity.IsChecked == true;
        updates["pauseOnVulnerability"] = UpdPause.IsChecked == true;
        return ui;
    }

    /// <summary>
    /// Transfers only what has been changed in the UI since the last load (or is still missing in the file).
    /// That way changes the core has saved itself in the meantime are kept, e.g. autostart from the tray menu.
    /// </summary>
    private void MergeInto(JsonObject config, JsonObject ui)
    {
        foreach (var (name, node) in ui)
        {
            var target = config.Section(name);
            var before = _uiState.Section(name);
            foreach (var (key, value) in (JsonObject)node!)
                if (!target.ContainsKey(key) || !JsonNode.DeepEquals(value, before[key]))
                    target[key] = value?.DeepClone();
        }
        // Remove outdated keys of the old setting so that two truths do not remain
        foreach (var legacy in new[] { "system", "microphone", "microphoneDeviceId", "separateTracks" })
            config.Section("audio").Remove(legacy);
        foreach (var (name, node) in _pending)
            foreach (var (key, value) in (JsonObject)node!) config.Section(name)[key] = value?.DeepClone();
        config["version"] = 1;
    }

    private bool _saving;  // A check or confirmation for saving is running: no second save, no input alongside

    private async Task<bool> SaveAsync()
    {
        if (_saving || !ValidateUi()) return false;
        _saving = true;
        try
        {
            if (!await ValidateFoldersAsync()) return false;
            return await SaveValidatedAsync();
        }
        finally
        {
            _saving = false;
        }
    }

    /// <summary>Read the settings fresh (the core may have changed them meanwhile); null after an error message.</summary>
    private JsonObject? LoadConfigForSave()
    {
        try
        {
            return Core.LoadConfig();
        }
        catch (Exception ex)
        {
            NotSaved(L.F("Nicht gespeichert: Die Einstellungen sind nicht lesbar. Starte WrenClip neu: Ist die Datenbank beschädigt, holt es dabei die letzte Sicherung.\n\n{0}", ex.Message));
            return null;
        }
    }

    private async Task<bool> SaveValidatedAsync()
    {
        if (LoadConfigForSave() is not { } config) return false;
        JsonObject ui = CollectFromUi();
        var planned = (JsonObject)config.DeepClone();
        MergeInto(planned, ui);
        if (NeedsStorageCheck(config, planned))
        {
            if (!await ConfirmStorageLimitAsync(config, planned)) return false;
            if (LoadConfigForSave() is not { } fresh) return false;  // Check and confirmation took a while
            config = fresh;
        }
        try
        {
            MergeInto(config, ui);
            if (ClientSecret.Password.Length > 0)
            {
                Credentials.Write(Credentials.ClientSecret, ClientSecret.Password.Trim());
                ClientSecret.Clear();
                SecretRow.Hint = SecretHint();
            }
            Core.SaveConfig(config);
            _cfg = config;
            bool waits = ChangesWaitForRecording(ui), beta = !JsonNode.DeepEquals(ui["updates"]?["beta"], _uiState["updates"]?["beta"]);
            if (!JsonNode.DeepEquals(ui["hotkeys"], _uiState["hotkeys"])) _heldByOthers = [];  // applies again only after a new query
            ApplyToUi();  // also shows what has been changed outside the UI meanwhile
            DebugLog.Write("CONFIG", "Saved");  // DebugLog.DiffConfig logs the changed values
            DebugSettings.Apply(DebugSettings.From(_cfg.Section("debug")));  // Apply debug settings immediately
            DebugLog.WatchOutputFolder(EffectiveOutputFolder());
            WatchFolder(EffectiveOutputFolder());
            Okay(L.T("Einstellungen gespeichert"));
            if (beta) _ = CheckUpdatesAsync();  // signed up or off: look right away what is offered now
            if (waits && QueryRecording())
                AppDialog.Notify(this, L.T("Gespeichert"), L.T("Die Aufnahme läuft weiter wie bisher. Änderungen an Aufnahme, Audio und Replay gelten erst danach."), DialogKind.Info);
            return true;
        }
        catch (Exception ex)
        {
            return NotSaved(L.F("Speichern fehlgeschlagen: {0}", ex.Message));
        }
    }

    private async void OnSave(object sender, RoutedEventArgs e)
    {
        var hotkeys = (JsonObject)_cfg.Section("hotkeys").DeepClone();
        if (!await SaveAsync() || SwitchLanguage()) return;
        if (!await NewHotkeyConflictAsync(hotkeys) && !IsDirty) CloseSettings();
    }

    private async void OnApply(object sender, RoutedEventArgs e)
    {
        var hotkeys = (JsonObject)_cfg.Section("hotkeys").DeepClone();
        if (await SaveAsync() && !SwitchLanguage()) await NewHotkeyConflictAsync(hotkeys);
    }

    // ------------------------------------------------------------------ language change

    /// <summary>
    /// Default of the core. It is always stored like this, but shown and uploaded in the program language
    /// (Config::LocalizeTexts). Older versions stored it in the language of that time.
    /// </summary>
    private const string StandardDescription = "Recorded with WrenClip";
    private static bool IsStandardDescription(string text) => text.Trim() is StandardDescription or "Aufgenommen mit WrenClip";

    /// <summary>
    /// If another language was saved, the UI restarts itself and opens Settings > Language and look again.
    /// Returns true if the window is closing for that right now. A running export or a sign-in depends on this window:
    /// then the new language only applies afterwards.
    /// </summary>
    private bool SwitchLanguage(string message = "--saved")
    {
        if (Lang.Normalize(_cfg.Section("general").Get("language", "")) == Lang.Current) return false;
        if (_export != null || !ConnectButton.IsEnabled)
        {
            StatusText.Text = L.T("Die Sprache wechselt beim nächsten Öffnen dieses Fensters.");
            return false;
        }
        try
        {
            Rect bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
            App.Restart(message, "--tab", "general", "--bounds", bounds.ToString(CultureInfo.InvariantCulture) + (WindowState == WindowState.Maximized ? ",max" : ""));
            return true;
        }
        catch (Exception ex)
        {
            return Fail(L.F("Die Oberfläche kann nicht neu gestartet werden: {0}", ex.Message));
        }
    }

    /// <summary>After a language change: open at the same place and in the same size.</summary>
    private void RestoreBoundsFromArguments()
    {
        string[] args = Environment.GetCommandLineArgs();
        int at = Array.IndexOf(args, "--bounds");
        if (at < 0 || at + 1 >= args.Length) return;
        string[] parts = args[at + 1].Split(',');
        var values = new double[4];
        for (int i = 0; i < 4; i++)
            if (i >= parts.Length || !double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out values[i]) || !double.IsFinite(values[i])) return;
        WindowStartupLocation = WindowStartupLocation.Manual;
        (Left, Top, Width, Height) = (values[0], values[1], Math.Max(MinWidth, values[2]), Math.Max(MinHeight, values[3]));
        if (parts.Length > 4) WindowState = WindowState.Maximized;
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        DiscardChanges();  // discard unsaved changes
        CloseSettings();
    }

    // ------------------------------------------------------------------ reactions

    private void OnCodecChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateEncoderHints();
        if (!_loading) UpdatePresets();
    }

    private static string CodecHint => L.T("Je neuer, desto kleiner die Datei");

    private void UpdateEncoderHints()
    {
        if (EncoderRow == null || CodecRow == null) return;
        if (_devices?["encoders"] is not JsonArray encoders)
        {
            CodecRow.Hint = CodecHint;
            return;
        }
        var list = encoders.OfType<JsonObject>().ToList();
        string codec = TagOf(Codec, "h264");
        bool Has(string c, string? enc = null) =>
            list.Any(x => x.Get("codec", "") == c && x.Get("available", false) && x.Get("encoder", "") != "x264" &&
                          (enc == null || x.Get("encoder", "") == enc));

        var hw = list.Where(x => x.Get("available", false) && x.Get("encoder", "") != "x264")
                     .GroupBy(x => x.Get("encoder", ""))
                     .Select(g => $"{g.Key.ToUpperInvariant()} ({g.First().Get("gpu", "")}): {string.Join(", ", g.Select(x => x.Get("codec", "")))}");
        EncoderRow.Hint = hw.Any() ? L.T("Welcher Chip das Video komprimiert") : L.T("Kein Hardware-Encoder gefunden, es wird x264 verwendet");
        EncoderRow.ToolTip = hw.Any() ? L.F("Verfügbar: {0}", string.Join(", ", hw)) : null;

        CodecRow.Hint = codec switch
        {
            "av1" when !Has("av1") => Has("hevc")
                ? L.T("Deine GPU kann AV1 nicht live kodieren: Aufnahme in HEVC, danach automatische Umwandlung nach AV1 im Hintergrund.")
                : L.T("Kein AV1/HEVC-Hardware-Encoder: Aufnahme in H.264, danach Umwandlung nach AV1."),
            "hevc" when !Has("hevc") => L.T("Kein HEVC-Hardware-Encoder gefunden – es wird H.264 verwendet."),
            _ => CodecHint,
        };
    }

    private void OnRateControlChanged(object sender, SelectionChangedEventArgs e)
    {
        if (BitrateRow == null || QualityRow == null) return;
        bool cqp = TagOf(RateControl, "vbr") == "cqp";
        BitrateRow.Visibility = cqp ? Visibility.Collapsed : Visibility.Visible;
        QualityRow.Visibility = cqp ? Visibility.Visible : Visibility.Collapsed;
        UpdateReplayHint();
        if (!_loading) UpdatePresets();
    }

    private void OnBitrateChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (BitrateValue != null) BitrateValue.Text = $"{Bitrate.Value:0} Mbit/s";
        UpdateReplayHint();
        if (!_loading) UpdatePresets();
    }

    // ------------------------------------------------------------------ debug settings

    private void ApplyDebugToUi(DebugSettings s)
    {
        bool wasLoading = _loading;
        _loading = true;
        DbgEnabled.IsChecked = s.Enabled;
        DbgFile.IsChecked = s.WriteFile;
        DbgShowWindow.IsChecked = s.ShowWindow;
        DbgTopmost.IsChecked = s.AlwaysOnTop;
        DbgRaise.IsChecked = s.RaiseOnStart;
        DbgAutoScroll.IsChecked = s.AutoScroll;
        DbgOpacity.Value = s.Opacity;
        DbgFontSize.Value = s.FontSize;
        DbgInput.IsChecked = s.LogInput;
        DbgLayout.IsChecked = s.LogLayout;
        DbgCore.IsChecked = s.LogCore;
        DbgFiles.IsChecked = s.LogFiles;
        DbgTestTab.IsChecked = s.TestTab;
        _loading = wasLoading;
        OnDebugSliderChanged(this, null!);
        DebugWindow.PreviewOpacity(s.Opacity);  // "Cancel" also reverts the preview in the debug window
    }

    private DebugSettings CollectDebug() => new()
    {
        Enabled = DbgEnabled.IsChecked == true,
        WriteFile = DbgFile.IsChecked == true,
        ShowWindow = DbgShowWindow.IsChecked == true,
        AlwaysOnTop = DbgTopmost.IsChecked == true,
        RaiseOnStart = DbgRaise.IsChecked == true,
        AutoScroll = DbgAutoScroll.IsChecked == true,
        Opacity = (int)DbgOpacity.Value,
        FontSize = (int)DbgFontSize.Value,
        LogInput = DbgInput.IsChecked == true,
        LogLayout = DbgLayout.IsChecked == true,
        LogCore = DbgCore.IsChecked == true,
        LogFiles = DbgFiles.IsChecked == true,
        TestTab = DbgTestTab.IsChecked == true,
    };

    private void OnDebugSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (DbgOpacityValue != null) DbgOpacityValue.Text = $"{DbgOpacity.Value:0} %";
        if (DbgFontValue != null) DbgFontValue.Text = $"{DbgFontSize.Value:0} px";
        if (!_loading && ReferenceEquals(sender, DbgOpacity)) DebugWindow.PreviewOpacity((int)DbgOpacity.Value);
    }

    /// <summary>
    /// If something was changed (and saved) in the debug window itself, the settings page stays in sync.
    /// Not yet saved changes of the page remain.
    /// </summary>
    private void OnDebugSettingsChanged()
    {
        var page = new JsonObject();
        CollectDebug().WriteTo(page);
        var current = new JsonObject();
        DebugSettings.Current.WriteTo(current);
        var before = _uiState.Section("debug");
        foreach (var (key, value) in current)
            if (!JsonNode.DeepEquals(value, before[key])) page[key] = value!.DeepClone();
        DebugSettings.Current.WriteTo(_cfg.Section("debug"));
        DebugSettings.Current.WriteTo(before);
        ApplyDebugToUi(DebugSettings.From(page));
    }

    /// <summary>"Start automatically" switch on the Replay card: saves only this one value right away.</summary>
    private void OnHomeReplayOnLaunch(object sender, RoutedEventArgs e)
    {
        bool on = HomeReplayOnLaunch.IsChecked == true;
        if (_loading || _cfg.Section("general").Get("startReplayOnLaunch", true) == on) return;
        try
        {
            JsonObject config = Core.LoadConfig();  // read fresh: the core may have changed it meanwhile
            config.Section("general")["startReplayOnLaunch"] = on;
            Core.SaveConfig(config);
        }
        catch (Exception ex)
        {
            HomeReplayOnLaunch.IsChecked = !on;
            Fail(L.F("Nicht gespeichert: {0}", ex.Message));
            return;
        }
        // Keep the settings page in sync, its other unsaved changes remain
        _cfg.Section("general")["startReplayOnLaunch"] = on;
        _uiState.Section("general")["startReplayOnLaunch"] = on;
        ReplayOnLaunch.IsChecked = on;
        DebugLog.Write("CONFIG", "Start replay automatically: " + (on ? "on" : "off"));
    }

    private void OnOpenDebugFile(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{DebugLog.FilePath}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Fail(L.F("Explorer kann nicht geöffnet werden: {0}", ex.Message));
        }
    }

    private void OnClearDebug(object sender, RoutedEventArgs e) => ConfirmClearLog(this);

    /// <summary>Confirmation before "Clear log", for the settings page and the debug window.</summary>
    internal static bool ConfirmClearLog(Window owner)
    {
        if (!AppDialog.Confirm(owner, L.T("Protokoll leeren?"), L.T("Alle angezeigten Zeilen werden endgültig entfernt. Die Protokolldatei bleibt erhalten."),
                L.T("Leeren"), danger: true)) return false;
        DebugLog.Clear();
        return true;
    }

    private void OnOverlaySliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (OvOpacityValue != null) OvOpacityValue.Text = $"{OvOpacity.Value:0} %";
        if (OvScaleValue != null) OvScaleValue.Text = $"{OvScale.Value:0} %";
        UpdateOverlayPreview();
    }

    private void OnQualityChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (QualityValue == null) return;
        QualityValue.Text = L.F("Stufe {0:0}", Quality.Value);
        QualityRow.Hint = L.T("Links kleinere Dateien, rechts bessere Qualität");
        if (!_loading) UpdatePresets();
    }

    private void OnPatternChanged(object sender, TextChangedEventArgs e)
    {
        if (PatternRow == null) return;
        var now = DateTime.Now;
        // One level and ignoring case – as in the core
        string name = FileNamePattern.Text.Trim();
        PatternRow.Error = name.Length == 0 ? L.T("Gib einen Dateinamen ein.") : "";
        name = Regex.Replace(name, @"\{(date|time|source|programm|program|type)\}", m => m.Groups[1].Value.ToLowerInvariant() switch
        {
            "date" => now.ToString("yyyy-MM-dd"),
            "time" => now.ToString("HH-mm-ss"),
            "source" => "Monitor1",
            "type" => "Clip",
            _ => "Cyberpunk2077",
        }, RegexOptions.IgnoreCase);
        name = CleanFileName(name);
        PatternRow.Hint = $"{name}.{ContainerValue}";
        string program = L.T("{programm}");  // the core knows both spellings
        FileNamePattern.ToolTip = L.F("Platzhalter: {0}. {1} = Programm im Vordergrund (bei Fenster-Aufnahme das aufgenommene)",
                                      $"{{date}} {{time}} {program} {{source}} {{type}}", program);
        FormatRow.Hint = ContainerValue == "mkv" ? L.T("Bleibt auch nach einem Absturz abspielbar") : L.T("Läuft überall");
    }

    private void OnBrowseOutput(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = L.T("Zielordner wählen"), InitialDirectory = OutputFolder.Text };
        if (dlg.ShowDialog(this) == true) OutputFolder.Text = dlg.FolderName;
    }

    private void OnBrowseReplayDir(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = L.T("Ordner für die Replay-Datei wählen") };
        if (dlg.ShowDialog(this) == true) ReplayDir.Text = dlg.FolderName;
    }

    // ------------------------------------------------------------------ YouTube

    private void UpdateConnectionState()
    {
        bool connected = Credentials.Exists(Credentials.RefreshToken);
        ConnectionRow.Hint = connected ? L.T("Verbunden") : L.T("Nicht verbunden");
        ConnectButton.Visibility = connected ? Visibility.Collapsed : Visibility.Visible;
        DisconnectButton.Visibility = connected ? Visibility.Visible : Visibility.Collapsed;
        UpdateSecretPlaceholder();
        UpdateOutputRows();
    }

    private async void OnConnect(object sender, RoutedEventArgs e)
    {
        // Client ID and secret must be saved beforehand: the sign-in runs in the core
        if (string.IsNullOrWhiteSpace(ClientId.Text))
        {
            Fail(L.T("Bitte zuerst die OAuth-Client-ID eintragen."));
            return;
        }
        if (ClientSecret.Password.Length == 0 && !Credentials.Exists(Credentials.ClientSecret))
        {
            Fail(L.T("Bitte zuerst das OAuth-Client-Secret eintragen."));
            return;
        }
        if (!await SaveAsync()) return;
        ConnectButton.IsEnabled = false;
        ConnectionRow.Hint = L.T("Anmeldung im Browser …");
        try
        {
            var (code, output) = await Core.RunAsync("--youtube-login");
            if (code != 0) Fail(output.Trim().Length > 0 ? output.Trim() : L.T("Anmeldung fehlgeschlagen (Details im Log)."));
            else Okay(L.T("Mit YouTube verbunden"));
        }
        catch (Exception ex)
        {
            Fail(ex.Message);
        }
        ConnectButton.IsEnabled = true;
        UpdateConnectionState();
        // Saved before the sign-in, maybe also a new language. What was changed meanwhile is not lost:
        // the language then only switches on the next save. Likewise for someone who is now watching or editing a clip.
        if (_export == null && SettingsRoot.Visibility == Visibility.Visible && !AppDialog.IsOpen && JsonNode.DeepEquals(CollectFromUi(), _uiState)) SwitchLanguage();
    }

    private async void OnDisconnect(object sender, RoutedEventArgs e)
    {
        if (!AppDialog.Confirm(this, L.T("YouTube trennen?"),
                L.T("WrenClip löscht die gespeicherte Anmeldung auf diesem PC. Zum Hochladen musst du dich neu verbinden."),
                L.T("Trennen"), danger: true)) return;
        try
        {
            var (code, _) = await Core.RunAsync(["--youtube-logout"], TimeSpan.FromSeconds(30));
            if (code != 0) throw new InvalidOperationException(L.F("WrenClipEncoder.exe antwortete nicht (Exitcode {0}).", code));
        }
        catch (Exception ex)
        {
            UpdateConnectionState();
            Fail(L.F("Die Verbindung konnte nicht getrennt werden: {0}", ex.Message));
            return;
        }
        UpdateConnectionState();
        Okay(L.T("YouTube-Verbindung getrennt"));
    }

    private sealed record UploadRow(string File, string State, string Info)
    {
        public string Uploader { get; init; } = "";  // empty = YouTube
        public string Link { get; init; } = "";
        public string Deletion { get; init; } = "";
        public Visibility LinkVisibility => ShotFlow.IsWebLink(Link) ? Visibility.Visible : Visibility.Collapsed;
        public Visibility CopyVisibility => Link.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        public Visibility DeletionVisibility => ShotFlow.IsWebLink(Deletion) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowUploads(List<UploadRow>? rows)
    {
        // Do not reset unchanged lists, otherwise the view loses focus every three seconds
        if (UploadList.ItemsSource is not List<UploadRow> old || rows == null || !old.SequenceEqual(rows)) UploadList.ItemsSource = rows;
        NavUploads.Tag = (rows?.Count ?? 0).ToString(Lang.Culture);
        UploadsEmpty.Visibility = rows is { Count: > 0 } ? Visibility.Collapsed : Visibility.Visible;
        UploadsEmptyHint.Text = Credentials.Exists(Credentials.RefreshToken)
            ? L.T("Mit „Teilen“ → „Auf YouTube hochladen“ landet ein Clip hier.")
            : L.T("Verbinde WrenClip mit deinem YouTube-Konto, um Clips hochzuladen.");
    }

    private void RefreshUploads()
    {
        try
        {
            var own = CustomUploadRows();
            if (Db.Get("uploads") is not { } queue)
            {
                ShowUploads(own);
                return;
            }
            var arr = JsonNode.Parse(queue) as JsonArray;
            var rows = arr?.OfType<JsonObject>().Reverse().Select(j =>
            {
                string state = j.Get("state", "");
                long sent = j.Get("bytesSent", 0L), total = j.Get("total", 0L);
                string stateText = state switch
                {
                    "done" => L.T("Fertig"),
                    "failed" => L.T("Fehlgeschlagen"),
                    "uploading" => total > 0 ? L.F("Lädt … {0} %", sent * 100 / total) : L.T("Lädt …"),
                    _ => total > 0 && sent > 0 ? L.F("Wartet ({0} %)", sent * 100 / total) : L.T("Wartet"),
                };
                string info = state == "done" ? "https://youtu.be/" + j.Get("videoId", "") : j.Get("error", "");
                return new UploadRow(Path.GetFileName(j.Get("file", "")), stateText, info) { Link = state == "done" ? info : "" };
            }).ToList();
            ShowUploads([.. own, .. rows ?? []]);
        }
        catch
        {
            // busy right now → again on the next tick
        }
    }

    // ------------------------------------------------------------------ general

    private void OnOpenLog(object sender, RoutedEventArgs e)
    {
        if (!File.Exists(Core.LogFile))
        {
            AppDialog.Notify(this, L.T("Noch kein Protokoll"), L.T("Die Protokolldatei gibt es noch nicht. Sie entsteht, sobald WrenClip einmal gelaufen ist."), DialogKind.Info);
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(Core.LogFile) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Fail(L.F("Datei kann nicht geöffnet werden: {0}", ex.Message));
        }
    }

    private void OnOpenConfigDir(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo(Path.GetDirectoryName(Core.DatabaseFile)!) { UseShellExecute = true });

    // ------------------------------------------------------------------ gallery (watching recordings)

    /// <summary>A tile of the gallery. The thumbnail comes later and announces itself via a change event.</summary>
    // Up to 0.6.0 exports were called "Name - Edit"; the export date was not stored then, so the file's date applies
    private static readonly System.Text.RegularExpressions.Regex OldExport = new(@" - Edit( \(?\d+\)?)?$");

    private sealed class RecordingRow : INotifyPropertyChanged, IDayItem
    {
        private BitmapSource? _thumbnail;
        private TimeSpan? _duration;
        private bool _isFavorite;
        private IReadOnlyList<ClipTag> _tags = [];
        private string? _customName;

        public RecordingRow(string name, string filePath, DateTime modified, long size)
        {
            Name = name;
            FilePath = filePath;
            Modified = modified;
            Size = size;
        }

        public string Name { get; }
        public string FilePath { get; }
        public DateTime Modified { get; }
        public long Size { get; }

        /// <summary>File name without extension, e.g. for renaming.</summary>
        public string Title => System.IO.Path.GetFileNameWithoutExtension(Name);

        /// <summary>When the clip came out of the editor (newly exported or overwritten), otherwise null.</summary>
        public DateTime? Edited
        {
            get => _edited;
            set
            {
                if (_edited == value) return;
                _edited = value;
                foreach (var name in new[] { nameof(Edited), nameof(WasEdited), nameof(EditedText) }) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
            }
        }

        /// <summary>Selected in the gallery (MainWindow.Pick.cs).</summary>
        public bool IsPicked
        {
            get => _isPicked;
            set
            {
                if (_isPicked == value) return;
                _isPicked = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsPicked)));
            }
        }

        /// <summary>Open in the editor: marked in its library.</summary>
        public bool InEdit
        {
            get => _inEdit;
            set
            {
                if (_inEdit == value) return;
                _inEdit = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(InEdit)));
            }
        }

        private bool _inEdit;
        private bool _isPicked;
        private DateTime? _edited;
        public bool WasEdited => _edited != null;

        /// <summary>Tooltip of the scissors badge: "Last edited: Today, 9:08 PM"; null without a badge.</summary>
        public string? EditedText => Edited is { } when ? L.F("Zuletzt bearbeitet: {0}", DayAndTime(when)) : null;

        /// <summary>Self-chosen name (ClipNames), otherwise null. The file keeps its name.</summary>
        public string? CustomName
        {
            get => _customName;
            set
            {
                if (_customName == value) return;
                _customName = value;
                foreach (var name in new[] { nameof(CustomName), nameof(DisplayTitle), nameof(NameMenuText), nameof(Tip) })
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
            }
        }

        /// <summary>Displayed name: the own one, otherwise the automatic one.</summary>
        public string DisplayTitle => _customName ?? AutoTitle;

        public string NameMenuText => _customName == null ? L.T("Namen geben …") : L.T("Namen ändern …");

        /// <summary>Lists read this text to screen readers as the name of the row.</summary>
        public override string ToString() => DisplayTitle;

        /// <summary>
        /// Automatic title from the file name. Automatic file names ("WrenClip_Clip_cod_2026-12-20_20-59-40") are shortened
        /// to "cod 8:59 PM", without a program in the name to "Clip 8:59 PM"; an addition after it stays. The full file name
        /// is directly below in the gallery.
        /// </summary>
        public string AutoTitle
        {
            get
            {
                Match m = AutomaticName.Match(Title);
                if (!m.Success || !DateTime.TryParseExact(m.Groups["time"].Value, "HH-mm-ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime time)) return Title;
                string source = m.Groups["source"].Value.Trim(' ', '_', '-');
                return (source.Length > 0 ? source + " " + Lang.Time(time) : Kind == "AUFNAHME" ? L.F("Aufnahme {0}", Lang.Time(time)) : NameWithoutProgram.Contains("screenshot", StringComparison.OrdinalIgnoreCase) ? "Screenshot " + Lang.Time(time) : "Clip " + Lang.Time(time)) + m.Groups["rest"].Value;
            }
        }

        private static readonly Regex AutomaticName = new(@"^WrenClip(?:[ _-](?:Clip|Aufnahme|Recording|Replay|Screenshot)(?=[ _-]))?(?<source>.*?)[ _-]\d{4}-\d{2}-\d{2}[ _](?<time>\d{2}-\d{2}-\d{2})(?<rest>.*)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        public string SizeText => TextOf(Size);

        public static string TextOf(long size) => size < 1L << 20 ? $"{Math.Max(1, size >> 10)} KB" : size >= 1L << 30 ? $"{size / (double)(1L << 30):0.0} GB" : $"{size / (double)(1L << 20):0} MB";

        /// <summary>
        /// "CLIP" / "AUFNAHME" if the file name reveals it (the default pattern contains {type}), otherwise empty. Fixed value for filters and
        /// comparisons, KindText is what is displayed. The core writes {type} in its language, existing files keep their name.
        /// </summary>
        public string Kind =>
            NameWithoutProgram.Contains("clip", StringComparison.OrdinalIgnoreCase) ? "CLIP" :
            NameWithoutProgram.Contains("aufnahme", StringComparison.OrdinalIgnoreCase) ||
            NameWithoutProgram.Contains("recording", StringComparison.OrdinalIgnoreCase) ? "AUFNAHME" : "";

        /// <summary>The name WrenClip itself contains "Clip"; it says nothing about the kind of file.</summary>
        private string NameWithoutProgram => Name.Replace("WrenClip", "", StringComparison.OrdinalIgnoreCase);

        /// <summary>Badge on the thumbnail.</summary>
        public string KindText => Kind == "AUFNAHME" ? L.T("Aufnahme") : Kind == "CLIP" ? "Clip" : "";

        /// <summary>Badge in the gallery, only for recordings.</summary>
        public string RecordingText => Kind == "AUFNAHME" ? L.T("Aufnahme") : "";

        /// <summary>Format in upper case, e.g. "MKV".</summary>
        public string Format => System.IO.Path.GetExtension(Name).TrimStart('.').ToUpperInvariant();

        /// <summary>A calm line below the title: date, time and size, e.g. "Today, 10:59 PM, 91 MB".</summary>
        public void DayChanged()
        {
            foreach (var name in new[] { nameof(SubText), nameof(FootText), nameof(Tip), nameof(EditedText) }) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }

        public string SubText => DateTimeText + ", " + SizeText;

        /// <summary>Second line of the card: "10:59 PM   91 MB"; if no day stands above it, also the date.</summary>
        public string FootText => _brief ? Lang.ShortDay(Modified) : (_dayShown ? Lang.Clock(Modified) : DateTimeText) + "\u2002\u2002" + SizeText;

        private bool _dayShown, _brief;

        /// <summary>A small tile beside the newest clip: only the day.</summary>
        public bool Brief
        {
            set
            {
                if (_brief == value) return;
                _brief = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(FootText)));
            }
        }

        /// <summary>The card is below the heading of its day.</summary>
        public bool DayShown
        {
            set
            {
                if (_dayShown == value) return;
                _dayShown = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(FootText)));
            }
        }

        /// <summary>The game if all of them are from the same one, otherwise how many there are.</summary>
        public string DayText(IReadOnlyList<IDayItem> day) =>
            Game is { } game && day.OfType<RecordingRow>().All(r => r.Game == game) ? game.Name : CountText(day);

        public string CountText(IReadOnlyList<IDayItem> day)
        {
            var kinds = day.OfType<RecordingRow>().ToList();
            int n = day.Count;
            if (kinds.All(r => Images.Contains(System.IO.Path.GetExtension(r.Name)))) return n == 1 ? L.T("1 Bild") : L.F("{0} Bilder", n);
            if (kinds.All(r => r.Kind == "CLIP")) return n == 1 ? "1 Clip" : $"{n} Clips";
            return n == 1 ? "1 Video" : $"{n} Videos";
        }

        private static readonly HashSet<string> Images = new(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".gif" };

        /// <summary>Filled star for favorites, otherwise empty (then the badge disappears).</summary>
        public string FavoriteGlyph => _isFavorite ? "\uE735" : "";

        /// <summary>Details only as a tooltip: file name, size, format, type.</summary>
        public string Tip
        {
            get
            {
                string kind = Kind == "CLIP" ? "Clip" : Kind == "AUFNAHME" ? L.T("Aufnahme") : "";
                return (_customName != null ? _customName + "\n" : "") + Name + "\n" + string.Join(", ", new[] { SizeText, Format, kind }.Where(x => x.Length > 0))
                    + (_game != null ? "\n" + _game.Name : "") + (_tags.Count > 0 ? "\nTags: " + string.Join(", ", _tags.Select(t => t.Name)) : "");
            }
        }

        /// <summary>Own tags, sorted by name.</summary>
        public IReadOnlyList<ClipTag> Tags
        {
            get => _tags;
            set
            {
                if (_tags.SequenceEqual(value)) return;
                _tags = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Tags)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasTags)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Tip)));
            }
        }

        /// <summary>Game from the own list, null = none.</summary>
        public GameInfo? Game
        {
            get => _game;
            set
            {
                if (_game == value) return;
                _game = value;
                foreach (var name in new[] { nameof(Game), nameof(HasGame), nameof(GameMenuText), nameof(Tip) }) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
            }
        }

        private GameInfo? _game;
        public bool HasGame => _game != null;
        public bool HasTags => Tags.Count > 0;
        public string GameMenuText => _game == null ? L.T("Spiel zuordnen …") : L.T("Spiel ändern …");

        public TimeSpan? Duration
        {
            get => _duration;
            set
            {
                _duration = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DurationText)));
            }
        }

        /// <summary>"0:15" or "1:02:30"; empty if the duration is unknown (e.g. a recording in progress).</summary>
        public string DurationText =>
            _duration is not { } d ? "" :
            d.TotalHours >= 1 ? $"{(int)d.TotalHours}:{d.Minutes:00}:{d.Seconds:00}" : $"{d.Minutes}:{d.Seconds:00}";

        /// <summary>When the file was finished writing: "Today, 10:59 PM", "Yesterday, 10:59 PM" or "11/13/2026, 10:59 PM".</summary>
        public string DateTimeText => DayAndTime(Modified);

        private static string DayAndTime(DateTime when)
        {
            string time = Lang.Time(when);
            if (when.Date == DateTime.Today) return L.F("Heute, {0}", time);
            if (when.Date == DateTime.Today.AddDays(-1)) return L.F("Gestern, {0}", time);
            return Lang.Date(when) + ", " + time;
        }

        public bool IsFavorite
        {
            get => _isFavorite;
            set
            {
                if (_isFavorite == value) return;
                _isFavorite = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsFavorite)));  // Star on the tile
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(FavoriteGlyph)));
            }
        }

        public BitmapSource? Thumbnail
        {
            get => _thumbnail;
            set
            {
                _thumbnail = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumbnail)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private List<RecordingRow> _allRecordings = new();
    private readonly Dictionary<string, BitmapSource> _thumbCache = new();
    private int _thumbVersion;          // invalidates running preview loads
    private string? _currentPath;       // File loaded in the player
    private TimeSpan? _duration;        // unknown for some fragmented MP4 recordings
    private bool _isPlaying;
    private bool _dragging;
    private readonly FavoriteStore _favorites = new(Library);
    private RecordingRow? _currentRow;                 // Clip playing in the player
    private List<RecordingRow> _viewRows = new();      // displayed (filtered, sorted) tiles: order for previous/next

    // ------------------------------------------------------------------ navigation

    private bool _switchingView;  // setting the tabs itself triggers Checked again

    // Checked already fires while the XAML loads; DialogHost is the last element and only exists afterwards
    private bool IgnoreNav => _switchingView || DialogHost == null;

    private void OnNavGallery(object sender, RoutedEventArgs e)
    {
        if (!IgnoreNav) Leave(() => ShowView(false, NavGallery));
    }

    private void OnNavFavorites(object sender, RoutedEventArgs e)
    {
        if (!IgnoreNav) Leave(() => ShowView(false, NavFavorites));
    }

    private void OnNavUploads(object sender, RoutedEventArgs e)
    {
        if (!IgnoreNav) Leave(() => ShowView(false, NavUploads));
    }

    private void OnNavSettings(object sender, RoutedEventArgs e)
    {
        if (!IgnoreNav) ShowView(true);
    }

    /// <summary>Switches the view; the settings only lie over it. Without an argument: gallery.</summary>
    private void ShowView(bool settings, RadioButton? active = null)
    {
        if (IgnoreNav || _setupOpen) return;
        if (!LeaveEditor())
        {
            if (_lastNavTab is { } stay) MarkTab(stay);
            return;
        }
        if (settings)
        {
            MarkTab(_viewTab ?? NavGallery);  // the view behind stays the selected one
            OpenSettings();
            return;
        }
        RadioButton tab = active ?? NavGallery;
        bool uploads = ReferenceEquals(tab, NavUploads), shots = ReferenceEquals(tab, NavScreenshots);
        bool galleryWas = GalleryRoot.Visibility == Visibility.Visible, uploadsWas = UploadsView.Visibility == Visibility.Visible, shotsWas = ScreenshotsView.Visibility == Visibility.Visible;
        bool sameTab = ReferenceEquals(_lastNavTab, tab);
        CloseShot();
        _viewTab = tab;
        MarkTab(tab);
        SettingsSearch.Clear();
        SettingsRoot.Visibility = Visibility.Collapsed;
        GalleryRoot.Visibility = uploads || shots ? Visibility.Collapsed : Visibility.Visible;
        UploadsView.Visibility = uploads ? Visibility.Visible : Visibility.Collapsed;
        ScreenshotsView.Visibility = shots ? Visibility.Visible : Visibility.Collapsed;
        ShowUpdateHint();
        if (uploads && !uploadsWas) Motion.Enter(UploadsView, 10, 220);  // Motion when opening the view (Motion.cs)
        else if (shots && !shotsWas) Motion.Enter(ScreenshotsView, 10, 220);
        else if (!uploads && !shots) { if (!galleryWas) { Motion.ArmStagger(); Motion.Enter(GalleryRoot, 0, 200); } }
        if (uploads || shots) SearchBox.Clear();
        ShowLibrary();  // End playback and release the file (otherwise WrenClip cannot replace it)
        if (uploads) RefreshUploads();
        else if (shots) ShowScreenshots();
        else
        {
            LibraryScroll.ScrollToTop();
            // Another tab: the cards are in place immediately and fade in. They should glide only if something changes within the same view
            _ = RefreshRecordingsAsync(slide: sameTab, fade: !sameTab && galleryWas);
        }
        DebugLog.Write("VIEW", tab.Name);
        Dispatcher.BeginInvoke(() => DebugLog.DumpLayout("View " + tab.Name, this, 5, 80), DispatcherPriority.ApplicationIdle);
    }

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (AppDialog.IsOpen || TagPickerOpen || _setupOpen) return;  // while a dialog or the tag popup is open, the keys belong to it
        if (Keyboard.FocusedElement is HotkeyBox) return;  // there every key is part of a combination, including Ctrl+F or Ctrl+K
        if (_saving)  // during the storage check: operate nothing, Alt+F4 keeps working
        {
            e.Handled = e.Key != Key.System;
            return;
        }
        if (_loadingScreen.IsOpen)
        {
            _loadingScreen.HandleKey(e);
            return;
        }
        if (e.Key == Key.Escape && e.IsRepeat)  // held down: closes only the topmost one, not everything one after another
        {
            e.Handled = true;
            return;
        }
        if (!SettingsOpen && HandlePickKey(e))
        {
            e.Handled = true;
            return;
        }
        if (e.Key == Key.K && Keyboard.Modifiers == ModifierKeys.Control && !_fullscreen && !Editing)  // in the edit view: split
        {
            e.Handled = true;
            if (GalleryInFront && PlayerView.Visibility != Visibility.Visible) FocusSearch();
            else Leave(() =>
            {
                ShowView(false);
                FocusSearch();
            });
            return;
        }
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control && SettingsOpen)
        {
            SettingsSearch.Focus();
            SettingsSearch.SelectAll();
            e.Handled = true;
            return;
        }
        if (SettingsOpen) return;  // no key reaches the view behind
        if (Editing && e.Key == Key.Escape && Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase)
        {
            PlayerView.Focus();  // leave the text box first, not the edit view right away
            e.Handled = true;
            return;
        }
        // While typing in a text box (search, name of the crop) letters are not player hotkeys
        if (Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase && e.Key != Key.Escape) return;
        // Held Space: it may only just have opened the tile and should not pause right away again
        if (e.Key == Key.Space && e.IsRepeat && PlayerView.Visibility == Visibility.Visible)
        {
            e.Handled = true;
            return;
        }
        if (HandleShotKey(e) || HandlePlayerKey(e)) e.Handled = true;
    }

    private void FocusSearch() => Dispatcher.BeginInvoke(() =>
    {
        SearchBox.Focus();
        SearchBox.SelectAll();
    }, DispatcherPriority.Input);

    private string EffectiveOutputFolder()
    {
        // The saved folder: gallery and core work with it, not with what is still in the box
        string folder = _cfg.Section("output").Get("folder", "");
        if (folder.Length == 0) folder = Core.DefaultVideoDir;
        return Environment.ExpandEnvironmentVariables(folder);
    }

    private static List<RecordingRow> ListRecordings(string folder)
    {
        var result = new List<RecordingRow>();
        if (!Directory.Exists(folder)) return result;
        foreach (var file in new DirectoryInfo(folder).EnumerateFiles())
        {
            string ext = file.Extension.ToLowerInvariant();
            if (ext != ".mp4" && ext != ".mkv") continue;
            if (file.Name.Contains(".av1-tmp", StringComparison.OrdinalIgnoreCase) || file.Name.Contains(".clip-tmp", StringComparison.OrdinalIgnoreCase)) continue;  // is being written
            result.Add(new RecordingRow(file.Name, file.FullName, file.LastWriteTime, file.Length));
        }
        return result;
    }

    private async Task RefreshRecordingsAsync(bool slide = true, bool fade = false)
    {
        string folder = EffectiveOutputFolder();
        var loadWatch = System.Diagnostics.Stopwatch.StartNew();
        int version = ++_listVersion;
        DiskBox.ToolTip = folder;
        CountScreenshots();
        var started = DateTime.UtcNow;
        try
        {
            var found = await Task.Run(() =>
            {
                var list = ListRecordings(folder);
                if (Directory.Exists(folder)) Library.Sync(folder, list.Select(r => new ClipFile(r.FilePath, r.Size, r.Modified.ToFileTimeUtc())).ToList());
                return list;
            });
            if (version != _listVersion) return;  // a newer read is running by now
            _allRecordings = Reuse(_allRecordings, WithoutDeleted(found, started));
        }
        catch (Exception ex)
        {
            if (version != _listVersion) return;
            _allRecordings = new List<RecordingRow>();
            ApplyGalleryFilter();
            Fail(L.F("Ordner nicht lesbar: {0}", ex.Message));
            return;
        }
        DebugLog.Write("GALLERY", $"{_allRecordings.Count} files read in {folder} ({loadWatch.ElapsedMilliseconds} ms), list width {RecordingList.ActualWidth:0}, tile width {GalleryMetrics.Instance.TileWidth:0}");
        foreach (var recording in _allRecordings)
        {
            recording.IsFavorite = _favorites.Contains(recording.FilePath);
            recording.Edited = Library.Get(recording.FilePath)?.Edited is { } ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime
                : OldExport.IsMatch(recording.Title) ? recording.Modified : null;
        }
        LoadTags();
        LoadNames();
        LoadGames();
        ApplyGalleryFilter(slide);
        if (fade) Motion.Enter(RecordingList, 0, 160);
        // All videos (not only the filtered ones), newest first: that way the images are there after a search too
        _ = LoadThumbnailsAsync(_allRecordings.OrderByDescending(r => r.Modified).ToList(), ++_thumbVersion);
    }

    private int _listVersion;
    private DateTime _rowsFrom = DateTime.Today;

    /// <summary>Unchanged files keep their row and with it tile, image and duration; only new ones are created.</summary>
    private List<RecordingRow> Reuse(List<RecordingRow> old, List<RecordingRow> found)
    {
        var known = old.GroupBy(r => r.FilePath).ToDictionary(g => g.Key, g => g.First());
        var rows = found.Select(r => known.TryGetValue(r.FilePath, out var same) && same.Modified == r.Modified && same.Size == r.Size ? same : r).ToList();
        if (_rowsFrom != DateTime.Today)  // after midnight "Today" becomes "Yesterday"
        {
            _rowsFrom = DateTime.Today;
            foreach (var row in _allRecordings.Concat(_shots)) row.DayChanged();
            DayPanel.Refresh(RecordingList, ShotList);  // "Today" turns into "Yesterday"
        }
        return rows;
    }

    // Files currently being deleted or already deleted (time). Their tile is gone at once and should not reappear
    // just because the folder still shows the old state.
    private readonly Dictionary<string, DateTime?> _deleted = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _deleteTurn = new(1, 1);

    private List<RecordingRow> WithoutDeleted(List<RecordingRow> found, DateTime readFrom)
    {
        // Read after deleting: the folder is correct, a file of the same name would have been restored
        foreach (string path in _deleted.Where(d => d.Value < readFrom).Select(d => d.Key).ToList())
            if (string.Equals(Path.GetDirectoryName(path), found.Count > 0 ? Path.GetDirectoryName(found[0].FilePath) : null, StringComparison.OrdinalIgnoreCase)) _deleted.Remove(path);
        return _deleted.Count == 0 ? found : found.Where(r => !_deleted.ContainsKey(r.FilePath)).ToList();
    }

    /// <summary>
    /// Moves a file to the Recycle Bin without stopping the UI, one after another. Its own thread keeps running
    /// even if the window is closed meanwhile.
    /// </summary>
    private async Task RecycleAsync(string path)
    {
        _deleted[path] = null;
        await _deleteTurn.WaitAsync();
        try
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var worker = new Thread(() =>
            {
                try
                {
                    Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                                                                      Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                    done.SetResult();
                }
                catch (Exception ex)
                {
                    done.SetException(ex);
                }
            }) { Name = "Recycle" };
            worker.SetApartmentState(ApartmentState.STA);  // required by the Windows shell
            worker.Start();
            await done.Task;
            _deleted[path] = DateTime.UtcNow;
        }
        catch
        {
            _deleted.Remove(path);
            throw;
        }
        finally
        {
            _deleteTurn.Release();
        }
    }

    private void OnRefreshRecordings(object sender, RoutedEventArgs e) => _ = RefreshRecordingsAsync();

    private void OnGalleryFilterChanged(object sender, RoutedEventArgs e)
    {
        ApplyGalleryFilter();
        if (e.OriginalSource is RadioButton { IsLoaded: true }) Motion.Enter(RecordingList, 6, 180);  // Filter change: the list fades in briefly
        // Re-sorted/filtered rows are the same objects, their thumbnails are kept
    }

    /// <summary>Computes the tile width from the list width, see GalleryMetrics.</summary>
    private void OnGalleryListSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged) GalleryMetrics.Instance.Update(RecordingList.ActualWidth);
    }

    /// <summary>Applies search and sorting to the loaded list.</summary>
    private void ApplyGalleryFilter(bool slide = false)
    {
        if (DialogHost == null) return;  // Events while the XAML loads
        string query = SearchBox.Text.Trim();
        IEnumerable<RecordingRow> items = _allRecordings;
        bool favoritesOnly = NavFavorites.IsChecked == true;
        if (favoritesOnly) items = items.Where(r => r.IsFavorite);
        if (WantedKind is { } kind) items = items.Where(r => r.Kind == kind);
        if (_tagFilter.Count > 0) items = items.Where(r => TagStore.Matches(r.Tags, _tagFilter));
        if (DateBox.SelectedIndex > 0) items = items.Where(InDateFilter);
        if (query.Length > 0) items = items.Where(r => r.Name.Contains(query, StringComparison.OrdinalIgnoreCase) || r.DisplayTitle.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                                                       || r.Game?.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase) == true || r.Tags.Any(t => t.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase)));
        var scope = items.ToList();
        UpdateGameBox(scope);
        if (_gameFilter != null) scope = scope.Where(InGameFilter).ToList();
        items = scope;
        items = SortBox.SelectedIndex switch
        {
            1 => items.OrderBy(r => r.Modified),
            2 => items.OrderByDescending(r => r.Size),
            3 => items.OrderBy(r => r.DisplayTitle, StringComparer.CurrentCultureIgnoreCase).ThenByDescending(r => r.Modified),
            _ => items.OrderByDescending(r => r.Modified),  // newest first
        };
        var list = items.ToList();
        _viewRows = list;

        EmptyPanel.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        // Really still empty, not just nothing found
        bool none = _allRecordings.Count == 0, noStars = favoritesOnly && query.Length == 0 && _tagFilter.Count == 0 && _gameFilter == null && DateBox.SelectedIndex <= 0 && KindBox.SelectedIndex <= 0 && !_allRecordings.Any(r => r.IsFavorite);
        EmptyHead.Visibility = none || noStars ? Visibility.Visible : Visibility.Collapsed;
        EmptyKeys.Visibility = none && HkSave.Value.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (EmptyKeys.IsVisible || none) HotkeyBox.ShowCaps(EmptyKeys, HkSave.Value, "");
        EmptyText.Text = _allRecordings.Count == 0
            ? L.T("Speichere mit dem Hotkey einen Clip oder starte eine Aufnahme.")
            : _tagFilter.Count > 0 && query.Length > 0 ? L.F("Keine Treffer für „{0}“ mit den gewählten Tags.", query)
            : query.Length > 0 ? L.F("Keine Treffer für „{0}“.", query)
            : _tagFilter.Count > 1 ? L.T("Kein Video hat alle gewählten Tags.\nWähle oben ein Tag ab, um mehr zu sehen.")
            : _tagFilter.Count == 1 ? L.F("Hier gibt es kein Video mit dem Tag „{0}“.", _tags.ById(_tagFilter.First())?.Name)
            : _gameFilter is { Length: > 0 } game ? L.F("Hier gibt es kein Video zu „{0}“.", Games.ByKey(game)?.Name)
            : DateBox.SelectedIndex > 0 ? L.T("In diesem Zeitraum gibt es hier kein Video.")
            : noStars ? L.T("Fahr über einen Clip und klick oben rechts auf den Stern.")
            : L.T("Keine Treffer für diese Auswahl.");

        // The newest clip belongs to "All videos"; in the other views and with search results the matches are on top
        HeroRow.Visibility = GalleryLayout != "standard" && NavGallery.IsChecked == true && query.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        SectionTitle.Text = query.Length > 0 ? L.T("Suchergebnisse") : ViewName;
        FillGallery(slide);  // one continuous list, no sections
        UpdateSideBar();
        UpdateFilterNames();
        UpdateHero();
        KeepShownPicks();
        ShowDisk();
    }

    /// <summary>Loads the thumbnails one after another in the background; known ones come from the cache.</summary>
    private async Task LoadThumbnailsAsync(List<RecordingRow> rows, int version)
    {
        foreach (var row in rows)
        {
            if (version != _thumbVersion) return;  // reloaded meanwhile
            if (row.Thumbnail != null && row.Duration != null) continue;
            string path = row.FilePath;
            var duration = await Task.Run(() => Mp4Info.TryGetDuration(path));
            if (version != _thumbVersion) return;
            row.Duration = duration;

            string key = $"{row.FilePath}|{row.Modified.Ticks}|{row.Size}";
            if (!_thumbCache.TryGetValue(key, out var bitmap))
            {
                bitmap = await Task.Run(() => ShellThumbnail.TryGet(path, 480, 270));
                if (bitmap != null) _thumbCache[key] = bitmap;
            }
            if (bitmap != null && version == _thumbVersion) row.Thumbnail = bitmap;
        }
    }

    /// <summary>
    /// A left click on a tile opens the player. Deliberately not via the list selection: the list
    /// also selects on a right click, then the clip would start instead of the context menu.
    /// </summary>
    private void OnCardClick(object sender, MouseButtonEventArgs e)
    {
        if (!_cardPressed) return;  // pressed elsewhere, e.g. to close the tag popup
        // Clicks on quick actions (buttons) and in the context menu are not part of the tile click – ignore
        if (IsInContextMenu(e.OriginalSource as DependencyObject)) return;
        if (RowOf(sender) is not { } row || PickByClick(sender, row)) return;
        OpenPlayer(row);
    }

    private UIElement? _returnFocus;  // tile opened by keyboard, gets the focus back when returning

    private static bool KeyboardInUse => InputManager.Current.MostRecentInputDevice is KeyboardDevice;

    /// <summary>Enter or Space on a tile opens the player. Keys on the buttons inside it belong to the buttons.</summary>
    private void OnCardKeyDown(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource != sender) return;
        if (e.Key == Key.Space && Keyboard.Modifiers == ModifierKeys.Control || Picking && e.Key is Key.Space or Key.Enter && Keyboard.Modifiers is ModifierKeys.None or ModifierKeys.Shift)
        {
            e.Handled = true;
            if (!e.IsRepeat && RowOf(sender) is { } picked) Pick(picked, Keyboard.Modifiers == ModifierKeys.Shift);
            return;
        }
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        if (MoveCardFocus((FrameworkElement)sender, e.Key)) { e.Handled = true; return; }
        if (e.IsRepeat || e.Key is not (Key.Enter or Key.Space or Key.T) || RowOf(sender) is not { } row) return;
        e.Handled = true;
        if (e.Key == Key.T)
        {
            OpenTagPicker(row, (FrameworkElement)sender);
            return;
        }
        _returnFocus = sender as UIElement;
        OpenPlayer(row);
    }

    /// <summary>
    /// Arrow keys: to the neighboring tile. By hand, because at the end of a row WPF jumps across the page and only scrolls
    /// partway with hidden rows. From the top row WPF takes over going up (sorting, header tile).
    /// </summary>
    private bool MoveCardFocus(FrameworkElement card, Key key)
    {
        if (key is not (Key.Left or Key.Right or Key.Up or Key.Down)) return false;
        if (System.Windows.Media.VisualTreeHelper.GetParent(card) is not FrameworkElement container) return false;
        if (ItemsControl.ItemsControlFromItemContainer(container) is not { } list) return false;  // Header tile
        int index = list.ItemContainerGenerator.IndexFromContainer(container), last = list.Items.Count - 1;
        if (index < 0) return false;
        int columns = Math.Max(1, (int)((list.ActualWidth + 0.5) / container.ActualWidth));
        if (key == Key.Up && index < columns) return false;
        int target = key switch
        {
            Key.Left => index - 1,
            Key.Right => index + 1,
            Key.Up => index - columns,
            _ => index / columns == last / columns ? index : Math.Min(index + columns, last),
        };
        if (list.ItemContainerGenerator.ContainerFromIndex(Math.Clamp(target, 0, last)) is { } next && System.Windows.Media.VisualTreeHelper.GetChildrenCount(next) > 0)
            (System.Windows.Media.VisualTreeHelper.GetChild(next, 0) as UIElement)?.Focus();
        return true;
    }

    private FrameworkElement? _focusCard;

    /// <summary>Notes on the tile whether it has keyboard focus. After a mouse click, for example on the circle for selecting, it does not count, otherwise the frame would stay.</summary>
    private void OnCardFocusChanged(object sender, KeyboardFocusChangedEventArgs e)
    {
        var card = (FrameworkElement)sender;
        bool got = e.RoutedEvent == Keyboard.GotKeyboardFocusEvent;
        if (got) _focusCard = card;
        else if (_focusCard == card) _focusCard = null;
        card.Tag = got && KeyFocus.Shown ? "Tastatur" : null;
    }

    private void OnKeyFocusChanged()
    {
        if (_focusCard != null) _focusCard.Tag = KeyFocus.Shown ? "Tastatur" : null;
    }

    private static bool IsInContextMenu(DependencyObject? element)
    {
        while (element != null)
        {
            if (element is System.Windows.Controls.ContextMenu or System.Windows.Controls.MenuItem or System.Windows.Controls.Primitives.ButtonBase) return true;
            element = element is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
                ? System.Windows.Media.VisualTreeHelper.GetParent(element)
                : LogicalTreeHelper.GetParent(element);
        }
        return false;
    }

    private void OpenPlayer(RecordingRow row)
    {
        StopPreview();
        LeaveClip();
        _currentRow = row;
        PlayerFoot.DataContext = row;
        NowPlayingTitle.Text = row.DisplayTitle;
        NowPlayingTitle.ToolTip = row.DisplayTitle;
        PlayerEdited.DataContext = row;
        NowPlayingInfo.ToolTip = row.Name;
        NowPlayingInfo.Text = L.F("{0} um {1}", Lang.Day(row.Modified), Lang.Clock(row.Modified)) + ", " + row.SizeText;  // the resolution arrives once the video is opened
        UpdateFavoriteButton();
        UpdatePlayerTags();
        ResetEdit();
        if (PlayerView.Visibility != Visibility.Visible) EnterPlayer();
        ShowBackdrop(row);
        LayoutPlayer();
        PlayerView.Focus();  // away from the search box, otherwise Space and hotkeys land there
        LoadVideo(row.FilePath);
    }

    // Context menu of a tile (right click)
    /// <summary>Three dots of the tile: the same menu as the right click, below the button.</summary>
    private void OnCardMore(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        DependencyObject? node = button;
        while (node != null && !(node is Border { Name: "Frame" })) node = System.Windows.Media.VisualTreeHelper.GetParent(node);
        if (node is not Border { ContextMenu: { } menu } frame) return;
        StopPreview();
        menu.DataContext = frame.DataContext;
        if (RowOf(frame) is { } row) PrepareCardMenu(menu, row);
        DropDown.Attach(menu, button, "BelowRight");  // under the three dots, Tags… opens there
        // Reset after closing: the right click should open the menu at the mouse again
        void Reset(object? s, RoutedEventArgs args)
        {
            menu.Closed -= Reset;
            DropDown.Detach(menu);
            menu.ClearValue(DataContextProperty);
        }
        menu.Closed += Reset;
        menu.IsOpen = true;
        e.Handled = true;  // no click on the tile: that would open the clip
    }

    private static RecordingRow? RowOf(object sender) => (sender as FrameworkElement)?.DataContext as RecordingRow;

    private void OnCardPlay(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row) OpenPlayer(row);
    }

    private void OnCardExplorer(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row) ShowInExplorer(row.FilePath);
    }

    private void OnCardExternal(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row) OpenExternal(row.FilePath);
    }

    private void OnCardCopyPath(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is not { } row) return;
        try
        {
            Clipboard.SetText(row.FilePath);
        }
        catch (Exception ex)
        {
            Fail(L.F("Zwischenablage nicht verfügbar: {0}", ex.Message));  // e.g. locked by another program
        }
    }

    private async void OnCardRename(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row) await RenameRowAsync(row);
    }

    private async Task RenameRowAsync(RecordingRow row)
    {
        string extension = Path.GetExtension(row.FilePath);
        DebugLog.Write("ACTION", $"Rename requested: {row.FilePath}");
        string? input = PromptDialog.Show(this, L.T("Datei umbenennen"), L.T("Neuer Dateiname (ohne Endung):"), row.Title);
        if (input == null) return;

        string name = input.Trim();
        if (name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) name = name[..^extension.Length].TrimEnd();  // Do not double the extension
        if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            Fail(L.T("Der Name ist leer oder enthält ungültige Zeichen:  \\ / : * ? \" < > |"));
            return;
        }

        string target = Path.Combine(Path.GetDirectoryName(row.FilePath)!, name + extension);
        if (string.Equals(target, row.FilePath, StringComparison.Ordinal)) return;  // unchanged
        bool onlyCaseChanged = string.Equals(target, row.FilePath, StringComparison.OrdinalIgnoreCase);
        if (!onlyCaseChanged && File.Exists(target))
        {
            Fail(L.F("„{0}“ existiert bereits in diesem Ordner.", name + extension));
            return;
        }
        var held = ReleaseHolds(row.FilePath);
        StopReaders(row.FilePath);
        try
        {
            File.Move(row.FilePath, target);
            held.MovedTo(target);
            Library.Renamed(row.FilePath, target);  // Star, tags and own name stay
        }
        catch (Exception ex)
        {
            Fail(L.F("Umbenennen nicht möglich: {0}\nWird die Datei noch von WrenClip verarbeitet (AV1-Umwandlung, YouTube-Upload)?", ex.Message));
            return;
        }
        finally
        {
            held.Dispose();  // reopen our own accesses
        }
        ReportNameSaveError();
        await RefreshRecordingsAsync();
    }

    private async void OnCardDelete(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is not { } row) return;
        if (_picked.Contains(row)) await DeletePickedAsync();
        else await DeleteRowAsync(row);
    }

    /// <summary>Network and removable drives usually have no Recycle Bin: deleting is then permanent.</summary>
    private static bool HasRecycleBin(string path)
    {
        try
        {
            string? root = Path.GetPathRoot(path);
            return string.IsNullOrEmpty(root) || new DriveInfo(root).DriveType is not (DriveType.Network or DriveType.Removable);
        }
        catch
        {
            return true;  // Drive cannot be determined: proceed with the Recycle Bin as usual
        }
    }

    /// <summary>true if the clip is gone afterwards.</summary>
    private async Task<bool> DeleteRowAsync(RecordingRow row)
    {
        DebugLog.Write("ACTION", $"Delete requested: {row.FilePath} ({row.Size / 1048576.0:0.##} MB, modified {row.Modified:g})");

        bool hasRecycleBin = HasRecycleBin(row.FilePath);
        bool confirmed = hasRecycleBin
            ? AppDialog.Confirm(this, L.T("Clip löschen?"), L.F("„{0}“ wird in den Papierkorb verschoben.", row.DisplayTitle), L.T("In den Papierkorb"),
                                danger: true, detail: L.T("Du kannst den Clip dort jederzeit wiederherstellen."))
            : AppDialog.Confirm(this, L.T("Clip endgültig löschen?"), L.F("„{0}“ wird endgültig gelöscht.", row.DisplayTitle), L.T("Endgültig löschen"),
                                danger: true, detail: L.T("Auf diesem Laufwerk gibt es keinen Papierkorb. Das lässt sich nicht rückgängig machen."));
        if (!confirmed) return false;

        StopPreview();
        var held = ReleaseHolds(row.FilePath);
        StopReaders(row.FilePath);
        try
        {
            var recycled = RecycleAsync(row.FilePath);
            await TileMotion.VanishAsync(_news.Contains(row) ? NewsList : RecordingList, row);
            _allRecordings = _allRecordings.Where(r => r.FilePath != row.FilePath).ToList();
            ApplyGalleryFilter(slide: true);  // the tile goes at once, the others move up
            await recycled;
            Library.Deleted(row.FilePath, row.Size, row.Modified.ToFileTimeUtc(), recoverable: hasRecycleBin);  // back from the Recycle Bin: everything is there again
        }
        catch (Exception ex)
        {
            _ = RefreshRecordingsAsync();  // the tile comes back
            Fail(L.F("Löschen nicht möglich: {0}", ex.Message));
            return false;
        }
        finally
        {
            held.Dispose();  // only if the file is still there is it opened again
        }
        ReportNameSaveError();
        ShowDisk();
        return true;
    }

    private void OnBackToLibrary(object sender, RoutedEventArgs e)
    {
        if (LeaveEditor()) ShowLibrary();
    }

    /// <summary>Back to the tiles; ends playback and releases the file.</summary>
    private void ShowLibrary()
    {
        SetFullscreen(false);
        ReleasePlayer();
        _currentPath = null;
        _currentRow = null;
        if (_backdropRow != null) _backdropRow.PropertyChanged -= OnBackdropRowChanged;  // do not hold on to the row
        _backdropRow = null;
        ResetEdit();
        if (PlayerView == null) return;
        PlayerView.Visibility = Visibility.Collapsed;
        if (KeyboardInUse) _returnFocus?.Focus();  // has no effect if the list has been rebuilt meanwhile
        _returnFocus = null;
    }

    private void LoadVideo(string path)
    {
        _currentPath = path;
        Scrub.Close();
        HoldForPlayer(path);
        _duration = null;
        _mediaReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _videoClicks = 0;  // the click that opened the video does not count as the first of a double click
        ResetSeekPreview();
        if (!Editing)
        {
            if (HasFilmstrip(path)) LoadSeekPreview();  // right away, not only once the video is running
            else LoadFilmLater();
        }
        PlayerMessage.Visibility = Visibility.Collapsed;
        SeekBar.IsEnabled = false;
        SeekBar.Value = 0;
        Player.Source = new Uri(path);
        Player.Volume = VolumeBar.Value;
        Player.IsMuted = MuteToggle.IsChecked == true;
        Player.SpeedRatio = CurrentSpeed();
        Player.Play();
        SetPlaying(true);
        _playTimer.Start();
    }

    private void SetPlaying(bool playing)
    {
        _isPlaying = playing;
        if (playing) _playTimer.Start();  // it is stopped after the next tick in UpdatePlayback: nothing ticks while idle
        EditPlayButton.Content = PlayButton.Content = playing ? "\uE769" : "\uE768";  // Pause or play icon (IconFont)
        UpdateBigPlay();
        ShowPlayerBar();
    }

    private void OnPlayPause(object sender, RoutedEventArgs e)
    {
        if (Player.Source == null)
        {
            // After an error or the end the player is empty: reload the video
            if (_currentPath != null) LoadVideo(_currentPath);
            return;
        }
        if (Editing)
        {
            if (_isPlaying)
            {
                PausePlayback();
            }
            else
            {
                if (_edit?.Head is not { } head || !ByClock(head)) RunDeck(Front);
                StartTail();
                SetPlaying(true);
                FollowSounds();
            }
        }
        else
        {
            if (_isPlaying) Player.Pause();
            else Player.Play();
            SetPlaying(!_isPlaying);
        }
        ShowOsd(_isPlaying ? "\uE768" : "\uE769");
    }

    private void OnVideoClick(object sender, MouseButtonEventArgs e)
    {
        if (!_videoPressed) return;  // only released, pressed elsewhere (e.g. on the tile in the gallery)
        _videoPressed = false;
        if (Editing)
        {
            OnEditPlay(sender, e);
            return;
        }
        OnPlayPause(sender, e);
        if (_videoClicks == 2) SetFullscreen(!_fullscreen);  // Double click: full screen (the two clicks cancel each other out for playback)
    }

    private void OnStopPlayback(object sender, RoutedEventArgs e)
    {
        if (Player.Source == null) return;
        Player.Stop();
        SetPlaying(false);
        SeekBar.Value = 0;
        UpdateTimeText(TimeSpan.Zero);
    }

    private void OnMediaOpened(object sender, RoutedEventArgs e)
    {
        _duration = Player.NaturalDuration.HasTimeSpan ? Player.NaturalDuration.TimeSpan : null;
        SeekBar.IsEnabled = _duration.HasValue && _duration.Value.TotalSeconds > 0;
        SeekBar.Maximum = _duration?.TotalSeconds ?? 1;
        UpdateTimeText(TimeSpan.Zero);
        if (_currentRow is { } row && Player.NaturalVideoWidth > 0)
            NowPlayingInfo.Text = L.F("{0} um {1}", Lang.Day(row.Modified), Lang.Clock(row.Modified)) + ", " + row.SizeText + $", {Player.NaturalVideoWidth} × {Player.NaturalVideoHeight}";
        FitVideo();
        _mediaReady.TrySetResult();  // StartEditing is waiting for this
        if (!Editing) return;
        HidePoster();
        PausePlayback();
        EdSeekSeq(0);
    }

    private void OnMediaEnded(object sender, RoutedEventArgs e)
    {
        if (Editing) return;  // EditStep goes on to the next clip, or stops
        if (LoopToggle.IsChecked == true)  // Repeat: keep playing from the start
        {
            Player.Position = TimeSpan.Zero;
            Player.Play();
            return;
        }
        Player.Stop();
        _ended = true;
        SetPlaying(false);
        SeekBar.Value = 0;
    }

    private void OnMediaFailed(object sender, ExceptionRoutedEventArgs e)
    {
        _playTimer.Stop();
        Player.Close();
        Player.Source = null;  // Play then reloads the video instead of starting a broken player
        SetPlaying(false);
        PlayerMessage.Text = _currentRow is { } missing && !File.Exists(missing.FilePath)
            ? L.T("Dieser Clip ist nicht mehr da. Er wurde gelöscht oder verschoben, oder das Laufwerk fehlt.")
            : L.F("Dieses Video kann der eingebaute Player nicht abspielen{0}.\nHEVC und AV1 brauchen die Windows-Erweiterungen „HEVC-Videoerweiterungen“ bzw. „AV1-Videoerweiterung“.",
                                 e.ErrorException?.Message is { Length: > 0 } msg ? $" ({msg})" : "");
        PlayerMessage.Visibility = Visibility.Visible;
        UpdateBigPlay();
        _mediaReady.TrySetResult();  // the edit view works without a picture too
    }

    private void OnVolumeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (Player == null) return;
        Player.Volume = VolumeBar.Value;
        if (Editing) ApplyPreview(Timeline.Position);
    }

    /// <summary>Dragging works anywhere on the bar, not only on the thumb. Without capture the release beside the bar would be missed.</summary>
    private void OnSeekDown(object sender, MouseButtonEventArgs e)
    {
        _dragging = SeekBar.CaptureMouse();
        e.Handled = true;
        if (!_dragging) return;
        OpenScrub();
        if (_isPlaying) Player.Pause();  // the picture now follows the mouse; after release it keeps playing
        ShowSeekPreview(e.GetPosition(SeekBar).X);
    }

    private void OnSeekUp(object sender, MouseButtonEventArgs e)
    {
        EndSeekDrag();
        SeekBar.ReleaseMouseCapture();
    }

    private void EndSeekDrag()
    {
        if (!_dragging) return;
        _dragging = false;
        if (Player.Source == null || !SeekBar.IsEnabled) return;
        double target = SeekBar.Value;
        Player.Position = TimeSpan.FromSeconds(target);
        if (_isPlaying) Player.Play();
        ReleaseScrub(target);
    }

    /// <summary>Starts the frame reader for scrubbing. Already when approaching the bar, so it is ready while dragging.</summary>
    private void OpenScrub()
    {
        if (Editing && _edit?.Head is { Deleted: false } head && _edit.SourceAt(head.Start) is { } other) Scrub.Open(other.Path, other.Width, other.Height, 960);
        else if (_currentPath != null && Player.Source != null) Scrub.Open(_currentPath, Player.NaturalVideoWidth, Player.NaturalVideoHeight, 960);
    }

    /// <summary>The scrub frame disappears once the video has arrived at the position: while playing it visibly runs, when paused the jump takes a moment.</summary>
    private void ReleaseScrub(double target)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        if (Editing)
        {
            Scrub.Release(() => Front.Opened && (_isPlaying ? FrontTime > target + 0.06 || FrontTime < target - 1 : watch.ElapsedMilliseconds > 600));
            return;
        }
        Scrub.Release(() => _isPlaying ? Player.Position.TotalSeconds > target + 0.06 || Player.Position.TotalSeconds < target - 1 : watch.ElapsedMilliseconds > 600);
    }

    private void OnSeekChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_dragging) UpdateTimeText(TimeSpan.FromSeconds(SeekBar.Value));
    }

    private void UpdatePlayback()
    {
        if (Player.Source == null) return;
        var position = Player.Position;
        if (position > TimeSpan.Zero) HidePoster();
        if (!_dragging && !SeekBar.IsMouseCaptureWithin && SeekBar.IsEnabled) SeekBar.Value = Math.Min(position.TotalSeconds, SeekBar.Maximum);
        if (!_dragging) UpdateTimeText(position);  // while dragging, the position under the mouse counts
        if (Editing) EditTick(FrontTime);
        if (!_isPlaying && !_dragging) _playTimer.Stop();  // Pause or end: jumps update the display themselves
    }

    private static string FormatTime(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";

    private void UpdateTimeText(TimeSpan position) =>
        (TimeText.Text, DurationText.Text) = (FormatTime(position), _duration is { } d ? " / " + FormatTime(d) : "");

    /// <summary>Ends playback and releases the file.</summary>
    private void ReleasePlayer()
    {
        _playTimer.Stop();
        if (Player == null) return;
        LeaveClip();
        Scrub.Close();
        Player.Close();
        Player.Source = null;
        HoldForPlayer(null);
        _duration = null;
        SetPlaying(false);
        SeekBar.IsEnabled = false;
        SeekBar.Value = 0;
        TimeText.Text = "0:00";
        DurationText.Text = "";
        ResetSeekPreview();
        PlayerMessage.Text = "";
        PlayerMessage.Visibility = Visibility.Collapsed;
    }

    private void OnOpenExternal(object sender, RoutedEventArgs e)
    {
        if (_currentPath != null) OpenExternal(_currentPath);
    }

    private void OnShowInExplorer(object sender, RoutedEventArgs e)
    {
        if (_currentPath != null) ShowInExplorer(_currentPath);
    }

    private void OpenExternal(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Fail(L.F("Datei kann nicht geöffnet werden: {0}", ex.Message));
        }
    }

    private void ShowInExplorer(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Fail(L.F("Explorer kann nicht geöffnet werden: {0}", ex.Message));
        }
    }

    private void OnOpenFolder(object sender, RoutedEventArgs e)
    {
        try
        {
            string folder = EffectiveOutputFolder();
            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Fail(L.F("Ordner kann nicht geöffnet werden: {0}", ex.Message));
        }
    }

    // ------------------------------------------------------------------ helpers

    private static void SelectTag(ComboBox box, string tag)
    {
        foreach (var item in box.Items.OfType<ComboBoxItem>())
            if (string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                box.SelectedItem = item;
                return;
            }
        if (box.SelectedIndex < 0 && box.Items.Count > 0) box.SelectedIndex = 0;
    }

    private static string TagOf(ComboBox box, string fallback) =>
        (box.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? fallback;

    private bool Fail(string message)
    {
        AppDialog.Notify(this, L.T("Hinweis"), message);
        return false;
    }
}
