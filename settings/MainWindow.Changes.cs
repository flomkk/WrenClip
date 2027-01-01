// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace WrenClip.Settings;

// Settings: floating save bar with the changed items, the notification at the bottom center and the
// "Reset to defaults" button together with the comparison against the defaults
public partial class MainWindow
{
    private const double PageBottom = 24, PageBottomWithBar = 96;
    private readonly DispatcherTimer _noticeTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private JsonObject? _defaults;
    private bool _defaultsAsked;
    private string _changedShown = "";
    private bool _saveBarShown;  // while sliding out it is still visible, but already counts as gone

    /// <summary>Once, in the constructor.</summary>
    private void WireChanges()
    {
        _noticeTimer.Tick += (_, _) => HideNotice();
        NoticeHost.MouseEnter += (_, _) => _noticeTimer.Stop();  // whoever is still reading does not have it run away
        NoticeHost.MouseLeave += (_, _) => { if (!_noticeStays) _noticeTimer.Start(); };
        SettingsRoot.IsVisibleChanged += async (_, _) =>
        {
            if (!SettingsRoot.IsVisible || _defaultsAsked) return;
            _defaultsAsked = true;
            try
            {
                _defaults = await SettingsTransfer.DefaultsAsync();
            }
            catch (Exception ex)
            {
                _defaultsAsked = false;  // once more on the next opening; until then the button simply stays usable
                DebugLog.Write("WARN", "Default settings not available: " + DebugLog.Msg(ex));
            }
            UpdateResetButton();
        };
    }

    // ------------------------------------------------------------------ save bar

    private void UpdateSaveBar()
    {
        if (_loading) return;
        UpdateResetButton();
        bool changed = IsDirty;
        if (changed) ShowChangedNames();
        if (changed == _saveBarShown) return;
        _saveBarShown = changed;
        SaveBar.IsHitTestVisible = changed;
        if (changed) Motion.RiseIn(SaveBar, 80);
        else Motion.SinkOut(SaveBar, 80);
        MakeRoomForSaveBar(changed);
        if (changed && !_noticeStays) HideNotice();
        NoticeHost.Margin = new Thickness(0, 0, 0, NoticeBottom);
    }

    /// <summary>Room at the end of the page so the bar never covers the last row.</summary>
    private void MakeRoomForSaveBar(bool shown)
    {
        if (Tabs.Template?.FindName("PageBody", Tabs) is not FrameworkElement body || Tabs.Template.FindName("PageScroll", Tabs) is not ScrollViewer scroll) return;
        body.Margin = new Thickness(body.Margin.Left, body.Margin.Top, body.Margin.Right, shown ? PageBottomWithBar : PageBottom);
        if (Tabs.Template.FindName("PageFade", Tabs) is EdgeFade fade) fade.IsTall = shown;
        if (shown) Dispatcher.BeginInvoke(() => UncoverFocused(scroll), DispatcherPriority.Background);
    }

    /// <summary>
    /// The page stays where it is. Only if the bar covers exactly what was just changed does the page move up by the
    /// missing amount.
    /// </summary>
    private void UncoverFocused(ScrollViewer scroll)
    {
        if (!_saveBarShown || Keyboard.FocusedElement is not FrameworkElement { IsVisible: true } changed || !changed.IsDescendantOf(scroll)) return;
        double top = changed.TranslatePoint(new Point(0, 0), scroll).Y, bottom = top + changed.ActualHeight;
        double covered = bottom - (scroll.ViewportHeight - PageBottomWithBar + 8);
        if (covered <= 0 || top < 0 || top >= scroll.ViewportHeight || changed.ActualHeight > 120) return;
        scroll.ScrollToVerticalOffset(scroll.VerticalOffset + covered);
    }

    private void ShowChangedNames()
    {
        var names = ChangedNames();
        string text = names.Count > 4 ? L.F("{0} und {1} weitere", string.Join(", ", names.Take(3)), names.Count - 3) : string.Join(", ", names);
        if (text == _changedShown) return;
        _changedShown = text;
        ChangedText.Inlines.Clear();
        ChangedText.Inlines.Add(new Run(L.T("Geändert:") + " "));
        ChangedText.Inlines.Add(new Run(text) { FontWeight = FontWeights.SemiBold, Foreground = (Brush)FindResource("TextBrush") });
        ChangedText.ToolTip = names.Count > 4 ? string.Join(", ", names) : null;
    }

    private List<string> ChangedNames()
    {
        var names = new List<string>();
        void Add(string section, string key)
        {
            string name = SettingName(section, key);
            if (!names.Contains(name)) names.Add(name);
        }
        JsonObject ui = CollectFromUi();
        foreach (var (section, node) in ui)
            foreach (var (key, value) in (JsonObject)node!)
                if (!JsonNode.DeepEquals(value, _uiState.Section(section)[key])) Add(section, key);
        foreach (var (section, node) in _pending)
            foreach (var (key, _) in (JsonObject)node!) Add(section, key);
        if (ClientSecret.Password.Length > 0) names.Add(L.T("Client-Secret"));
        return names;
    }

