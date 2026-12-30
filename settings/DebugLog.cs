// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace WrenClip.Settings;

/// <summary>
/// Complete debug log of the GUI, separate from the normal core log (wrenclip.log).
/// File: %LOCALAPPDATA%\WrenClip\logs\wrenclip-debug.log (the previous run is kept as wrenclip-debug.prev.log).
/// It is shown in the DebugWindow (off by default). Logged are: system data, window sizes, all mouse clicks
/// and control keys (text fields only with their length), selection changes, dialogs with layout sizes, folder/file events and the lines of the core log.
/// Starting with "--no-debug" suppresses the window (the file is still written).
/// </summary>
/// <summary>Settings of the debug log (section "debug"). Changes take effect immediately.</summary>
internal sealed class DebugSettings
{
    public bool Enabled = true;       // logging as a whole
    public bool ShowWindow = false;   // show debug window
    public bool AlwaysOnTop = true;   // always on top (like Task Manager)
    public bool RaiseOnStart = true;  // bring to front at startup, never minimized
    public int Opacity = 100;         // 30 … 100
    public int FontSize = 12;         // 9 … 20
    public bool AutoScroll = true;
    public bool LogInput = true;      // clicks, keys, selection, switches, sliders, text fields
    public bool LogLayout = true;     // window/dialog sizes and layout dumps
    public bool LogCore = true;       // lines of the core log
    public bool LogFiles = true;      // file events (output folder, configuration)
    public bool WriteFile = true;     // write wrenclip-debug.log
    public bool TestTab;              // "Testing" page in the settings, only with DebugMode

    public static DebugSettings Current { get; private set; } = new();

    /// <summary>Raised after every change (always on the UI thread).</summary>
    public static event Action? Changed;

    public static DebugSettings From(JsonObject section) => new()
    {
        Enabled = section.Get("enabled", true),
        ShowWindow = section.Get("showWindow", false),
        AlwaysOnTop = section.Get("alwaysOnTop", true),
        RaiseOnStart = section.Get("raiseOnStart", true),
        Opacity = Math.Clamp(section.Get("opacity", 100), 30, 100),
        FontSize = Math.Clamp(section.Get("fontSize", 12), 9, 20),
        AutoScroll = section.Get("autoScroll", true),
        LogInput = section.Get("logInput", true),
        LogLayout = section.Get("logLayout", true),
        LogCore = section.Get("logCore", true),
        LogFiles = section.Get("logFiles", true),
        WriteFile = section.Get("writeFile", true),
        TestTab = section.Get("testTab", false),
    };

    public void WriteTo(JsonObject section)
    {
        section["enabled"] = Enabled;
        section["showWindow"] = ShowWindow;
        section["alwaysOnTop"] = AlwaysOnTop;
        section["raiseOnStart"] = RaiseOnStart;
        section["opacity"] = Opacity;
        section["fontSize"] = FontSize;
        section["autoScroll"] = AutoScroll;
        section["testTab"] = TestTab;
        section["logInput"] = LogInput;
        section["logLayout"] = LogLayout;
        section["logCore"] = LogCore;
        section["logFiles"] = LogFiles;
        section["writeFile"] = WriteFile;
    }

    /// <summary>At startup: read settings (error → default values).</summary>
    public static void LoadFromFile()
    {
        try
        {
            Current = From(Core.LoadConfig().Section("debug"));
        }
        catch
        {
            Current = new DebugSettings();
        }
    }

    /// <summary>Applies settings without saving (the settings page saves itself).</summary>
    public static void Apply(DebugSettings settings)
    {
        Current = settings;
        Changed?.Invoke();
    }

    /// <summary>Changes a setting (e.g. in the debug window), saves only the "debug" section and takes effect immediately.</summary>
    public static void Update(Action<DebugSettings> change)
    {
        DebugSettings copy = From(ToJson(Current));
        change(copy);
        try
        {
            JsonObject config = Core.LoadConfig();
            copy.WriteTo(config.Section("debug"));
            Core.SaveConfig(config);
        }
        catch (Exception ex)
        {
            DebugLog.Write("ERROR", "Debug settings could not be saved: " + DebugLog.Msg(ex));
        }
        Apply(copy);
    }

    private static JsonObject ToJson(DebugSettings settings)
    {
        var json = new JsonObject();
        settings.WriteTo(json);
        return json;
    }
}

internal static class DebugLog
{
    private static int _errorCount;
    private static readonly DateTime StartedAt = DateTime.Now;
    public static int ErrorCount => _errorCount;
    public static int LineCount { get { lock (Gate) return Lines.Count; } }
    public static DateTime Started => StartedAt;
    public static string OutputFolder { get; private set; } = "";

    private static DebugWindow? _window;
    private static bool _shuttingDown;

    /// <summary>Does the category belong to a disabled group?</summary>
    private static bool IsAllowed(string category)
    {
        DebugSettings s = DebugSettings.Current;
        if (!s.Enabled) return false;
        return category switch
        {
            "CLICK" or "KEY" or "SELECT" or "TOGGLE" or "SLIDER" or "TEXT" or "MENU" or "MOUSE" or "FOCUS" or "HOVER" or "SCROLL" or "CMD" or "DRAG" or "POPUP" => s.LogInput,
            "LAYOUT" or "WINDOW" => s.LogLayout,
            "CORE" => s.LogCore,
            "FILE" or "CONFIG" or "CRASH" => s.LogFiles,
            _ => true,  // startup, system, errors, dialogs, actions always
        };
    }

    private static readonly Dictionary<string, string> OldNames = new()
    {
        ["KLICK"] = "CLICK", ["TASTE"] = "KEY", ["AUSWAHL"] = "SELECT", ["SCHALT"] = "TOGGLE", ["REGLER"] = "SLIDER", ["MENÜ"] = "MENU", ["MAUS"] = "MOUSE",
        ["FOKUS"] = "FOCUS", ["FENSTER"] = "WINDOW", ["KERN"] = "CORE", ["DATEI"] = "FILE", ["KONFIG"] = "CONFIG", ["ABSTURZ"] = "CRASH", ["FEHLER"] = "ERROR",
        ["AKTION"] = "ACTION", ["ANSICHT"] = "VIEW", ["HARDWR"] = "DEVICE", ["WARNUNG"] = "WARN", ["PROZESS"] = "PROCESS", ["SPRACHE"] = "LANG", ["SCHRIFT"] = "FONT",
        ["NETZ"] = "NET", ["ENDE"] = "END", ["HÄNGER"] = "HANG", ["BINDUNG"] = "BINDING", ["AUSNAHM"] = "EXCEPT", ["GALERIE"] = "GALLERY",
    };

    /// <summary>Category in today's English spelling (old German names from earlier log files are converted).</summary>
    public static string Canonical(string category) => OldNames.GetValueOrDefault(category, category);

    private static readonly object Gate = new();
    private static readonly List<string> Lines = new();
    private static StreamWriter? _file;
    private static bool _started;
    private static Window? _main;

    /// <summary>Called for every new line (can come from any thread).</summary>
    public static event Action<string>? LineAdded;

    public static string FilePath => Path.Combine(Core.LocalDir, "logs", "wrenclip-debug.log");

    /// <summary>Interpolated texts are formatted with the invariant culture: log lines are always English, numbers too (0.5 instead of 0,5).</summary>
    public static void Write(string category, LogText message) => Write(category, message.ToStringAndClear());

