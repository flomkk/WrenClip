// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace WrenClip.Settings;

/// <summary>Windows Credential Manager (same entries as the C++ core).</summary>
internal static class Credentials
{
    public const string ClientSecret = "WrenClip/YouTube/ClientSecret";
    public const string RefreshToken = "WrenClip/YouTube/RefreshToken";

    public static void Write(string target, string secret)
    {
        byte[] blob = Encoding.UTF8.GetBytes(secret);
        IntPtr mem = Marshal.AllocHGlobal(blob.Length);
        try
        {
            Marshal.Copy(blob, 0, mem, blob.Length);
            var c = new CREDENTIAL
            {
                Type = 1, // CRED_TYPE_GENERIC
                TargetName = target,
                CredentialBlobSize = (uint)blob.Length,
                CredentialBlob = mem,
                Persist = 2, // CRED_PERSIST_LOCAL_MACHINE
                UserName = "WrenClip",
            };
            if (!CredWrite(ref c, 0)) throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally
        {
            // Overwrite the plaintext in memory
            Marshal.Copy(new byte[blob.Length], 0, mem, blob.Length);
            Marshal.FreeHGlobal(mem);
            Array.Clear(blob);
        }
    }

    public static bool Exists(string target)
    {
        if (!CredRead(target, 1, 0, out IntPtr p)) return false;
        CredFree(p);
        return true;
    }

    public static void Delete(string target) => CredDelete(target, 1, 0);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CREDENTIAL
    {
        public uint Flags;
        public uint Type;
        public string TargetName;
        public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWrite(ref CREDENTIAL credential, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredRead(string target, uint type, uint flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDelete(string target, uint type, uint flags);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr buffer);
}

/// <summary>Snapshot of the core; default = not running or not responding.</summary>
internal readonly record struct CoreStatus(bool Running, bool Recording, bool Replay, bool Saving, int Buffered, int Total, int RecordingSeconds, string Encoder)
{
    /// <summary>The core is running but not responding right now. What it is doing is then unknown.</summary>
    public bool Hung { get; init; }
    /// <summary>Source "game": Replay is on, but no game is running, so nothing is being recorded.</summary>
    public bool Waiting { get; init; }
}

/// <summary>Actions of the core, values like HotkeyAction in src/app/Hotkeys.h.</summary>
internal enum CoreAction { ToggleRecording = 1, SaveReplay = 2, ToggleReplay = 3, ToggleOverlay = 4, Screenshot = 5, Region = 6, LastRegion = 7, ActiveWindow = 8 }

/// <summary>Connection to the running core (WrenClipEncoder.exe): reload configuration, query status, trigger actions.</summary>
internal static class CoreWindow
{
    public static bool IsRunning => FindWindow("WrenClipCoreWindow", null) != IntPtr.Zero;

    /// <summary>wrenclip.exe in the program folder, which keeps the recorder alive; 0 = not running.</summary>
    public static int MainProcessId()
    {
        IntPtr h = FindWindow("WrenClipMainWindow", null);
        return h != IntPtr.Zero && GetWindowThreadProcessId(h, out int id) != 0 ? id : 0;
    }

    /// <summary>Live status of the core; layout of the 64 bits see App::QueryStatus (src/app/App.cpp).</summary>
    public static CoreStatus Query()
    {
        IntPtr h = FindWindow("WrenClipCoreWindow", null);
        if (h == IntPtr.Zero) return default;
        if (SendMessageTimeout(h, RegisterWindowMessage("WrenClip.QueryStatus"), IntPtr.Zero, IntPtr.Zero, SmtoAbortIfHung, 400, out IntPtr reply) == IntPtr.Zero)
            return IsRunning ? new CoreStatus { Hung = true } : default;
        long v = reply.ToInt64();
        if ((v & 8) == 0) return default;  // older core without this query
        string backend = ((v >> 8) & 15) switch { 1 => "NVENC", 2 => "AMF", 3 => "Quick Sync", 4 => "x264", 5 => "SVT-AV1", _ => "" };
        string codec = ((v >> 12) & 15) switch { 1 => "H.264", 2 => "HEVC", 3 => "AV1", _ => "" };
        return new CoreStatus(true, (v & 1) != 0, (v & 2) != 0, (v & 4) != 0, (int)(v >> 16 & 0x3FFF), (int)(v >> 30 & 0x3FFF),
                              (int)(v >> 44 & 0x7FFFF), backend.Length > 0 ? $"{backend}, {codec}" : "") { Waiting = v < 0 };
    }

    /// <summary>The game being captured: hash of its key in the list (GameStore.ByHash), 1 = the desktop, 0 = none or unknown.</summary>
    public static uint QueryGame()
    {
        IntPtr h = FindWindow("WrenClipCoreWindow", null);
        if (h == IntPtr.Zero || SendMessageTimeout(h, RegisterWindowMessage("WrenClip.QueryGame"), IntPtr.Zero, IntPtr.Zero, SmtoAbortIfHung, 400, out IntPtr reply) == IntPtr.Zero) return 0;
        return (uint)reply.ToInt64();
    }

    /// <summary>Triggers the same action in the core as the corresponding hotkey.</summary>
    public static void Send(CoreAction action)
    {
        IntPtr h = FindWindow("WrenClipCoreWindow", null);
        if (h != IntPtr.Zero) PostMessage(h, RegisterWindowMessage("WrenClip.Action"), (IntPtr)(int)action, IntPtr.Zero);
    }

    /// <summary>Suspend hotkeys; expires in the core after 3 s, so repeat every second.</summary>
    public static void SuspendHotkeys() => HotkeyMode(1, IntPtr.Zero);

    /// <summary>Only report hotkeys instead of executing them: the window gets HotkeyPressedMessage, wParam = CoreAction. Repeat every second.</summary>
    public static void TestHotkeys(IntPtr hwnd) => HotkeyMode(2, hwnd);

    public static void ResumeHotkeys() => HotkeyMode(0, IntPtr.Zero);

    public static uint HotkeyPressedMessage { get; } = RegisterWindowMessage("WrenClip.HotkeyPressed");

    private static void HotkeyMode(int mode, IntPtr hwnd)
    {
        IntPtr h = FindWindow("WrenClipCoreWindow", null);
        // In order: Suspend and Resume must not overtake each other, and the box should not wait for the core
        if (h != IntPtr.Zero) PostMessage(h, RegisterWindowMessage("WrenClip.HotkeyMode"), (IntPtr)mode, hwnd);
    }

    /// <summary>Hotkeys taken by another program. null = the core is not running or does not know the query.</summary>
    public static HashSet<CoreAction>? FailedHotkeys()
    {
        IntPtr h = FindWindow("WrenClipCoreWindow", null);
        if (h == IntPtr.Zero || SendMessageTimeout(h, RegisterWindowMessage("WrenClip.HotkeyStatus"), IntPtr.Zero, IntPtr.Zero, SmtoAbortIfHung, 400, out IntPtr reply) == IntPtr.Zero)
            return null;
        long bits = reply.ToInt64();
        return (bits & 0x100) == 0 ? null : Enum.GetValues<CoreAction>().Where(a => (bits & 1L << ((int)a - 1)) != 0).ToHashSet();
    }

    /// <summary>One counter of the recorder, numbers see App::QueryPerformance. null = not running or an older recorder.</summary>
    public static long? Performance(int value)
    {
        IntPtr h = FindWindow("WrenClipCoreWindow", null);
        if (h == IntPtr.Zero || SendMessageTimeout(h, RegisterWindowMessage("WrenClip.Performance"), value, IntPtr.Zero, SmtoAbortIfHung, 400, out IntPtr reply) == IntPtr.Zero)
            return null;
        return reply == IntPtr.Zero ? null : reply.ToInt64() - 1;
    }

    /// <summary>Shows a sample notification. false = the core is not running.</summary>
    /// <param name="kind">kind as ToastKind in the core, -1 = the general sample notification.</param>
    public static bool TestNotice(bool sound, int kind = -1)
    {
        IntPtr h = FindWindow("WrenClipCoreWindow", null);
        return h != IntPtr.Zero && PostMessage(h, RegisterWindowMessage("WrenClip.TestNotice"), sound ? 1 : 0, kind + 1);
    }

    /// <summary>Puts a finished file from the output folder into the upload queue. false = rejected or core not reachable.</summary>
    public static bool Upload(string path) => SendText(0x4C435550, path);

    /// <summary>
    /// Has the core reopen the UI with these arguments. That way it stays its child process, and Task Manager shows
    /// both as one group. false = core not reachable or too old.
    /// </summary>
    public static bool Reopen(string arguments)
    {
        AllowSetForegroundWindow(-1);  // the new window should be in front again
        return SendText(0x4C435250, arguments);
    }

    /// <summary>Notification of the recorder (kind: info, saved, error). false = core not reachable or too old.</summary>
    public static bool Notice(string kind, string title, string text)
    {
        static string Line(string s) => s.Replace("\r", "").Replace('\n', ' ');
        return SendText(0x4C434E54, $"{Line(kind)}\n{Line(title)}\n{Line(text)}");
    }

    private static bool SendText(int id, string value)
    {
        IntPtr h = FindWindow("WrenClipCoreWindow", null);
        if (h == IntPtr.Zero) return false;
        IntPtr text = Marshal.StringToHGlobalUni(value);
        try
        {
            var data = new COPYDATASTRUCT { Id = id, Size = (value.Length + 1) * 2, Data = text };
            return SendCopyData(h, WmCopyData, IntPtr.Zero, ref data, SmtoAbortIfHung, 3000, out IntPtr reply) != IntPtr.Zero && reply != IntPtr.Zero;
        }
        finally
        {
            Marshal.FreeHGlobal(text);
        }
    }

    private const uint SmtoAbortIfHung = 2, WmCopyData = 0x4A;

    [StructLayout(LayoutKind.Sequential)]
    private struct COPYDATASTRUCT
    {
        public IntPtr Id;
        public int Size;
        public IntPtr Data;
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
    private static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint msg, IntPtr w, IntPtr l, uint flags, uint timeout, out IntPtr result);

    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
    private static extern IntPtr SendCopyData(IntPtr hwnd, uint msg, IntPtr w, ref COPYDATASTRUCT l, uint flags, uint timeout, out IntPtr result);

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);

    public static void RequestReload()
    {
        IntPtr h = FindWindow("WrenClipCoreWindow", null);
        if (h != IntPtr.Zero) PostMessage(h, RegisterWindowMessage("WrenClip.ReloadConfig"), IntPtr.Zero, IntPtr.Zero);
    }

    [DllImport("user32.dll", EntryPoint = "FindWindowW", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? cls, string? title);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out int pid);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);

    [DllImport("user32.dll", EntryPoint = "RegisterWindowMessageW", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string name);
}
