// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace WrenClip.Settings;

/// <summary>
/// Service for the CPU temperature: it is set up and removed by the helper program sensor\wrenclip-sensor.exe with
/// admin rights. Both are properties so that tests can replace them without really installing anything.
/// </summary>
internal static class SensorSetup
{
    public static Func<bool> IsInstalled { get; set; } = ReadInstalled;

    /// <summary>Starts the helper program with --install or --remove and returns its exit code.</summary>
    public static Func<string, Task<int>> Run { get; set; } = StartAsync;

    private static bool ReadInstalled()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\WrenClipSensor");  // read only
        return key != null;
    }

    private static Task<int> StartAsync(string argument) => Task.Run(async () =>  // the admin prompt holds up Start()
    {
        string file = Path.Combine(Core.AppDir, "sensor", "wrenclip-sensor.exe");
        if (!File.Exists(file)) return 13;
        using var process = Process.Start(new ProcessStartInfo(file, argument)
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
        }) ?? throw new Win32Exception();
        await process.WaitForExitAsync();
        return process.ExitCode;
    });
}