    public static void Write(string category, string message)
    {
        if (category == "UPDATE") UpdateLog.Write(HideProfile(OneLine(message)));
        if (!IsAllowed(category)) return;
        // One message, one line. Only the tree views (LAYOUT) are meant to be multi-line
        if (category != "LAYOUT") message = OneLine(message);
        if (category is "CRASH" or "EXCEPT") message = $"settings {AppInfo.Version}: {message}";  // crash lines state the version
        Add(category, message);
    }

    private static string OneLine(string text) => text.AsSpan().IndexOfAny('\r', '\n') < 0 ? text
        : string.Join(" | ", text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    /// <summary>First line of every log, regardless of the filters.</summary>
    private static void WriteHeader()
    {
        string driver = AppInfo.Installed().Driver;
        Add("START", $"WrenClip {AppInfo.Version} (build {AppInfo.BuildDate}), {AppInfo.WindowsName} build {AppInfo.WindowsBuild}, PawnIO {(driver.Length > 0 ? driver : "not installed")}");
    }

    private static void Add(string category, string message)
    {
        message = HideProfile(message);
        if (category == "ERROR") Interlocked.Increment(ref _errorCount);
        string line = $"{DateTime.Now:HH:mm:ss.fff} T{Environment.CurrentManagedThreadId,-2} [{category,-7}] {message}";
        lock (Gate)
        {
            Lines.Add(line);
            if (Lines.Count > 100000) Lines.RemoveRange(0, 10000);
            try
            {
                if (DebugSettings.Current.WriteFile) _file?.WriteLine(line);
            }
            catch
            {
                // log file not writable: the display in the window keeps working
            }
        }
        LineAdded?.Invoke(line);
    }

    private static readonly string Profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>Replaces the user folder so that the Windows user name does not appear in the log (also in JSON notation with \\).</summary>
    private static string HideProfile(string text) => Profile.Length == 0 ? text :
        text.Replace(Profile, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase)
            .Replace(Profile.Replace("\\", "\\\\"), "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int FormatMessageW(int flags, IntPtr source, int messageId, int languageId, StringBuilder buffer, int size, IntPtr arguments);

    /// <summary>Windows system text for an error code, always in English (en-US); empty if there is none.</summary>
    private static string EnglishSystemText(int code)
    {
        try
        {
            var sb = new StringBuilder(512);
            int n = FormatMessageW(0x1000 | 0x200, IntPtr.Zero, code, 0x0409, sb, sb.Capacity, IntPtr.Zero);  // FROM_SYSTEM | IGNORE_INSERTS
            return n > 0 ? sb.ToString().Trim() : "";
        }
        catch
        {
            return "";
        }
    }

    /// <summary>Text of an exception for the log, always English: system errors (Win32, COM, IOException) with the en-US system text, without one only with the code.</summary>
    public static string Msg(Exception ex)
    {
        // Its text repeats the one of the cause in the language of Windows
        if (ex is System.Net.Http.HttpRequestException http)
            return http.HttpRequestError + (http.StatusCode is { } status ? $", status {(int)status}" : "") + (http.InnerException is { } cause ? ", " + Msg(cause) : "");
        bool system = ex is System.ComponentModel.Win32Exception or System.Runtime.InteropServices.COMException || ex.GetType() == typeof(IOException);
        if (!system) return ex.Message;  // .NET's own texts are English
        int hr = ex.HResult;
        int code = ex is System.ComponentModel.Win32Exception win32 ? win32.NativeErrorCode : (hr & unchecked((int)0xFFFF0000)) == unchecked((int)0x80070000) ? hr & 0xFFFF : 0;
        string text = EnglishSystemText(code != 0 ? code : hr);
        string detail = code != 0 ? $"Win32 error {code} (0x{(uint)hr:X8})" : $"HResult 0x{(uint)hr:X8}";
        return text.Length > 0 ? $"{text} ({detail})" : $"{ex.GetType().Name}, {detail}";
    }

    public static string[] Snapshot()
    {
        lock (Gate) return Lines.ToArray();
    }

    /// <summary>The last lines, without copying the whole log.</summary>
    public static string[] Tail(int count)
    {
        lock (Gate)
        {
            int start = Math.Max(0, Lines.Count - count);
            return Lines.GetRange(start, Lines.Count - start).ToArray();
        }
    }

    public static void Clear()
    {
        lock (Gate) Lines.Clear();
        WriteHeader();
    }

    // ------------------------------------------------------------------ Startup

    /// <summary>Global error handlers and input hooks; call very early (App.OnStartup).</summary>
    public static void Initialize(Application app)
    {
        if (_started) return;
        _started = true;
        DebugSettings.LoadFromFile();
        try
        {
            string dir = Path.GetDirectoryName(FilePath)!;
            Directory.CreateDirectory(dir);
            string previous = Path.Combine(dir, "wrenclip-debug.prev.log");
            KeepCrashedLog(dir);
            if (File.Exists(FilePath)) File.Move(FilePath, previous, overwrite: true);
            _file = new StreamWriter(new FileStream(FilePath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false)) { AutoFlush = true };
        }
        catch
        {
            _file = null;
        }

        WriteHeader();
        DebugMode.Read();
        Write("START", $"WrenClip GUI started, process {Environment.ProcessId}, arguments: {string.Join(' ', Environment.GetCommandLineArgs().Skip(1))}");
        app.DispatcherUnhandledException += (_, e) => WriteException("ERROR", e.Exception, $"settings {AppInfo.Version}: Unhandled UI exception: ");
        AppDomain.CurrentDomain.UnhandledException += (_, e) => { if (e.ExceptionObject is Exception unhandled) WriteException("ERROR", unhandled, $"settings {AppInfo.Version}: Unhandled exception: "); else Write("ERROR", $"settings {AppInfo.Version}: Unhandled exception: {e.ExceptionObject}"); };
        TaskScheduler.UnobservedTaskException += (_, e) => WriteException("ERROR", e.Exception, $"settings {AppInfo.Version}: Unobserved task exception: ");
        app.Exit += (_, e) => Write("END", $"GUI exited, exit code {e.ApplicationExitCode}");
        LogSystem();
        RegisterInputHooks();
        RegisterExtendedHooks(app);
        RegisterMoreDiagnostics(app);
    }

    /// <summary>
    /// If the last run ended with a crash, its log is kept as wrenclip-debug.crash.log. Otherwise it would be overwritten after two
    /// more starts, and a memory dump alone does not show what happened last.
    /// </summary>
    private static void KeepCrashedLog(string dir)
    {
        try
        {
            var last = new FileInfo(FilePath);
            string dumps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CrashDumps");
            if (!last.Exists || !Directory.Exists(dumps)) return;
            // Windows writes the dump shortly after the last log line
            bool crashed = Directory.EnumerateFiles(dumps, "wrenclip*.dmp").Select(File.GetLastWriteTimeUtc)
                                    .Any(at => at > last.LastWriteTimeUtc.AddSeconds(-30) && at < last.LastWriteTimeUtc.AddMinutes(2));
            if (crashed) last.CopyTo(Path.Combine(dir, "wrenclip-debug.crash.log"), overwrite: true);
        }
        catch
        {
            // carry on without a copy: the log must never prevent the start
        }
    }

    /// <summary>Shows the debug window and starts monitoring (main window must already exist).</summary>
    public static void Attach(Window main)
    {
        _main = main;
        main.SizeChanged += (_, e) => Debounce("size", () => Write("WINDOW", $"Size {e.NewSize.Width:0}x{e.NewSize.Height:0} (before {e.PreviousSize.Width:0}x{e.PreviousSize.Height:0}), state {main.WindowState}"));
        main.LocationChanged += (_, _) => Debounce("loc", () => Write("WINDOW", $"Position {main.Left:0}, {main.Top:0}"));
        main.StateChanged += (_, _) => Write("WINDOW", $"State: {main.WindowState}");
        main.Activated += (_, _) => Write("WINDOW", "Main window activated");
        main.Deactivated += (_, _) => Write("WINDOW", "Main window deactivated");
        main.DpiChanged += (_, e) => Write("WINDOW", $"DPI changed: {e.OldDpi.DpiScaleX:0.00} -> {e.NewDpi.DpiScaleX:0.00}");
        main.Closing += (_, e) =>
        {
            if (!e.Cancel) Write("WINDOW", "Main window closing");
        };

        StartCoreTail();
        StartHeartbeat();
        Db.Changed += DiffConfig;
        Db.StartWatching();

        bool noWindow = Environment.GetCommandLineArgs().Any(a => string.Equals(a, "--no-debug", StringComparison.OrdinalIgnoreCase));
        if (noWindow) DebugSettings.Current.ShowWindow = false;
        main.Closed += (_, _) =>
        {
            _shuttingDown = true;
            _window?.Close();
        };
        DebugSettings.Changed += ApplyWindowSettings;
        ApplyWindowSettings();
        Write("START", $"Main window ready: {main.ActualWidth:0}x{main.ActualHeight:0}, DPI factor {VisualTreeHelper.GetDpi(main).DpiScaleX:0.00}");
    }

    private static bool _asleep;
    private static readonly List<DispatcherTimer> Clocks = [];

    /// <summary>The main window is hidden: the debug window goes with it and nothing is measured or read.</summary>
    public static void Sleep(bool on)
    {
        _asleep = on;
        foreach (var timer in Clocks) timer.IsEnabled = !on;
        ApplyWindowSettings();
    }

    /// <summary>Shows/hides the debug window and applies its appearance according to the settings.</summary>
    public static void ApplyWindowSettings()
    {
        DebugSettings s = DebugSettings.Current;
        if (s.ShowWindow && DebugMode.On && !_shuttingDown && !_asleep)
        {
            if (_window is { IsVisible: false })
            {
                _window.Discard();
                _window = null;
            }
            _window ??= new DebugWindow();
            _window.ApplySettings();
            if (!_window.IsVisible)
            {
                _window.Show();
                _window.RestoreIfMinimized();
            }
        }
        else _window?.Hide();
    }

    /// <summary>Called by the debug window: closing (X) only hides it and remembers that in the settings.</summary>
    public static bool ShouldReallyClose => _shuttingDown;

    private static void LogSystem()
    {
        Write("SYSTEM", $"{Environment.OSVersion} · .NET {Environment.Version} · 64-Bit: {Environment.Is64BitProcess} · culture {System.Globalization.CultureInfo.CurrentUICulture.Name}");
        Write("SYSTEM", $"Primary screen {SystemParameters.PrimaryScreenWidth:0}x{SystemParameters.PrimaryScreenHeight:0} (DIU), work area {SystemParameters.WorkArea.Width:0}x{SystemParameters.WorkArea.Height:0}, animations: {SystemParameters.ClientAreaAnimation}");
        Write("SYSTEM", $"Database: {Core.DatabaseFile} (exists: {File.Exists(Core.DatabaseFile)}), core log: {Core.LogFile} (exists: {File.Exists(Core.LogFile)})");
        // Fonts: missing fonts are the most common cause of squares instead of text
        string[] fonts = { "Segoe UI", "Segoe UI Variable Text", "Segoe Fluent Icons", "Segoe MDL2 Assets", "Consolas" };
        var installed = new HashSet<string>(Fonts.SystemFontFamilies.Select(f => f.Source), StringComparer.OrdinalIgnoreCase);
        Write("SYSTEM", "Fonts: " + string.Join(", ", fonts.Select(f => $"{f}={(installed.Contains(f) ? "yes" : "NO")}")));
        Write("SYSTEM", $"Processors {Environment.ProcessorCount}, render tier {System.Windows.Media.RenderCapability.Tier >> 16}, virtual screen {SystemParameters.VirtualScreenWidth:0}x{SystemParameters.VirtualScreenHeight:0}, high contrast {SystemParameters.HighContrast}, path {Environment.ProcessPath}");
        Write("SYSTEM", $"Working directory {Environment.CurrentDirectory}, runtime {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}");
        Write("SYSTEM", $"System font (messages): {SystemFonts.MessageFontFamily.Source} {SystemFonts.MessageFontSize:0.#}");
    }

    /// <summary>Reports characters of a text that the font cannot display (would appear as a square).</summary>
    public static void CheckGlyphs(string context, string text, string fontName = "Segoe UI")
    {
        try
        {
            var typeface = new Typeface(fontName);
            if (!typeface.TryGetGlyphTypeface(out GlyphTypeface? glyphs))
            {
                Write("FONT", $"{context}: font \"{fontName}\" cannot be loaded");
                return;
            }
            var missing = text.Where(c => !char.IsControl(c) && !glyphs.CharacterToGlyphMap.ContainsKey(c)).Distinct().ToList();
            if (missing.Count > 0)
                Write("FONT", $"{context}: missing characters in {fontName}: " + string.Join(' ', missing.Select(c => $"U+{(int)c:X4}")));
        }
        catch (Exception ex)
        {
            Write("FONT", $"{context}: check failed: {DebugLog.Msg(ex)}");
        }
    }

    // ------------------------------------------------------------------ Input hooks

    private static readonly Dictionary<string, DispatcherTimer> Debouncers = new();

    private static void Debounce(string key, Action action)
    {
        if (!Debouncers.TryGetValue(key, out var timer))
        {
            timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                if (timer.Tag is Action latest) latest();
            };
            Debouncers[key] = timer;
        }
        // in each case run the action passed last
        timer.Tag = action;
        timer.Stop();
        timer.Start();
    }

    private static bool IsOwnWindow(object? source) =>
        source is DependencyObject d && Window.GetWindow(d) is DebugWindow;

    /// <summary>Key that types a character in a text field; such keys are never logged. Shift and AltGr (Ctrl+Alt) type, Ctrl or Alt alone don't.</summary>
    private static bool IsTyping(object source, Key key, bool ignoreModifiers)
    {
        if (source is not TextBoxBase || source is HotkeyBox) return false;
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0, alt = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;
        if (!ignoreModifiers && ctrl != alt) return false;
        return key is >= Key.A and <= Key.Z or >= Key.D0 and <= Key.D9 or >= Key.NumPad0 and <= Key.Divide or Key.Space
            or >= Key.Oem1 and <= Key.Oem3 or >= Key.Oem4 and <= Key.Oem102 or Key.ImeProcessed or Key.DeadCharProcessed;
    }

    private static void RegisterInputHooks()
    {
        EventManager.RegisterClassHandler(typeof(UIElement), UIElement.PreviewMouseDownEvent, new MouseButtonEventHandler((s, e) =>
        {
            if (IsOwnWindow(s)) return;
            string where = "";
            if (s is IInputElement element && _main != null)
            {
                try
                {
                    Point p = e.GetPosition(_main);
                    where = $" at {p.X:0}, {p.Y:0}";
                }
                catch
                {
                    // position cannot be determined
                }
            }
            if (e.OriginalSource == s) Write("CLICK", $"{e.ChangedButton} {Describe(e.OriginalSource as DependencyObject)}{where}");
        }), true);

        EventManager.RegisterClassHandler(typeof(UIElement), UIElement.PreviewKeyDownEvent, new KeyEventHandler((s, e) =>
        {
            if (IsOwnWindow(s) || e.OriginalSource != s) return;
            if (s is PasswordBox) return;  // never log secrets
            Key key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (IsTyping(s, key, ignoreModifiers: false)) return;
            Write("KEY", $"{Keyboard.Modifiers}+{key} in {Describe(s as DependencyObject)}");
        }), true);

        EventManager.RegisterClassHandler(typeof(Selector), Selector.SelectionChangedEvent, new SelectionChangedEventHandler((s, e) =>
        {
            if (!ReferenceEquals(e.OriginalSource, s) || IsOwnWindow(s)) return;
            string added = string.Join(", ", e.AddedItems.Cast<object>().Select(ItemText));
            Write("SELECT", $"{Describe(s as DependencyObject)} -> {added}");
        }), true);

        EventManager.RegisterClassHandler(typeof(ToggleButton), ToggleButton.CheckedEvent, new RoutedEventHandler((s, e) =>
        {
            if (!IsOwnWindow(s)) Write("TOGGLE", $"{Describe(s as DependencyObject)} = on");
        }), true);
        EventManager.RegisterClassHandler(typeof(ToggleButton), ToggleButton.UncheckedEvent, new RoutedEventHandler((s, e) =>
        {
            if (!IsOwnWindow(s)) Write("TOGGLE", $"{Describe(s as DependencyObject)} = off");
        }), true);

        EventManager.RegisterClassHandler(typeof(RangeBase), RangeBase.ValueChangedEvent, new RoutedPropertyChangedEventHandler<double>((s, e) =>
        {
            // Only real user input (dragging/keyboard), not the playback progress display
            if (s is RangeBase range && !IsOwnWindow(s) && (range.IsMouseCaptureWithin || range.IsKeyboardFocusWithin))
                Write("SLIDER", $"{Describe(s as DependencyObject)} = {e.NewValue:0.##}");
        }), true);

        EventManager.RegisterClassHandler(typeof(TextBox), UIElement.LostKeyboardFocusEvent, new KeyboardFocusChangedEventHandler((s, e) =>
        {
            if (s is TextBox box && !IsOwnWindow(s)) Write("TEXT", $"{Describe(box)} left, length {box.Text.Length}");
        }), true);

        EventManager.RegisterClassHandler(typeof(ContextMenu), ContextMenu.OpenedEvent, new RoutedEventHandler((s, e) =>
        {
            if (s is ContextMenu menu) Write("MENU", $"Context menu opened: {menu.ActualWidth:0}x{menu.ActualHeight:0}, {menu.Items.Count} items");
        }), true);

        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((s, e) =>
        {
            if (s is Window w && w is not DebugWindow)
                Write("WINDOW", $"Window opened: {w.GetType().Name} \"{w.Title}\" {w.ActualWidth:0}x{w.ActualHeight:0} at {w.Left:0}, {w.Top:0}");
        }), true);
    }


