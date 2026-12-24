// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace WrenClip.Setup
{
    /// <summary>
    /// Copy of the installed version while its files are being replaced: the invisible installer deletes old folders first and
    /// does not bring them back if it fails. Lies next to the program folder. If the PC loses power, it is still there for the next attempt.
    /// </summary>
    internal sealed class Backup
    {
        private readonly string _folder, _copy;
        private bool _ready;

        public Backup(string folder)
        {
            _folder = folder;
            _copy = folder + ".setup-backup";
        }

        /// <summary>null = everything can be replaced, otherwise the names of the programs that prevent it. Waits a few seconds, for example for a virus scan.</summary>
        public string[] Locked()
        {
            if (!Directory.Exists(_folder)) return null;
            string file = null;
            for (int i = 0; i < 10; i++)
            {
                file = Directory.GetFiles(_folder, "*", SearchOption.AllDirectories).FirstOrDefault(InUse);
                if (file == null) return null;
                Thread.Sleep(500);
            }
            Log.Fail("SETUP", "Still in use after 5 s, nothing is changed: " + file);
            return Log.Locks(_folder);
        }

        private static bool InUse(string file)
        {
            // Delete and write, everything shared: only fails if somebody really prevents replacing the file
            using (var handle = CreateFileW(file, 0x10000 | 2, 7, IntPtr.Zero, 3, 0, IntPtr.Zero))
                return handle.IsInvalid && Marshal.GetLastWin32Error() == 32;
        }

        /// <summary>Without a copy (disk full) the installation goes on as well, as a repair must always be possible.</summary>
        public void Create()
        {
            if (!File.Exists(Path.Combine(_folder, "wrenclip.exe"))) return;
            try
            {
                if (Directory.Exists(_copy)) Log.Warn("BACKUP", "Copy of an interrupted installation found, it is kept: " + _copy);
                else
                {
                    var clock = Stopwatch.StartNew();
                    string unfinished = _copy + ".part";
                    if (Directory.Exists(unfinished)) Directory.Delete(unfinished, true);
                    int count = Copy(_folder, unfinished);
                    Directory.Move(unfinished, _copy);  // only a complete copy has the right name
                    Log.Write("BACKUP", $"Installed version saved to {_copy}, {count} files, {clock.ElapsedMilliseconds} ms");
                }
                _ready = true;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { Log.Error("No copy of the installed version", e, true); }
        }

        /// <summary>true = the previous version is complete again.</summary>
        public bool Restore()
        {
            if (!_ready) return false;
            try
            {
                Log.Write("BACKUP", "Previous version restored, " + Copy(_copy, _folder) + " files");
                Remove();
                return true;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                Log.Error("Previous version not completely restored, the copy stays at " + _copy, e);
                return false;
            }
        }

        public void Remove()
        {
            if (!_ready) return;
            try { Directory.Delete(_copy, true); Log.Write("BACKUP", "Copy removed"); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { Log.Error("Copy not removed: " + _copy, e, true); }
            _ready = false;
        }

        /// <summary>When uninstalling: a copy that an interrupted installation has left behind.</summary>
        public void RemoveOld()
        {
            _ready = Directory.Exists(_copy);
            Remove();
        }

        /// <summary>Leaves out files that are already there unchanged: they may be the ones that are locked.</summary>
        private static int Copy(string from, string to)
        {
            int count = 0;
            Directory.CreateDirectory(to);
            foreach (FileInfo file in new DirectoryInfo(from).GetFiles("*", SearchOption.AllDirectories))
            {
                var target = new FileInfo(Path.Combine(to, file.FullName.Substring(from.Length).TrimStart('\\')));
                if (target.Exists && target.Length == file.Length && target.LastWriteTimeUtc == file.LastWriteTimeUtc) continue;
                target.Directory.Create();
                file.CopyTo(target.FullName, true);
                count++;
            }
            return count;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string file, uint access, uint share, IntPtr security, uint mode, uint flags, IntPtr template);
    }
}
