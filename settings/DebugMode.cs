// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace WrenClip.Settings;

/// <summary>
/// Switch for the "Debug" and "Testing" pages and the debug window: "debug" in %APPDATA%\WrenClip\debug.json. Off unless it
/// says true there. A separate hand-edited file instead of a switch so that the pages don't show up in the finished program.
/// </summary>
internal static class DebugMode
{
    private static readonly Regex Pattern = new("\"debug\"\\s*:\\s*\"?(true|1)\\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);  // True and "true" too

    public static string FilePath => Path.Combine(Path.GetDirectoryName(Core.DatabaseFile)!, "debug.json");
    public static bool On { get; private set; }

    /// <summary>Reads the file. If it is missing, it is created with false so that there is something to flip.</summary>
    /// <returns>true: the switch is now set differently than before.</returns>
    public static bool Read()
    {
        bool on = false;
        try
        {
            if (File.Exists(FilePath)) on = Pattern.IsMatch(File.ReadAllText(FilePath));
            else using (var file = new StreamWriter(new FileStream(FilePath, FileMode.CreateNew, FileAccess.Write), new UTF8Encoding(false)))
                file.Write("{\n  \"debug\": false\n}\n");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            DebugLog.Write("WARN", "debug.json could not be read: " + DebugLog.Msg(e));
            return false;  // currently locked while saving: next time
        }
        if (on == On) return false;
        On = on;
        DebugLog.Write("CONFIG", $"Debug mode {(on ? "on" : "off")} (debug.json)");
        return true;
    }
}
