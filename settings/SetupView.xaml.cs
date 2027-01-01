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
    int GameCount { get; }
    /// <summary>Null = the combination is free, otherwise the reason why not.</summary>
    string? KeyProblem(string value);
    double Gigabytes(int seconds);
    /// <summary>Saves the choice. Nothing is saved before.</summary>
    void Finish();
    void Cancel();
}

/// <summary>
/// Setup of the first start in three steps: picture, sound, keys. The stage on the right shows the clip taking shape.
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
    private readonly Waveform _pc = new(190), _mic = new(190);
    private readonly List<ScreenPart> _screens = [];
    private readonly List<WindowPart> _windows = [];
    private readonly HashSet<UIElement> _shown = [];
    private ISetupHost? _host;
    private AudioMeters? _meters;
    private NoiseFloor _noise = new();
    private Window? _window;
    private Screen? _screen;
    private WindowEntry? _absent;  // chosen, but not open right now
    private string _exe = "", _key = "", _pcId = "", _micId = "";
    private int _step, _ticks, _seconds = 120;
    private bool _first, _filling, _spoken, _hasMic = true;

    public SetupView()
    {
        InitializeComponent();
        PcWave.Wave = _pc;
        MicWave.Wave = _mic;
        _tick.Tick += (_, _) => Tick();
        KeyBox.Rejected += (_, message) => ShowKeyError(message);
        KeyBox.LostKeyboardFocus += (_, _) => { if (KeyBox.Value.Length == 0) ShowKey(_key); };  // emptied: the old keys stay
        KeyBox.TextChanged += (_, _) =>
        {
            if (_filling || KeyBox.Value.Length == 0 || KeyBox.Value == _key) return;
            TakeKey(KeyBox.Value);
        };
        foreach (var (name, icon) in new[] { (L.T("Aufnahme"), "IconRecording"), (L.T("Ton"), "IconAudio"), ("Clip", "IconReplay") })
        {
            int step = Steps.Children.Count;
            var check = new TextBlock { Text = "\uE73E", FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Hidden };
            check.SetResourceReference(TextBlock.FontFamilyProperty, "IconFont");
            check.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
            DockPanel.SetDock(check, Dock.Right);
            var button = new RadioButton { Style = (Style)Resources["Step"], Tag = FindResource(icon), Content = new DockPanel { Children = { check, new TextBlock { Text = name } } } };
            AutomationProperties.SetName(button, name);
            button.Click += (_, _) => { if (step < _step) Go(step); };
            Steps.Children.Add(button);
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

        _spoken = false;
        _noise = new NoiseFloor();
        ShowKey(key);
        ShowKeyError(null);
        _shown.Clear();
        foreach (FrameworkElement part in new FrameworkElement[] { WindowScroll, GameView }) Hide(part);
        BuildScreens(all);
        Go(0, animate: false);
        _tick.Start();
        Dispatcher.BeginInvoke(() => (PickGame.IsChecked == true ? PickGame : PickApp.IsChecked == true ? PickApp : PickScreen).Focus(), DispatcherPriority.Input);
    }

    /// <summary>Same size and scale as the settings.</summary>
    internal void Fit(double width, double height, Transform scale) => (Box.Width, Box.Height, Box.LayoutTransform) = (width, height, scale);

    internal void Close()
    {
        _tick.Stop();
        _meters?.Dispose();
        _meters = null;
        foreach (var w in _windows) w.Live.Source = IntPtr.Zero;
        _windows.Clear();
        Windows.Children.Clear();
        DropScreens();
        GamePicture.ImageSource = null;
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
        MicRow.Hint = _hasMic ? L.T("Deine Stimme") : L.T("Kein Mikrofon gefunden");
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
        if (_step < 2) Go(_step + 1);
        else _host?.Finish();
    }

    private void OnBack(object sender, RoutedEventArgs e)
    {
        if (_step > 0) Go(_step - 1);
    }

    private void OnSkip(object sender, RoutedEventArgs e) => _host?.Cancel();

    private void Go(int step, bool animate = true)
    {
        _step = step;
        DebugLog.Write("VIEW", $"Setup, step {step + 1}");
        FrameworkElement[] texts = [Say0, Say1, Say2];
        for (int i = 0; i < 3; i++) texts[i].Visibility = i == step ? Visibility.Visible : Visibility.Collapsed;
        if (animate) Motion.Enter(texts[step], 8, 200);
        for (int i = 0; i < 3; i++)
        {
            var button = (RadioButton)Steps.Children[i];
            button.IsChecked = i == step;
            ((DockPanel)button.Content).Children[0].Visibility = i < step ? Visibility.Visible : Visibility.Hidden;
            button.Opacity = i > step ? 0.55 : 1;
            button.Cursor = i < step ? Cursors.Hand : Cursors.Arrow;
            button.IsHitTestVisible = button.Focusable = i < step;
        }
        Back.Visibility = step > 0 ? Visibility.Visible : Visibility.Collapsed;
        Skip.Visibility = step < 2 || !_first ? Visibility.Visible : Visibility.Collapsed;
        Skip.Content = _first ? L.T("Überspringen") : L.T("Schließen");
        Next.Content = step < 2 ? L.T("Weiter") : L.T("Fertig");

        if (step > 0 && _meters == null) _meters = new AudioMeters();
        if (step == 0)
        {
            _meters?.Dispose();
            _meters = null;
        }
        if (step == 2)
        {
            ShowLength();
            ShowKeyError(_host?.KeyProblem(_key));
        }
        RefreshWindows();
        Arrange(animate);
        ShowNext();
    }

    private void ShowNext() => Next.IsEnabled = _step != 0 || PickApp.IsChecked != true || _exe.Length > 0;

    private void OnSource(object sender, RoutedEventArgs e)
    {
        if (_host == null || _filling) return;
        RefreshWindows();
        Arrange(true);
        ShowNext();
    }

    // ------------------------------------------------------------------ stage

    /// <summary>What belongs to the chosen source fades in on the stage, the rest fades out.</summary>
    private void Arrange(bool animate)
    {
        bool game = PickGame.IsChecked == true, app = PickApp.IsChecked == true;
        Why.Text = game ? L.F("WrenClip kennt {0} Spiele. Läuft keins davon, nimmt es nichts auf. Fehlt deins, nimm Bildschirm oder Programm.", _host?.GameCount ?? 0)
            : app ? L.T("Klick unten auf das Programm. Fehlt es, öffne es kurz, dann taucht es hier auf.") : L.T("Klick unten auf den Bildschirm, auf dem du spielst.");
        PlaceStage();
        foreach (var part in _screens) Show(part.Button, !game && !app, animate);
        Show(GameView, game, animate);
        Show(WindowScroll, app, animate);
        NoWindows.Visibility = app && _windows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RunScreens();
    }

    private void OnStageSize(object sender, SizeChangedEventArgs e)
    {
        PlaceStage();
        RunScreens();
    }

    /// <summary>The screens as they stand on the desk, and the picture of the game.</summary>
    private void PlaceStage()
    {
        if (Stage.ActualWidth < 60 || Stage.ActualHeight < 60) return;
        var room = new Rect(18, 18, Stage.ActualWidth - 36, Stage.ActualHeight - 36);
        Put(GameView, Fit(16, 9, room));
        if (_screens.Count == 0) return;
        var area = Rect.Empty;
        foreach (var part in _screens) area.Union(Of(part.Screen));
        Rect all = Fit(area.Width, area.Height, room);
        double k = all.Width / area.Width;
        const double gap = 12;
        foreach (var part in _screens)
        {
            Rect b = Of(part.Screen);
            part.Home = new Rect(all.X + (b.X - area.X) * k + gap / 2, all.Y + (b.Y - area.Y) * k + gap / 2, Math.Max(40, b.Width * k - gap), Math.Max(40, b.Height * k - gap));
            Put(part.Button, part.Home);
        }
        static Rect Of(Screen s) => new(s.Bounds.X, s.Bounds.Y, s.Bounds.Width, s.Bounds.Height);
    }

    private static Rect Fit(double width, double height, Rect box)
    {
        double k = Math.Min(box.Width / width, box.Height / height);
        return new Rect(box.X + (box.Width - width * k) / 2, box.Y + (box.Height - height * k) / 2, width * k, height * k);
    }

    private static void Put(FrameworkElement part, Rect to)
    {
        Canvas.SetLeft(part, to.X);
        Canvas.SetTop(part, to.Y);
        (part.Width, part.Height) = (to.Width, to.Height);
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
        foreach (var screen in all)
        {
            var picture = new ImageBrush { Stretch = Stretch.Fill };
            string name = L.F("Bildschirm {0}", _screens.Count + 1);
            var button = new RadioButton { Style = (Style)Resources["StageTile"], GroupName = "setupScreen", Background = picture, Content = (_screens.Count + 1).ToString(), IsChecked = ReferenceEquals(screen, _screen), Opacity = 0, Visibility = Visibility.Collapsed };
            AutomationProperties.SetName(button, name);
            button.Checked += (_, _) => _screen = screen;
            _screens.Add(new ScreenPart { Screen = screen, Button = button, Picture = picture });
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
        double scale = VisualTreeHelper.GetDpi(this).DpiScaleX * Box.LayoutTransform.Value.M11;
        foreach (var part in _screens)
        {
            bool on = _step == 0 && _shown.Contains(part.Button);
            int width = (int)(part.Home.Width * scale), height = (int)(part.Home.Height * scale);
            if (width < 1 || height < 1) continue;
            if (part.Live == null)
            {
                if (!on) continue;
                var live = part.Live = new LiveScreen(part.Screen, width, height, Dispatcher);
                live.PictureChanged += () => part.Picture.ImageSource = live.Picture;
            }
            part.Live.Resize(width, height);
            part.Live.MaxFps = on && awake ? 30 : 0;
        }
    }

    // ------------------------------------------------------------------ programs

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
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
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
        var picture = new Border { CornerRadius = new CornerRadius(4), Child = new Grid { Children = { Icon(40), live } } };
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

    // ------------------------------------------------------------------ keys

    private void ShowKey(string key)
    {
        _key = key;
        _filling = true;
        KeyBox.Value = key;
        _filling = false;
        ShowKeyError(null);
        CapRow.Children.Clear();
        foreach (string part in key.Split('+', StringSplitOptions.RemoveEmptyEntries))
        {
            var text = new TextBlock { Text = HotkeyBox.Display(part), FontSize = 18, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            text.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
            var cap = new Border { CornerRadius = new CornerRadius(5), MinWidth = 88, Padding = new Thickness(18, 0, 18, 0), Margin = new Thickness(4, 0, 4, 0), Child = text };
            cap.SetResourceReference(Border.BackgroundProperty, "SurfaceRaisedBrush");
            CapRow.Children.Add(cap);
        }
        ShowLength();
    }

    private void TakeKey(string value)
    {
        if (_host == null) return;
        string? problem = _host.KeyProblem(value);
        if (problem != null)
        {
            ShowKey(_key);
            ShowKeyError(problem);
            return;
        }
        ShowKey(value);
        Next.Focus();  // closes the field, and the recorder's hotkeys work again
    }

    internal void ShowKeyError(string? text) => KeyRow.Error = text ?? "";

    private void ShowLength()
    {
        Sentence.Text = MainWindow.SaveSentence(_key, _seconds);
        LengthRow.Hint = _host == null ? "" : L.F("etwa {0:0.0} GB Platz", _host.Gigabytes(_seconds));
        Far.Text = _seconds < 60 ? L.F("vor {0} s", _seconds) : L.F("vor {0} Min.", MainWindow.Minutes(_seconds));
    }

    private void Tick()
    {
        if (_window?.WindowState == WindowState.Minimized) return;
        Measure();
        if (++_ticks % 20 != 0) return;
        if (PickApp.IsChecked == true)
        {
            RefreshWindows();
            NoWindows.Visibility = _windows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            ShowNext();
        }
        RunScreens();
    }
}
