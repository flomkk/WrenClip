// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace WrenClip.Settings;

/// <summary>Always visible window with the debug log. Never takes the focus from the game/GUI (ShowActivated=false).</summary>
internal partial class DebugWindow : Window
{
    /// <summary>One log line, split into columns. Line is the original text (for copying).</summary>
    internal sealed record LogRow(string Line, string Head, string Category, string Text, Brush CategoryBrush, Brush TextBrush, Brush Back,
                                  double HeadWidth, double CategoryWidth)
    {
        public string FirstLine => Text.IndexOf('\n') is > 0 and var end ? Text[..end].TrimEnd() + " …" : Text;
    }

    private static Brush Res(string key) => (Brush)Application.Current.FindResource(key);

    // category groups for the filter chips
    private static readonly (string Label, string[] Categories)[] Groups =
    {
        (L.T("Fehler"), new[] { "ERROR", "EXCEPT", "STACK", "HANG", "BINDING", "CRASH" }),
        (L.T("Eingaben"), new[] { "CLICK", "KEY", "SELECT", "TOGGLE", "SLIDER", "TEXT", "MENU", "MOUSE", "FOCUS", "HOVER", "SCROLL", "CMD", "DRAG", "POPUP" }),
        (L.T("Fenster"), new[] { "WINDOW", "LAYOUT", "DIALOG", "VIEW", "GALLERY" }),
        (L.T("Kern"), new[] { "CORE", "PROCESS" }),
        (L.T("Dateien"), new[] { "FILE", "CONFIG", "ACTION" }),
        ("System", new[] { "START", "SYSTEM", "LANG", "STATUS", "END", "DEVICE", "NET" }),
    };

    private readonly List<(ToggleButton Chip, string[] Categories)> _chips = new();
    private readonly ToggleButton _allChip;
    private ObservableCollection<LogRow> _rows = new();
    private readonly ConcurrentQueue<string> _pending = new();
    private readonly DispatcherTimer _flush;
    private readonly DispatcherTimer _infoTimer;
    private readonly bool _ready;  // ignore events while the XAML loads
    private bool _applying;
    private int _infoTick;
    private int _fileCount = -1;
    private string _freeSpace = "";
    private bool _minimized;  // minimized via the button: then leave it in the taskbar and down, even with "Always on top"

    public DebugWindow()
    {
        InitializeComponent();
        Rect work = SystemParameters.WorkArea;  // home position bottom right; every opening starts there (Discard)
        Left = work.Right - Width - 12;
        Top = work.Bottom - Height - 12;

        _allChip = AddChip(L.T("Alle"));
        _allChip.IsChecked = true;
        _allChip.Click += (_, _) =>
        {
            foreach (var (chip, _) in _chips) chip.IsChecked = false;
            _allChip.IsChecked = true;
            Rebuild();
        };
        foreach (var (label, categories) in Groups)
        {
            ToggleButton chip = AddChip(label);
            chip.Click += (_, _) =>
            {
                _allChip.IsChecked = !_chips.Any(c => c.Chip.IsChecked == true);
                Rebuild();
            };
            _chips.Add((chip, categories));
        }
        _ready = true;

        // X only hides (and remembers it); it is closed for good together with the main window
        Closing += (_, e) =>
        {
            if (_discarded || DebugLog.ShouldReallyClose) return;
            e.Cancel = true;
            DebugSettings.Update(s => s.ShowWindow = false);
        };
        DebugLog.LineAdded += OnLine;
        Accent.Instance.PropertyChanged += OnAccent;  // lines remember their brushes
        Closed += (_, _) =>
        {
            DebugLog.LineAdded -= OnLine;
            Accent.Instance.PropertyChanged -= OnAccent;
            _flush?.Stop();
            _infoTimer?.Stop();
        };
        _flush = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _flush.Tick += (_, _) => Flush();
        _flush.Start();
        _infoTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _infoTimer.Tick += (_, _) =>
        {
            if (_minimized) return;
            if (_recolor)
            {
                _recolor = false;
                Rebuild();
            }
            bool lostTopmost = DebugSettings.Current.AlwaysOnTop && !Topmost;
            if (lostTopmost) Topmost = true;
            UpdateInfo();
        };
        _infoTimer.Start();
        ApplySettings();
        UpdateInfo();
        Rebuild();
        WireDebugMotion();  // DebugWindow.Motion.cs
    }