    /// <summary>What the value is called on its page.</summary>
    private static string SettingName(string section, string key) => (section, key) switch
    {
        ("general", "language") => L.T("Sprache"),
        ("general", "accentColor") => L.T("Akzentfarbe"),
        ("general", "startReplayOnLaunch") => L.T("Automatisch starten"),
        ("general", "autostart") => L.T("Mit Windows starten"),
        ("general", "startMinimized") => L.T("Minimiert starten"),
        ("general", "festive") => L.T("Festliche Deko"),
        ("general", "festiveMotion") => L.T("Schnee und Feuerwerk bewegen"),
        ("general", "discordPresence") => L.T("Im Profil zeigen, was du clippst"),
        ("general", "logLevel") => L.T("Protokoll"),
        ("capture", "captureCursor") => L.T("Mauszeiger aufnehmen"),
        ("capture", _) => L.T("Quelle"),
        ("video", "codec") => L.T("Videoformat"),
        ("video", "encoder") => "Encoder",
        ("video", "fps") => L.T("Bildrate"),
        ("video", "width" or "height") => L.T("Auflösung"),
        ("video", "rateControl") => L.T("Steuerung"),
        ("video", "bitrateKbps" or "quality") => L.T("Qualität"),
        ("video", "av1TranscodeOnlyWhenIdle") => L.T("AV1-Umwandlung nur ohne Spiel"),
        ("audio", "bitrateKbps") => L.T("Tonqualität"),
        ("audio", _) => L.T("Tonspuren"),
        ("replay", "seconds") => L.T("Länge"),
        ("replay", "bufferDir") => L.T("Ordner"),
        ("output", "mode") => L.T("Aufnahmen und Clips"),
        ("output", "folder") => L.T("Zielordner"),
        ("output", "container") => L.T("Dateiformat"),
        ("output", "fileNamePattern") => L.T("Dateiname"),
        ("output", "deleteAfterUpload") => L.T("Nach dem Hochladen löschen"),
        ("output", "minFreeSpaceMB") => L.T("Mindestens frei lassen"),
        ("output", _) => L.T("Speicherplatz begrenzen"),
        ("youtube", "clientId") => L.T("Client-ID"),
        ("youtube", "titleTemplate") => L.T("Titel"),
        ("youtube", "description") => L.T("Beschreibung"),
        ("youtube", "tags") => "Tags",
        ("youtube", "privacy") => L.T("Sichtbarkeit"),
        ("youtube", "categoryId") => L.T("Kategorie"),
        ("youtube", "maxUploadKbps") => L.T("Upload begrenzen"),
        ("screenshots", "edit") => L.T("Bildeditor öffnen"),
        ("screenshots", "save") => L.T("Speichern"),
        ("screenshots", "copyImage") => L.T("Bild kopieren"),
        ("screenshots", "upload") => L.T("Automatisch hochladen"),
        ("screenshots", "copyLink") => L.T("Link kopieren"),
        ("screenshots", "openLink") => L.T("Link öffnen"),
        ("screenshots", "showCursor") => L.T("Mauszeiger mit aufnehmen"),
        ("screenshots", _) => "Uploader",
        ("notifications", "enabled") => L.T("Im Spiel einblenden"),
        ("notifications", _) => L.T("Ton dazu abspielen"),
        ("updates", "check") => L.T("Automatisch suchen"),
        ("updates", "notify") => L.T("Benachrichtigen"),
        ("updates", "paused") => L.T("Updates pausieren"),
        ("updates", "beta") => L.T("Beta-Updates erhalten"),
        ("updates", "security") => L.T("Vor Sicherheitslücken warnen"),
        ("updates", _) => L.T("Bei Sicherheitslücke pausieren"),
        ("hotkeys", _) => "Hotkeys",
        ("overlay", _) => "Overlay",
        ("debug", _) => "Debug",
        _ => key,
    };

    // ------------------------------------------------------------------ notification at the bottom center

    private bool _noticeStays;
    private const double NoticeTravel = 76;  // Height and distance to the edge: comes in from all the way below

    /// <summary>Green with a check mark: it worked. Goes away by itself after three seconds.</summary>
    private void Okay(string text) => ShowNotice(text, failed: false);

    /// <summary>Red with the reason, stays until closed. Always returns false.</summary>
    private bool NotSaved(string text)
    {
        ShowNotice(text, failed: true);
        return false;
    }

    /// <summary>Neutral hint, goes away by itself like the green one.</summary>
    private void ShowHint(string text) => ShowNotice(text, failed: false, hint: true);

