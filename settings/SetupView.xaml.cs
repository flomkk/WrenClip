// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace WrenClip.Settings;

/// <summary>What the setup needs from the window around it (MainWindow.Setup.cs).</summary>
internal interface ISetupHost
{
    CoreStatus Status { get; }
    /// <summary>Saves the choice and starts the replay for the practice clip. practice = record this screen instead of the chosen source.</summary>
    void StartPractice(Screen? practice);
    int GameCount { get; }
    void SaveClip();
    /// <summary>Null = the combination is saved and free, otherwise the reason why not.</summary>
    Task<string?> SetKeyAsync(string value);
    void SetLength(int seconds);
    double Gigabytes(int seconds);
    /// <summary>picture = where the saved clip flies off from, null = without a clip.</summary>
    void Finish(string? clip, ImageSource? picture, FrameworkElement? from);
    void Cancel();
}

/// <summary>
/// Setup of the first start in three steps: picture, sound, first clip. The stage on the right shows the clip taking shape.
/// Everything only runs while the view is open: previews and level meters end with Close.
/// </summary>
public partial class SetupView : UserControl
{
    private sealed record Device(string Id, string Name)
    {
        public override string ToString() => Name;  // what a screen reader says
    }

    private sealed class ScreenPart
    {
        public required Screen Screen;
        public required RadioButton Button;
        public required ImageBrush Picture;
        public Rect Home;
        public LiveScreen? Live;
    }

    private sealed class WindowPart
    {
        public required WindowEntry Entry;
        public required RadioButton Button;
        public required WindowPreview Live;
    }

    private static readonly int[] LengthChoices = [30, 120, 300, 600, 1200];

