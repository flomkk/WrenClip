// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Diagnostics;
using System.Globalization;
using System.Windows;

namespace WrenClip.Settings;

public partial class App : Application
{
    private const string ShowEventName = @"Local\WrenClip.Settings.Show";

    private Mutex? _mutex;
    private EventWaitHandle? _showEvent;

    /// <summary>Runs before everything else, even before App.xaml: after this the language is fixed for every window and dialog.</summary>
    public App()
    {
        Core.PrepareDatabase();
        Lang.Initialize();
    }

    private const string AfterArgument = "--after";

    /// <summary>
    /// Restarts the UI (language change), the core keeps running. The new instance waits until this one has exited:
    /// that way there are never two windows open, and the single-instance check does not take it for a second start.
    /// </summary>
    public static void Restart(params string[] arguments)
    {
        var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
        foreach (string argument in arguments) info.ArgumentList.Add(argument);
        if (Environment.GetCommandLineArgs().Contains("--no-debug", StringComparer.OrdinalIgnoreCase)) info.ArgumentList.Add("--no-debug");
        info.ArgumentList.Add(AfterArgument);
        info.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        if (!CoreWindow.Reopen(string.Join(' ', info.ArgumentList)))  // otherwise start it ourselves, e.g. when the core is not running
        {
            using var started = Process.Start(info);
        }
        (Current.MainWindow as MainWindow)?.AllowClose();
        Current.MainWindow?.Close();  // close normally, this also closes the debug window
        Current.Shutdown();
    }

    private static void WaitForPredecessor(string[] args)
    {
        int at = Array.IndexOf(args, AfterArgument);
        if (at < 0 || at + 1 >= args.Length || !int.TryParse(args[at + 1], NumberStyles.None, CultureInfo.InvariantCulture, out int id)) return;
        try
        {
            using var predecessor = Process.GetProcessById(id);
            predecessor.WaitForExit(10000);
        }
        catch (ArgumentException)
        {
            // already exited
        }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        KeyFocus.Wire();
        // Region selection is its own process beside the window (own mutex, no MainWindow)
        if (ShotHost.Handles(e.Args)) { ShotHost.Run(this, e.Args); return; }
        WaitForPredecessor(e.Args);
        // Only one window at a time. A second start (e.g. because WrenClip was launched again) exits
        // immediately and instead brings the already open window to the front, even if it is minimized.
        _mutex = new Mutex(true, @"Local\WrenClip.Settings", out bool created);
        if (!created)
        {
            try
            {
                using var existing = EventWaitHandle.OpenExisting(WantsUpdatesPage(e.Args) ? ShowEventName + ".Updates" : ShowEventName);
                existing.Set();
            }
            catch
            {
                // the first window is not listening (yet): then nothing happens
            }
            Shutdown();
            return;
        }

        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        var updatesEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName + ".Updates");  // second start with --page updates
        var exitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName + ".Exit");  // "Exit" in the tray menu
        var listener = new Thread(() =>
        {
            while (true)
            {
                int which = WaitHandle.WaitAny([_showEvent, updatesEvent, exitEvent]);
                if (which == 2)
                {
                    Dispatcher.BeginInvoke(() =>
                    {
                        if (MainWindow is MainWindow main) _ = main.ExitAsync();
                        else Shutdown();
                    });
                    continue;
                }
                bool updates = which == 1;
                Dispatcher.BeginInvoke(() =>
                {
                    ShowMainWindow();
                    if (updates && !AppDialog.IsOpen && MainWindow is MainWindow { IsLoaded: true } window) window.ShowUpdatesPage();
                });
            }
        })
        { IsBackground = true };
        listener.Start();

        DebugLog.Initialize(this);
        DispatcherUnhandledException += OnUnhandled;  // after DebugLog: the error is already in there by then
        base.OnStartup(e);
        var opened = new MainWindow();
        MainWindow = opened;
        opened.Show();
        if (!e.Args.Contains(AfterArgument)) opened.StartWithWindow();  // after a restart of the window everything stays as it was
    }

    /// <summary>Never hold up shutdown or sign-out: no prompt about unsaved settings.</summary>
    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        (MainWindow as MainWindow)?.AllowClose();
        base.OnSessionEnding(e);
    }

    private readonly Queue<DateTime> _errors = new();

    /// <summary>
    /// An error in a single user action does not end the whole window, otherwise unsaved settings and the steps in the editor
    /// would be lost. If errors pile up (e.g. while drawing), the window is beyond saving.
    /// </summary>
    private void OnUnhandled(object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
    {
        if (MainWindow is not MainWindow { IsLoaded: true } window) return;
        DateTime now = DateTime.UtcNow;
        while (_errors.Count > 0 && now - _errors.Peek() > TimeSpan.FromSeconds(30)) _errors.Dequeue();
        _errors.Enqueue(now);
        if (_errors.Count > 5) return;
        e.Handled = true;
        window.ReportError(e.Exception);
    }

    private static bool WantsUpdatesPage(string[] args)
    {
        int at = Array.IndexOf(args, "--page");
        return at >= 0 && at + 1 < args.Length && string.Equals(args[at + 1], "updates", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Restores the main window, also a hidden one, and brings it to the foreground.</summary>
    private void ShowMainWindow()
    {
        if (MainWindow is not Window window) return;
        (window as MainWindow)?.WakeUp();
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Show();
        window.Activate();
        window.Topmost = true;   // Windows only allows other processes limited activation;
        window.Topmost = false;  // briefly setting it "on top" reliably brings the window in front of the others
        window.Focus();
        (window as MainWindow)?.StartWithWindow();
    }
}