    // ------------------------------------------------------------------ Extended hooks (everything else)

    /// <summary>Passes WPF binding errors (wrong paths, missing resources) on to the debug log.</summary>
    private sealed class BindingListener : TraceListener
    {
        private readonly StringBuilder _buffer = new();
        public override void Write(string? message) => _buffer.Append(message);
        public override void WriteLine(string? message)
        {
            _buffer.Append(message);
            string text = _buffer.ToString();
            _buffer.Clear();
            DebugLog.Write("BINDING", text);
        }
    }

    private static void RegisterExtendedHooks(Application app)
    {
        // binding errors: level "Warning" gives path, target and reason
        try
        {
            PresentationTraceSources.Refresh();
            PresentationTraceSources.DataBindingSource.Listeners.Add(new BindingListener());
            PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Warning;
            PresentationTraceSources.ResourceDictionarySource.Listeners.Add(new BindingListener());
            PresentationTraceSources.ResourceDictionarySource.Switch.Level = SourceLevels.Warning;
        }
        catch (Exception ex)
        {
            Write("ERROR", "Binding trace cannot be enabled: " + DebugLog.Msg(ex));
        }

        // Every exception, handled ones too (first chance), with type, message, HResult, cause and stack
        AppDomain.CurrentDomain.FirstChanceException += (_, e) =>
        {
            if (_inFirstChance) return;  // guard against recursion
            _inFirstChance = true;
            try
            {
                Interlocked.Increment(ref _firstChanceCount);
                WriteException("EXCEPT", e.Exception);
            }
            finally { _inFirstChance = false; }
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Write("END", "Process exiting");
        AppDomain.CurrentDomain.AssemblyLoad += (_, e) => Write("SYSTEM", "Assembly loaded: " + e.LoadedAssembly.GetName().Name);

        // System events
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += (_, _) => Write("SYSTEM", $"Display settings changed: {SystemParameters.PrimaryScreenWidth:0}x{SystemParameters.PrimaryScreenHeight:0}");
        Microsoft.Win32.SystemEvents.PowerModeChanged += (_, e) => Write("SYSTEM", "Power mode: " + e.Mode);
        Microsoft.Win32.SystemEvents.SessionSwitch += (_, e) => Write("SYSTEM", "Session switch: " + e.Reason);
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += (_, e) => Write("SYSTEM", "User preference changed: " + e.Category);

        // Mouse: release, double click, wheel
        EventManager.RegisterClassHandler(typeof(UIElement), UIElement.PreviewMouseUpEvent, new MouseButtonEventHandler((s, e) =>
        {
            if (!IsOwnWindow(s) && e.OriginalSource == s) Write("MOUSE", $"{e.ChangedButton} released on {Describe(e.OriginalSource as DependencyObject)}");
        }), true);
        EventManager.RegisterClassHandler(typeof(UIElement), UIElement.PreviewMouseDownEvent, new MouseButtonEventHandler((s, e) =>
        {
            bool isDouble = e.ClickCount >= 2;
            if (isDouble && !IsOwnWindow(s) && e.OriginalSource == s) Write("MOUSE", $"Multi-click ({e.ClickCount}x) on {Describe(e.OriginalSource as DependencyObject)}");
        }), true);
        EventManager.RegisterClassHandler(typeof(UIElement), UIElement.PreviewMouseWheelEvent, new MouseWheelEventHandler((s, e) =>
        {
            if (!IsOwnWindow(s) && e.OriginalSource == s) Debounce("wheel", () => Write("MOUSE", $"Mouse wheel last {e.Delta} over {Describe(e.OriginalSource as DependencyObject)}"));
        }), true);

        // Keyboard: release and text input (never PasswordBox)
        EventManager.RegisterClassHandler(typeof(UIElement), UIElement.PreviewKeyUpEvent, new KeyEventHandler((s, e) =>
        {
            if (IsOwnWindow(s) || e.OriginalSource != s || s is PasswordBox) return;
            Key key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (!IsTyping(s, key, ignoreModifiers: true)) Write("KEY", $"{key} released");
        }), true);
        EventManager.RegisterClassHandler(typeof(TextBox), TextBoxBase.TextChangedEvent, new TextChangedEventHandler((s, e) =>
        {
            if (s is TextBox box && !IsOwnWindow(s))
                Debounce("text:" + box.GetHashCode(), () => Write("TEXT", $"{Describe(box)} changed, length {box.Text.Length}, caret {box.CaretIndex}"));
        }), true);

        // Focus
        EventManager.RegisterClassHandler(typeof(UIElement), UIElement.GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler((s, e) =>
        {
            if (!IsOwnWindow(s) && e.OriginalSource == s) Write("FOCUS", $"Focus -> {Describe(s as DependencyObject)}");
        }), true);

        // Buttons (Click = executed action), menu items
        EventManager.RegisterClassHandler(typeof(ButtonBase), ButtonBase.ClickEvent, new RoutedEventHandler((s, e) =>
        {
            if (!IsOwnWindow(s)) Write("CMD", $"Click: {Describe(s as DependencyObject)}");
        }), true);
        EventManager.RegisterClassHandler(typeof(MenuItem), MenuItem.ClickEvent, new RoutedEventHandler((s, e) =>
        {
            if (!IsOwnWindow(s)) Write("MENU", $"Menu item: {Describe(s as DependencyObject)}");
        }), true);
        EventManager.RegisterClassHandler(typeof(ContextMenu), ContextMenu.ClosedEvent, new RoutedEventHandler((s, e) => Write("MENU", "Context menu closed")), true);

        // Hover over operable elements (helps with "hover doesn't work" bugs)
        foreach (Type type in new[] { typeof(ButtonBase), typeof(TabItem), typeof(MenuItem), typeof(ListBoxItem), typeof(ComboBoxItem) })
        {
            EventManager.RegisterClassHandler(type, UIElement.MouseEnterEvent, new MouseEventHandler((s, e) =>
            {
                if (!IsOwnWindow(s)) Write("HOVER", $"Mouse over {Describe(s as DependencyObject)}");
            }), true);
        }

        // Drop-down menus, tooltips, popups, expanders
        // DropDownOpened/Closed are not routed events: attach to each ComboBox individually when it loads
        EventManager.RegisterClassHandler(typeof(ComboBox), FrameworkElement.LoadedEvent, new RoutedEventHandler((s, e) =>
        {
            if (s is not ComboBox box || HookedBoxes.TryGetValue(box, out _)) return;
            HookedBoxes.Add(box, box);
            box.DropDownOpened += (_, _) => Write("POPUP", $"Drop-down opened: {Describe(box)}, {box.Items.Count} items");
            box.DropDownClosed += (_, _) => Write("POPUP", $"Drop-down closed: {Describe(box)}");
        }), true);
        EventManager.RegisterClassHandler(typeof(FrameworkElement), FrameworkElement.ToolTipOpeningEvent, new ToolTipEventHandler((s, e) => Write("POPUP", $"Tooltip at {Describe(s as DependencyObject)}")), true);
        EventManager.RegisterClassHandler(typeof(Expander), Expander.ExpandedEvent, new RoutedEventHandler((s, e) => Write("TOGGLE", $"{Describe(s as DependencyObject)} expanded")), true);
        EventManager.RegisterClassHandler(typeof(Expander), Expander.CollapsedEvent, new RoutedEventHandler((s, e) => Write("TOGGLE", $"{Describe(s as DependencyObject)} collapsed")), true);

        // Scrolling (debounced)
        EventManager.RegisterClassHandler(typeof(ScrollViewer), ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((s, e) =>
        {
            if (s is ScrollViewer sv && !IsOwnWindow(s) && e.VerticalChange != 0)
                Debounce("scroll:" + sv.GetHashCode(), () => Write("SCROLL", $"{Describe(sv)} position {sv.VerticalOffset:0}/{sv.ScrollableHeight:0}"));
        }), true);

        // Drag & drop
        EventManager.RegisterClassHandler(typeof(UIElement), UIElement.DropEvent, new DragEventHandler((s, e) =>
        {
            if (!IsOwnWindow(s)) Write("DRAG", $"Drop on {Describe(s as DependencyObject)}, formats: {string.Join(", ", e.Data.GetFormats())}");
        }), true);

        // All windows: size, closing
        // Closed is not a routed event: attach when each window loads
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((s, e) =>
        {
            if (s is Window w && w is not DebugWindow)
                w.Closed += (_, _) => Write("WINDOW", $"Window closed: {w.GetType().Name} \"{w.Title}\"");
        }), true);
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.SizeChangedEvent, new SizeChangedEventHandler((s, e) =>
        {
            if (s is Window w && w is not DebugWindow && !ReferenceEquals(w, _main))
                Debounce("wsize:" + w.GetHashCode(), () => Write("WINDOW", $"{w.GetType().Name} size {e.NewSize.Width:0}x{e.NewSize.Height:0}"));
        }), true);