    private bool _recolor;

    /// <summary>New accent color: rebuild the lines once, while dragging in the color picker only after a short pause.</summary>
    private void OnAccent(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => _recolor = true;

    private ToggleButton AddChip(string text)
    {
        var chip = new ToggleButton { Content = text, Style = (Style)FindResource("FilterChip") };
        ChipPanel.Children.Add(chip);
        return chip;
    }

    /// <summary>Applies opacity, font, foreground and switches from the settings (without writing them back).</summary>
    public void ApplySettings()
    {
        DebugSettings s = DebugSettings.Current;
        _applying = true;
        try
        {
            Topmost = s.AlwaysOnTop;
            ShowInTaskbar = !s.AlwaysOnTop || _minimized;  // not always on top or minimized: taskbar button, so the window is never lost
            ApplyOpacity(s.Opacity);
            AutoScrollCheck.IsChecked = s.AutoScroll;
            if (Math.Abs(LogList.FontSize - s.FontSize) > 0.1)
            {
                LogList.FontSize = s.FontSize;
                Rebuild();  // the column widths depend on the font size
            }
            LoggingCheck.IsChecked = s.Enabled;
            TopmostCheck.IsChecked = s.AlwaysOnTop;
            RaiseCheck.IsChecked = s.RaiseOnStart;
            OpacitySlider.Value = s.Opacity;

            // Running = red field, off = gray. Only brushes from the resources, no color copies.
            StatePill.Background = Res(s.Enabled ? "LiveBrush" : "ControlBrush");
            StateDot.Fill = s.Enabled ? Brushes.White : Res("MutedBrush");
            StateText.Foreground = s.Enabled ? Brushes.White : Res("MutedBrush");
            StateText.Text = s.Enabled ? L.T("Protokollierung läuft") : L.T("Protokollierung aus");
            UpdateEmptyText();
        }
        finally
        {
            _applying = false;
        }
    }

    // Window opacity via a layered window (WPF Window.Opacity only works with AllowsTransparency, which allows no window frame)
    private const int GwlExStyle = -20;
    private const int WsExLayered = 0x80000;
    private const uint LwaAlpha = 0x2;

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint colorKey, byte alpha, uint flags);

    private const int WmStyleChanging = 0x7C;

    private int _wantedOpacity = 100;
    private bool _layered;

    /// <summary>Shows a not yet saved opacity in the open debug window (slider on the settings page).</summary>
    public static void PreviewOpacity(int percent)
    {
        if (Application.Current.Windows.OfType<DebugWindow>().FirstOrDefault() is not { } window) return;
        bool wasApplying = window._applying;
        window._applying = true;  // the slider only follows and does not save
        window.OpacitySlider.Value = percent;
        window._applying = wasApplying;
        window.ApplyOpacity(percent);
    }