    private readonly DispatcherTimer _tick = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(50) };
    private readonly Waveform _pc = new(140), _mic = new(140);
    private readonly List<ScreenPart> _screens = [];
    private readonly List<WindowPart> _windows = [];
    private readonly HashSet<UIElement> _shown = [];
    private readonly List<(Border Face, TextBlock Text, string Key)> _caps = [];
    private ISetupHost? _host;
    private AudioMeters? _meters;
    private NoiseFloor _noise = new();
    private Window? _window;
    private Screen? _screen;
    private WindowEntry? _absent;  // chosen, but not open right now
    private string _exe = "", _key = "", _pcId = "", _micId = "";
    private int _step, _ticks, _pressedUntil, _seconds = 120;
    private long _practiceSince;
    private bool _first, _filling, _spoken, _cutting, _hasMic = true;

    public SetupView()
    {
        InitializeComponent();
        PcWave.Wave = _pc;
        MicWave.Wave = _mic;
        _tick.Tick += (_, _) => Tick();
        KeyBox.Rejected += (_, message) => ShowKeyError(message);
        KeyBox.TextChanged += async (_, _) =>
        {
            if (_filling || KeyBox.Value.Length == 0 || KeyBox.Value == _key) return;
            await TakeKeyAsync(KeyBox.Value);
        };
        KeyBox.LostKeyboardFocus += (_, _) => CloseKeyBox();
        foreach (string name in new[] { L.T("Aufnahme"), L.T("Ton"), "Clip" })
        {
            int step = Progress.Children.Count;
            var ticks = new TickScale { Pitch = 9, Height = 22, Margin = new Thickness(0, 0, 0, 6) };
            var button = new Button { Style = (Style)Resources["Quiet"], FontSize = 14, HorizontalContentAlignment = HorizontalAlignment.Left, Content = new StackPanel { Children = { ticks, new TextBlock { Text = name } } } };
            AutomationProperties.SetName(button, name);
            button.Click += (_, _) => { if (step < _step && !_cutting) Go(step); };
            Progress.Children.Add(button);
        }
        foreach (int value in LengthChoices)
        {
            var button = new RadioButton
            {
                Style = (Style)FindResource("Seg"), GroupName = "setupLength", Tag = value, HorizontalContentAlignment = HorizontalAlignment.Center,
                Content = value < 60 ? L.F("{0} s", value) : value == LengthChoices[^1] ? L.F("{0} Min.", value / 60) : (value / 60).ToString(),
            };
            AutomationProperties.SetName(button, MainWindow.SpanText(value));
            button.Checked += (_, _) =>
            {
                if (_filling) return;
                _seconds = value;
                ShowLength();
                _host?.SetLength(value);
            };
            Lengths.Children.Add(button);
        }
    }

    // ------------------------------------------------------------------ result

    /// <summary>Settings for the chosen source.</summary>
    internal JsonObject Capture
    {
        get
        {
            if (PickGame.IsChecked == true) return new JsonObject { ["source"] = "game" };
            if (PickApp.IsChecked == true) return new JsonObject { ["source"] = "window", ["windowExe"] = _exe, ["windowTitle"] = "" };
            return ScreenChoice(_screen);
        }
    }

    internal static JsonObject ScreenChoice(Screen? screen) => new()
    {
        ["source"] = "monitor", ["monitorIndex"] = screen == null ? 0 : Math.Max(0, Screen.All().IndexOf(screen)), ["monitorId"] = screen?.Id ?? "",
    };

    internal (bool On, string Id, string Name) Pc => (PcOn.IsChecked == true, _pcId, NameOf(PcBox));
    internal (bool On, string Id, string Name) Mic => (MicOn.IsChecked == true, _micId, NameOf(MicBox));
    internal int Seconds => _seconds;
    internal bool First => _first;
    internal int Step => _step;
    internal string SaveKey => _key;

    private static string NameOf(ComboBox box) => box.SelectedItem is Device { Id.Length: > 0 } device ? device.Name : "";

    // ------------------------------------------------------------------ open and close

    internal void Open(ISetupHost host, bool first, JsonObject capture, JsonArray? sources, int seconds, string key)
    {
        (_host, _first, _seconds) = (host, first, seconds);
        _window = Window.GetWindow(this);
        _filling = true;
        string source = capture.Get("source", "monitor");
        PickGame.IsChecked = first && !capture.ContainsKey("source") || source == "game";
        PickApp.IsChecked = source == "window";
        PickScreen.IsChecked = PickGame.IsChecked != true && PickApp.IsChecked != true;
        _exe = capture.Get("windowExe", "");
        var all = Screen.All();
        string id = capture.Get("monitorId", "");
        _screen = all.FirstOrDefault(s => id.Length > 0 && string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase)) ?? all.ElementAtOrDefault(id.Length > 0 ? 0 : capture.Get("monitorIndex", 0)) ?? all.FirstOrDefault();

        var rows = sources?.OfType<JsonObject>().ToList() ?? [];
        var pc = rows.FirstOrDefault(r => r.Get("kind", "output") == "output");
        var mic = rows.FirstOrDefault(r => r.Get("kind", "output") == "input");
        PcOn.IsChecked = first || pc != null;
        MicOn.IsChecked = first || mic != null;
        (_pcId, _micId) = (pc?.Get("deviceId", "") ?? "", mic?.Get("deviceId", "") ?? "");
        SetDevices(null);

        foreach (RadioButton b in Lengths.Children) b.IsChecked = (int)b.Tag == seconds;
        if (GamePicture.ImageSource == null) GamePicture.ImageSource = LoadGame();
        _filling = false;

        (_spoken, _cutting) = (false, false);
        _noise = new NoiseFloor();
        ShowKey(key);
        ShowKeyError(null);
        CloseKeyBox();
        Cut.Visibility = Visibility.Collapsed;
        _shown.Clear();
        foreach (FrameworkElement part in new FrameworkElement[] { WindowScroll, GameView, WindowView, Practice, PcLane, MicLane, Buffer }) Hide(part);
        BuildScreens(all);
        Go(0, animate: false);
        _tick.Start();
        Dispatcher.BeginInvoke(() => (PickGame.IsChecked == true ? PickGame : PickApp.IsChecked == true ? PickApp : PickScreen).Focus(), DispatcherPriority.Input);
    }

    internal void Close()
    {
        _tick.Stop();
        _meters?.Dispose();
        _meters = null;
        WindowLive.Source = IntPtr.Zero;
        foreach (var w in _windows) w.Live.Source = IntPtr.Zero;
        _windows.Clear();
        Windows.Children.Clear();
        DropScreens();
        GamePicture.ImageSource = null;
        CutPicture.ImageSource = null;
        _host = null;
    }

    private static BitmapSource? LoadGame()
    {
        try
        {
            using var stream = Application.GetResourceStream(new Uri("SetupGame.jpg", UriKind.Relative)).Stream;
            var picture = new BitmapImage();
            picture.BeginInit();
            picture.CacheOption = BitmapCacheOption.OnLoad;
            picture.DecodePixelWidth = 1024;
            picture.StreamSource = stream;
            picture.EndInit();
            picture.Freeze();
            return picture;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException)
        {
            DebugLog.Write("ERROR", "Setup: the game picture could not be loaded: " + ex.Message);
            return null;
        }
    }

    /// <summary>From the recorder's list (--list-devices); null = not there yet, then only the Windows default.</summary>
    internal void SetDevices(JsonObject? list)
    {
        bool before = _filling;
        _filling = true;
        Fill(PcBox, "outputs", _pcId);
        Fill(MicBox, "inputs", _micId);
        _filling = before;
        _hasMic = list?["inputs"] is not JsonArray { Count: 0 };
        MicHint.Text = _hasMic ? L.T("Deine Stimme") : L.T("Kein Mikrofon gefunden");
        MicOn.IsEnabled = _hasMic;
        if (!_hasMic) MicOn.IsChecked = false;
        ShowSound();

        void Fill(ComboBox box, string kind, string chosen)
        {
            var devices = (list?[kind] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
            string standard = devices.FirstOrDefault(d => d.Get("default", false))?.Get("name", "") ?? "";
            var items = new List<Device> { new("", standard.Length > 0 ? L.F("Windows-Standard ({0})", standard) : L.T("Windows-Standard")) };
            items.AddRange(devices.Select(d => new Device(d.Get("id", ""), d.Get("name", ""))));
            if (items.All(d => d.Id != chosen)) items.Add(new Device(chosen, L.T("Gewähltes Gerät")));
            box.ItemsSource = items;
            box.SelectedItem = items.First(d => d.Id == chosen);
        }
    }

    // ------------------------------------------------------------------ steps

    private void OnNext(object sender, RoutedEventArgs e)
    {
        if (_cutting) return;
        if (_step < 2) Go(_step + 1);
        else _host?.Finish(null, null, null);
    }

    private void OnBack(object sender, RoutedEventArgs e)
    {
        if (!_cutting && _step > 0) Go(_step - 1);
    }

    private void OnSkip(object sender, RoutedEventArgs e) => _host?.Cancel();

    private void Go(int step, bool animate = true)
    {
        int before = _step;
        _step = step;
        DebugLog.Write("VIEW", $"Setup, step {step + 1}");
        StackPanel[] texts = [Say0, Say1, Say2];
        for (int i = 0; i < 3; i++) texts[i].Visibility = i == step ? Visibility.Visible : Visibility.Collapsed;
        if (animate) Motion.Enter(texts[step], 0, 260);
        for (int i = 0; i < 3; i++)
        {
            var button = (Button)Progress.Children[i];
            ((TickScale)((StackPanel)button.Content).Children[0]).Filled = i <= step ? 12 : 0;
            button.SetResourceReference(ForegroundProperty, i == step ? "TextBrush" : "MutedBrush");
            button.IsHitTestVisible = button.Focusable = i < step;
        }
        Back.Visibility = step > 0 ? Visibility.Visible : Visibility.Collapsed;
        Skip.Visibility = step < 2 ? Visibility.Visible : Visibility.Collapsed;
        Skip.Content = _first ? L.T("Überspringen") : L.T("Schließen");
        Next.Content = step < 2 ? L.T("Weiter") : L.T("Ohne Probeclip fertig");
        Next.Style = (Style)FindResource(step < 2 ? "BtnPrimary" : "Btn");
        Next.IsDefault = step < 2;  // in the last step Enter could end it by accident
        CloseKeyBox();

        if (step > 0 && _meters == null) _meters = new AudioMeters();
        if (step == 0)
        {
            _meters?.Dispose();
            _meters = null;
        }
        if (step == 2 && before != 2)
        {
            _practiceSince = Environment.TickCount64;
            BufferTicks.Filled = 0;
            Kept.Text = L.T("Replay startet …");
            _host?.StartPractice(PracticeScreen);
            ShowLength();
        }
        RefreshWindows();
        Arrange(animate);
        ShowNext();
    }

    /// <summary>For practice the screen: with source "game" nothing would be recorded now, and a closed program has no picture.</summary>
    private Screen? PracticeScreen =>
        PickGame.IsChecked == true || PickApp.IsChecked == true && Chosen() == null ? _screens.FirstOrDefault(s => s.Screen.Primary)?.Screen ?? _screens.FirstOrDefault()?.Screen : null;

    private void ShowNext() => Next.IsEnabled = _step != 0 || PickApp.IsChecked != true || _exe.Length > 0;

    private void OnSource(object sender, RoutedEventArgs e)
    {
        if (_host == null || _filling) return;
        RefreshWindows();
        Arrange(true);
        ShowNext();
    }

    // ------------------------------------------------------------------ stage

    /// <summary>Everything to its place for the current step. The chosen picture glides, the others fade.</summary>
    private void Arrange(bool animate)
    {
        bool game = PickGame.IsChecked == true, app = PickApp.IsChecked == true;
        Why.Text = game ? L.F("WrenClip kennt {0} Spiele. Läuft keins davon, nimmt es nichts auf. Fehlt deins, nimm Bildschirm oder Programm.", _host?.GameCount ?? 0)
            : app ? L.T("Klick rechts auf das Programm. Fehlt es, öffne es kurz, dann taucht es hier auf.") : L.T("Klick rechts auf den Bildschirm, auf dem du spielst.");
        Rect box = _step == 2 ? new Rect(72, 28, 630, 354) : new Rect(52, 28, 670, 377);
        Screen? practice = _step == 2 ? PracticeScreen : null;
        Screen? shown = practice ?? (game || app ? null : _screen);
        foreach (var part in _screens)
        {
            bool mine = ReferenceEquals(part.Screen, shown);
            bool visible = _step == 0 ? !game && !app : mine;
            Put(part.Button, _step == 0 || !mine ? part.Home : Fit(part.Screen.Bounds.Width, part.Screen.Bounds.Height, box), animate && _shown.Contains(part.Button));
            part.Button.Tag = _step == 0 ? null : "plain";
            part.Button.IsHitTestVisible = part.Button.Focusable = _step == 0;
            Show(part.Button, visible, animate);
        }
        Put(GameView, _step == 0 ? new Rect(52, 95, 670, 377) : box, animate && _shown.Contains(GameView));
        Show(GameView, game && _step < 2, animate);
        Show(WindowScroll, app && _step == 0, animate);
        NoWindows.Visibility = app && _step == 0 && _windows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Put(WindowView, box, animate && _shown.Contains(WindowView));
        Show(WindowView, app && _step > 0 && practice == null, animate);
        PracticeText.Text = game ? L.T("Zum Üben dein Bildschirm, später nur dein Spiel") : L.T("Zum Üben dein Bildschirm, später nur das Programm");
        Show(Practice, practice != null, animate);
        Put(Cut, box, false);

        bool glide = animate && _shown.Contains(PcLane);
        Put(PcLane, _step == 2 ? new Rect(72, 396, 630, 42) : new Rect(52, 421, 670, 56), glide);
        Put(MicLane, _step == 2 ? new Rect(72, 444, 630, 42) : new Rect(52, 485, 670, 56), glide);
        Show(PcLane, _step > 0, animate);
        Show(MicLane, _step > 0, animate);
        Put(Buffer, new Rect(72, 502, 630, 44), false);
        Show(Buffer, _step == 2, animate);
        ShowWindow();
        RunScreens();
    }

    private static Rect Fit(double width, double height, Rect box)
    {
        double k = Math.Min(box.Width / width, box.Height / height);
        return new Rect(box.X + (box.Width - width * k) / 2, box.Y + (box.Height - height * k) / 2, width * k, height * k);
    }

    private static void Put(FrameworkElement part, Rect to, bool glide)
    {
        foreach (var (property, value) in new[] { (Canvas.LeftProperty, to.X), (Canvas.TopProperty, to.Y), (WidthProperty, to.Width), (HeightProperty, to.Height) })
        {
            if (glide && Motion.Enabled && !double.IsNaN((double)part.GetValue(property)))
            {
                part.BeginAnimation(property, new DoubleAnimation(value, TimeSpan.FromMilliseconds(550)) { EasingFunction = Motion.OutStrong });
                continue;
            }
            part.BeginAnimation(property, null);
            part.SetValue(property, value);
        }
    }

    private void Hide(FrameworkElement part)
    {
        part.BeginAnimation(OpacityProperty, null);
        part.Opacity = 0;
        part.Visibility = Visibility.Collapsed;
    }

    private void Show(FrameworkElement part, bool on, bool animate)
    {
        if (on == _shown.Contains(part)) return;
        if (on)
        {
            _shown.Add(part);
            part.Visibility = Visibility.Visible;
        }
        else _shown.Remove(part);
        if (!animate || !Motion.Enabled)
        {
            part.BeginAnimation(OpacityProperty, null);
            part.Opacity = on ? 1 : 0;
            if (!on) part.Visibility = Visibility.Collapsed;
            return;
        }
        var fade = new DoubleAnimation(on ? 1 : 0, TimeSpan.FromMilliseconds(on ? 300 : 180)) { EasingFunction = Motion.Out };
        fade.Completed += (_, _) => { if (!_shown.Contains(part)) part.Visibility = Visibility.Collapsed; };
        part.BeginAnimation(OpacityProperty, fade);
    }

    // ------------------------------------------------------------------ screens

    private void BuildScreens(List<Screen> all)
    {
        DropScreens();
        if (all.Count == 0) return;
        var area = Rect.Empty;
        foreach (var s in all) area.Union(new Rect(s.Bounds.X, s.Bounds.Y, s.Bounds.Width, s.Bounds.Height));
        Rect room = Fit(area.Width, area.Height, new Rect(28, 28, 718, 512));
        double k = room.Width / area.Width;
        const double gap = 14;
        foreach (var screen in all)
        {
            var picture = new ImageBrush { Stretch = Stretch.Fill };
            var b = screen.Bounds;
            var home = new Rect(room.X + (b.X - area.X) * k + gap / 2, room.Y + (b.Y - area.Y) * k + gap / 2, Math.Max(40, b.Width * k - gap), Math.Max(40, b.Height * k - gap));
            string name = L.F("Bildschirm {0}", _screens.Count + 1);
            var button = new RadioButton { Style = (Style)Resources["StageTile"], GroupName = "setupScreen", Background = picture, Content = (_screens.Count + 1).ToString(), IsChecked = ReferenceEquals(screen, _screen), Opacity = 0, Visibility = Visibility.Collapsed };
            AutomationProperties.SetName(button, name);
            button.Checked += (_, _) => _screen = screen;
            _screens.Add(new ScreenPart { Screen = screen, Button = button, Picture = picture, Home = home });
            Stage.Children.Insert(0, button);
        }
    }

    private void DropScreens()
    {
        foreach (var part in _screens)
        {
            part.Live?.Dispose();
            _shown.Remove(part.Button);
            Stage.Children.Remove(part.Button);
        }
        _screens.Clear();
    }

    /// <summary>Only what is visible moves, and only while this window is in front.</summary>
    private void RunScreens()
    {
        bool awake = _window is { IsActive: true } && _window.WindowState != WindowState.Minimized;
        double scale = VisualTreeHelper.GetDpi(this).DpiScaleX * Math.Max(0.5, ActualWidth / 1260);
        foreach (var part in _screens)
        {
            bool on = _shown.Contains(part.Button);
            Rect size = _step == 0 ? part.Home : new Rect(0, 0, 630, 354);
            int width = (int)(size.Width * scale), height = (int)(size.Height * scale);
            if (part.Live == null)
            {
                if (!on) continue;
                var live = part.Live = new LiveScreen(part.Screen, width, height, Dispatcher);
                live.PictureChanged += () => part.Picture.ImageSource = live.Picture;
            }
            part.Live.Resize(width, height);
            part.Live.MaxFps = on && awake && !_cutting ? 30 : 0;
        }
    }

    // ------------------------------------------------------------------ programs

    private WindowEntry? Chosen() => _exe.Length == 0 ? null : OpenWindows.Match(_windows.Select(w => w.Entry), _exe, "");

    /// <summary>One tile per program, in the order in which they were first seen: nothing jumps while the user aims.</summary>
    private void RefreshWindows()
    {
        if (PickApp.IsChecked != true) return;
        var open = OpenWindows.All().Where(w => w.Exe.Length > 0 && !string.Equals(w.Exe, "wrenclip.exe", StringComparison.OrdinalIgnoreCase)).ToList();
        var programs = open.GroupBy(w => w.Exe, StringComparer.OrdinalIgnoreCase).Select(g => OpenWindows.Match(g, g.Key, "")!).ToList();
        if (_exe.Length == 0 && programs.Count > 0) _exe = programs[0].Exe;
        bool absent = _exe.Length > 0 && programs.All(w => !string.Equals(w.Exe, _exe, StringComparison.OrdinalIgnoreCase));
        if (!absent) _absent = null;
        else if (!string.Equals(_absent?.Exe, _exe, StringComparison.OrdinalIgnoreCase)) _absent = new WindowEntry { Exe = _exe, Title = L.F("{0}, gerade nicht geöffnet", _exe) };
        if (_absent != null) programs.Insert(0, _absent);

        foreach (var old in _windows.Where(w => programs.All(p => p.Handle != w.Entry.Handle || p.Exe != w.Entry.Exe)).ToList())
        {
            old.Live.Source = IntPtr.Zero;
            _windows.Remove(old);
            Windows.Children.Remove(old.Button);
        }
        foreach (var entry in programs)
        {
            if (_windows.FirstOrDefault(w => w.Entry.Handle == entry.Handle && w.Entry.Exe == entry.Exe) is { } known) known.Entry.Title = entry.Title;
            else AddWindow(entry);
        }
        _filling = true;
        foreach (var w in _windows)
        {
            w.Button.IsChecked = string.Equals(w.Entry.Exe, _exe, StringComparison.OrdinalIgnoreCase);
            bool live = _step == 0 && w.Entry.Handle != IntPtr.Zero && !OpenWindows.IsMinimized(w.Entry.Handle);
            w.Live.Source = live ? w.Entry.Handle : IntPtr.Zero;
        }
        _filling = false;
    }

    private void AddWindow(WindowEntry entry)
    {
        var title = new TextBlock { FontSize = 13.5, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        title.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(WindowEntry.Title)));
        Image Icon(double size)
        {
            var image = new Image { Width = size, Height = size };
            image.SetBinding(Image.SourceProperty, new System.Windows.Data.Binding(nameof(WindowEntry.Icon)));
            return image;
        }
        var live = new WindowPreview();
        var name = new DockPanel { Height = 24, Margin = new Thickness(4, 6, 4, 0), Children = { Icon(18), title } };
        DockPanel.SetDock(name, Dock.Bottom);
        var picture = new Border { CornerRadius = new CornerRadius(5), Child = new Grid { Children = { Icon(40), live } } };
        picture.SetResourceReference(Border.BackgroundProperty, "InnerBrush");
        var button = new RadioButton { Style = (Style)Resources["WindowTile"], DataContext = entry, Content = new DockPanel { Children = { name, picture } } };
        AutomationProperties.SetName(button, entry.Title);
        button.Checked += (_, _) =>
        {
            if (_filling) return;
            _exe = entry.Exe;
            ShowNext();
        };
        _windows.Add(new WindowPart { Entry = entry, Button = button, Live = live });
        Windows.Children.Add(button);
        OpenWindows.LoadIcon(entry);
    }

    /// <summary>The chosen program, large.</summary>
    private void ShowWindow()
    {
        var entry = _shown.Contains(WindowView) ? Chosen() ?? _absent : null;
        WindowLive.Source = entry == null || _cutting || entry.Handle == IntPtr.Zero || OpenWindows.IsMinimized(entry.Handle) ? IntPtr.Zero : entry.Handle;
        WindowIcon.Source = entry?.Icon;
        WindowName.Text = entry?.Title ?? "";
    }

    // ------------------------------------------------------------------ sound

    private void OnSound(object sender, RoutedEventArgs e)
    {
        if (_filling) return;
        _pcId = (PcBox.SelectedItem as Device)?.Id ?? "";
        _micId = (MicBox.SelectedItem as Device)?.Id ?? "";
        if (ReferenceEquals(sender, MicBox) || ReferenceEquals(sender, MicOn)) (_noise, _spoken) = (new NoiseFloor(), false);
        ShowSound();
    }

    private void ShowSound()
    {
        PcBox.IsEnabled = PcOn.IsChecked == true;
        MicBox.IsEnabled = MicOn.IsChecked == true;
        PcWave.Blank = PcOn.IsChecked != true;
        MicWave.Blank = MicOn.IsChecked != true;
        ShowSpeak();
    }

    private void ShowSpeak()
    {
        bool on = MicOn.IsChecked == true;
        Speak.Text = on ? L.T("Sag etwas, dann siehst du hier deine Stimme") : L.T("Wird nicht aufgenommen");
        Speak.Visibility = on && _spoken ? Visibility.Collapsed : Visibility.Visible;
        MicWave.Visibility = on && _spoken ? Visibility.Visible : Visibility.Hidden;
    }

    private void Measure()
    {
        if (_meters == null) return;
        bool pc = PcOn.IsChecked == true, mic = MicOn.IsChecked == true;
        var wanted = new List<(string, string)>();
        if (pc) wanted.Add(("output", _pcId));
        if (mic) wanted.Add(("input", _micId));
        _meters.SetSources(wanted);
        _pc.Push(pc ? MainWindow.Position(_meters.Level("output", _pcId) ?? 0) : 0);
        float voice = mic ? _meters.Level("input", _micId) ?? 0 : 0;
        _mic.Push(MainWindow.Position(voice));
        if (_spoken || !mic || !_noise.Over(voice)) return;
        _spoken = true;
        ShowSpeak();
    }

    // ------------------------------------------------------------------ first clip

    private void ShowKey(string key)
    {
        _key = key;
        _filling = true;
        KeyBox.Value = key;
        _filling = false;
        CapRow.Children.Clear();
        _caps.Clear();
        foreach (string part in key.Split('+', StringSplitOptions.RemoveEmptyEntries))
        {
            var text = new TextBlock { Text = HotkeyBox.Display(part), FontSize = 21, FontWeight = FontWeights.SemiBold };
            text.SetResourceReference(TextBlock.FontFamilyProperty, "DisplayFont");
            text.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
            var face = new Border { CornerRadius = new CornerRadius(12), Margin = new Thickness(0, 0, 0, 7), Child = new Viewbox { StretchDirection = StretchDirection.DownOnly, Child = text, Margin = new Thickness(8, 0, 8, 0) }, RenderTransform = new TranslateTransform() };
            face.SetResourceReference(Border.BackgroundProperty, "SurfaceRaisedBrush");
            var foot = new Border { CornerRadius = new CornerRadius(12), Background = new SolidColorBrush(Color.FromRgb(0x2C, 0x2D, 0x32)), Margin = new Thickness(0, 7, 0, 0) };
            CapRow.Children.Add(new Grid { Margin = new Thickness(5, 0, 5, 0), Children = { foot, face } });
            _caps.Add((face, text, part));
        }
        Caps.Visibility = _caps.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>The drawn keys follow the real ones. The last key belongs to the recorder's hotkey and never arrives here: it goes down with the saving.</summary>
    private void ShowPressed()
    {
        bool all = _cutting || Environment.TickCount < _pressedUntil || Caps.IsPressed || _host?.Status.Saving == true;
        bool front = _window?.IsActive == true;
        foreach (var (face, text, key) in _caps)
        {
            bool down = all || front && key switch
            {
                "Ctrl" => Keyboard.Modifiers.HasFlag(ModifierKeys.Control),
                "Alt" => Keyboard.Modifiers.HasFlag(ModifierKeys.Alt),
                "Shift" => Keyboard.Modifiers.HasFlag(ModifierKeys.Shift),
                "Win" => Keyboard.IsKeyDown(Key.LWin) || Keyboard.IsKeyDown(Key.RWin),
                _ => false,
            };
            var move = (TranslateTransform)face.RenderTransform;
            if (down == (face.Tag != null)) continue;
            face.Tag = down ? "down" : null;
            face.SetResourceReference(Border.BackgroundProperty, down ? "AccentBrush" : "SurfaceRaisedBrush");
            text.SetResourceReference(TextBlock.ForegroundProperty, down ? "OnAccentBrush" : "TextBrush");
            move.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(down ? 6 : 0, Motion.Enabled ? TimeSpan.FromMilliseconds(80) : TimeSpan.Zero));
        }
    }

    private void OnCaps(object sender, RoutedEventArgs e)
    {
        if (_cutting || _host is not { Status: { Replay: true, Saving: false } }) return;
        _pressedUntil = Environment.TickCount + 260;
        _host.SaveClip();
    }

    private void OnOtherKeys(object sender, RoutedEventArgs e)
    {
        OtherKeys.Visibility = Visibility.Collapsed;
        KeyBox.Visibility = Visibility.Visible;
        ShowKeyError(null);
        KeyBox.Focus();
    }

    private void CloseKeyBox()
    {
        KeyBox.Visibility = Visibility.Collapsed;
        OtherKeys.Visibility = Visibility.Visible;
    }

    private async Task TakeKeyAsync(string value)
    {
        if (_host == null) return;
        string? problem = await _host.SetKeyAsync(value);
        if (_host == null) return;
        ShowKeyError(problem);
        if (problem != null)
        {
            _filling = true;
            KeyBox.Value = _key;
            _filling = false;
            return;
        }
        ShowKey(value);
        Next.Focus();  // closes the field, and the recorder's hotkeys work again
    }

    internal void ShowKeyError(string? text)
    {
        KeyError.Text = text ?? "";
        KeyError.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ShowLength()
    {
        Size.Text = _host == null ? "" : L.F("etwa {0:0.0} GB Platz", _host.Gigabytes(_seconds));
        Far.Text = _seconds < 60 ? L.F("vor {0} s", _seconds) : L.F("vor {0} Min.", MainWindow.Minutes(_seconds));
    }

    private void ShowBuffer()
    {
        if (_host == null || _cutting) return;
        var s = _host.Status;
        BufferTicks.Filled = s.Replay && s.Total > 0 ? Math.Clamp((int)Math.Ceiling(81.0 * s.Buffered / s.Total), 1, 81) : 0;
        Kept.Text = s.Replay ? L.F("{0} gemerkt", MainWindow.Clock(s.Buffered))
            : Environment.TickCount64 - _practiceSince < 10_000 ? L.T("Replay startet …") : L.T("Replay startet gerade nicht. Du kannst trotzdem fertig werden.");
    }

    /// <summary>The recorder has written a clip: freeze the picture, show the message, then off to the gallery. Null = only played, there is no file.</summary>
    internal async Task ClipSavedAsync(string? path)
    {
        if (_step != 2 || _cutting || _host == null) return;
        _cutting = true;
        // The length from the file: the buffer starts over with every clip
        var (picture, length) = path == null ? (null, TimeSpan.FromSeconds(_host.Status.Buffered)) : await Task.Run(() => (ShellThumbnail.TryGet(path, 960, 540), Mp4Info.TryGetDuration(path)));
        if (_host == null) return;
        ToastText.Text = length is { } time ? L.F("{0} lang", MainWindow.Clock(Math.Max(1, (int)Math.Round(time.TotalSeconds)))) : "";
        CutPicture.ImageSource = picture ?? _screens.FirstOrDefault(s => _shown.Contains(s.Button))?.Picture.ImageSource ?? GamePicture.ImageSource;
        RunScreens();
        ShowWindow();
        Show(Practice, false, true);
        Cut.Visibility = Visibility.Visible;
        if (Motion.Enabled)
        {
            var slide = new TranslateTransform();
            Toast.RenderTransform = slide;
            slide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(-30, 0, TimeSpan.FromMilliseconds(280)) { EasingFunction = Motion.OutStrong });
        }
        await Task.Delay(1500);
        _host?.Finish(path, CutPicture.ImageSource, Cut);
    }

    private void Tick()
    {
        if (_window?.WindowState == WindowState.Minimized) return;
        Measure();
        if (_step == 2) ShowPressed();
        if (++_ticks % 5 == 0 && _step == 2) ShowBuffer();
        if (_ticks % 20 != 0 || _cutting) return;
        if (PickApp.IsChecked == true)
        {
            RefreshWindows();
            NoWindows.Visibility = _step == 0 && _windows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            ShowWindow();
            ShowNext();
        }
        RunScreens();
    }
}
