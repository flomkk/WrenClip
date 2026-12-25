// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Diagnostics;
using System.IO;
using System.Reflection;
using Microsoft.Win32;

namespace WrenClip.Settings;

/// <summary>Version details: own version and build date (from ..\VERSION, see csproj), Windows and PawnIO.</summary>
public static class AppInfo
{
    public static string Version { get; } = typeof(AppInfo).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    public static string BuildDate { get; } = typeof(AppInfo).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(a => a.Key == "BuildDate")?.Value ?? "";

    /// <summary>"WrenClip 0.1.0" or "WrenClip 0.1.0 (Beta)", for the sidebar.</summary>
    public static string Title => "WrenClip " + Version + (_beta ? " (Beta)" : "");
    public static event EventHandler? TitleChanged;  // WPF binds to it by its name

    private static bool _beta;

    /// <summary>Known from the last update check (UpdateState.IsBeta).</summary>
    internal static void SetBeta(bool on)
    {
        if (_beta == on) return;
        _beta = on;
        TitleChanged?.Invoke(null, EventArgs.Empty);
    }

    public static int WindowsBuild => Environment.OSVersion.Version.Build;

    public static string WindowsName => WindowsBuild >= 22000 ? "Windows 11" : "Windows 10";

    /// <summary>Installed versions of the PawnIO driver and sensor modules, empty = not present. Replaceable for tests.</summary>
    internal static Func<(string Driver, string Modules)> Installed { get; set; } = ReadInstalled;

    /// <summary>Read only: file version of the driver and the module version recorded during setup.</summary>
    private static (string, string) ReadInstalled()
    {
        try
        {
            using var service = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\PawnIO");
            string path = service?.GetValue("ImagePath") as string ?? "";
            if (path.StartsWith(@"\??\", StringComparison.Ordinal)) path = path[4..];
            string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (path.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase)) path = Path.Combine(windows, path[12..]);
            else if (path.Length > 0 && !Path.IsPathFullyQualified(path)) path = Path.Combine(windows, path);
            string driver = File.Exists(path) && FileVersionInfo.GetVersionInfo(path) is { FileMajorPart: var major } info && info.FileVersion != null
                ? $"{major}.{info.FileMinorPart}.{info.FileBuildPart}" : "";

            using var sensor = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\WrenClipSensor");
            using var own = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WrenClip Sensor");
            string modules = sensor == null ? "" : own?.GetValue("ModulesVersion") as string ?? "0.2.12";
            return (driver, modules);
        }
        catch
        {
            return ("", "");
        }
    }
}
