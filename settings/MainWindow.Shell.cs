// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace WrenClip.Settings;

// Window frame: title bar, search, live status of the core, gallery header area, uploads, overlay preview.
public partial class MainWindow
{
    private readonly DispatcherTimer _statusTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _folderTimer = new() { Interval = TimeSpan.FromSeconds(1.5) };  // combines file events
    private FileSystemWatcher? _folderWatcher;
    private CoreStatus _status;
    private bool _statusBusy;
    private int _hungPolls;
    private string? _heroKey;  // File whose large thumbnail is loaded

    private void StartShell()
    {
        _statusTimer.Tick += (_, _) => _ = PollStatusAsync();
        _statusTimer.Start();
        _folderTimer.Tick += (_, _) =>
        {
            if (PlayerView.Visibility == Visibility.Visible) return;  // reload only after the player is closed
            _folderTimer.Stop();
            if (GalleryRoot.Visibility == Visibility.Visible) _ = RefreshRecordingsAsync();
        };
        Tabs.SelectedIndex = Math.Max(0, Tabs.SelectedIndex);
        Activated += (_, _) => UpdatePulse();
        LibraryView.IsVisibleChanged += (_, _) => UpdateStatusPill();
        SizeChanged += (_, _) => UpdateStatusPill();
        Deactivated += (_, _) => UpdatePulse();
        ShowStatus(default);
        _ = PollStatusAsync();
    }

    // ------------------------------------------------------------------ title bar

    private void OnMinimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximize(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseWindow(object sender, RoutedEventArgs e) => Close();

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        bool maximized = WindowState == WindowState.Maximized;
        MaximizeButton.Content = maximized ? "\uE923" : "\uE922";
        MaximizeButton.ToolTip = maximized ? L.T("Verkleinern") : L.T("Maximieren");
        // A maximized window with its own title bar sticks out beyond the screen by the frame width
        RootGrid.Margin = new Thickness(maximized && !_fullscreen ? 8 : 0);
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (DialogHost == null) return;
        bool galleryOpen = GalleryRoot.Visibility == Visibility.Visible && PlayerView.Visibility != Visibility.Visible;
        if (SearchBox.Text.Length > 0 && !galleryOpen) Leave(() => ShowView(false), SearchBox.Clear);  // Searching leads from any view into the gallery
        else ApplyGalleryFilter();
    }

    // ------------------------------------------------------------------ live status of the core

    private async Task PollStatusAsync()
    {
        if (_statusBusy || WindowState == WindowState.Minimized) return;
        _statusBusy = true;
        try
        {
            CoreStatus status = await Task.Run(CoreWindow.Query);  // not on the UI thread: the core can be busy briefly
            _hungPolls = status.Hung ? _hungPolls + 1 : 0;
            if (_hungPolls is 1 or 2) return;  // briefly busy, e.g. while switching the recording source: keep the last display
            bool finished = (_status.Recording && !status.Recording) || (_status.Saving && !status.Saving);
            bool saves = !_status.Saving && status.Saving;
            _status = status;
            ShowStatus(status);
            if (saves) Celebrate();
            if (finished) QueueFolderRefresh();
        }
        finally
        {
            _statusBusy = false;
        }
    }

