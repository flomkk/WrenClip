// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
// Window of the uninstaller, with the same layout as the installer. It sits next to wrenclip.exe as WrenClip-Uninstall.exe and is
// started by the Windows settings. The actual work is done by Inno Setup's invisible uninstaller (unins000.exe).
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


[assembly: AssemblyTitle("WrenClip Uninstall")]

namespace WrenClip.Setup
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            string self = Assembly.GetExecutingAssembly().Location, folder = Path.GetDirectoryName(self);
            int from = Array.IndexOf(args, "--from"), log = Array.IndexOf(args, "--log");
            Log.Start("uninstall", args, log >= 0 && log + 1 < args.Length ? args[log + 1] : null);
            if (from < 0)
            {
                // Carry on from a copy in the temp folder so that this file can be deleted too
                string copy = Path.Combine(Path.GetTempPath(), "WrenClip-Uninstall", Path.GetFileName(self));
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(copy));
                    File.Copy(self, copy, true);
                    string on = Log.File == null ? "" : " --log \"" + Log.File + "\"";
                    using (Process p = Process.Start(new ProcessStartInfo(copy, string.Join(" ", args) + " --from \"" + folder + "\"" + on) { UseShellExecute = false, WorkingDirectory = Path.GetTempPath() }))
                        Log.Write("START", "Continues from " + copy + ", process " + p.Id);
                    return 0;
                }
                catch (IOException e) { Log.Error("Copy in the temp folder not written, probably already running", e, true); return Wizard.Run(@"Local\WrenClip.Uninstall", () => null); }  // Copy is already running: bring it to the front
            }
            if (from + 1 >= args.Length) return 2;
            return Wizard.Run(@"Local\WrenClip.Uninstall", () => new Uninstaller(args, args[from + 1].TrimEnd('\\')));
        }
    }

    internal sealed class Uninstaller : Wizard
    {
        private readonly string _folder;
        private readonly bool _hasSensor;
        private bool _removeSensor;

        protected override bool Backwards => true;

        public Uninstaller(string[] args, string folder) : base(args)
        {
            _folder = folder;
            using (RegistryKey key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\WrenClipSensor"))
                _hasSensor = key != null && !Build.Test && File.Exists(Sensor);
            _removeSensor = _hasSensor;
            Log.Write("REMOVE", "Folder " + _folder + ", CPU temperature service: " + (_hasSensor ? "present" : "not present"));
            Log.Contents(_folder, "Before");
            Log.Traces("Before");
            Window.Title = T("WrenClip deinstallieren", "Uninstall WrenClip");
            ChoicePage();
        }

        private string Sensor => Path.Combine(_folder, "sensor", "wrenclip-sensor.exe");
        private string Inno => Path.Combine(_folder, "unins000.exe");

        private void Steps(int current) =>
            DrawSteps(current, T("Auswahl", "Choose"), T("Bestätigen", "Confirm"), T("Deinstallation", "Uninstall"), T("Fertig", "Done"));

        private Button Danger(string text, Action click)
        {
            Button b = Action(text, click);
            b.Style = (Style)Window.FindResource("Danger");
            return b;
        }

        private void ChoicePage()
        {
            Steps(0);
            var page = new StackPanel();
            if (_hasSensor)
            {
                var box = new CheckBox { Content = T("Auch die CPU-Temperatur entfernen", "Also remove the CPU temperature"), IsChecked = _removeSensor };
                box.Checked += (s, e) => { _removeSensor = true; Log.Write("OPTION", "Remove CPU temperature on"); };
                box.Unchecked += (s, e) => { _removeSensor = false; Log.Write("OPTION", "Remove CPU temperature off"); };
                page.Children.Add(box);
                TextBlock note = Muted(T("Entfernt den Dienst „WrenClip Sensor“. Windows fragt dafür nach Adminrechten.",
                                         "Removes the “WrenClip Sensor” service. Windows will ask for administrator rights."));
                note.Margin = new Thickness(28, -8, 0, 0);
                page.Children.Add(note);
            }
            else page.Children.Add(Muted(_folder));
            Fill(T("WrenClip deinstallieren", "Uninstall WrenClip"), T("Deine Clips und Einstellungen bleiben erhalten.", "Your clips and settings are kept."), page,
                 Action(T("Abbrechen", "Cancel"), Window.Close), Action(T("Weiter", "Next"), ConfirmPage, true));
        }

        private void ConfirmPage()
        {
            Steps(1);
            var page = new StackPanel();
            page.Children.Add(new TextBlock { Text = T("Entfernt wird", "Removed"), FontWeight = FontWeights.SemiBold });
            page.Children.Add(Muted(T("Das Programm, seine Verknüpfungen und der Autostart", "The program, its shortcuts and the startup entry") +
                                    (_removeSensor ? T(", dazu der Dienst für die CPU-Temperatur", ", plus the CPU temperature service") : ""), 2));
            page.Children.Add(new TextBlock { Text = T("Bleibt erhalten", "Kept"), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 16, 0, 0) });
            page.Children.Add(Muted(T("Alle Clips und deine Einstellungen", "All clips and your settings"), 2));
            Fill(T("WrenClip wirklich entfernen?", "Really remove WrenClip?"), T("WrenClip wird dafür beendet. Der Replay-Puffer geht dabei verloren.",
                 "WrenClip will be closed. The replay buffer is lost."), page,
                 Action(T("Zurück", "Back"), ChoicePage), Danger(T("Deinstallieren", "Uninstall"), Remove));
            // The Enter key must not remove anything here
            Window.Dispatcher.BeginInvoke(new Action(() => Get<StackPanel>("Footer").Children[0].Focus()), System.Windows.Threading.DispatcherPriority.ContextIdle);
        }

        private async void Remove()
        {
            Steps(2);
            Busy = true;
            Cancelled = false;
            Fill(T("WrenClip wird entfernt", "Removing WrenClip"), T("Wird vorbereitet", "Preparing"), ProgressView());
            var clock = Stopwatch.StartNew();
            Log.Write("REMOVE", "Removing WrenClip, CPU temperature service: " + (_removeSensor ? "remove too" : _hasSensor ? "keep" : "not present"));
            try
            {
                if (!await CloseWrenClip()) { Busy = false; ChoicePage(); return; }
                Get<StackPanel>("Footer").Children.Clear();
                SetProgress(0.1);
                if (_removeSensor)
                {
                    Get<TextBlock>("Sub").Text = T("CPU-Temperatur wird entfernt", "Removing the CPU temperature");
                    int result = await Task.Run(() => RunAndWait(Sensor, "--remove", true));
                    if (result != 0 && result != 3010) { SensorFailed(); return; }
                    _removeSensor = false;
                }
                SetProgress(0.2);
                Get<TextBlock>("Sub").Text = T("Dateien werden entfernt", "Removing files");
                int total = Math.Max(1, FilesLeft());
                bool leftovers = !File.Exists(Inno);  // second attempt: the invisible uninstaller has already removed itself
                Task<int> work = Task.Run(() => leftovers ? RemoveLeftovers() : RunAndWait(Inno, "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /LOG=\"" + Log.InnoFile + "\"", false));
                // The uninstaller carries on from its own copy: it is done when its file is gone
                for (int i = 0; i < 600 && !(work.IsCompleted && (work.Result != 0 || !File.Exists(Inno))); i++)
                {
                    SetProgress(0.2 + 0.79 * (1 - Math.Min(1.0, (double)FilesLeft() / total)));
                    await Task.Delay(100);
                }
                if (!leftovers) await Task.Run(() => Log.AppendInno());
                if (!leftovers) Log.Write("REMOVE", "Invisible uninstaller: " + (!work.IsCompleted ? "still running after 60 s" : work.Result == -1 ? "not started" : "code " + Log.InnoCode(work.Result)));
                Log.Contents(_folder, "After");
                Log.Traces("After");
                Busy = false;
                if (File.Exists(Inno) || File.Exists(Path.Combine(_folder, "wrenclip.exe")))
                {
                    await Task.Run(() => Log.Locks(_folder));
                    Failed(T("Einige Dateien ließen sich nicht entfernen. Prüfe, ob WrenClip noch läuft.", "Some files could not be removed. Check whether WrenClip is still running."));
                    return;
                }
                new Backup(_folder).RemoveOld();
                await FinishProgress();
                Log.Write("REMOVE", "Removed after " + clock.ElapsedMilliseconds + " ms");
                DonePage();
            }
            catch (Exception e)
            {
                Log.Error("Removal stopped after " + clock.ElapsedMilliseconds + " ms", e);
                Failed(e.Message);
            }
        }

        /// <summary>What was still locked in the first attempt. Only WrenClip's own files and folders, the same ones an update replaces (WrenClip.iss).</summary>
        private int RemoveLeftovers()
        {
            Log.Write("REMOVE", "The invisible uninstaller has already finished, removing the rest");
            foreach (string name in new[] { "sensor", "recorder", "settings", "wrenclip.exe", "WrenClip-Uninstall.exe" })
            {
                string path = Path.Combine(_folder, name);
                try
                {
                    if (Directory.Exists(path)) Directory.Delete(path, true);
                    else if (File.Exists(path)) File.Delete(path);
                    else continue;
                    Log.Write("REMOVE", "Deleted " + path);
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { Log.Error("Not deleted: " + path, e); }
            }
            try { if (Directory.Exists(_folder) && !Directory.EnumerateFileSystemEntries(_folder).Any()) Directory.Delete(_folder); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { Log.Error("Folder not deleted", e, true); }
            return 0;
        }

        private int FilesLeft()
        {
            try { return Directory.Exists(_folder) ? Directory.GetFiles(_folder, "*", SearchOption.AllDirectories).Length : 0; }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { return 0; }  // folder is just disappearing
        }

        /// <summary>Exit code, -1 = not started, for example because the admin prompt was declined.</summary>
        private static int RunAndWait(string exe, string arguments, bool admin)
        {
            try
            {
                Log.Write("REMOVE", "Starting " + exe + " " + arguments + (admin ? " (with administrator rights)" : ""));
                using (Process p = Process.Start(new ProcessStartInfo(exe, arguments) { UseShellExecute = admin, Verb = admin ? "runas" : "", WorkingDirectory = Path.GetTempPath() }))
                {
                    p.WaitForExit();
                    Log.Write("REMOVE", Path.GetFileName(exe) + " ended with code " + (admin ? SensorCode(p.ExitCode) : p.ExitCode.ToString(CultureInfo.InvariantCulture)));
                    return p.ExitCode;
                }
            }
            catch (System.ComponentModel.Win32Exception e)
            {
                if (e.NativeErrorCode == 1223) Log.Warn("REMOVE", "Administrator rights declined");
                else Log.Error(Path.GetFileName(exe) + " not started", e);
                return -1;
            }
        }

        /// <summary>Exit codes of wrenclip-sensor.exe (src/sensor/main.cpp).</summary>
        private static string SensorCode(int code)
        {
            switch (code)
            {
                case 0: return "0 (success)";
                case 11: return "11 (driver PawnIO could not be removed)";
                case 12: return "12 (service could not be removed)";
                case 3010: return "3010 (success, Windows needs a restart)";
                default: return code.ToString(CultureInfo.InvariantCulture);
            }
        }

        private void SensorFailed()
        {
            Busy = false;
            Log.Fail("REMOVE", "CPU temperature service not removed, WrenClip is unchanged");
            Fill(T("CPU-Temperatur nicht entfernt", "CPU temperature not removed"),
                 T("Ohne Adminrechte bleibt der Dienst „WrenClip Sensor“ auf diesem PC. WrenClip selbst ist noch vollständig da.",
                   "Without administrator rights the “WrenClip Sensor” service stays on this PC. WrenClip itself is still complete."), ShowLog(),
                 Action(T("Dienst behalten", "Keep service"), () => { _removeSensor = false; Remove(); }), Action(T("Erneut versuchen", "Try again"), Remove, true));
        }

        private void Failed(string reason)
        {
            Busy = false;
            Log.Fail("REMOVE", "WrenClip not fully removed");
            Fill(T("Nicht vollständig entfernt", "Not fully removed"), reason, ShowLog(),
                 Action(T("Schließen", "Close"), Window.Close), Action(T("Erneut versuchen", "Try again"), Remove, true));
        }

        private void DonePage()
        {
            Steps(3);
            string clips = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "WrenClip");
            Button finish = Action(T("Fertig", "Finish"), Window.Close, true);
            Fill(T("WrenClip ist entfernt", "WrenClip is removed"), T("Deine Clips und Einstellungen sind noch da.", "Your clips and settings are still here."), null,
                 Directory.Exists(clips) ? new[] { Action(T("Clips öffnen", "Open clips"), () => Process.Start("explorer.exe", "\"" + clips + "\"")), finish } : new[] { finish });
        }
    }
}
