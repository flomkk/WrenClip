// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
// Shared window of installer (Setup.cs) and uninstaller (Uninstall.cs): pages with one card in the look of the program, replay scale as progress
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
        private Scale _scale;
        private TextBlock _percent;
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
            Get<TextBlock>("VersionText").Text = Build.Version;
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
            Note("");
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

        /// <summary>Small text at the bottom left, next to the buttons.</summary>
        protected void Note(string text, bool problem = false)
        {
            var note = Get<TextBlock>("Note");
            note.Text = text;
            note.Foreground = (Brush)Window.FindResource(problem ? "Red" : "Muted");
        }

        // ---------- Rows of the card, as in WrenClip's settings ----------

        protected const double RowHeight = 54;  // four of them fill the card

        protected static UIElement Card(params UIElement[] rows)
        {
            var card = new StackPanel();
            for (int i = 0; i < rows.Length; i++)
                card.Children.Add(new Border
                {
                    Height = RowHeight, Child = rows[i], BorderThickness = new Thickness(0, i == 0 ? 0 : 1, 0, 0),
                    BorderBrush = new SolidColorBrush(Color.FromRgb(0x2E, 0x2E, 0x2E)),
                });
            return card;
        }

        private UIElement Texts(string title, string hint)
        {
            var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) };
            texts.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.Medium, TextTrimming = TextTrimming.CharacterEllipsis });
            if (!string.IsNullOrEmpty(hint))
                texts.Children.Add(new TextBlock { Text = hint, ToolTip = hint, FontSize = 12.5, Foreground = (Brush)Window.FindResource("Muted"), TextTrimming = TextTrimming.CharacterEllipsis });
            return texts;
        }

        protected UIElement Row(string title, string hint, UIElement right)
        {
            var row = new DockPanel();
            if (right != null)
            {
                DockPanel.SetDock(right, Dock.Right);
                row.Children.Add(right);
            }
            row.Children.Add(Texts(title, hint));
            return row;
        }

        protected UIElement Row(string title, string hint, string value, string brush = "Muted") =>
            Row(title, hint, new TextBlock { Text = value, Foreground = (Brush)Window.FindResource(brush), VerticalAlignment = VerticalAlignment.Center, MaxWidth = 380, ToolTip = value, TextTrimming = TextTrimming.CharacterEllipsis });

        protected UIElement Switch(string title, string hint, string log, bool on, Action<bool> set)
        {
            var box = new CheckBox { Content = Texts(title, hint), IsChecked = on };
            AutomationProperties.SetName(box, title);
            box.Checked += (s, e) => { set(true); Log.Write("OPTION", log + " on"); };
            box.Unchecked += (s, e) => { set(false); Log.Write("OPTION", log + " off"); };
            return box;
        }

        protected Button InRow(string text, Action click)
        {
            Button b = Action(text, click);
            b.Style = (Style)Window.FindResource("InRow");
            b.VerticalAlignment = VerticalAlignment.Center;
            return b;
        }

        /// <summary>A path as the user knows it, without the name of the account.</summary>
        protected static string Short(string folder)
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return folder.StartsWith(local + "\\", StringComparison.OrdinalIgnoreCase) ? "%LocalAppData%" + folder.Substring(local.Length) : folder;
        }

        /// <summary>Page with a large percentage and scale.</summary>
        protected UIElement ProgressView()
        {
            _percent = new TextBlock { FontSize = 44, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 18) };
            System.Windows.Documents.Typography.SetNumeralAlignment(_percent, FontNumeralAlignment.Tabular);
            _scale = new Scale { Height = 54 };
            var page = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            page.Children.Add(_percent);
            page.Children.Add(_scale);
            _progress = _shown = 0;
            _last = _clock.Elapsed.TotalSeconds;
            // Runs only while this page is visible
            page.Loaded += (s, e) => CompositionTarget.Rendering += Glide;
            page.Unloaded += (s, e) => CompositionTarget.Rendering -= Glide;
            return page;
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
            _scale.Value = display;
            _percent.Text = Math.Round(display * 100) + " %";
        }

        /// <summary>Waits until the display has reached the end and lets it rest there briefly.</summary>
        protected async Task FinishProgress()
        {
            SetProgress(1);
            while (_shown < 1) await Task.Delay(30);
            await Task.Delay(350);
        }

        /// <summary>Page that reports an error: the reason in the card, below it the log.</summary>
        protected void Fail(string heading, string reason, params Button[] buttons)
        {
            Fill(heading, null, null, buttons);
            Log.Write("PAGE", "Reason: " + English(reason));
            var sign = new Canvas { Width = 24, Height = 24 };
            sign.Children.Add(new System.Windows.Shapes.Path { Data = Geometry.Parse("M12,4 L21,19.5 H3 Z"), Fill = (Brush)Window.FindResource("Red"), Stroke = (Brush)Window.FindResource("Red"), StrokeThickness = 2.4, StrokeLineJoin = PenLineJoin.Round });
            sign.Children.Add(new System.Windows.Shapes.Path { Data = Geometry.Parse("M12,9.4 V13.6 M12,16.9 V17"), Stroke = (Brush)Window.FindResource("RedField"), StrokeThickness = 2.2, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
            var field = new Border { Width = 44, Height = 44, CornerRadius = new CornerRadius(5), Background = (Brush)Window.FindResource("RedField"), Child = new Viewbox { Width = 24, Height = 24, Child = sign }, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 0, 16, 0) };
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = reason, TextWrapping = TextWrapping.Wrap, LineHeight = 21 });
            if (ShowLog() is UIElement log) text.Children.Add(log);
            var page = new DockPanel { Margin = new Thickness(0, 18, 0, 18) };
            page.Children.Add(field);
            page.Children.Add(text);
            Get<ContentControl>("Page").Content = page;
        }

        private UIElement ShowLog()
        {
            if (Log.File == null) return null;
            Button show = InRow(T("Protokoll zeigen", "Show log"), Log.Show);
            show.HorizontalAlignment = HorizontalAlignment.Left;
            show.Margin = new Thickness(0, 14, 0, 0);
            return show;
        }

        /// <summary>Asks WrenClip to exit and waits. A running recording is never aborted. false = canceled.</summary>
        protected async Task<bool> CloseWrenClip()
        {
            Waiting = true;
            try
            {
                var sub = Get<TextBlock>("Sub");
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
                        sub.Text = name + T(" nimmt gerade auf. Sobald du die Aufnahme beendest, geht es hier weiter.",
                                     " is recording. Setup continues as soon as you stop the recording.");
                    }
                    else
                    {
                        Note(i < 40 ? "Asking " + name + " to close" : name + " is still running after " + waited.ElapsedMilliseconds + " ms, the user has to close it");
                        sub.Text = i < 40 ? T(name + " wird beendet", "Closing " + name)
                                          : name + T(" läuft noch. Bitte schließe das Fenster und beende es über das Tray-Symbol.",
                                              " is still running. Please close its window and exit it from the tray icon.");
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

    /// <summary>Progress as the scale of the replay buffer: filled ticks and the playhead of the editor.</summary>
    internal sealed class Scale : FrameworkElement
    {
        private static readonly Brush On = Frozen(0xFC, 0xAF, 0x17), Off = Frozen(0x42, 0x42, 0x42), Needle = Frozen(0xF2, 0xF2, 0xF2);
        private double _value;

        private static Brush Frozen(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }

        public double Value
        {
            get => _value;
            set { _value = Math.Max(0, Math.Min(1, value)); InvalidateVisual(); }
        }

        protected override void OnRender(DrawingContext dc)
        {
            const int count = 60;
            double width = ActualWidth - 3, bottom = ActualHeight - 3;
            for (int i = 0; i <= count; i++)
            {
                double height = i % 6 == 0 ? 34 : 22, x = 0.5 + width * i / count;
                dc.DrawRoundedRectangle((double)i / count <= _value ? On : Off, null, new Rect(x, bottom - height, 2, height), 1, 1);
            }
            dc.DrawRoundedRectangle(Needle, null, new Rect(width * _value, 0, 3, ActualHeight), 1.5, 1.5);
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