        // Dispatcher: tasks that are aborted or rejected
        app.Dispatcher.UnhandledExceptionFilter += (_, e) => Write("ERROR", "UI exception (filter): " + DebugLog.Msg(e.Exception));
        Write("START", "Extended hooks active: binding errors, first-chance exceptions, system events, mouse, keyboard, focus, hover, scrolling, popups, drag & drop");
    }

    private static bool _inFirstChance;
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ComboBox, ComboBox> HookedBoxes = new();

    /// <summary>Every 5 s: memory, threads, handles, GC, CPU time. Also reports UI hangs (> 1 s without a response from the UI thread).</summary>
    private static void StartHeartbeat()
    {
        var process = Process.GetCurrentProcess();
        TimeSpan lastCpu = process.TotalProcessorTime;
        DateTime lastTime = DateTime.UtcNow;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        timer.Tick += (_, _) =>
        {
            try
            {
                process.Refresh();
                TimeSpan cpu = process.TotalProcessorTime;
                DateTime now = DateTime.UtcNow;
                double usage = (cpu - lastCpu).TotalSeconds / Math.Max(0.001, (now - lastTime).TotalSeconds) / Environment.ProcessorCount * 100;
                lastCpu = cpu;
                lastTime = now;
                Write("STATUS", $"RAM {process.WorkingSet64 / 1048576} MB, private {process.PrivateMemorySize64 / 1048576} MB, managed {GC.GetTotalMemory(false) / 1048576} MB, threads {process.Threads.Count}, handles {process.HandleCount}, CPU {usage:0.0} %, GC {GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}, lines {LineCount}, errors {ErrorCount}");
                LogRuntimeSample();
            }
            catch
            {
                // process data briefly not readable
            }
        };
        Clocks.Add(timer);
        timer.Start();

        // UI hang watchdog: a background thread posts a task to the UI thread every 500 ms and measures the response time
        Dispatcher ui = Application.Current.Dispatcher;
        var watchdog = new Thread(() =>
        {
            while (!_shuttingDown)
            {
                var sw = Stopwatch.StartNew();
                try
                {
                    ui.Invoke(() => { }, DispatcherPriority.Normal, CancellationToken.None, TimeSpan.FromSeconds(30));
                }
                catch
                {
                    break;
                }
                if (sw.ElapsedMilliseconds > 1000) Write("HANG", $"UI thread did not respond for {sw.ElapsedMilliseconds} ms");
                Thread.Sleep(500);
            }
        }) { IsBackground = true, Name = "WrenClip-Debug-Watchdog" };
        watchdog.Start();
    }


    // ------------------------------------------------------------------ Exceptions, hardware, configuration, processes

    private static long _firstChanceCount;
    private static long _abortedCount;
    private static Dictionary<string, string> _lastConfig = new();

    /// <summary>Writes an exception into one line (type, message, HResult, source, inner exceptions) and the stack with up to 25 calls into a second one (STACK).</summary>
    public static void WriteException(string category, Exception exception, string context = "")
    {
        var text = new StringBuilder(context);
        var stack = new StringBuilder();
        int depth = 0;
        for (Exception? current = exception; current != null && depth < 6; current = current.InnerException, depth++)
        {
            if (depth > 0) text.Append($" <- cause {depth}: ");
            text.Append($"{current.GetType().FullName}: {Msg(current)} (HResult 0x{current.HResult:X8}, source {current.Source})");
            string[] frames = (current.StackTrace ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (frames.Length == 0) continue;
            if (depth > 0) stack.Append(stack.Length > 0 ? " | " : "").Append($"cause {depth}: ");
            stack.AppendJoin(" < ", frames.Take(25).Select(f => f.StartsWith("at ", StringComparison.Ordinal) ? f[3..] : f));
            if (frames.Length > 25) stack.Append($" < ... {frames.Length - 25} more");
        }
        Write(category, text.ToString());
        if (stack.Length > 0) Write("STACK", stack.ToString());
    }

    /// <summary>Hardware and environment once at startup: operating system, CPU, RAM, graphics cards, drives, program files.</summary>
    private static void LogHardware()
    {
        try
        {
            using var windows = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            Write("DEVICE", $"Windows: {windows?.GetValue("ProductName")} {windows?.GetValue("DisplayVersion")} Build {windows?.GetValue("CurrentBuild")}.{windows?.GetValue("UBR")}");
            using var cpu = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            Write("DEVICE", $"CPU: {cpu?.GetValue("ProcessorNameString")} ({Environment.ProcessorCount} logical cores, {cpu?.GetValue("~MHz")} MHz)");
            GCMemoryInfo memory = GC.GetGCMemoryInfo();
            Write("DEVICE", $"Total memory: {memory.TotalAvailableMemoryBytes / 1073741824.0:0.0} GB");
            using var video = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (video != null)
                foreach (string name in video.GetSubKeyNames().Where(n => n.Length == 4 && char.IsDigit(n[0])))
                {
                    using var gpu = video.OpenSubKey(name);
                    if (gpu?.GetValue("DriverDesc") is string desc)
                        Write("DEVICE", $"Graphics {name}: {desc}, driver {gpu.GetValue("DriverVersion")} from {gpu.GetValue("DriverDate")}");
                }
        }
        catch (Exception ex)
        {
            Write("ERROR", "Hardware query: " + DebugLog.Msg(ex));
        }
        try
        {
            foreach (DriveInfo drive in DriveInfo.GetDrives().Where(d => d.IsReady))
                Write("DEVICE", $"Drive {drive.Name} {drive.DriveType} {drive.DriveFormat}: {drive.AvailableFreeSpace / 1073741824.0:0.0} of {drive.TotalSize / 1073741824.0:0.0} GB free");
        }
        catch (Exception ex)
        {
            Write("ERROR", "Drives: " + DebugLog.Msg(ex));
        }
        try
        {
            // program files: missing or wrong DLLs are a common source of errors
            string baseDir = AppContext.BaseDirectory;
            Write("FILE", $"Program folder: {baseDir}");
            foreach (string file in Directory.EnumerateFiles(baseDir, "*.*", SearchOption.TopDirectoryOnly)
                         .Where(f => f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)).Take(60))
            {
                var info = FileVersionInfo.GetVersionInfo(file);
                Write("FILE", $"  {Path.GetFileName(file)} {new FileInfo(file).Length / 1024} KB, version {info.FileVersion}, modified {File.GetLastWriteTime(file):yyyy-MM-dd HH:mm}");
            }
            string dumps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CrashDumps");
            if (Directory.Exists(dumps))
            {
                // Windows keeps the files for a long time: only crashes since this version was installed are worth a message
                DateTime installed = File.GetLastWriteTime(typeof(DebugLog).Assembly.Location);
                var all = Directory.EnumerateFiles(dumps, "wrenclip*.dmp").Select(d => new FileInfo(d)).OrderByDescending(d => d.LastWriteTime).ToList();
                var current = all.Where(d => d.LastWriteTime > installed).ToList();
                foreach (var dump in current.Take(10))
                    Write("CRASH", $"Crash dump present: {dump.Name} from {dump.LastWriteTime:yyyy-MM-dd HH:mm}, {dump.Length / 1048576} MB");
                if (all.Count > current.Count) Write("FILE", $"Crash dumps of older builds: {all.Count - current.Count}, newest from {all.First(d => d.LastWriteTime <= installed).LastWriteTime:yyyy-MM-dd HH:mm}");
            }
        }
        catch (Exception ex)
        {
            Write("ERROR", "Program files: " + DebugLog.Msg(ex));
        }
    }

    // values from text fields: show only the length
    private static readonly HashSet<string> FreeText = new()
    {
        "capture.windowTitle", "capture.windowExe", "output.fileNamePattern",
        "youtube.clientId", "youtube.titleTemplate", "youtube.description", "youtube.tags",
    };

    private static void FlattenJson(System.Text.Json.Nodes.JsonNode? node, string path, Dictionary<string, string> into)
    {
        if (FreeText.Contains(path))
        {
            into[path] = $"({node?.ToString().Length ?? 0} characters)";
            return;
        }
        switch (node)
        {
            case System.Text.Json.Nodes.JsonObject obj:
                foreach (var pair in obj) FlattenJson(pair.Value, path.Length == 0 ? pair.Key : path + "." + pair.Key, into);
                break;
            case System.Text.Json.Nodes.JsonArray array:
                into[path] = array.ToJsonString();
                break;
            default:
                bool secret = System.Text.RegularExpressions.Regex.IsMatch(path, "secret|token|password|refresh", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                into[path] = secret ? "***" : node?.ToJsonString() ?? "null";
                break;
        }
    }

    /// <summary>After saving. Without a main window (screenshots) nothing is compared.</summary>
    public static void ConfigChanged()
    {
        if (_main != null) Application.Current?.Dispatcher.BeginInvoke(DiffConfig);
    }

    /// <summary>Compares the settings with the last state and logs every changed setting (secrets masked).</summary>
    private static void DiffConfig()
    {
        try
        {
            var current = new Dictionary<string, string>();
            FlattenJson(Core.LoadConfig(), "", current);
            if (_lastConfig.Count > 0)
            {
                foreach (var pair in current)
                {
                    bool known = _lastConfig.TryGetValue(pair.Key, out string? before);
                    if (!known) Write("CONFIG", $"  + {pair.Key} = {pair.Value}");
                    else if (before != pair.Value) Write("CONFIG", $"  ~ {pair.Key}: {before} -> {pair.Value}");
                }
                foreach (string removed in _lastConfig.Keys.Where(k => !current.ContainsKey(k))) Write("CONFIG", $"  - {removed} removed");
            }
            else Write("CONFIG", $"Configuration read: {current.Count} values");
            _lastConfig = current;
        }
        catch (Exception ex)
        {
            Write("CONFIG", "Configuration not readable: " + DebugLog.Msg(ex));
        }
    }

    private static readonly Dictionary<int, string> KnownProcesses = new();

    /// <summary>Further sources: network, input language, commands, clipboard, dispatcher, rendering, crash dumps, core process.</summary>
    private static void RegisterMoreDiagnostics(Application app)
    {
        System.Net.NetworkInformation.NetworkChange.NetworkAvailabilityChanged += (_, e) => Write("NET", "Network available: " + e.IsAvailable);
        System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += (_, _) => Write("NET", "Network address changed");
        InputLanguageManager.Current.InputLanguageChanged += (_, e) => Write("SYSTEM", $"Input language: {e.PreviousLanguage?.Name} -> {e.NewLanguage?.Name}");

        // Commands (copy, paste, media …) and clipboard
        EventManager.RegisterClassHandler(typeof(UIElement), CommandManager.ExecutedEvent, new ExecutedRoutedEventHandler((s, e) =>
        {
            if (!IsOwnWindow(s) && e.OriginalSource == s) Write("CMD", $"Command {(e.Command as RoutedCommand)?.Name ?? e.Command.ToString()} auf {Describe(s as DependencyObject)}");
        }), true);
        EventManager.RegisterClassHandler(typeof(UIElement), DataObject.CopyingEvent, new DataObjectCopyingEventHandler((s, e) => Write("CMD", $"Copy from {Describe(s as DependencyObject)}")), true);
        EventManager.RegisterClassHandler(typeof(UIElement), DataObject.PastingEvent, new DataObjectPastingEventHandler((s, e) =>
            Write("CMD", $"Paste into {Describe(s as DependencyObject)}, formats: {string.Join(", ", e.DataObject.GetFormats())}")), true);
        EventManager.RegisterClassHandler(typeof(TextBoxBase), TextBoxBase.SelectionChangedEvent, new RoutedEventHandler((s, e) =>
        {
            if (s is TextBox box && !IsOwnWindow(s) && box.SelectionLength > 0)
                Debounce("sel:" + box.GetHashCode(), () => Write("TEXT", $"{Describe(box)} selection {box.SelectionStart}+{box.SelectionLength}"));
        }), true);
        EventManager.RegisterClassHandler(typeof(UIElement), Mouse.GotMouseCaptureEvent, new MouseEventHandler((s, e) =>
        {
            if (!IsOwnWindow(s) && e.OriginalSource == s) Write("MOUSE", $"Mouse capture: {Describe(s as DependencyObject)}");
        }), true);
        EventManager.RegisterClassHandler(typeof(FrameworkElement), FrameworkElement.ToolTipClosingEvent, new ToolTipEventHandler((s, e) => Write("POPUP", $"Tooltip closed: {Describe(s as DependencyObject)}")), true);
        EventManager.RegisterClassHandler(typeof(FrameworkElement), FrameworkElement.ContextMenuOpeningEvent, new ContextMenuEventHandler((s, e) => Write("MENU", $"Context menu requested for {Describe(s as DependencyObject)}")), true);

        // Discarded dispatcher tasks: WPF constantly cancels its own tasks (layout, mouse position, tooltips). This is
        // normal and not an error, so only count them and print them in the status.
        app.Dispatcher.Hooks.OperationAborted += (_, _) => Interlocked.Increment(ref _abortedCount);

        LogHardware();
        DiffConfig();
    }

    /// <summary>Short-lived WrenClipEncoder.exe processes of the UI (seek frames, waveform …): PID and task.</summary>
    internal static readonly System.Collections.Concurrent.ConcurrentDictionary<int, string> CoreHelpers = new();

    /// <summary>Every 5 s: runtime counters and data of the core process (WrenClipEncoder.exe).</summary>
    private static void LogRuntimeSample()
    {
        TimeSpan gcPause = GC.GetTotalPauseDuration();
        Write("STATUS", $"Thread pool {ThreadPool.ThreadCount} threads, {ThreadPool.PendingWorkItemCount} pending · dispatcher aborts {Interlocked.Exchange(ref _abortedCount, 0)} · lock contentions {Monitor.LockContentionCount} · exceptions {Interlocked.Read(ref _firstChanceCount)} · GC pause {gcPause.TotalMilliseconds:0} ms · allocated {GC.GetTotalAllocatedBytes() / 1048576} MB · JIT {System.Runtime.JitInfo.GetCompilationTime().TotalMilliseconds:0} ms");
        try
        {
            var running = new Dictionary<int, string>();
            foreach (Process core in Process.GetProcessesByName("wrenclip").Concat(Process.GetProcessesByName("WrenClipEncoder")))
            {
                if (core.Id == Environment.ProcessId) { core.Dispose(); continue; }  // the UI itself
                string path = SafePath(core);
                if (!path.StartsWith(Core.AppDir, StringComparison.OrdinalIgnoreCase)) { core.Dispose(); continue; }  // just exited or another copy
                running[core.Id] = core.ProcessName;
                if (CoreHelpers.TryGetValue(core.Id, out string? helper))  // often lives only for moments: ask nothing that fails on an exited process
                {
                    if (!KnownProcesses.ContainsKey(core.Id)) Write("PROCESS", $"Core helper ({helper}) started: PID {core.Id}");
                    Write("PROCESS", $"Core helper ({helper}) PID {core.Id}: RAM {core.WorkingSet64 / 1048576} MB, private {core.PrivateMemorySize64 / 1048576} MB, threads {core.Threads.Count}");
                    core.Dispose();
                    continue;
                }
                string kind = string.Equals(path, Core.MainExe, StringComparison.OrdinalIgnoreCase) ? "Main process" : "Core";
                if (!KnownProcesses.ContainsKey(core.Id)) Write("PROCESS", $"{kind} started: PID {core.Id}, start {core.StartTime:HH:mm:ss}, path {path}");
                Write("PROCESS", $"{kind} PID {core.Id}: RAM {core.WorkingSet64 / 1048576} MB, private {core.PrivateMemorySize64 / 1048576} MB, threads {core.Threads.Count}, handles {core.HandleCount}, CPU time {core.TotalProcessorTime.TotalSeconds:0.0} s, responding {core.Responding}");
                core.Dispose();
            }
            foreach (var gone in KnownProcesses.Where(k => !running.ContainsKey(k.Key)).ToList()) Write("PROCESS", $"{(CoreHelpers.TryRemove(gone.Key, out string? task) ? $"Core helper ({task})" : "Core")} exited: PID {gone.Key}");
            KnownProcesses.Clear();
            foreach (var pair in running) KnownProcesses[pair.Key] = pair.Value;
        }
        catch (Exception ex)
        {
            Write("PROCESS", "Core process cannot be queried: " + DebugLog.Msg(ex));
        }
    }

    /// <summary>Path of a process of WrenClip; others are never asked.</summary>
    private static string SafePath(Process process)
    {
        // Not via MainModule: that reads the process's memory and fails with an exception while it is still starting
        IntPtr handle = OpenProcess(QueryLimitedInformation, false, process.Id);
        if (handle == IntPtr.Zero) return "(access denied)";
        try
        {
            var path = new StringBuilder(1024);
            int size = path.Capacity;
            return QueryFullProcessImageNameW(handle, 0, path, ref size) ? path.ToString() : "?";
        }
        finally { CloseHandle(handle); }
    }

    private const int QueryLimitedInformation = 0x1000;

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern IntPtr OpenProcess(int access, bool inherit, int processId);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern bool QueryFullProcessImageNameW(IntPtr process, int flags, StringBuilder path, ref int size);

    private static string ItemText(object item) => item switch
    {
        TabItem t => Lang.ForLog(t.Header?.ToString() ?? "null"),
        ContentControl c => $"{(c.Content is string cs ? Lang.ForLog(cs) : c.Content)} (tag {c.Tag})",
        _ => Lang.ForLog(item?.ToString() ?? "null"),
    };

    /// <summary>Short description of an element: type, name, caption, size.</summary>
    public static string Describe(DependencyObject? element)
    {
        // walk up to the next meaningful control (click on text in a button → button)
        DependencyObject? current = element;
        FrameworkElement? best = null;
        for (int i = 0; current != null && i < 12; i++)
        {
            if (current is FrameworkElement fe)
            {
                best ??= fe;
                if (fe is ButtonBase or MenuItem or TabItem or ListBoxItem or ComboBoxItem or TextBox or Slider or ComboBox or CheckBox || !string.IsNullOrEmpty(fe.Name))
                {
                    best = fe;
                    break;
                }
            }
            current = (current is Visual || current is System.Windows.Media.Media3D.Visual3D) ? VisualTreeHelper.GetParent(current) : LogicalTreeHelper.GetParent(current);
        }
        if (best == null) return element?.GetType().Name ?? "?";
        var sb = new StringBuilder(best.GetType().Name);
        if (!string.IsNullOrEmpty(best.Name)) sb.Append('#').Append(best.Name);
        if (best is ContentControl { Content: string text } && text.Length > 0) sb.Append($" \"{Lang.ForLog(text)}\"");
        else if (best.ToolTip is string tip && tip.Length > 0) sb.Append($" [{Lang.ForLog(tip)}]");
        sb.Append($" {best.ActualWidth:0}x{best.ActualHeight:0}");
        return sb.ToString();
    }

    // ------------------------------------------------------------------ Layout

    /// <summary>Writes type, name, size and position (relative to the main window) of all visible elements under root.</summary>
    public static void DumpLayout(string title, DependencyObject root, int maxDepth = 8, int maxNodes = 400)
    {
        var sb = new StringBuilder();
        int count = 0;
        void Visit(DependencyObject node, int depth)
        {
            if (count >= maxNodes || depth > maxDepth) return;
            if (node is FrameworkElement fe && fe.IsVisible && fe.ActualWidth > 0 && fe.ActualHeight > 0)
            {
                count++;
                string pos = "";
                try
                {
                    if (_main != null)
                    {
                        Point p = fe.TransformToAncestor(Window.GetWindow(fe) ?? _main).Transform(new Point(0, 0));
                        pos = $" @{p.X:0},{p.Y:0}";
                    }
                }
                catch
                {
                    // not in the same visual tree
                }
                string name = string.IsNullOrEmpty(fe.Name) ? "" : "#" + fe.Name;
                sb.Append(new string(' ', depth * 2)).Append(fe.GetType().Name).Append(name)
                  .Append($" {fe.ActualWidth:0.#}x{fe.ActualHeight:0.#}{pos}").AppendLine();
            }
            int n = VisualTreeHelper.GetChildrenCount(node);
            for (int i = 0; i < n; i++) Visit(VisualTreeHelper.GetChild(node, i), depth + 1);
        }
        Visit(root, 0);
        Write("LAYOUT", $"{title} ({count} elements{(count >= maxNodes ? ", truncated" : "")}):\n" + sb.ToString().TrimEnd());
    }

    // ------------------------------------------------------------------ Files and core

    private static readonly List<FileSystemWatcher> Watchers = new();
    private static readonly ConcurrentDictionary<string, DateTime> LastChange = new();
    private static FileSystemWatcher? _outputWatcher;

    private static FileSystemWatcher? WatchFolder(string folder, string filter, string category)
    {
        try
        {
            if (!Directory.Exists(folder)) return null;
            var watcher = new FileSystemWatcher(folder, filter)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                EnableRaisingEvents = true,
            };
            watcher.Created += (_, e) => Write(category, $"New: {e.Name}{SizeText(e.FullPath)}");
            watcher.Deleted += (_, e) => Write(category, $"Deleted: {e.Name}");
            watcher.Renamed += (_, e) => Write(category, $"Renamed: {e.OldName} -> {e.Name}{SizeText(e.FullPath)}");
            watcher.Changed += (_, e) =>
            {
                // report growing files (recording in progress) only every 5 s
                DateTime now = DateTime.UtcNow;
                if (LastChange.TryGetValue(e.FullPath, out var last) && now - last < TimeSpan.FromSeconds(5)) return;
                LastChange[e.FullPath] = now;
                Write(category, $"Changed: {e.Name}{SizeText(e.FullPath)}");
            };
            Watchers.Add(watcher);
            return watcher;
        }
        catch (Exception ex)
        {
            Write("ERROR", $"Folder watching {folder}: {DebugLog.Msg(ex)}");
            return null;
        }
    }

    /// <summary>Watches the output folder: new clips/recordings are logged with their size.</summary>
    public static void WatchOutputFolder(string folder)
    {
        if (_outputWatcher != null)
        {
            _outputWatcher.EnableRaisingEvents = false;
            Watchers.Remove(_outputWatcher);
            _outputWatcher.Dispose();
            _outputWatcher = null;
        }
        OutputFolder = folder;
        _outputWatcher = WatchFolder(folder, "*.*", "FILE");
        Write("FILE", $"Output folder watched: {folder} (exists: {Directory.Exists(folder)})");
    }

    private static string SizeText(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? $" ({info.Length / 1048576.0:0.##} MB)" : "";
        }
        catch
        {
            return "";
        }
    }

    private static long _corePos = -1;
    private static bool _coreWasRunning;

    /// <summary>Reads new lines from the core log (wrenclip.log) and shows them here; the original stays untouched.</summary>
    private static void StartCoreTail()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        timer.Tick += (_, _) =>
        {
            try
            {
                bool running = CoreWindow.IsRunning;
                if (running != _coreWasRunning)
                {
                    _coreWasRunning = running;
                    Write("CORE", running ? "Core process (WrenClipEncoder.exe) running" : "Core process (WrenClipEncoder.exe) NOT running");
                }
                string path = Core.LogFile;
                if (!File.Exists(path)) return;
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (_corePos < 0) _corePos = Math.Max(0, stream.Length - 4096);  // show the last lines at startup
                if (stream.Length < _corePos) _corePos = 0;                       // log was recreated
                if (stream.Length == _corePos) return;
                stream.Seek(_corePos, SeekOrigin.Begin);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                string? line;
                while ((line = reader.ReadLine()) != null)
                    if (line.Length > 0) Write("CORE", line);
                _corePos = stream.Position;
            }
            catch
            {
                // file currently locked: again on the next tick
            }
        };
        Clocks.Add(timer);
        timer.Start();
    }
}

/// <summary>Formats interpolated log texts with the invariant culture (see DebugLog.Write).</summary>
[System.Runtime.CompilerServices.InterpolatedStringHandler]
internal ref struct LogText
{
    private System.Runtime.CompilerServices.DefaultInterpolatedStringHandler _inner;

    public LogText(int literalLength, int formattedCount) =>
        _inner = new System.Runtime.CompilerServices.DefaultInterpolatedStringHandler(literalLength, formattedCount, System.Globalization.CultureInfo.InvariantCulture);

    public void AppendLiteral(string value) => _inner.AppendLiteral(value);
    public void AppendFormatted<T>(T value) => _inner.AppendFormatted(value);
    public void AppendFormatted<T>(T value, string? format) => _inner.AppendFormatted(value, format);
    public void AppendFormatted<T>(T value, int alignment) => _inner.AppendFormatted(value, alignment);
    public void AppendFormatted<T>(T value, int alignment, string? format) => _inner.AppendFormatted(value, alignment, format);
    public string ToStringAndClear() => _inner.ToStringAndClear();
}