    private void ShowStatus(CoreStatus s)
    {
        string buffered = Clock(s.Buffered), total = Clock(s.Total);
        bool live = s.Running && (s.Recording || s.Replay);
        string state = s.Hung ? L.T("WrenClip antwortet nicht") : !s.Running ? L.T("WrenClip läuft nicht")
            : s.Recording ? L.F("Aufnahme läuft, {0}", Clock(s.RecordingSeconds))
            : s.Replay ? L.T("Replay läuft") : s.Waiting ? L.T("Warte auf Spiel") : L.T("Replay ist aus");
        StatusPillText.Text = s.Running && s.Recording ? L.F("Aufnahme {0}", Clock(s.RecordingSeconds)) : state;
        StatusPill.Tag = live ? "live" : null;

        // Red bar in the Replay panel: must show at a glance that something is running
        LiveText.Text = state;
        LiveText.Foreground = (Brush)FindResource(live ? "TextBrush" : "MutedBrush");
        LiveBar.Background = (Brush)FindResource(live ? "LiveBrush" : "SurfaceRaisedBrush");
        LiveDot.Fill = live ? Brushes.White : Brushes.Transparent;
        LiveDot.Stroke = live ? null : (Brush)FindResource("MutedBrush");
        LiveFrame.Visibility = s.Recording ? Visibility.Visible : Visibility.Collapsed;
        _shownReplay = s.Replay || s.Waiting;
        ReplaySwitch.IsChecked = _shownReplay;
        ReplaySwitch.IsEnabled = s.Running;
        _live = live;
        UpdatePulse();
        UpdateStatusPill();  // also when starting directly in the settings (--tab)

        UpdatePauseHint();
        ShowGameStage();
        EncoderText.Text = string.IsNullOrEmpty(s.Encoder) ? "" : L.F("Nimmt mit {0} auf", s.Encoder);
        RingValue.Text = s.Replay ? buffered : "0:00";
        RingValue.Foreground = (Brush)FindResource(s.Replay ? "TextBrush" : "MutedBrush");
        RingTotal.Text = s.Hung ? L.T("einen Moment warten") : !s.Running ? L.T("WrenClip zuerst starten") : s.Waiting && !s.Recording ? L.T("startet mit dem Spiel") : !s.Replay ? s.Recording ? L.T("Replay ist aus") : L.T("nichts wird gesichert")
            : s.Buffered >= s.Total ? L.T("bereit zum Speichern") : L.F("von {0}", total);
        RulerStart.Text = s.Total > 0 ? L.F("vor {0}", Words(s.Total)) : "";
        Ruler.Show(s.Replay && s.Total > 0 ? Math.Clamp((double)s.Buffered / s.Total, 0, 1) : 0, s.Replay, IsLoaded);

        SaveClipText.Text = s.Saving ? L.T("Wird gespeichert …") : !s.Running ? L.T("WrenClip starten") : s.Replay || s.Waiting ? L.T("Clip speichern") : L.T("Replay einschalten");
        SaveClipKey.Text = !s.Running || s.Waiting ? "" : HotkeyBox.Display(s.Replay ? HkSave.Value : HkReplay.Value);
        SaveClipChip.Visibility = SaveClipKey.Text.Length > 0 && !s.Saving ? Visibility.Visible : Visibility.Collapsed;
        SaveClipButton.IsEnabled = !s.Saving && !s.Hung && !s.Waiting && !_startingCore;
        RecordText.Text = s.Recording ? L.F("Aufnahme stoppen, {0}", Clock(s.RecordingSeconds)) : L.T("Aufnahme starten");
        RecordButton.Style = (Style)FindResource(s.Recording ? "BtnDanger" : "Btn");
        RecordSign.CornerRadius = new CornerRadius(s.Recording ? 2 : 5);
        RecordSign.Background = s.Recording ? Brushes.White : (Brush)FindResource("RecBrush");
        RecordButton.IsEnabled = s.Running;
        CoreState.Text = s.Recording
            ? L.T("WrenClip nimmt gerade auf. Änderungen an Aufnahme, Audio und Replay gelten danach.")
            : s.Running
            ? L.T("WrenClip läuft – Änderungen werden sofort übernommen.")
            : L.T("WrenClip läuft gerade nicht. Änderungen gelten beim nächsten Start.");
    }

    // ------------------------------------------------------------------ running indicator

    private bool _live, _pulsing, _shownReplay;