    // WPF removes WS_EX_LAYERED again on every style change as long as AllowsTransparency is off.
    // So the style is added here and the message is not passed on to WPF.
    private IntPtr KeepLayered(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WmStyleChanging || !_layered || unchecked((int)wParam.ToInt64()) != GwlExStyle) return IntPtr.Zero;
        const int styleNew = 4;  // STYLESTRUCT { styleOld, styleNew }
        int style = System.Runtime.InteropServices.Marshal.ReadInt32(lParam, styleNew);
        System.Runtime.InteropServices.Marshal.WriteInt32(lParam, styleNew, style | WsExLayered);
        handled = true;
        return IntPtr.Zero;
    }

    private void ApplyOpacity(int percent)
    {
        _wantedOpacity = percent;
        _layered |= percent < 100;
        if (!_layered) return;  // never was translucent: leave a normal window
        IntPtr handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero) return;  // done later in OnSourceInitialized
        long style = GetWindowLongPtr(handle, GwlExStyle).ToInt64();
        SetWindowLongPtr(handle, GwlExStyle, new IntPtr(style | WsExLayered));
        SetLayeredWindowAttributes(handle, 0, (byte)Math.Clamp(percent * 255 / 100, 40, 255), LwaAlpha);
    }

    private bool _discarded;

    /// <summary>Closes the hidden window for good. The next one is new and back at the home position, wherever this one was dragged, maximized or minimized.</summary>
    public void Discard()
    {
        _discarded = true;
        Close();
    }

    // ---- Foreground behavior ----

    /// <summary>Brings the window to the front once (briefly on top, then as set again) without stealing the focus.</summary>
    public void RaiseToFront()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Topmost = true;
        Topmost = DebugSettings.Current.AlwaysOnTop;
        DebugLog.Write("WINDOW", $"Debug window brought to front (always on top: {DebugSettings.Current.AlwaysOnTop})");
    }

    protected override void OnContentRendered(EventArgs e)
    {
        base.OnContentRendered(e);
        if (DebugSettings.Current.RaiseOnStart || DebugSettings.Current.AlwaysOnTop) RaiseToFront();
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        bool maximized = WindowState == WindowState.Maximized;
        MaximizeButton.Content = maximized ? "\uE923" : "\uE922";
        MaximizeButton.ToolTip = maximized ? L.T("Verkleinern") : L.T("Maximieren");
        // Maximized windows with a custom title bar extend beyond the screen by the frame width
        Root.Margin = new Thickness(maximized ? 8 : 0);
        if (WindowState == WindowState.Minimized)
        {
            // always on top: minimize only via its own button (like Task Manager in "Always on top" mode)
            if (DebugSettings.Current.AlwaysOnTop && !_minimized) WindowState = WindowState.Normal;
            return;
        }
        if (!_minimized) return;
        _minimized = false;
        ShowInTaskbar = !DebugSettings.Current.AlwaysOnTop;
        Rebuild();  // what was added meanwhile
        UpdateInfo();
    }

    protected override void OnDeactivated(EventArgs e)
    {
        base.OnDeactivated(e);
        // Windows can lose the topmost property after switching to other fullscreen/topmost windows: set it again
        if (DebugSettings.Current.AlwaysOnTop && !_minimized)
        {
            Topmost = false;
            Topmost = true;
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        System.Windows.Interop.HwndSource.FromHwnd(new System.Windows.Interop.WindowInteropHelper(this).Handle)?.AddHook(KeepLayered);
        ApplyOpacity(_wantedOpacity);
    }

    // ---- Controls ----

    private void Push(Action<DebugSettings> change)
    {
        if (_applying || !_ready) return;
        DebugSettings.Update(change);
    }

    private void OnSettingClick(object sender, RoutedEventArgs e) => Push(s =>
    {
        s.Enabled = LoggingCheck.IsChecked == true;
        s.AlwaysOnTop = TopmostCheck.IsChecked == true;
        s.RaiseOnStart = RaiseCheck.IsChecked == true;
        s.AutoScroll = AutoScrollCheck.IsChecked == true;
    });

    private void OnOpacityChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => Push(s => s.Opacity = (int)OpacitySlider.Value);

    private void OnFontSmaller(object sender, RoutedEventArgs e) => Push(s => s.FontSize = Math.Max(9, s.FontSize - 1));

    private void OnFontLarger(object sender, RoutedEventArgs e) => Push(s => s.FontSize = Math.Min(20, s.FontSize + 1));

    private void OnHide(object sender, RoutedEventArgs e) => Close();

    private void OnMinimize(object sender, RoutedEventArgs e)
    {
        _minimized = true;
        ShowInTaskbar = true;  // before minimizing, otherwise only a remnant would stay at the screen edge
        _beforeMinimize = WindowState;
        WindowState = WindowState.Minimized;
    }

    private WindowState _beforeMinimize;

    /// <summary>Brings back the minimized window, for example when it is switched on again in the settings.</summary>
    public void RestoreIfMinimized()
    {
        if (WindowState == WindowState.Minimized) WindowState = _beforeMinimize;
    }

    private void OnMaximize(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnClear(object sender, RoutedEventArgs e)
    {
        if (MainWindow.ConfirmClearLog(this)) Rebuild();
    }

    private void OnDump(object sender, RoutedEventArgs e)
    {
        if (Application.Current.MainWindow is { } main) DebugLog.DumpLayout("Main window complete", main, 14, 700);
    }

    private void OnShowFile(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{DebugLog.FilePath}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            DebugLog.Write("ERROR", "Explorer: " + DebugLog.Msg(ex));
        }
    }

    private void OnCopyAll(object sender, RoutedEventArgs e) => Copy(DebugLog.Snapshot());

    /// <summary>Ctrl+C copies the selected lines in their order in the log.</summary>
    private void OnLogKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.C || Keyboard.Modifiers != ModifierKeys.Control) return;
        e.Handled = true;
        var selected = new HashSet<object>(LogList.SelectedItems.Cast<object>(), ReferenceEqualityComparer.Instance);
        if (selected.Count > 0) Copy(_rows.Where(selected.Contains).Select(r => r.Line));
    }

    private static void Copy(IEnumerable<string> lines)
    {
        try
        {
            Clipboard.SetText(string.Join(Environment.NewLine, lines));
        }
        catch (Exception ex)
        {
            DebugLog.Write("ERROR", "Clipboard: " + DebugLog.Msg(ex));
        }
    }

    // ---- Key figures ----

    private void UpdateInfo()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            bool coreRunning = CoreWindow.IsRunning;
            CoreValue.Text = coreRunning ? L.T("läuft") : L.T("läuft nicht");
            CoreValue.Foreground = Res(coreRunning ? "TextBrush" : "DangerHoverBrush");
            UptimeValue.Text = $"{DateTime.Now - DebugLog.Started:hh\\:mm\\:ss}";
            UptimeSub.Text = L.F("seit {0}", Lang.Time(DebugLog.Started));
            MemoryValue.Text = $"{process.WorkingSet64 / 1048576.0:0} MB";
            MemorySub.Text = $"{process.Threads.Count} Threads";
            if (Application.Current.MainWindow is { } main)
            {
                WindowValue.Text = $"{main.ActualWidth:0}×{main.ActualHeight:0}";
                WindowSub.Text = L.F("Skalierung {0:0} %", VisualTreeHelper.GetDpi(main).DpiScaleX * 100);
            }

            string folder = DebugLog.OutputFolder;
            if (folder.Length > 0 && (_fileCount < 0 || _infoTick % 5 == 0)) ReadFolder(folder);
            if (_fileCount >= 0)
            {
                FolderValue.Text = L.F(_fileCount == 1 ? "{0} Datei" : "{0} Dateien", _fileCount);
                FolderSub.Text = _freeSpace;
            }
            int errors = DebugLog.ErrorCount;
            LinesValue.Text = $"{DebugLog.LineCount:N0}";
            LinesSub.Text = errors == 0 ? L.T("keine Fehler") : L.F("{0} Fehler", errors);
            LinesSub.Foreground = Res(errors > 0 ? "DangerHoverBrush" : "MutedBrush");
            _infoTick++;
        }
        catch (Exception ex)
        {
            CoreSub.Text = ex.Message;
        }
    }

    private void ReadFolder(string folder)
    {
        try
        {
            _fileCount = Directory.Exists(folder) ? Directory.EnumerateFiles(folder).Count() : 0;
            string? drive = Path.GetPathRoot(folder);
            _freeSpace = string.IsNullOrEmpty(drive) ? "" : L.F("{0:0} GB frei", new DriveInfo(drive).AvailableFreeSpace / 1073741824.0);
        }
        catch
        {
            _fileCount = Math.Max(0, _fileCount);  // folder or drive currently not reachable
            _freeSpace = "";
        }
    }

    // ---- Log lines ----

    private void OnLine(string line) => _pending.Enqueue(line);

    /// <summary>Category of a line ("HH:mm:ss.fff T1  [CLICK ] …").</summary>
    private static string CategoryOf(string line)
    {
        int open = line.IndexOf('[');
        int close = open >= 0 ? line.IndexOf(']', open) : -1;
        return open >= 0 && close > open ? DebugLog.Canonical(line.Substring(open + 1, close - open - 1).Trim()) : "";
    }

    private bool Matches(string line)
    {
        if (FilterBox.Text.Length > 0 && !line.Contains(FilterBox.Text, StringComparison.OrdinalIgnoreCase)) return false;
        if (_allChip.IsChecked == true) return true;
        string category = CategoryOf(line);
        return _chips.Any(c => c.Chip.IsChecked == true && c.Categories.Contains(category));
    }

    /// <summary>Splits a line into time, category and text and colors it by its kind.</summary>
    private LogRow MakeRow(string line)
    {
        string category = CategoryOf(line);
        int close = category.Length > 0 ? line.IndexOf(']') : -1;
        string head = close > 0 ? line[..line.IndexOf('[')].TrimEnd() : "";
        string text = (close > 0 ? line[(close + 1)..] : line).TrimEnd();
        if (text.StartsWith(' ')) text = text[1..];  // further spaces are indentation

        bool isError = category is "ERROR" or "EXCEPT" or "STACK" or "CRASH";
        bool isWarn = category is "HANG" or "BINDING" or "WARN";
        bool isQuiet = category is "HOVER" or "SCROLL" or "FOCUS" or "STATUS";
        bool isSystem = category is "START" or "SYSTEM" or "END" or "CORE";
        Brush body = Res(isError ? "DangerHoverBrush" : isWarn ? "AccentBrush" : isQuiet || isSystem ? "MutedBrush" : "TextBrush");
        Brush accent = Res(isError ? "DangerHoverBrush" : isWarn ? "AccentBrush" : isQuiet ? "MutedBrush" : "TextBrush");
        double character = LogList.FontSize * 0.6;  // character width of the monospace font
        return new LogRow(line, head, category, text, accent, body, isError ? Res("DangerSoftBrush") : Brushes.Transparent,
                          Math.Ceiling(character * 17), Math.Ceiling(character * 10));
    }

    private void Flush()
    {
        if (_minimized)
        {
            _pending.Clear();  // draw nothing while minimized; Rebuild catches everything up
            return;
        }
        if (_pending.IsEmpty) return;
        bool added = false;
        int newRows = 0;
        while (_pending.TryDequeue(out string? line))
        {
            if (!Matches(line)) continue;
            _rows.Add(MakeRow(line));
            added = true;
            newRows++;
        }
        if (!added) return;
        if (_rows.Count > 6000) Rebuild();  // keep the display small (the file contains everything)
        else { ScrollToEnd(); AnimateNewRows(newRows); }
        UpdateEmptyText();
    }

    private void ScrollToEnd()
    {
        if (AutoScrollCheck.IsChecked == true && _rows.Count > 0) LogList.ScrollIntoView(_rows[^1]);
    }

    private void OnFilterChanged(object sender, TextChangedEventArgs e)
    {
        if (!_ready) return;
        FilterHint.Visibility = FilterBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Rebuild();
    }

    private void Rebuild()
    {
        while (_pending.TryDequeue(out _)) { }
        _rows = new ObservableCollection<LogRow>(DebugLog.Snapshot().Where(Matches).TakeLast(4000).Select(MakeRow));
        LogList.ItemsSource = _rows;
        ScrollToEnd();
        UpdateEmptyText();
        AnimateListChange();
    }

    private void UpdateEmptyText()
    {
        EmptyText.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyText.Text = !DebugSettings.Current.Enabled ? L.T("Die Protokollierung ist ausgeschaltet.\nMit „Protokollieren“ unten links schaltest du sie ein.")
            : _allChip.IsChecked == true && FilterBox.Text.Length == 0 ? L.T("Noch keine Einträge.") : L.T("Keine Zeilen für diese Auswahl.");
    }
}
