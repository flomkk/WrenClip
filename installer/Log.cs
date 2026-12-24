// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
// Log of installer and uninstaller, always in English. One file per run in %LOCALAPPDATA%\WrenClip\logs:
//   setup_2026-12-24_00-50-49.log, uninstall_2026-12-24_00-50-49.log (the last ten of each are kept)
// The detailed log of the invisible Inno installer is appended at the end of the same file, so one file is enough for support.
// Nothing in here may ever stop an installation: if writing fails, setup continues without a log.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace WrenClip.Setup
{
    internal static class Log
    {
        private const int Keep = 10;
        private static readonly object Gate = new object();
        private static StreamWriter _out;
        private static bool _crashing;

        /// <summary>The log file of this run or null.</summary>
        public static string File { get; private set; }

        /// <summary>kind = "setup" or "uninstall". existing = go on writing to the file of the first process.</summary>
        public static void Start(string kind, string[] args, string existing = null)
        {
            AppDomain.CurrentDomain.UnhandledException += (s, e) => Crash("Unhandled exception, the program ends", e.ExceptionObject as Exception);
            TaskScheduler.UnobservedTaskException += (s, e) => Error("Unobserved exception in the background", e.Exception);
            foreach (string folder in existing != null ? new[] { Path.GetDirectoryName(existing) } : new[] { Folder(), Fallback })
            {
                try
                {
                    Directory.CreateDirectory(folder);
                    if (existing == null) Prune(folder, kind);
                    string file = existing ?? Path.Combine(folder, kind + "_" + DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture) + ".log");
                    // Two starts within one second share the file
                    _out = new StreamWriter(new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete), new UTF8Encoding(false)) { AutoFlush = true };
                    File = file;
                    break;
                }
                catch (Exception) { }  // next folder
            }
            Write("START", (existing == null ? "" : "Continued by the copy in the temp folder: ") + "WrenClip " + kind + " " + Build.Version + (Build.Test ? " (test build)" : ""));
            Try("program", () =>
            {
                using (Process self = Process.GetCurrentProcess())
                    Write("START", "Program " + Assembly.GetExecutingAssembly().Location + ", process " + self.Id + ", session " + self.SessionId +
                                   ", arguments: " + (args.Length == 0 ? "none" : string.Join(" ", args)));
            });
            if (existing == null) Computer();
        }

        private static string Fallback => Path.Combine(Path.GetTempPath(), "WrenClip-Setup-Logs");

        private static string Folder()
        {
            if (Build.Test && Environment.GetEnvironmentVariable("WRENCLIP_SETUP_LOGS") is string test) return test;
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Build.Name, "logs");
        }

        private static void Prune(string folder, string kind)
        {
            // The names contain the date: sorted by name is sorted by age
            foreach (string old in Directory.GetFiles(folder, kind + "_????-??-??_*.log").OrderByDescending(f => f, StringComparer.OrdinalIgnoreCase).Skip(Keep - 1))
                try { System.IO.File.Delete(old); } catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
        }

        // ---------- writing ----------

        public static void Write(string area, string text) => Line("INFO ", area, text);
        public static void Warn(string area, string text) => Line("WARN ", area, text);
        public static void Fail(string area, string text) => Line("ERROR", area, text);

        private static readonly string Profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        /// <summary>The Windows user name does not belong in a log that people pass on, as in settings/DebugLog.cs.</summary>
        private static string HideProfile(string text)
        {
            for (int i; Profile.Length > 0 && (i = text.IndexOf(Profile, StringComparison.OrdinalIgnoreCase)) >= 0;)
                text = text.Substring(0, i) + "%USERPROFILE%" + text.Substring(i + Profile.Length);
            return text;
        }

        private static void Line(string level, string area, string text)
        {
            text = HideProfile(text);
            lock (Gate)
            {
                try { _out?.WriteLine($"{DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)} [{level}] [{area,-7}] {text.Replace("\r", "").Replace("\n", "\n    ")}"); }
                catch (Exception) { }  // disk full, folder gone
            }
        }

        /// <summary>
        /// .NET and Windows give their texts only in the language of Windows, the log is always in English: own texts for the errors
        /// that happen during an installation, plus the file it is about. Everything else keeps its original text and can be looked up by its code.
        /// </summary>
        private static string English(Exception e)
        {
            int code = e is System.ComponentModel.Win32Exception win ? win.NativeErrorCode
                     : e is UnauthorizedAccessException ? 5
                     : e is IOException && (e.HResult & 0xFFFF0000) == 0x80070000 ? e.HResult & 0xFFFF : 0;
            string text = WindowsError(code);
            if (text == null) return e.Message;
            // The message names the file or registry key in quotes, which differ by language
            var name = System.Text.RegularExpressions.Regex.Match(e.Message, @"[""'\u201C\u201E\u00AB]([^""'\u201C\u201D\u201E\u00BB]+)[""'\u201C\u201D\u00BB]");
            return text + (name.Success ? " (" + name.Groups[1].Value + ")" : "");
        }

        private static string WindowsError(int code)
        {
            switch (code)
            {
                case 2: return "File not found";
                case 3: return "Folder not found";
                case 5: return "Access denied";
                case 8: case 14: case 1450: return "Not enough memory or system resources";
                case 19: return "The drive is write-protected";
                case 21: return "The drive is not ready";
                case 23: case 1117: case 1392: return "The drive or file is damaged";
                case 32: case 33: return "The file is in use by another process";
                case 80: case 183: return "The file already exists";
                case 112: return "The drive is full";
                case 145: return "The folder is not empty";
                case 193: case 216: return "Not a valid program for this version of Windows";
                case 206: return "The path is too long";
                case 225: case 226: return "Blocked by the antivirus as malicious or unwanted";
                case 740: return "Administrator rights required";
                case 1223: return "Canceled by the user";
                case 1260: return "Blocked by a group policy";
                case 4551: return "Blocked by Smart App Control or an application control policy";
                default: return null;
            }
        }

        /// <summary>Exception with type, error codes, causes and stack.</summary>
        public static void Error(string what, Exception e, bool warning = false)
        {
            var text = new StringBuilder(what);
            for (Exception x = e; x != null; x = x.InnerException)
            {
                text.Append(x == e ? ": " : "\ncaused by: ").Append(x.GetType().FullName).Append(" 0x").Append(x.HResult.ToString("X8"));
                if (x is System.ComponentModel.Win32Exception win) text.Append(", Windows error ").Append(win.NativeErrorCode);
                text.Append(": ").Append(English(x));
            }
            if (e?.StackTrace != null) text.Append('\n').Append(e.StackTrace);
            Line(warning ? "WARN " : "ERROR", "EXCEPT", text.ToString());
        }

        public static void Crash(string what, Exception e)
        {
            if (_crashing) return;  // the dispatcher and the process report the same one
            _crashing = true;
            Error(what, e);
        }

        /// <summary>For information that is only nice to have: an error is logged and ignored.</summary>
        public static void Try(string what, Action action)
        {
            try { action(); }
            catch (Exception e) { Warn("SYSTEM", what + " not available: " + e.GetType().Name + ": " + e.Message); }
        }

        // ---------- log of the Inno installer ----------

        /// <summary>Where the invisible installer should write. If this program is killed, the file simply stays there.</summary>
        public static string InnoFile => File == null ? Path.Combine(Path.GetTempPath(), "WrenClip-inno.log") : Path.ChangeExtension(File, ".files.log");

        /// <summary>Appends its log to this one. Waits a moment: the uninstaller finishes in its own copy.</summary>
        public static void AppendInno()
        {
            string file = InnoFile;
            try
            {
                string text = null;
                for (int i = 0; text == null; i++)
                {
                    if (!System.IO.File.Exists(file)) { Warn("INNO", "No log from the invisible installer: " + file); return; }
                    try
                    {
                        using (var reader = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, i < 50 ? FileShare.Read : FileShare.ReadWrite | FileShare.Delete)))
                            text = reader.ReadToEnd();
                    }
                    catch (IOException) when (i < 50) { Thread.Sleep(100); }
                }
                Write("INNO", "Log of the invisible installer, " + text.Split('\n').Length + " lines\n" + text.TrimEnd());
                if (File != null) System.IO.File.Delete(file);
            }
            catch (Exception e) { Error("Log of the invisible installer not readable, it stays at " + file, e, true); }
        }

        /// <summary>Exit codes of Inno Setup, https://jrsoftware.org/ishelp/topic_setupexitcodes.htm</summary>
        public static string InnoCode(int code)
        {
            switch (code)
            {
                case 0: return "0 (success)";
                case 1: return "1 (could not initialize)";
                case 2: return "2 (canceled before the installation started)";
                case 3: return "3 (fatal error while preparing the next step)";
                case 4: return "4 (fatal error during the installation)";
                case 5: return "5 (canceled during the installation; without dialogs also after an error with a file, see INNO)";
                case 6: return "6 (terminated by a debugger)";
                case 7: return "7 (cannot start, WrenClip is probably still running)";
                case 8: return "8 (cannot start, Windows needs a restart first)";
                default: return code + " (0x" + code.ToString("X8") + ", ended from outside or crashed)";
            }
        }

        // ---------- computer ----------

        private static void Computer()
        {
            Try("Windows version", () =>
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                    Write("SYSTEM", $"Windows build {key.GetValue("CurrentBuild")}.{key.GetValue("UBR")} {key.GetValue("DisplayVersion")}, {key.GetValue("EditionID")}, " +
                                    (Environment.Is64BitOperatingSystem ? "64-bit " : "32-bit ") + Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE"));
            });
            Try(".NET Framework version", () =>
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full"))
                    Write("SYSTEM", $".NET Framework {key.GetValue("Version")}, release {key.GetValue("Release")}, language {CultureInfo.CurrentUICulture.Name}, region {CultureInfo.CurrentCulture.Name}");
            });
            Try("user rights", () =>
            {
                using (WindowsIdentity user = WindowsIdentity.GetCurrent())
                    Write("SYSTEM", "Administrator rights: " + (new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator) ? "yes" : "no"));
            });
            Try("drives", () =>
            {
                foreach (DriveInfo drive in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady))
                    Write("SYSTEM", $"Drive {drive.Name} {drive.DriveFormat}, {drive.AvailableFreeSpace / 1000000} MB of {drive.TotalSize / 1000000} MB free");
            });
            Write("SYSTEM", "Temp folder " + Path.GetTempPath());
            Try("app protection", () =>
            {
                // Both can block an unsigned installer without any message
                object smart = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\CI\Policy", "VerifiedAndReputablePolicyState", null);
                object folders = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows Defender\Windows Defender Exploit Guard\Controlled Folder Access", "EnableControlledFolderAccess", null);
                Write("SYSTEM", "Smart App Control " + (smart == null ? "not present" : smart.Equals(1) ? "on" : smart.Equals(2) ? "evaluating" : "off") +
                                ", controlled folder access " + (folders == null || folders.Equals(0) ? "off" : folders.Equals(1) ? "on" : "mode " + folders));
            });
            // Asking the Security Center can take seconds, setup does not wait for it
            Task.Run(() => Try("antivirus", () =>
            {
                using (var search = new System.Management.ManagementObjectSearcher(@"root\SecurityCenter2", "SELECT displayName, productState FROM AntiVirusProduct"))
                using (var found = search.Get())
                    foreach (System.Management.ManagementBaseObject product in found)
                        Write("SYSTEM", $"Antivirus {product["displayName"]}, state 0x{Convert.ToUInt32(product["productState"], CultureInfo.InvariantCulture):X6}");
            }));
        }

        // ---------- program folder and files ----------

        /// <summary>What is in the program folder: number and size of the files, versions of the programs.</summary>
        public static void Contents(string folder, string when) => Try("program folder", () =>
        {
            if (!Directory.Exists(folder)) { Write("FILES", when + ": folder does not exist: " + folder); return; }
            FileInfo[] files = new DirectoryInfo(folder).GetFiles("*", SearchOption.AllDirectories);
            Write("FILES", $"{when}: {folder}, {files.Length} files, {files.Sum(f => f.Length)} bytes");
            foreach (FileInfo f in files.Where(f => f.Extension.Equals(".exe", StringComparison.OrdinalIgnoreCase)))
                Write("FILES", $"  {f.FullName.Substring(folder.Length).TrimStart('\\')}, {f.Length} bytes, version {FileVersionInfo.GetVersionInfo(f.FullName).ProductVersion?.Trim()}");
        });

        /// <summary>Shortcuts, autostart, entry in the Windows list of programs and services.</summary>
        public static void Traces(string when) => Try("entries in Windows", () =>
        {
            string Link(Environment.SpecialFolder place) => System.IO.File.Exists(Path.Combine(Environment.GetFolderPath(place), Build.Name + ".lnk")) ? "yes" : "no";
            Write("ENTRIES", $"{when}: start menu {Link(Environment.SpecialFolder.Programs)}, desktop {Link(Environment.SpecialFolder.DesktopDirectory)}");
            using (RegistryKey run = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
                Write("ENTRIES", "  autostart: " + (run?.GetValue("WrenClip") ?? "none"));
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\{" + Build.Id + "}_is1"))
                Write("ENTRIES", key == null ? "  Windows list of programs: no entry"
                                             : $"  Windows list of programs: version {key.GetValue("DisplayVersion")}, folder {key.GetValue("InstallLocation")}, uninstall {key.GetValue("UninstallString")}");
            foreach (string service in new[] { "WrenClipSensor", "PawnIO" })
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + service))
                    if (key != null) Write("ENTRIES", $"  service {service}: start type {key.GetValue("Start")}, {key.GetValue("ImagePath")}");
        });

        /// <summary>Which programs keep files of the folder open, by name. Asks Windows (Restart Manager), touches no process.</summary>
        public static string[] Locks(string folder)
        {
            var names = new List<string>();
            Try("locked files", () => FindLocks(folder, names));
            return names.Distinct().ToArray();
        }

        private static void FindLocks(string folder, List<string> names)
        {
            if (!Directory.Exists(folder)) return;
            string[] files = Directory.GetFiles(folder, "*", SearchOption.AllDirectories);
            if (files.Length == 0) return;
            if (RmStartSession(out uint session, 0, new StringBuilder(64)) != 0) return;
            try
            {
                int code = RmRegisterResources(session, (uint)files.Length, files, 0, IntPtr.Zero, 0, null);
                var found = new RmProcess[32];
                uint count = (uint)found.Length, reasons = 0;
                if (code == 0) code = RmGetList(session, out uint _, ref count, found, ref reasons);
                if (code != 0) { Warn("LOCKS", "Windows could not say who keeps files open, error " + code); return; }
                if (count == 0) Write("LOCKS", "No program keeps files of the folder open");
                for (int i = 0; i < count; i++)
                {
                    Warn("LOCKS", $"In use by {found[i].AppName} (process {found[i].Id}, service \"{found[i].Service}\")");
                    names.Add(found[i].AppName);
                }
            }
            finally { RmEndSession(session); }
        }

        /// <summary>Opens the folder in Explorer with the log selected.</summary>
        public static void Show()
        {
            try { Process.Start("explorer.exe", "/select,\"" + File + "\""); }
            catch (System.ComponentModel.Win32Exception e) { Error("Explorer not started", e); }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct RmProcess
        {
            public int Id;
            public System.Runtime.InteropServices.ComTypes.FILETIME Started;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string AppName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string Service;
            public int Type;
            public uint Status, Session;
            [MarshalAs(UnmanagedType.Bool)] public bool Restartable;
        }

        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern int RmStartSession(out uint session, int flags, StringBuilder key);
        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern int RmRegisterResources(uint session, uint files, string[] names, uint apps, IntPtr app, uint services, string[] service);
        [DllImport("rstrtmgr.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern int RmGetList(uint session, out uint needed, ref uint count, [In, Out] RmProcess[] found, ref uint reasons);
        [DllImport("rstrtmgr.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern int RmEndSession(uint session);
    }
}