    /// <summary>
    /// The dot pulses while something is running and this window is in front. In the background (game in front) it stands still:
    /// a constant animation should cost no performance there. The indicator stays red in any case.
    /// </summary>
    private void UpdatePulse()
    {
        bool on = _live && IsActive && Motion.Enabled;
        if (on == _pulsing) return;
        _pulsing = on;
        (UIElement Ring, ScaleTransform Scale)[] rings = [(LiveRing, LiveRingScale), (StatusRing, StatusRingScale)];
        if (!on)
        {
            foreach (var (ring, scale) in rings)
            {
                ring.BeginAnimation(OpacityProperty, null);
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            }
            return;
        }
        // The tray menu draws the same pulse (TrayMenuPainter.DrawDot)
        DoubleAnimation Loop(double from, double to)
        {
            var a = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(1700)) { RepeatBehavior = RepeatBehavior.Forever, EasingFunction = Motion.Out };
            System.Windows.Media.Animation.Timeline.SetDesiredFrameRate(a, 30);
            return a;
        }
        foreach (var (ring, scale) in rings)
        {
            ring.BeginAnimation(OpacityProperty, Loop(0.7, 0));
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, Loop(1, 2.4));
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, Loop(1, 2.4));
        }
    }

    private void OnReplaySwitch(object sender, RoutedEventArgs e)
    {
        if (ReplaySwitch.IsChecked == _shownReplay) return;  // set by the status, not by the user
        ReplaySwitch.IsChecked = _shownReplay;  // always shows the real state; the core reports the new one shortly
        SendAction(CoreAction.ToggleReplay);
    }

    /// <summary>In a narrow window there is no room for the hotkey next to the search text, in a very narrow one only the magnifier remains.</summary>
    private void OnSearchBoxSize(object sender, SizeChangedEventArgs e)
    {
        SearchKey.Visibility = e.NewSize.Width >= 200 ? Visibility.Visible : Visibility.Collapsed;
        SearchPlaceholder.Visibility = e.NewSize.Width >= 160 ? Visibility.Visible : Visibility.Hidden;
    }

    private void OnStatusPill(object sender, RoutedEventArgs e)
    {
        Leave(() =>
        {
            SearchBox.Text = "";  // with search results the Replay panel is hidden
            ShowView(false);
            LibraryScroll.ScrollToTop();
        });
    }

    /// <summary>The running indicator at the top is only absent while the large red bar of the Replay panel is visible itself.</summary>
    private void UpdateStatusPill()
    {
        bool panel = LibraryView.IsVisible && HeroRow.Visibility == Visibility.Visible && (SplitShown || LibraryScroll.VerticalOffset < 30);
        StatusReveal.IsOpen = !panel;
        // In a narrow window the search needs the room of the name; the "LC" mark stays
        WordmarkReveal.IsOpen = panel && !UpdateReveal.IsOpen || ActualWidth >= 1140 || _setupOpen;
    }

    private void OnLibraryScrolled(object sender, ScrollChangedEventArgs e)
    {
        UpdateStatusPill();
        UpdateListHead();
        ScrollFestive();
    }

    internal static string Clock(int seconds) => FormatTime(TimeSpan.FromSeconds(seconds));

    private static string Words(int seconds) =>
        seconds <= 60 || (seconds < 120 && seconds % 60 != 0) ? L.F("{0} Sekunden", seconds) : L.F("{0} Minuten", seconds % 60 == 0 ? seconds / 60 : Clock(seconds));

    internal void ReportError(Exception ex) => Fail(L.F("Das hat nicht geklappt: {0}", ex.Message));

    private bool _startingCore;

    /// <summary>
    /// Via Explorer, so that WrenClip does not run as a child process of this window (otherwise it would be listed under it in Task Manager).
    /// </summary>
    private async Task StartWrenClipAsync()
    {
        if (_startingCore) return;
        _startingCore = true;
        SaveClipButton.IsEnabled = false;
        try
        {
            if (!File.Exists(Core.MainExe)) throw new FileNotFoundException(L.T("wrenclip.exe nicht gefunden"));
            DebugLog.Write("ACTION", "Starting WrenClip");
            using (Process.Start(new ProcessStartInfo("explorer.exe", $"\"{Core.MainExe}\"") { UseShellExecute = false })) { }
            for (int i = 0; i < 40 && !CoreWindow.IsRunning; i++) await Task.Delay(250);
        }
        catch (Exception ex)
        {
            Fail(L.F("WrenClip kann nicht gestartet werden: {0}", ex.Message));
        }
        finally
        {
            _startingCore = false;
            await PollStatusAsync();
        }
    }

    private void OnSaveClip(object sender, RoutedEventArgs e)
    {
        if (!_status.Running) _ = StartWrenClipAsync();
        else SaveClipOrStartReplay();
    }

    private void SaveClipOrStartReplay() => SendAction(_status.Replay ? CoreAction.SaveReplay : CoreAction.ToggleReplay);

    private void OnToggleRecording(object sender, RoutedEventArgs e) => SendAction(CoreAction.ToggleRecording);

    private async void SendAction(CoreAction action)
    {
        DebugLog.Write("ACTION", $"To the core: {action}");
        CoreWindow.Send(action);
        if (action == CoreAction.SaveReplay) Celebrate();
        await Task.Delay(250);
        await PollStatusAsync();
    }

    // ------------------------------------------------------------------ new files in the output folder

    private void WatchFolder(string folder)
    {
        if (string.Equals(_folderWatcher?.Path, folder, StringComparison.OrdinalIgnoreCase)) return;
        _folderWatcher?.Dispose();
        _folderWatcher = null;
        try
        {
            if (!Directory.Exists(folder)) return;
            var watcher = new FileSystemWatcher(folder) { NotifyFilter = NotifyFilters.FileName };
            void Changed(object _, FileSystemEventArgs e)
            {
                string ext = Path.GetExtension(e.FullPath).ToLowerInvariant();
                if (ext is ".mp4" or ".mkv") Dispatcher.BeginInvoke(QueueFolderRefresh);
            }
            watcher.Created += Changed;
            watcher.Deleted += Changed;
            watcher.Renamed += (s, e) => Changed(s, e);
            watcher.EnableRaisingEvents = true;
            _folderWatcher = watcher;
        }
        catch (Exception ex)
        {
            DebugLog.Write("FILE", "Folder cannot be watched: " + DebugLog.Msg(ex));  // The gallery can still be refreshed by hand
        }
    }

    private void QueueFolderRefresh()
    {
        if (_asleep) return;  // everything is read again when the window comes back
        _folderTimer.Stop();
        _folderTimer.Start();
    }

    // ------------------------------------------------------------------ header area: newest clip

    private RecordingRow? NewestRow()
    {
        // A recording still in progress is not "last saved"; its file changes constantly
        DateTime recordingSince = _status.Recording ? DateTime.Now.AddSeconds(-_status.RecordingSeconds - 2) : DateTime.MaxValue;
        return _allRecordings.Where(r => r.Kind != "AUFNAHME" || r.Modified < recordingSince).MaxBy(r => r.Modified);
    }

    private async void UpdateHero()
    {
        RecordingRow? newest = NewestRow();
        HeroCard.DataContext = newest;
        HeroContent.Visibility = newest != null ? Visibility.Visible : Visibility.Collapsed;
        HeroEmpty.Visibility = newest == null ? Visibility.Visible : Visibility.Collapsed;
        HeroCard.Cursor = newest != null ? Cursors.Hand : Cursors.Arrow;
        string? key = newest == null ? null : $"{newest.FilePath}|{newest.Modified.Ticks}|{newest.Size}";
        if (key == _heroKey) return;
        _heroKey = key;
        // The small image of the tile is usually there already: that way the header never stays empty until the large one is loaded
        HeroImage.BeginAnimation(Brush.OpacityProperty, null);
        HeroImage.ImageSource = newest?.Thumbnail;
        if (newest == null) return;
        string path = newest.FilePath;
        BitmapSource? image = await Task.Run(() => ShellThumbnail.TryGet(path, 1920, 1080));
        if (_heroKey != key) return;  // there is a newer clip by now
        bool empty = HeroImage.ImageSource == null;
        if (image != null) HeroImage.ImageSource = image;
        if (image != null && empty && Motion.Enabled)  // new header image cross-fades
            HeroImage.BeginAnimation(Brush.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(320)) { EasingFunction = Motion.OutStrong });
        if (image == null) _heroKey = null;  // try again on the next load (the file may still have been in the middle of being written)
    }

    // ------------------------------------------------------------------ YouTube

    private void OnCardUpload(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is not { } row) return;
        if (!Credentials.Exists(Credentials.RefreshToken))
        {
            if (AppDialog.Confirm(this, L.T("YouTube ist nicht verbunden"), L.T("Zum Hochladen muss WrenClip zuerst mit deinem YouTube-Konto verbunden werden."),
                                  L.T("Einstellungen öffnen")))
                OpenYouTubeSettings();
            return;
        }
        // The core uploads with the saved settings, not with what is currently unsaved in the box
        string saved = _cfg.Section("youtube").Get("privacy", "private");
        string privacy = PrivacyName(saved);
        if (!AppDialog.Confirm(this, L.T("Auf YouTube hochladen?"), L.F("„{0}“ wird hochgeladen. Sichtbarkeit: {1}.", row.DisplayTitle, privacy), L.T("Hochladen"),
                               detail: L.T("Titel, Beschreibung und Sichtbarkeit stammen aus den YouTube-Einstellungen. Die lokale Datei bleibt erhalten.")))
            return;
        if (!CoreWindow.Upload(row.FilePath))
        {
            Fail(L.T("Der Upload konnte nicht gestartet werden. Läuft WrenClip, und ist die Datei schon fertig gespeichert?"));
            return;
        }
        ShowView(false, NavUploads);
    }

    private void OnOpenYouTubeSettings(object sender, RoutedEventArgs e) => OpenYouTubeSettings();

    private void OpenYouTubeSettings()
    {
        Tabs.SelectedItem = YouTubeTab;
        ShowView(true);
    }

    private void OnOpenUpload(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is UploadRow { Link: var link }) ShotFlow.OpenLink(link);  // only http and https
    }

    // ------------------------------------------------------------------ settings

    private void OnSettingsPageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DialogHost == null || !ReferenceEquals(e.OriginalSource, Tabs)) return;  // Combo boxes on the pages report here too
        (Tabs.Template.FindName("PageScroll", Tabs) as ScrollViewer)?.ScrollToTop();
        MarkFeet();
        AnimateSettingsPage(e);
        UpdateResetButton();
        if (SettingsRoot.Visibility == Visibility.Visible && !_switchingView) MarkTab(NavSettings);
        UpdateOverlayPreview();
    }

    private void MarkTab(RadioButton tab)
    {
        bool before = _switchingView;
        _switchingView = true;  // only mark, do not switch views
        tab.IsChecked = true;
        _switchingView = before;
        GlideNavTab(tab);
    }

    private string OverlayStyle => OvStyleBar.IsChecked == true ? "bar" : OvStyleText.IsChecked == true ? "text" : "card";

    private void OnOverlayPreviewChanged(object sender, RoutedEventArgs e) => UpdateOverlayPreview();

    private void UpdateOverlayPreview()
    {
        if (DialogHost == null) return;
        OvPreview.Show(new OverlayView(OverlayStyle, OvCpu.IsChecked == true, OvCpuTemp.IsChecked == true, OvGpu.IsChecked == true, OvGpuTemp.IsChecked == true,
            OvDriveTemp.IsChecked == true, OvRam.IsChecked == true, OvStatus.IsChecked == true,
            OvHotkey.IsChecked == true && HkSave.Value.Length > 0 ? HotkeyBox.Display(HkSave.Value) : "",
            !TagOf(OvPosition, "top-right").EndsWith("left")));
        HotkeyBox.ShowCaps(OvHotkeyCaps, HkOverlay.Value, L.T("nicht belegt"));
        OvOffText.Visibility = OvEnabled.IsChecked == true ? Visibility.Collapsed : Visibility.Visible;
        OvCpuTempRow.IsOff = OvCpu.IsChecked != true;
        OvGpuRow.IsOff = OvGpu.IsChecked != true;

        OvPreview.Opacity = OvOpacity.Value / 100;
        OvScene.Show(TagOf(OvPosition, "top-right"), OvScale.Value / 100, OvEnabled.IsChecked == true);
    }
}