    private void ShowNotice(string text, bool failed, bool hint = false)
    {
        bool there = hint && NoticeHost.Visibility == Visibility.Visible && NoticeGlyph.Text == "\uE946";
        _noticeTimer.Stop();
        _noticeStays = failed;
        NoticeText.Text = text;
        NoticeGlyph.Text = failed ? "\uE7BA" : hint ? "\uE946" : "\uE73E";
        NoticeBack.Background = (Brush)FindResource(failed ? "DangerBrush" : hint ? "ControlBrush" : "LevelGoodBrush");
        NoticeText.Foreground = NoticeGlyph.Foreground = failed ? Brushes.White : hint ? (Brush)FindResource("TextBrush") : new SolidColorBrush(Color.FromRgb(0x0C, 0x21, 0x15));
        if (hint) NoticeGlyph.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
        NoticeClose.Visibility = failed ? Visibility.Visible : Visibility.Collapsed;
        NoticeHost.Margin = new Thickness(0, 0, 0, NoticeBottom);
        if (!there) Motion.RiseIn(NoticeHost, NoticeTravel);  // repeated clicks: the hint simply stays
        if (!failed) _noticeTimer.Start();
    }

    private void HideNotice()
    {
        _noticeTimer.Stop();
        _noticeStays = false;
        if (NoticeHost.Visibility == Visibility.Visible) Motion.SinkOut(NoticeHost, NoticeTravel);
    }

    private void OnCloseNotice(object sender, RoutedEventArgs e) => HideNotice();

    // ------------------------------------------------------------------ comparison with the defaults

    /// <summary>Sections and keys of a page that "Reset to defaults" affects; Keys null = the whole section.</summary>
    private (string Section, string[]? Keys)[] ResetParts(TabItem? page) =>
        page == RecordingTab ? [("capture", null), ("video", null)]
        : page == AudioTab ? [("audio", null)]
        : page == ReplayTab ? [("replay", null), ("general", ["startReplayOnLaunch"])]
        : page == StorageTab ? [("output", ["mode", "container", "fileNamePattern", "deleteAfterUpload", "minFreeSpaceMB", "limitStorage", "maxStorageGB"])]
        : page == OverlayTab ? [("overlay", null)]
        : page == ScreenshotsTab ? [("screenshots", ["edit", "save", "copyImage", "upload", "copyLink", "openLink", "showCursor"])]
        : page == HotkeysTab ? [("hotkeys", null)]
        : page == LookTab ? [("general", ["language", "accentColor", "festive", "festiveMotion"])]
        : page == AppTab ? [("general", ["autostart", "startMinimized", "discordPresence"]), ("notifications", null)]
        : page == HelpTab ? [("general", ["logLevel"])]
        : page == UpdatesTab ? [("updates", null)]
        : page == DebugTab ? [("debug", null)]
        : [];

    private void UpdateResetButton()
    {
        var parts = ResetParts(Tabs.SelectedItem as TabItem);
        bool searching = SettingsSearch.Text.Trim().Length > 0;
        ResetPageButton.Visibility = parts.Length > 0 && !searching ? Visibility.Visible : Visibility.Collapsed;
        if (parts.Length == 0 || searching) return;
        bool standard = IsStandard(parts);
        ResetPageButton.IsEnabled = !standard;
        ResetPageButton.ToolTip = standard ? L.T("Auf dieser Seite steht alles auf Standard") : L.T("Nur die Einstellungen auf dieser Seite");
    }

    private bool IsStandard((string Section, string[]? Keys)[] parts)
    {
        if (_defaults == null) return false;
        JsonObject ui = CollectFromUi();
        foreach (var (section, keys) in parts)
            foreach (var (key, value) in ui.Section(section))
            {
                if (keys != null && !keys.Contains(key)) continue;
                // The main monitor is the default; its ID is only filled in by the device list
                if (section == "capture" && key == "monitorId" && ui.Section(section).Get("monitorIndex", 0) == 0) continue;
                if (!SameAsDefault(value, _defaults.Section(section)[key])) return false;
            }
        return _pending.Count == 0 || parts.All(p => !_pending.ContainsKey(p.Section));
    }

    /// <summary>What the UI does not know does not count.</summary>
    private static bool SameAsDefault(JsonNode? ui, JsonNode? standard) => (ui, standard) switch
    {
        (JsonObject a, JsonObject b) => a.All(p => !b.ContainsKey(p.Key) || SameAsDefault(p.Value, b[p.Key])),
        (JsonArray a, JsonArray b) => a.Count == b.Count && a.Zip(b).All(p => SameAsDefault(p.First, p.Second)),
        (null, null) => true,
        (null, _) or (_, null) => false,
        _ => ui!.ToJsonString() == standard!.ToJsonString() || JsonNode.DeepEquals(ui, standard),
    };
}
