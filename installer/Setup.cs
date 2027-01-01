// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
// Window of the WrenClip installer. A single program for the .NET Framework 4.8, which is part of Windows: it asks for the folder and
// options, closes WrenClip cleanly and lets the embedded Inno installer (WrenClip.iss) work invisibly.
//
//   WrenClip-Setup-<version>.exe                      normal installation
//   WrenClip-Setup-<version>.exe --update --lang de   update from within WrenClip: no questions, restarts WrenClip afterwards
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

[assembly: AssemblyTitle("WrenClip Setup")]

namespace WrenClip.Setup
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            Log.Start("setup", args);
            return Wizard.Run(@"Local\WrenClip.Setup", () => new Installer(args));
        }
    }

    internal sealed class Installer : Wizard
    {
        private const int ProgressMessage = 0x8001;  // WM_APP + 1, see WrenClip.iss

        private readonly bool _update;
        private readonly bool _existing;       // WrenClip is already there
        private string _folder;
        private bool _startMenu = true, _desktop, _autostart, _launch = true;
        private readonly bool _autostartBefore;
        private bool _launchPrevious;
        
        public Installer(string[] args) : base(args)
        {
            _update = args.Contains("--update");
            string standard = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", Build.Name);
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(UninstallKey))
                _folder = (key?.GetValue("InstallLocation") as string)?.TrimEnd('\\') ?? standard;
            if (!IsWrenClip(_folder)) _folder = standard;
            _existing = IsWrenClip(_folder);
            if (_existing)
            {
                _startMenu = File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), Build.Name + ".lnk"));
                _desktop = File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Build.Name + ".lnk"));
            }
            bool? stored = Settings.Autostart;
            _autostartBefore = _autostart = stored ?? false;
            Log.Write("SETUP", (_update ? "Update started by WrenClip" : _existing ? "Installation over an existing WrenClip" : "New installation") + ", folder " + _folder);
            Log.Write("SETUP", "Autostart in the settings: " + (stored == null ? "not set" : stored == true ? "on" : "off"));
            Log.Contents(_folder, "Before");
            Log.Traces("Before");

            Window.Title = T("WrenClip installieren", "Install WrenClip");
            Window.Loaded += (s, e) => { if (_update) Install(); };
            // After a failed update the previous version goes on working
            Window.Closing += (s, e) => { if (!Busy && _launchPrevious) { _launchPrevious = false; Launch(); } };
            if (_update) ProgressPage();
            else StartPage();
        }

        private static bool IsWrenClip(string folder) => File.Exists(Path.Combine(folder, "wrenclip.exe")) && Directory.Exists(Path.Combine(folder, "settings"));

        // ---------- Pages ----------

        /// <summary>Everything there is to choose, on one page.</summary>
        private void StartPage()
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string shown = _folder.StartsWith(local + "\\", StringComparison.OrdinalIgnoreCase) ? "%LocalAppData%" + _folder.Substring(local.Length) : _folder;
            string problem = Problem(_folder, out string space);
            var page = new StackPanel();
            page.Children.Add(new TextBlock { Text = T("Installieren nach", "Install to"), FontWeight = FontWeights.Medium, Margin = new Thickness(0, 0, 0, 7) });
            var row = new DockPanel();
            Button change = Action(T("Ändern", "Change"), ChooseFolder);
            change.Margin = new Thickness(8, 0, 0, 0);
            DockPanel.SetDock(change, Dock.Right);
            row.Children.Add(change);
            row.Children.Add(new Border
            {
                Height = 38, CornerRadius = new CornerRadius(5), Background = new SolidColorBrush(Color.FromRgb(0x0E, 0x0E, 0x0E)), Padding = new Thickness(12, 0, 12, 0),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x35, 0x35, 0x35)), BorderThickness = new Thickness(1),
                Child = new TextBlock { Text = shown, ToolTip = _folder, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center },
            });
            page.Children.Add(row);
            TextBlock note = Muted(problem ?? space, 7);
            note.Margin = new Thickness(0, 7, 0, 20);
            if (problem != null) note.Foreground = (Brush)Window.FindResource("Red");
            page.Children.Add(note);
            page.Children.Add(Check(T("Im Startmenü anzeigen", "Show in the Start menu"), null, "Start menu", _startMenu, v => _startMenu = v));
            page.Children.Add(Check(T("Symbol auf dem Desktop", "Desktop icon"), null, "Desktop icon", _desktop, v => _desktop = v));
            page.Children.Add(Check(T("Mit Windows starten", "Start with Windows"), null, "Autostart", _autostart, v => _autostart = v));
            Button install = Action(_existing ? T("Aktualisieren", "Update") : T("Installieren", "Install"), () => { ProgressPage(); Install(); }, true);
            install.IsEnabled = problem == null;
            Fill(_existing ? T("WrenClip aktualisieren", "Update WrenClip") : T("WrenClip installieren", "Install WrenClip"),
                 _existing ? T("Deine Clips und Einstellungen bleiben erhalten.", "Your clips and settings are kept.")
                           : T("Nur für dein Benutzerkonto, ohne Adminrechte.", "Only for your user account, no administrator rights."),
                 page,
                 Action(T("Abbrechen", "Cancel"), Window.Close), install);
        }

        /// <summary>Why the folder won't do, otherwise null. space = space figure.</summary>
        private string Problem(string folder, out string space)
        {
            space = "";
            try
            {
                const long needed = Build.InstalledBytes;
                long free = new DriveInfo(Path.GetPathRoot(folder)).AvailableFreeSpace;
                space = string.Format(T("Braucht {0} MB, {1} GB sind frei", "Needs {0} MB, {1} GB free"), needed / 1000000, free / 1000000000);
                if (free < needed + 100000000) Log.Warn("FOLDER", $"Too little space for {folder}: {free} bytes free, {needed} needed");
                if (free < needed + 100000000) return T("Auf diesem Laufwerk ist zu wenig Platz.", "There is not enough space on this drive.");
                // Test write in the nearest folder that already exists
                string parent = folder;
                while (!Directory.Exists(parent)) parent = Path.GetDirectoryName(parent) ?? throw new DirectoryNotFoundException();
                using (File.Create(Path.Combine(parent, Path.GetRandomFileName()), 1, FileOptions.DeleteOnClose)) { }
                Log.Write("FOLDER", $"{folder} is writable, {free} bytes free, {needed} needed");
                return null;
            }
            catch (Exception e)
            {
                Log.Error("Folder cannot be used: " + folder, e, true);
                return T("In diesen Ordner darf WrenClip nicht schreiben. Bitte wähle einen anderen.", "WrenClip can't write to this folder. Please choose another one.");
            }
        }

        private void ChooseFolder()
        {
            string start = _folder;
            while (!string.IsNullOrEmpty(start) && !Directory.Exists(start)) start = Path.GetDirectoryName(start);
            string chosen = Native.PickFolder(new WindowInteropHelper(Window).Handle, start);
            if (chosen == null) return;
            // Never directly into someone else's folder: updating and uninstalling clean up inside it
            if (!IsWrenClip(chosen) && !string.Equals(Path.GetFileName(chosen.TrimEnd('\\')), "WrenClip", StringComparison.OrdinalIgnoreCase))
                chosen = Path.Combine(chosen, "WrenClip");
            Log.Write("FOLDER", "Chosen: " + chosen);
            _folder = chosen;
            StartPage();
        }

        private void ProgressPage()
        {
            Fill(_existing ? T("WrenClip wird aktualisiert", "Updating WrenClip") : T("WrenClip wird installiert", "Installing WrenClip"),
                 T("Das dauert nur ein paar Sekunden.", "This only takes a few seconds."), ProgressView());
        }

        private void DonePage()
        {
            Fill(_existing ? T("WrenClip ist aktuell", "WrenClip is up to date") : T("WrenClip ist installiert", "WrenClip is installed"),
                 _existing ? T("Deine Clips und Einstellungen sind unverändert.", "Your clips and settings are unchanged.")
                           : T("Im Spiel speicherst du Clips mit einem Tastenkürzel.", "In the game you save clips with a hotkey."),
                 Check(T("WrenClip jetzt starten", "Start WrenClip now"), null, "Start WrenClip", _launch, v => _launch = v),
                 Action(T("Fertig", "Finish"), () => { if (_launch) Launch(); Window.Close(); }, true));
        }

        private void FailPage(string reason)
        {
            Busy = false;
            Log.Fail("SETUP", "Installation failed");
            _launchPrevious = _update && IsWrenClip(_folder);
            Fill(T("Nicht installiert", "Not installed"), reason, ShowLog(),
                 Action(T("Schließen", "Close"), Window.Close), Action(T("Erneut versuchen", "Try again"), () => { ProgressPage(); Install(); }, true));
        }

        private void Launch()
        {
            try
            {
                using (Process p = Process.Start(new ProcessStartInfo(Path.Combine(_folder, "wrenclip.exe")) { WorkingDirectory = _folder, UseShellExecute = false }))
                    Log.Write("SETUP", "WrenClip started, process " + p.Id);
            }
            catch (Exception e) { Log.Error("WrenClip not started", e); MessageBox.Show(Window, e.Message, "WrenClip", MessageBoxButton.OK, MessageBoxImage.Warning); }
        }

        // ---------- Installation ----------

        protected override IntPtr OnMessage(IntPtr hwnd, int msg, IntPtr w, IntPtr l, ref bool handled)
        {
            if (msg == ProgressMessage && Busy) SetProgress(0.1 + 0.9 * Math.Min(1000, Math.Max(0, w.ToInt64())) / 1000);
            return IntPtr.Zero;
        }

        private async void Install()
        {
            Busy = true;
            Cancelled = _launchPrevious = false;
            var backup = new Backup(_folder);
            string temp = Path.Combine(Path.GetTempPath(), "WrenClip-Setup-" + Guid.NewGuid().ToString("N"));
            var clock = Stopwatch.StartNew();
            Log.Write("SETUP", $"Installing {Build.Version} to {_folder}, start menu {_startMenu}, desktop {_desktop}, autostart {_autostart}");
            try
            {
                if (!await CloseWrenClip()) { Busy = false; Window.Close(); return; }
                Status(T("Dateien werden kopiert", "Copying files"));
                NoCancel();
                string[] locked = await Task.Run(() => backup.Locked());
                if (locked != null)
                {
                    string by = locked.Length == 0 ? "" : " (" + string.Join(", ", locked) + ")";
                    FailPage(T($"Ein anderes Programm benutzt gerade Dateien von WrenClip{by}. Es wurde nichts geändert.",
                               $"Another program is using WrenClip's files{by}. Nothing was changed."));
                    return;
                }
                await Task.Run(() => backup.Create());
                Directory.CreateDirectory(temp);
                string payload = Path.Combine(temp, "payload.exe");
                await Task.Run(() => Unpack(payload));

                // Always English: nothing of it is visible, but its messages end up in the log
                var start = new ProcessStartInfo(payload)
                {
                    UseShellExecute = false,
                    Arguments = $"/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CURRENTUSER /LANG=en /DIR=\"{_folder}\" /TASKS=\"{Tasks()}\" " +
                                $"/LOG=\"{Log.InnoFile}\" /PROGRESSWND={new WindowInteropHelper(Window).Handle.ToInt64()}",
                };
                int code;
                Log.Write("SETUP", "Starting the invisible installer: " + start.Arguments);
                using (Process p = Process.Start(start))
                {
                    await Task.Run(() => p.WaitForExit());
                    code = p.ExitCode;
                }
                await Task.Run(() => Log.AppendInno());
                if (code == 0) Log.Write("SETUP", "Invisible installer ended with code " + Log.InnoCode(code));
                else Log.Fail("SETUP", "Invisible installer ended with code " + Log.InnoCode(code));
                Log.Contents(_folder, "After");
                Log.Traces("After");
                if (code != 0)
                {
                    await Task.Run(() => Log.Locks(_folder));
                    bool restored = await Task.Run(() => backup.Restore());
                    FailPage(T($"Dateien ließen sich nicht kopieren (Code {code}). Prüfe, ob WrenClip noch läuft oder ein Virenscanner die Dateien sperrt." + (restored ? " Die bisherige Version ist wieder da." : ""),
                               $"The files could not be copied (code {code}). Check whether WrenClip is still running or an antivirus blocks the files." + (restored ? " The previous version is back." : "")));
                    return;
                }
                await Task.Run(() => backup.Remove());
                if (!_update && _autostart != _autostartBefore)
                {
                    // WrenClip is already installed here; autostart can also be changed in the settings
                    try { Settings.Autostart = _autostart; Log.Write("SETUP", "Autostart in the settings changed to " + (_autostart ? "on" : "off")); }
                    catch (Exception e) { Log.Error("Autostart in the settings not changed", e, true); }
                }
                await FinishProgress();
                Busy = false;
                Log.Write("SETUP", "Installation finished after " + clock.ElapsedMilliseconds + " ms");
                if (_update) { Launch(); Window.Close(); }
                else DonePage();
            }
            catch (Exception e)
            {
                Log.Error("Installation stopped after " + clock.ElapsedMilliseconds + " ms", e);
                await Task.Run(() => backup.Restore());
                FailPage(e.Message);
            }
            finally
            {
                try { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { Log.Error("Temp folder not removed", e, true); }  // otherwise Windows cleans up
            }
        }

        private string Tasks() => string.Join(",", new[] { _startMenu ? "startmenu" : null, _desktop ? "desktop" : null }.Where(t => t != null));

        private void Unpack(string file)
        {
            using (Stream from = Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.exe"))
            using (Stream to = File.Create(file))
            using (var hash = System.Security.Cryptography.SHA256.Create())
            {
                var clock = Stopwatch.StartNew();
                var buffer = new byte[1 << 20];
                long done = 0;
                for (int n; (n = from.Read(buffer, 0, buffer.Length)) > 0;)
                {
                    to.Write(buffer, 0, n);
                    hash.TransformBlock(buffer, 0, n, null, 0);
                    done += n;
                    double part = 0.1 * done / from.Length;
                    Window.Dispatcher.BeginInvoke(new Action(() => SetProgress(part)));
                }
                hash.TransformFinalBlock(buffer, 0, 0);
                Log.Write("SETUP", $"Unpacked {done} bytes in {clock.ElapsedMilliseconds} ms, SHA-256 {BitConverter.ToString(hash.Hash).Replace("-", "").ToLowerInvariant()}");
            }
        }

    }

    /// <summary>The one value from WrenClip's settings that the installer offers. Everything else stays untouched.</summary>
    internal static class Settings
    {
        private static readonly Regex Pattern = new Regex("(\"autostart\"\\s*:\\s*)(true|false)");
        private static string ConfigFile => Build.Test ? Environment.GetEnvironmentVariable("WRENCLIP_SETUP_CONFIG") ?? "" : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WrenClip", "config.json");

        // Since 0.6.0 the settings are kept in a database. If it doesn't exist yet, WrenClip takes over config.json on first start.
        private static string Database => ConfigFile.Length == 0 ? "" : Path.Combine(Path.GetDirectoryName(ConfigFile), "wrenclip.db");
        private const string Key = "settings.general.autostart";

        public static bool? Autostart
        {
            get
            {
                try
                {
                    if (File.Exists(Database))
                    {
                        string stored = Sql("SELECT value FROM key_values WHERE key = '" + Key + "'");
                        return stored == null ? (bool?)null : stored == "true";
                    }
                    Match m = File.Exists(ConfigFile) ? Pattern.Match(File.ReadAllText(ConfigFile)) : Match.Empty;
                    return m.Success ? m.Groups[2].Value == "true" : (bool?)null;
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { Log.Error("Autostart in the settings not readable", e, true); return null; }
            }
            set
            {
                if (File.Exists(Database))
                {
                    Sql("INSERT OR REPLACE INTO key_values(key, value) VALUES('" + Key + "', '" + (value == true ? "true" : "false") + "')");
                    return;
                }
                string on = value == true ? "true" : "false", text = "{\n  \"general\": { \"autostart\": " + on + " }\n}\n";
                if (File.Exists(ConfigFile))
                {
                    string old = File.ReadAllText(ConfigFile);
                    if (Pattern.Matches(old).Count != 1) { Log.Warn("SETUP", "Settings have an unknown structure, autostart is not changed"); return; }  // better change nothing
                    text = Pattern.Replace(old, "${1}" + on);
                }
                Directory.CreateDirectory(Path.GetDirectoryName(ConfigFile));
                string temp = ConfigFile + ".setup";
                File.WriteAllText(temp, text, new UTF8Encoding(false));
                if (File.Exists(ConfigFile)) File.Replace(temp, ConfigFile, null);
                else File.Move(temp, ConfigFile);
            }
        }

        /// <summary>One command; returns the first column of the first row or null.</summary>
        private static string Sql(string command)
        {
            IntPtr db = IntPtr.Zero, row = IntPtr.Zero;
            try
            {
                int code = sqlite3_open_v2(Encoding.UTF8.GetBytes(Database + "\0"), out db, 2, IntPtr.Zero);
                if (code == 0) code = sqlite3_busy_timeout(db, 3000);
                if (code == 0) code = sqlite3_prepare_v2(db, Encoding.UTF8.GetBytes(command + "\0"), -1, out row, IntPtr.Zero);
                if (code == 0) code = sqlite3_step(row);
                if (code == 100) return Marshal.PtrToStringAnsi(sqlite3_column_text(row, 0));
                if (code != 101) throw new IOException("SQLite " + code);
                return null;
            }
            finally
            {
                sqlite3_finalize(row);
                sqlite3_close(db);
            }
        }

        [DllImport("winsqlite3.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern int sqlite3_open_v2(byte[] file, out IntPtr db, int flags, IntPtr vfs);
        [DllImport("winsqlite3.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern int sqlite3_busy_timeout(IntPtr db, int milliseconds);
        [DllImport("winsqlite3.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int length, out IntPtr row, IntPtr tail);
        [DllImport("winsqlite3.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern int sqlite3_step(IntPtr row);
        [DllImport("winsqlite3.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern IntPtr sqlite3_column_text(IntPtr row, int column);
        [DllImport("winsqlite3.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern int sqlite3_finalize(IntPtr row);
        [DllImport("winsqlite3.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern int sqlite3_close(IntPtr db);
    }
}
