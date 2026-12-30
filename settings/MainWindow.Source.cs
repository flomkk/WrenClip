// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace WrenClip.Settings;

// Recording page, source: map of the screens and window list with live preview. The panel always has the same height,
// no matter how many screens or windows there are.
public partial class MainWindow
{
    private sealed record MonitorChoice(int Index, string Id);

    private sealed class ScreenTile
    {
        public required Screen Screen;
        public required RadioButton Button;
        public required ImageBrush Picture;
        public LiveScreen? Live;
    }

    private readonly DispatcherTimer _sourceTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly ObservableCollection<WindowEntry> _windowList = [];
    private readonly List<ScreenTile> _tiles = [];
    private List<Screen> _screens = [];
    private List<WindowEntry> _openWindows = [];
    private MonitorChoice _monitor = new(0, "");
    private string _windowExe = "";
    private bool _sourceFilling;
    private int _sourceTicks, _fpsStored = 60;
    private IntPtr _shownWindow;  // last marked window

    /// <summary>Once, in the constructor.</summary>
    private void WireSource()
    {
        WindowList.ItemsSource = _windowList;
        // Enter on an entry selects it; the list itself lets Enter through, and that triggered "Save"
        WindowList.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            if (e.OriginalSource is ListBoxItem item) item.IsSelected = true;
            e.Handled = true;
        };
        _sourceTimer.Tick += (_, _) => SourceTick();
        Tabs.SelectionChanged += (_, e) =>
        {
            if (ReferenceEquals(e.OriginalSource, Tabs)) WatchSource();
        };
        SettingsRoot.IsVisibleChanged += (_, _) => WatchSource();
        StateChanged += (_, _) => WatchSource();
        Activated += (_, _) =>
        {
            if (_sourceTimer.IsEnabled) SourceTick(atOnce: true);
        };
        WirePause();
        Closed += (_, _) =>
        {
            _sourceTimer.Stop();
            DropScreens();
        };
        ScreenMap.SizeChanged += (_, _) => LayoutScreens();
    }

    /// <summary>The preview only runs while the page is visible.</summary>
    private void WatchSource()
    {
        bool show = SettingsRoot.IsVisible && WindowState != WindowState.Minimized && ReferenceEquals(Tabs.SelectedItem, RecordingTab);
        if (show == _sourceTimer.IsEnabled) return;
        _sourceTimer.IsEnabled = show;
        if (!show)
        {
            LivePreview.Source = IntPtr.Zero;
            RunScreens();
            return;
        }
        _sourceTicks = 0;
        SourceTick(atOnce: true);
        _pauseDelay.Start();  // opened in the background: pauses as well
    }

    private void SourceTick(bool atOnce = false)
    {
        // Check less often in the background (game in front); the frames themselves run in LiveScreen
        if (!atOnce && !IsActive && ++_sourceTicks % 3 != 0) return;
        var now = Screen.All();
        if (now.Count > 0 && !now.SequenceEqual(_screens))
        {
            RebaseDevices(() =>
            {
                ChooseMonitor(_monitor);
                FillResolutions(TagOf(Resolution, "0x0"));
            });
            UpdatePresets();
            _ = ReloadDevicesAsync();  // HDR is only in the core's list
        }
        if (SrcWindow.IsChecked == true) RefreshWindows();
        RunScreens();
    }

    private void OnSourceChanged(object sender, RoutedEventArgs e)
    {
        if (WindowPicker == null || ScreenMap == null || TitleRow == null || GameStage == null) return;
        bool window = SrcWindow.IsChecked == true, game = SrcGame.IsChecked == true;
        ScreenMap.Visibility = window || game ? Visibility.Collapsed : Visibility.Visible;
        GameStage.Visibility = game ? Visibility.Visible : Visibility.Collapsed;
        ShowGameStage();
        WindowPicker.Visibility = window ? Visibility.Visible : Visibility.Collapsed;
        TitleRow.Visibility = window ? Visibility.Visible : Visibility.Collapsed;
        SourceRow.Error = "";
        UpdateSourceHint();
        if (_sourceTimer.IsEnabled) SourceTick(atOnce: true);
        else RunScreens();
        if (!window) LivePreview.Source = IntPtr.Zero;
        NameOriginal();
        if (!_loading) UpdatePresets();
    }

    /// <summary>Source "game": there is nothing to choose, so the panel says what happens.</summary>
    private void ShowGameStage()
    {
        if (GameStage?.Visibility != Visibility.Visible) return;
        GameStageTitle.Text = _status.Waiting ? L.T("Warte auf Spiel") : L.T("Erkennt dein Spiel von selbst");
        GameStageHint.Text = (_status.Waiting ? L.T("Gerade läuft keins, deshalb wird nichts aufgenommen.") + " " : "")
            + L.F("WrenClip kennt {0} Spiele. Fehlt deins, nimm den ganzen Bildschirm oder ein einzelnes Fenster.", Games.All.Count);
    }

    private void UpdateSourceHint()
    {
        if (SourceRow == null) return;
        if (SrcWindow.IsChecked == true)
        {
            string title = WindowTitle.Text.Trim();
            var match = MatchWindow(title);
            SourceRow.Hint = _windowExe.Length == 0 && title.Length == 0 ? L.T("Klick das Fenster an, das du aufnehmen willst")
                : match != null ? L.F("Nur {0}, auch wenn etwas davor liegt", Shorten(match.Title))
                : _windowExe.Length > 0 ? L.F("{0}, gerade nicht geöffnet", _windowExe) : L.F("{0}, gerade nicht geöffnet", title);
            return;
        }
        if (SrcGame.IsChecked == true)
        {
            SourceRow.Hint = L.T("Nur solange ein Spiel läuft. Desktop und andere Programme sind nie zu sehen.");
            return;
        }
        var screen = ChosenScreen();
        if (screen == null)
        {
            SourceRow.Hint = L.T("Dieser Monitor ist nicht angeschlossen. Solange wird der Hauptbildschirm aufgenommen.");
            return;
        }
        SourceRow.Hint = ScreenText(screen);
    }

    /// <summary>Long titles should not wrap the row, otherwise the panel below slides.</summary>
    private static string Shorten(string title) => title.Length <= 48 ? title : title[..47].TrimEnd() + "…";

    // ------------------------------------------------------------------ screens

    /// <summary>Connected screen for the selection: by the fixed ID; by the number only if there is none.</summary>
    private Screen? ChosenScreen()
    {
        bool byId = _monitor.Id.Length > 0 && _screens.Any(s => s.Id.Length > 0);
        return byId ? _screens.FirstOrDefault(s => string.Equals(s.Id, _monitor.Id, StringComparison.OrdinalIgnoreCase))
                    : _screens.ElementAtOrDefault(_monitor.Index);
    }

    /// <summary>Re-reads the screens and selects wanted. If it is unplugged, the selection still stays.</summary>
    private void ChooseMonitor(MonitorChoice wanted)
    {
        var now = Screen.All();
        _monitor = wanted;
        if (_tiles.Count == 0 || !now.SequenceEqual(_screens))
        {
            _screens = now;
            BuildScreens();
        }
        if (ChosenScreen() is { } screen) _monitor = new MonitorChoice(_screens.IndexOf(screen), screen.Id.Length > 0 ? screen.Id : wanted.Id);
        MarkScreen();
    }

    private void MarkScreen()
    {
        var chosen = ChosenScreen();
        _sourceFilling = true;
        foreach (var tile in _tiles) tile.Button.IsChecked = ReferenceEquals(tile.Screen, chosen);
        _sourceFilling = false;
        UpdateSourceHint();
    }

    private string ScreenText(Screen screen)
    {
        object[] values = [_screens.IndexOf(screen) + 1, screen.Bounds.Width, screen.Bounds.Height];
        string text = screen.Primary ? L.F("Monitor {0}, {1} × {2}, Hauptbildschirm", values) : string.Format("Monitor {0}, {1} × {2}", values);
        bool hdr = (_devices?["monitors"] as JsonArray)?.OfType<JsonObject>().Any(m => m.Get("name", "") == screen.Device && m.Get("hdr", false)) == true;
        return hdr ? text + ", HDR" : text;
    }

    private void BuildScreens()
    {
        DropScreens();
        _tiles.Clear();
        ScreenMap.Children.Clear();
        foreach (var screen in _screens)
        {
            var picture = new ImageBrush { Stretch = Stretch.Fill };
            var button = new RadioButton
            {
                Style = (Style)FindResource("ScreenTile"), GroupName = "screens", Background = picture,
                Content = (_screens.IndexOf(screen) + 1).ToString(), ToolTip = ScreenText(screen),
            };
            AutomationProperties.SetName(button, ScreenText(screen));
            button.Checked += (_, _) =>
            {
                if (_sourceFilling) return;
                _monitor = new MonitorChoice(_screens.IndexOf(screen), screen.Id);
                OnMonitorPicked();
            };
            _tiles.Add(new ScreenTile { Screen = screen, Button = button, Picture = picture });
            ScreenMap.Children.Add(button);
        }
        LayoutScreens();
    }

    /// <summary>Arranges the screens as in Windows and scales them down until all fit into the panel.</summary>
    private void LayoutScreens()
    {
        if (_tiles.Count == 0 || ScreenMap.ActualWidth <= 0) return;
        var all = Rect.Empty;
        foreach (var t in _tiles) all.Union(new Rect(t.Screen.Bounds.X, t.Screen.Bounds.Y, t.Screen.Bounds.Width, t.Screen.Bounds.Height));
        const double edge = 20, gap = 6;
        double k = Math.Min((ScreenMap.ActualWidth - 2 * edge) / all.Width, (ScreenMap.ActualHeight - 2 * edge) / all.Height);
        double left = (ScreenMap.ActualWidth - all.Width * k) / 2, top = (ScreenMap.ActualHeight - all.Height * k) / 2;
        foreach (var t in _tiles)
        {
            var b = t.Screen.Bounds;
            t.Button.Width = Math.Max(24, b.Width * k - gap);
            t.Button.Height = Math.Max(24, b.Height * k - gap);
            Canvas.SetLeft(t.Button, left + (b.X - all.X) * k + gap / 2);
            Canvas.SetTop(t.Button, top + (b.Y - all.Y) * k + gap / 2);
        }
        RunScreens();
    }

    /// <summary>Starts, throttles or pauses the live frames, depending on what is currently visible.</summary>
    private void RunScreens()
    {
        bool show = _sourceTimer.IsEnabled && SrcMonitor.IsChecked == true;
        int fps = show && !_sourcePaused ? 60 : 0;
        double dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        foreach (var tile in _tiles)
        {
            int width = (int)Math.Round(tile.Button.Width * dpi), height = (int)Math.Round(tile.Button.Height * dpi);
            if (tile.Live == null)
            {
                if (!show || width <= 0 || height <= 0) continue;  // no dimensions yet
                var live = tile.Live = new LiveScreen(tile.Screen, width, height, Dispatcher);
                live.PictureChanged += () => tile.Picture.ImageSource = live.Picture;
            }
            else if (width > 0 && height > 0) tile.Live.Resize(width, height);
            tile.Live.MaxFps = fps;
        }
        ShowPause();
    }

    private void DropScreens()
    {
        foreach (var tile in _tiles)
        {
            tile.Live?.Dispose();
            tile.Live = null;
        }
    }

    // ------------------------------------------------------------------ windows

    private void RefreshWindows()
    {
        _openWindows = OpenWindows.All();
        FillWindowList();
    }

    /// <summary>
    /// The window the core would take. If several rank equally (e.g. two maximized ones of the same program), the one marked so far
    /// stays: otherwise the selection would jump on every switch between them. The sorting is stable.
    /// </summary>
    private WindowEntry? MatchWindow(string title) =>
        OpenWindows.Match(_openWindows.OrderByDescending(w => w.Handle == _shownWindow), _windowExe, title);

    /// <summary>Syncs the list without rebuilding it: existing entries keep their place, new ones are added.</summary>
    private void FillWindowList()
    {
        string search = WindowSearch.Text.Trim(), title = WindowTitle.Text.Trim();
        var match = MatchWindow(title);
        if (match != null) _shownWindow = match.Handle;
        var wanted = _openWindows.Where(w => (!string.Equals(w.Exe, "wrenclip.exe", StringComparison.OrdinalIgnoreCase) || ReferenceEquals(w, match))
            && search.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(word => (w.Title + " " + w.Exe).Contains(word, StringComparison.CurrentCultureIgnoreCase))).ToList();

        // Chosen but not open right now: listed on top. Otherwise you could not see what WrenClip is waiting for.
        WindowEntry? absent = match == null && search.Length == 0 && _windowExe.Length + title.Length > 0
            ? new WindowEntry { Exe = _windowExe, Title = _windowExe.Length > 0 ? Path.GetFileNameWithoutExtension(_windowExe) : title } : null;
        string typed = ProgramFrom(search);
        WindowEntry? offer = typed.Length > 0 && !_openWindows.Any(w => string.Equals(w.Exe, typed, StringComparison.OrdinalIgnoreCase))
            ? new WindowEntry { Exe = typed, Title = L.T("Dieses Programm aufnehmen"), IsOffer = true } : null;

        _sourceFilling = true;
        for (int i = _windowList.Count - 1; i >= 0; i--)
        {
            var old = _windowList[i];
            var same = wanted.FirstOrDefault(w => old.Handle != IntPtr.Zero && w.Handle == old.Handle && w.Path == old.Path);
            if (same != null) old.Title = same.Title;
            else if (!IsSame(old, absent) && !IsSame(old, offer)) _windowList.RemoveAt(i);
        }
        foreach (var w in wanted)
            if (!_windowList.Any(old => old.Handle == w.Handle))
            {
                _windowList.Add(w);
                OpenWindows.LoadIcon(w);
            }
        if (absent != null && !_windowList.Any(w => IsSame(w, absent))) _windowList.Insert(0, absent);
        if (offer != null && !_windowList.Any(w => IsSame(w, offer))) _windowList.Add(offer);
        var selected = match != null ? _windowList.FirstOrDefault(w => w.Handle == match.Handle) : absent == null ? null : _windowList.First(w => IsSame(w, absent));
        if (!ReferenceEquals(WindowList.SelectedItem, selected)) WindowList.SelectedItem = selected;
        _sourceFilling = false;

        WindowsEmpty.Visibility = _windowList.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        bool minimized = match != null && OpenWindows.IsMinimized(match.Handle);
        LivePreview.Source = match == null || minimized || _sourcePaused || !_sourceTimer.IsEnabled ? IntPtr.Zero : match.Handle;
        PreviewText.Text = minimized ? L.T("Das Fenster ist minimiert.\nHol es nach vorn, damit WrenClip es aufnehmen kann.")
            : match != null ? ""
            : _windowExe.Length + title.Length > 0 ? L.T("Gerade nicht geöffnet.\nIst das Replay eingeschaltet, startet es, sobald du das Programm öffnest.")
            : L.T("Wähle links ein Fenster aus.");
        _pausedWindow = match != null && !minimized ? selected : null;
        UpdateSourceHint();
        ShowPause();

        static bool IsSame(WindowEntry a, WindowEntry? b) =>
            b != null && a.Handle == b.Handle && a.IsOffer == b.IsOffer && a.Exe == b.Exe && (a.Exe.Length > 0 || a.Title == b.Title);
    }

    /// <summary>"gta5" → "gta5.exe"; a full path is shortened to the file name. Empty if it cannot be a file name.</summary>
    private static string ProgramFrom(string text)
    {
        text = text.Trim('"', ' ');
        text = text[(text.LastIndexOfAny(['\\', '/']) + 1)..];
        if (text.Length == 0 || text.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return "";
        return text.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? text : text + ".exe";
    }

    private void OnWindowPicked(object sender, SelectionChangedEventArgs e)
    {
        if (_sourceFilling || WindowList.SelectedItem is not WindowEntry picked) return;
        bool open = picked.Handle != IntPtr.Zero;
        if (!open && !picked.IsOffer) return;  // is already in the settings like this
        _windowExe = picked.Exe;
        _shownWindow = picked.Handle;
        _sourceFilling = true;
        WindowTitle.Text = open ? picked.Title : "";
        if (picked.IsOffer) WindowSearch.Clear();
        _sourceFilling = false;
        SourceRow.Error = "";
        // Only after the click: otherwise the list changes in the middle of its own selection
        Dispatcher.BeginInvoke(RefreshWindows);
    }

    private void OnWindowSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (!_sourceFilling && WindowPicker != null) FillWindowList();
    }

    private void OnWindowSearchKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && WindowSearch.Text.Length > 0) WindowSearch.Clear();
        else if (e.Key == Key.Down && _windowList.Count > 0)
        {
            WindowList.ScrollIntoView(WindowList.SelectedItem ?? _windowList[0]);
            WindowList.UpdateLayout();
            (WindowList.ItemContainerGenerator.ContainerFromItem(WindowList.SelectedItem ?? _windowList[0]) as UIElement)?.Focus();
        }
        else if (e.Key == Key.Enter)  // takes the first match; otherwise Enter would trigger "Save"
        {
            if (WindowSearch.Text.Trim().Length > 0 && _windowList.Count > 0) WindowList.SelectedItem = _windowList[0];
        }
        else return;
        e.Handled = true;
    }

    private void OnWindowTitleChanged(object sender, TextChangedEventArgs e)
    {
        if (!_sourceFilling && !_loading && WindowPicker is { IsVisible: true }) FillWindowList();
        else UpdateSourceHint();
    }

    // ------------------------------------------------------------------ advanced

    private void OnAdvanced(object sender, RoutedEventArgs e) => ShowAdvanced(AdvancedPanel.Visibility != Visibility.Visible);

    private void ShowAdvanced(bool open)
    {
        AdvancedPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        AdvancedButton.Content = open ? "\uE70E" : "\uE70D";
        AdvancedButton.ToolTip = open ? L.T("Einklappen") : L.T("Ausklappen");
    }

    private void OnAdvancedRowClick(object sender, MouseButtonEventArgs e)
    {
        if (e.Handled) return;  // the arrow itself
        OnAdvanced(sender, e);
        e.Handled = true;
    }

    /// <summary>Collapsed, one line shows what is set.</summary>
    private void UpdateAdvancedHint()
    {
        string codec = TagOf(Codec, "h264") switch { "hevc" => "HEVC", "av1" => "AV1", _ => "H.264" };
        string encoder = TagOf(Encoder, "auto") switch
        {
            "nvenc" => "NVENC", "amf" => "AMF", "qsv" => "Quick Sync", "x264" => "x264", _ => L.T("Encoder automatisch"),
        };
        string rate = TagOf(RateControl, "vbr") switch { "cqp" => L.T("konstante Qualität"), "cbr" => L.T("konstante Bitrate"), _ => L.T("variable Bitrate") };
        AdvancedRow.Hint = $"{codec}, {encoder}, {rate}";
    }

    // ------------------------------------------------------------------ frame rate

    // Another number from the file (e.g. 144) shows 60 as in the core, but is kept until a frame rate is chosen
    private int FpsValue
    {
        get => _fpsStored;
        set
        {
            _fpsStored = value;
            (value == 30 ? Fps30 : value == 120 ? Fps120 : Fps60).IsChecked = true;
        }
    }

    private void OnFpsChanged(object sender, RoutedEventArgs e)
    {
        if (_loading || DialogHost == null) return;
        // Chosen by the user; with a preset the number is already there
        _fpsStored = Fps30.IsChecked == true ? 30 : Fps120.IsChecked == true ? 120 : 60;
        UpdatePresets();
        UpdateReplayHint();
    }
}
