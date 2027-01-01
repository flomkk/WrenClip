// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
// Shared window of installer (Setup.cs) and uninstaller (Uninstall.cs): logo on the left, one page at a time on the right
// and closing WrenClip cleanly.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Shapes;
using Microsoft.Win32;
using Path = System.IO.Path;


[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8", FrameworkDisplayName = ".NET Framework 4.8")]
[assembly: AssemblyProduct("WrenClip")]
[assembly: AssemblyCopyright("© 2026 flomkk, based on LiteCap © 2026 fabianpriv4t. GNU GPL v3 with additional terms")]
[assembly: AssemblyVersion(WrenClip.Setup.Build.Version + ".0")]
[assembly: AssemblyInformationalVersion(WrenClip.Setup.Build.Version)]

namespace WrenClip.Setup
{
    internal abstract class Wizard
    {
        protected const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{" + Build.Id + "}_is1";

        protected readonly bool German;
        protected bool Busy;      // Files are being changed, the window stays open
        protected bool Waiting;   // still waiting for WrenClip to exit, canceling is possible
        protected bool Cancelled;
        private Border _bar;
        private TextBlock _percent, _status;
        private double _progress, _shown, _last;  // actual progress, shown progress, time of the last frame
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        protected virtual bool Backwards => false;
        public Window Window { get; }

        private readonly Dictionary<string, string> _english = new Dictionary<string, string>();  // for the log, which is always in English

        protected string T(string de, string en)
        {
            if (German) _english[de] = en;
            return German ? de : en;
        }

        private string English(string text) => _english.TryGetValue(text, out string en) ? en : text;
        protected TElement Get<TElement>(string name) => (TElement)Window.FindName(name);

        protected Wizard(string[] args)
        {
            int lang = Array.IndexOf(args, "--lang");
            string language = lang >= 0 && lang + 1 < args.Length ? args[lang + 1] : CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
            German = language == "de";
            Log.Write("WINDOW", "Language " + (German ? "German" : "English"));
            using (Stream xaml = Assembly.GetExecutingAssembly().GetManifestResourceStream("Setup.xaml"))
                Window = (Window)XamlReader.Load(xaml);
            // WrenClip's own font, embedded by Build-Installer.ps1
            Window.FontFamily = new FontFamily(new Uri("pack://application:,,,/"), "./fonts/#Onest, Segoe UI Variable Text, Segoe UI");
            Get<TextBlock>("VersionText").Text = "Version " + Build.Version;
            var close = Get<Button>("CloseButton");
            AutomationProperties.SetName(close, T("Schließen", "Close"));
            close.Click += (s, e) => Window.Close();
            Window.MouseLeftButtonDown += (s, e) => { if (e.ButtonState == MouseButtonState.Pressed) Window.DragMove(); };
            Window.KeyDown += (s, e) => { if (e.Key == Key.Escape && !Busy) Window.Close(); };
            Window.SourceInitialized += (s, e) =>
            {
                IntPtr handle = new WindowInteropHelper(Window).Handle;
                HwndSource.FromHwnd(handle).AddHook(OnMessage);
                int round = 2, dark = 1;
                Native.DwmSetWindowAttribute(handle, 33, ref round, 4);  // rounded corners on Windows 11
                Native.DwmSetWindowAttribute(handle, 20, ref dark, 4);
            };
            // A half-done state would not start: the window stays open while copying or deleting
            Window.Closing += (s, e) =>
            {
                Log.Write("WINDOW", !Busy ? "Window closes" : Waiting ? "Closing the window cancels waiting for WrenClip" : "Window cannot be closed while files are being changed");
                if (Busy) { e.Cancel = true; Cancelled = Waiting; }
            };
        }

        protected virtual IntPtr OnMessage(IntPtr hwnd, int msg, IntPtr w, IntPtr l, ref bool handled) => IntPtr.Zero;

        /// <summary>Starts the window, at most one at a time.</summary>
        public static int Run(string mutex, Func<Wizard> create)
        {
            Native.SetDefaultDllDirectories(0x800);  // System folder instead of download folder: don't load foreign DLLs from there
            using (var single = new Mutex(true, mutex, out bool created))
            {
                if (!created)
                {
                    Log.Warn("START", "Already running, its window is brought to the front. This start ends here");
                    Native.ShowOther();  // already running: bring its window to the front
                    return 1;
                }
                var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
                app.DispatcherUnhandledException += (s, e) => Log.Crash("Unhandled exception in the window, the program ends", e.Exception);
                int code = app.Run(create().Window);
                Log.Write("END", "Finished with code " + code);
                return code;
            }
        }

        protected void Fill(string heading, string sub, UIElement page, params Button[] buttons)
        {
            Log.Write("PAGE", English(heading) + (string.IsNullOrEmpty(sub) ? "" : " | " + English(sub)));
            Get<TextBlock>("Heading").Text = heading;
            Get<TextBlock>("Sub").Text = sub;
            Get<ContentControl>("Page").Content = page;
            var footer = Get<StackPanel>("Footer");
            footer.Children.Clear();
            foreach (Button b in buttons) footer.Children.Add(b);
            Window.Dispatcher.BeginInvoke(new Action(() => buttons.LastOrDefault()?.Focus()), System.Windows.Threading.DispatcherPriority.Loaded);
        }

        protected Button Action(string text, Action click, bool primary = false)
        {
            var b = new Button { Content = text, IsDefault = primary };
            if (primary) b.Style = (Style)Window.FindResource("Primary");
            b.Click += (s, e) =>
            {
                Log.Write("CLICK", English(text));
                click();
            };
            return b;
        }

        protected CheckBox Check(string text, string hint, string log, bool on, Action<bool> set)
        {
            var content = new StackPanel();
            content.Children.Add(new TextBlock { Text = text });
            if (hint != null) content.Children.Add(Muted(hint, 1));
            var box = new CheckBox { Content = content, IsChecked = on };
            AutomationProperties.SetName(box, text);
            box.Checked += (s, e) => { set(true); Log.Write("OPTION", log + " on"); };
            box.Unchecked += (s, e) => { set(false); Log.Write("OPTION", log + " off"); };
            return box;
        }

        protected TextBlock Muted(string text, double top = 0) =>
            new TextBlock { Text = text, Foreground = (Brush)Window.FindResource("Muted"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, top, 0, 0), FontSize = 13 };

        /// <summary>Page with what is happening, the percentage and the bar.</summary>
        protected UIElement ProgressView()
        {
            _percent = new TextBlock { FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Bottom };
            _status = new TextBlock { Text = T("Wird vorbereitet", "Preparing"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 16, 0) };
            _bar = new Border { Height = 8, CornerRadius = new CornerRadius(4), Background = (Brush)Window.FindResource("Accent"), HorizontalAlignment = HorizontalAlignment.Left, Width = 0 };
            var line = new DockPanel { Margin = new Thickness(0, 12, 0, 10) };
            DockPanel.SetDock(_percent, Dock.Right);
            line.Children.Add(_percent);
            line.Children.Add(_status);
            var page = new StackPanel();
            page.Children.Add(line);
            page.Children.Add(new Border { Height = 8, CornerRadius = new CornerRadius(4), Background = new SolidColorBrush(Color.FromRgb(0x2E, 0x2E, 0x2E)), Child = _bar });
            _progress = _shown = 0;
            _last = _clock.Elapsed.TotalSeconds;
            // Runs only while this page is visible
            page.Loaded += (s, e) => CompositionTarget.Rendering += Glide;
            page.Unloaded += (s, e) => CompositionTarget.Rendering -= Glide;
            return page;
        }

        /// <summary>What is being done right now, above the bar.</summary>
        protected void Status(string text) => _status.Text = text;

        /// <summary>From here on there is no way back: the button stays visible, but off.</summary>
        protected void NoCancel()
        {
            Button cancel = Action(T("Abbrechen", "Cancel"), () => { });
            cancel.IsEnabled = false;
            var footer = Get<StackPanel>("Footer");
            footer.Children.Clear();
            footer.Children.Add(cancel);
        }

        /// <summary>Progress from 0 to 1. When uninstalling (Backwards) the display runs from 100 to 0 %.</summary>
        protected void SetProgress(double value) => _progress = Math.Max(_progress, value);  // never jump back

        /// <summary>Lets the display glide smoothly to the actual progress, at most 80 % per second.</summary>
        private void Glide(object sender, EventArgs e)
        {
            double now = _clock.Elapsed.TotalSeconds, step = Math.Min(0.1, now - _last);
            _last = now;
            _shown = Math.Min(_progress, _shown + Math.Min(0.8, 0.05 + 4 * (_progress - _shown)) * step);
            double display = Backwards ? 1 - _shown : _shown;
            _bar.Width = ((FrameworkElement)_bar.Parent).ActualWidth * display;
            _percent.Text = Math.Round(display * 100) + " %";
        }

        /// <summary>Waits until the display has reached the end and lets it rest there briefly.</summary>
        protected async Task FinishProgress()
        {
            SetProgress(1);
            while (_shown < 1) await Task.Delay(30);
            await Task.Delay(350);
        }

        /// <summary>Content of the pages that report an error.</summary>
        protected UIElement ShowLog()
        {
            if (Log.File == null) return null;
            Button show = Action(T("Protokoll zeigen", "Show log"), Log.Show);
            show.HorizontalAlignment = HorizontalAlignment.Left;
            show.Margin = new Thickness(0);
            return show;
        }

        /// <summary>Asks WrenClip to exit and waits. A running recording is never aborted. false = canceled.</summary>
        protected async Task<bool> CloseWrenClip()
        {
            Waiting = true;
            try
            {
                if (WrenClipProcesses() == 0)
                {
                    Log.Write("CLOSE", "WrenClip is not running");
                    return true;
                }
                var waited = Stopwatch.StartNew();
                string before = null, processes = null;
                // Only log what has changed, this can take as long as a recording
                void Note(string state)
                {
                    string now = DescribeProcesses();
                    if (now != processes) Log.Write("CLOSE", "Running: " + (now.Length == 0 ? "nothing any more" : now));
                    if (state != before) Log.Write("CLOSE", state);
                    processes = now;
                    before = state;
                }
                var footer = Get<StackPanel>("Footer");
                footer.Children.Add(Action(T("Abbrechen", "Cancel"), () => Cancelled = true));
                for (int i = 0; WrenClipProcesses() > 0; i++)
                {
                    if (Cancelled)
                    {
                        Log.Warn("CLOSE", "Canceled after " + waited.ElapsedMilliseconds + " ms, WrenClip keeps running");
                        return false;
                    }
                    const string name = "WrenClip";
                    if (Native.CoreIsRecording())
                    {
                        Note(name + " is recording or saving a clip, waiting for the end");
                        Status(name + T(" nimmt gerade auf. Sobald du die Aufnahme beendest, geht es hier weiter.",
                                     " is recording. Setup continues as soon as you stop the recording."));
                    }
                    else
                    {
                        Note(i < 40 ? "Asking " + name + " to close" : name + " is still running after " + waited.ElapsedMilliseconds + " ms, the user has to close it");
                        Status(i < 40 ? T(name + " wird beendet", "Closing " + name)
                                          : name + T(" läuft noch. Bitte schließe das Fenster und beende es über das Tray-Symbol.",
                                              " is still running. Please close its window and exit it from the tray icon."));
                        // Repeated because the topmost window of the UI can also be the debug window
                        if (i % 8 == 0) AskToClose();
                    }
                    await Task.Delay(500);
                }
                Log.Write("CLOSE", "Closed after " + waited.ElapsedMilliseconds + " ms");
                return true;
            }
            finally { Waiting = false; }
        }

        private static int WrenClipProcesses()
        {
            if (Build.Test) return 0;  // the test build leaves the real WrenClip alone
            int session, count = 0;
            using (Process self = Process.GetCurrentProcess()) session = self.SessionId;
            foreach (Process p in AllProcesses())
                using (p) if (p.SessionId == session) count++;
            return count;
        }

        private static string DescribeProcesses()
        {
            var list = new List<string>();
            foreach (Process p in AllProcesses())
                using (p)
                {
                    string where;
                    try { where = p.MainModule.FileName; }
                    catch (Exception e) when (e is System.ComponentModel.Win32Exception || e is InvalidOperationException) { where = p.ProcessName + " (" + e.Message + ")"; }
                    list.Add(p.Id + " " + where);
                }
            return string.Join(", ", list);
        }

        private static IEnumerable<Process> AllProcesses() => Process.GetProcessesByName("wrenclip").Concat(Process.GetProcessesByName("WrenClipEncoder"));

        /// <summary>Main process and UI are both called wrenclip.exe (so was the recorder up to 0.6.29), the UI is in the "settings" subfolder.</summary>
        private static bool IsWindow(Process p)
        {
            try { return Path.GetFileName(Path.GetDirectoryName(p.MainModule.FileName)).Equals("settings", StringComparison.OrdinalIgnoreCase); }
            catch (System.ComponentModel.Win32Exception) { return false; }
        }

        private static void AskToClose()
        {
            Log.Write("CLOSE", "Message to the recorder: " + (Native.CloseCore() ? "sent" : "no window found"));
            foreach (Process p in AllProcesses())
                using (p) try { if (IsWindow(p)) Log.Write("CLOSE", "Message to the window of process " + p.Id + ": " + (p.CloseMainWindow() ? "sent" : "no window found")); }
                    catch (InvalidOperationException) { }  // just exited
        }
    }

    internal static class Native
    {
        [DllImport("kernel32.dll")] public static extern bool SetDefaultDllDirectories(uint flags);
        [DllImport("dwmapi.dll")] public static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowW(string cls, string title);
        [DllImport("user32.dll")] private static extern bool PostMessageW(IntPtr window, uint msg, IntPtr w, IntPtr l);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessageW(string name);
        [DllImport("user32.dll")] private static extern IntPtr SendMessageTimeoutW(IntPtr window, uint msg, IntPtr w, IntPtr l, uint flags, uint timeout, out IntPtr result);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
        private static extern void SHCreateItemFromParsingName(string path, IntPtr context, [MarshalAs(UnmanagedType.LPStruct)] Guid id, out IShellItem item);

        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);

        public static void ShowOther()
        {
            using (System.Diagnostics.Process self = System.Diagnostics.Process.GetCurrentProcess())
                foreach (System.Diagnostics.Process p in System.Diagnostics.Process.GetProcessesByName(self.ProcessName))
                    using (p) if (p.Id != self.Id && p.MainWindowHandle != IntPtr.Zero) SetForegroundWindow(p.MainWindowHandle);
        }

        private static IntPtr Core => FindWindowW("WrenClipCoreWindow", null);
        /// <summary>false = there is nobody to ask.</summary>
        public static bool CloseCore()
        {
            if (Core != IntPtr.Zero) return PostMessageW(Core, 0x10, IntPtr.Zero, IntPtr.Zero);
            IntPtr main = FindWindowW("WrenClipMainWindow", null);
            return main != IntPtr.Zero && PostMessageW(main, 0x10, IntPtr.Zero, IntPtr.Zero);
        }

        /// <summary>Bit 0 = recording, bit 2 = clip is being saved (App::QueryStatus in the core).</summary>
        public static bool CoreIsRecording() =>
            Core != IntPtr.Zero && SendMessageTimeoutW(Core, RegisterWindowMessageW("WrenClip.QueryStatus"), IntPtr.Zero, IntPtr.Zero, 2, 400, out IntPtr reply) != IntPtr.Zero &&
            (reply.ToInt64() & 5) != 0;

        /// <summary>Windows folder picker. null = canceled.</summary>
        public static string PickFolder(IntPtr owner, string start)
        {
            var dialog = (IFileDialog)new FileOpenDialog();
            dialog.SetOptions(0x20 | 0x40);  // folders instead of files, file system only
            if (!string.IsNullOrEmpty(start))
            {
                SHCreateItemFromParsingName(start, IntPtr.Zero, typeof(IShellItem).GUID, out IShellItem folder);
                dialog.SetFolder(folder);
            }
            if (dialog.Show(owner) != 0) return null;
            dialog.GetResult(out IShellItem item);
            item.GetDisplayName(0x80058000, out string path);
            return path;
        }

        [ComImport, Guid("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7")] private class FileOpenDialog { }

        [ComImport, Guid("42F85136-DB7E-439C-85F1-E4075D135FC8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFileDialog
        {
            [PreserveSig] int Show(IntPtr owner);
            void SetFileTypes(uint count, IntPtr types);
            void SetFileTypeIndex(uint index);
            void GetFileTypeIndex(out uint index);
            void Advise(IntPtr events, out uint cookie);
            void Unadvise(uint cookie);
            void SetOptions(uint options);
            void GetOptions(out uint options);
            void SetDefaultFolder(IShellItem folder);
            void SetFolder(IShellItem folder);
            void GetFolder(out IShellItem folder);
            void GetCurrentSelection(out IShellItem item);
            void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
            void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string name);
            void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
            void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string text);
            void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string text);
            void GetResult(out IShellItem item);
        }

        [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItem
        {
            void BindToHandler(IntPtr context, ref Guid handler, ref Guid id, out IntPtr result);
            void GetParent(out IShellItem parent);
            void GetDisplayName(uint kind, [MarshalAs(UnmanagedType.LPWStr)] out string name);
        }
    }
}
