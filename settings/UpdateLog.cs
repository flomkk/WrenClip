// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.IO;
using System.Text;

namespace WrenClip.Settings;

/// <summary>
/// Installing updates is always logged, even with the debug log switched off: %LOCALAPPDATA%\WrenClip\logs\update-install.log.
/// Up to the start of the setup it is written here, after that the setup writes its own log (installer/Log.cs).
/// </summary>
internal static class UpdateLog
{
    private const long MaxBytes = 256 << 10;
    private static readonly object Gate = new();

    public static string FilePath => Path.Combine(Core.LocalDir, "logs", "update-install.log");

    public static void Write(string message)
    {
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                if (File.Exists(FilePath) && new FileInfo(FilePath).Length > MaxBytes) File.Move(FilePath, Path.ChangeExtension(FilePath, ".prev.log"), overwrite: true);
                File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} WrenClip {AppInfo.Version}: {message}\n", new UTF8Encoding(false));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }  // an update must not fail because of its log
        }
    }
}
