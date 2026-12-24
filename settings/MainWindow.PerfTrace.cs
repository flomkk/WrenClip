// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;

namespace WrenClip.Settings;

// Row "Performance recording" on the General page. The measuring itself is in PerfTrace.cs.
public partial class MainWindow
{
    private const int TraceSeconds = 30;

    private bool _tracing;
    private string _traceFile = "";

    /// <summary>Folder for the file, replaceable for tests.</summary>
    internal static Func<string> TraceFolder { get; set; } = DownloadsFolder;

    private async void OnRecordTrace(object sender, RoutedEventArgs e) => await RecordTraceAsync(TraceSeconds);

    private async Task RecordTraceAsync(int seconds)
    {
        if (_tracing) return;
        _tracing = true;
        TraceButton.IsEnabled = false;
        TraceShow.Visibility = Visibility.Collapsed;
        string hint = TraceRow.Hint;
        DebugLog.Write("STATUS", $"Performance recording started, {seconds} s");
        try
        {
            string file = Path.Combine(TraceFolder(), $"WrenClip-Performance-{DateTime.Now:yyyy-MM-dd'T'HH-mm-ss}.zip");
            await PerfTrace.RecordAsync(file, seconds, DescribeView, left => TraceRow.Hint = left > 0
                ? L.F("Läuft noch {0} Sekunden. Benutze WrenClip dabei so, dass das Problem auftritt.", left)
                : L.T("Datei wird geschrieben …"), CancellationToken.None);
            _traceFile = file;
            TraceShow.Visibility = Visibility.Visible;
            DebugLog.Write("STATUS", $"Performance recording written, {new FileInfo(file).Length / 1024} KB");
            Okay(L.T("Leistung aufgezeichnet"));  // the row has "Show file"
        }
        catch (Exception ex)
        {
            DebugLog.Write("ERROR", "Performance recording: " + DebugLog.Msg(ex));
            Fail(L.F("Die Datei konnte nicht gespeichert werden: {0}", ex.Message));
        }
        finally
        {
            TraceRow.Hint = hint;
            TraceButton.IsEnabled = true;
            _tracing = false;
        }
    }

    private void OnShowTrace(object sender, RoutedEventArgs e) => ShowInExplorer(_traceFile);

    /// <summary>What is open, for the recording. Always English and without names of clips.</summary>
    private string DescribeView()
    {
        string view = SettingsRoot.IsVisible ? "Settings, " + ((Tabs.SelectedItem as FrameworkElement)?.Name.Replace("Tab", "") ?? "")
            : PlayerView.IsVisible ? Editing ? "Editor" : "Player"
            : ShotView.IsVisible ? "Screenshot"
            : ScreenshotsView.IsVisible ? "Screenshots"
            : UploadsView.IsVisible ? "Uploads" : "Gallery";
        string state = !IsVisible || WindowState == WindowState.Minimized ? "minimized" : $"{ActualWidth:0}x{ActualHeight:0}{(WindowState == WindowState.Maximized ? " maximized" : "")}";
        return $"{view}, {state}, {(IsActive ? "in front" : "in the background")}{(Sky.IsVisible ? ", decoration" : "")}";
    }

    private static string DownloadsFolder()
    {
        if (SHGetKnownFolderPath(new Guid("374DE290-123F-4565-9164-39C4925E467B"), 0, IntPtr.Zero, out string path) == 0 && Directory.Exists(path)) return path;
        return Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid id, uint flags, IntPtr token, [MarshalAs(UnmanagedType.LPWStr)] out string path);
}
