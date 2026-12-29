// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows.Input;

namespace WrenClip.Settings;

// "Limit storage space": check and confirmation on saving, plus the video files held open.
// Only the core deletes; it opens exclusively for that and skips everything that is open here.
public partial class MainWindow
{
    private const int DefaultStorageGB = 50, MinStorageGB = 5, MaxStorageGB = 10000;
    private static readonly TimeSpan StorageTimeout = TimeSpan.FromSeconds(15);

    private ClipHold? _playerHold, _exportHold;
    private bool _closed;

    private void WireStorage()
    {
        WireDriveBar();
        Closed += (_, _) => _closed = true;
        PreviewMouseDown += (_, e) => { if (_saving && !AppDialog.IsOpen) e.Handled = true; };
    }

    private void OnLimitStorageToggled(object sender, RoutedEventArgs e) => UpdateLimitRow();

    private void UpdateLimitRow()
    {
        bool on = LimitStorage.IsChecked == true;
        MaxStorageBox.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        LimitRow.Hint = on ? L.T("Älteste Clips werden endgültig gelöscht, Favoriten bleiben")
            : L.T("Löscht an der Grenze die ältesten Clips, Favoriten bleiben");
        UpdateLimitBar();
    }

    private void OnMaxStorageChanged(object sender, TextChangedEventArgs e)
    {
        if (LimitRow != null && LimitStorage != null) UpdateLimitBar();
    }

    // ------------------------------------------------------------------ drive of the target folder

    private sealed record DriveUse(string Name, long Total, long Free, long Clips);

    private readonly DispatcherTimer _driveTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private DriveUse? _drive;
    private int _driveVersion;

    private void WireDriveBar()
    {
        _driveTimer.Tick += (_, _) => RefreshDrive();
        OutputFolder.TextChanged += (_, _) =>
        {
            _driveTimer.Stop();
            _driveTimer.Start();
        };
        Tabs.SelectionChanged += (_, e) =>
        {
            if (!ReferenceEquals(e.OriginalSource, Tabs)) return;
            if (ReferenceEquals(Tabs.SelectedItem, OutputTab)) RefreshDrive();
            if (ReferenceEquals(Tabs.SelectedItem, ReplayTab)) UpdateReplayHint();  // Hotkey and free space may have changed
        };
        SettingsRoot.IsVisibleChanged += (_, _) => RefreshDrive();
        Activated += (_, _) => RefreshDrive();
        Loaded += (_, _) => UpdateLimitRow();
    }

    /// <summary>Reads in the background: a sleeping or network drive can take seconds.</summary>
    private async void RefreshDrive()
    {
        _driveTimer.Stop();
        if (_closed || !SettingsRoot.IsVisible) return;
        int version = ++_driveVersion;
        string folder = OutputFolder.Text.Trim();
        if (folder.Length == 0) folder = Core.DefaultVideoDir;
        var drive = await Task.Run(() => ReadDrive(folder));
        if (version != _driveVersion || _closed) return;
        _drive = drive;
        ShowDrive();
        UpdateLimitBar();
    }

    /// <summary>null = drive missing or not readable. Clips are the video files directly in the target folder.</summary>
    private static DriveUse? ReadDrive(string folder)
    {
        try
        {
            string full = Environment.ExpandEnvironmentVariables(folder);
            if (!Path.IsPathFullyQualified(full)) return null;
            var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(full))!);
            if (!drive.IsReady) return null;
            var directory = new DirectoryInfo(full);
            long clips = !directory.Exists ? 0 : directory.EnumerateFiles()
                .Where(f => f.Extension.ToLowerInvariant() is ".mp4" or ".mkv").Sum(f => f.Length);
            return new DriveUse(drive.Name.TrimEnd('\\'), drive.TotalSize, drive.AvailableFreeSpace, clips);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            DebugLog.Write("FILE", "Drive of the output folder not readable: " + DebugLog.Msg(ex));
            return null;  // also network paths without a drive letter
        }
    }

    private static string DriveSize(long bytes) =>
        bytes >= 10L << 30 ? $"{(bytes / (double)(1L << 30)).ToString("0", Lang.Culture)}\u00A0GB" : bytes <= 0 ? "0\u00A0GB" : FileSize(bytes);

    private void ShowDrive()
    {
        DriveBar.Children.Clear();
        DriveBar.ColumnDefinitions.Clear();
        if (_drive is not { } d)
        {
            DriveRow.Title = L.T("Laufwerk");
            DriveRow.Hint = L.T("Gerade nicht erreichbar");
            DriveFree.Text = "";
            return;
        }
        DriveRow.Title = L.F("Laufwerk {0}", d.Name);
        DriveFree.Text = L.F("{0} frei", DriveSize(d.Free));
        long other = Math.Max(0, d.Total - d.Free - d.Clips);
        string label = L.F("Clips {0}, anderes {1}", DriveSize(d.Clips), DriveSize(other));
        DriveRow.Hint = label;
        DriveBar.ToolTip = L.F("{0} insgesamt", DriveSize(d.Total));
        AddBarPart(DriveBar, d.Clips, "AccentBrush", d.Clips > 0 ? 8 : 0);
        AddBarPart(DriveBar, other, "StrokeStrongBrush", 0);
        AddBarPart(DriveBar, d.Free, "InnerBrush", 0);
        AutomationProperties.SetName(DriveBar, label);
    }

    private static void AddBarPart(Grid bar, double share, string brush, double minWidth)
    {
        var part = new Border { CornerRadius = new CornerRadius(4), Margin = new Thickness(bar.Children.Count > 0 ? 2 : 0, 0, 0, 0) };
        part.SetResourceReference(Border.BackgroundProperty, brush);
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0, share), GridUnitType.Star), MinWidth = minWidth });
        Grid.SetColumn(part, bar.ColumnDefinitions.Count - 1);
        bar.Children.Add(part);
    }

    private Grid? _limitBar;
    private TextBlock? _limitText;

    /// <summary>How full the maximum size already is; without a limit the row has no area.</summary>
    private void UpdateLimitBar()
    {
        if (LimitStorage.IsChecked != true || _drive is not { } d || !TryGetStorageGB(out int gb))
        {
            (LimitRow.Lane as DockPanel)?.Children.Clear();
            LimitRow.Lane = null;
            return;
        }
        _limitBar ??= new Grid { Height = 8 };
        if (_limitText == null)
        {
            _limitText = new TextBlock { FontSize = 12.5, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            _limitText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            DockPanel.SetDock(_limitText, Dock.Right);
        }
        _limitBar.Children.Clear();
        _limitBar.ColumnDefinitions.Clear();
        double max = gb * (double)(1L << 30), used = Math.Min(d.Clips, max);
        string label = DriveSize(d.Clips);
        _limitText.Text = label;
        AddBarPart(_limitBar, used, "AccentBrush", used > 0 ? 8 : 0);
        AddBarPart(_limitBar, max - used, "InnerBrush", 0);
        AutomationProperties.SetName(_limitBar, label);
        LimitRow.Lane ??= new DockPanel { Children = { _limitText, _limitBar } };
    }

    private bool TryGetStorageGB(out int gb) => int.TryParse(MaxStorage.Text, out gb) && gb >= MinStorageGB && gb <= MaxStorageGB;

    // ------------------------------------------------------------------ check before saving

    private static string StorageFolder(JsonObject config)
    {
        string folder = config.Section("output").Get("folder", "").Trim();
        return Environment.ExpandEnvironmentVariables(folder.Length == 0 ? Core.DefaultVideoDir : folder);
    }

    private static string Comparable(string folder)
    {
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        }
        catch (Exception)
        {
            return folder;
        }
    }

    /// <summary>Only then can saving cost clips: limit newly switched on, smaller or pointed at another folder.</summary>
    private static bool NeedsStorageCheck(JsonObject before, JsonObject after)
    {
        JsonObject was = before.Section("output"), now = after.Section("output");
        if (!now.Get("limitStorage", false)) return false;
        return !was.Get("limitStorage", false)
            || now.Get("maxStorageGB", DefaultStorageGB) < was.Get("maxStorageGB", DefaultStorageGB)
            || !string.Equals(Comparable(StorageFolder(before)), Comparable(StorageFolder(after)), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Runs a storage command of the core. Throws with an understandable message if it does not answer with "ok": true.</summary>
    private static async Task<JsonObject> StorageCommandAsync(params string[] args)
    {
        var (code, output) = await Core.RunAsync(args, StorageTimeout);
        DebugLog.Write("CONFIG", $"Storage command {args[0]}: exit code {code}, {output.Trim()}");
        JsonObject? result = null;
        try
        {
            result = JsonNode.Parse(output.Trim()) as JsonObject;
        }
        catch (System.Text.Json.JsonException)
        {
            // no response in the expected format
        }
        if (code == 0 && result?.Get("ok", false) == true) return result;
        string error = result?.Get("error", "") ?? "";
        throw new InvalidOperationException(error.Length > 0 ? error : L.F("WrenClipEncoder.exe antwortete nicht (Exitcode {0}).", code));
    }

    private static string FormatBytes(long bytes) =>
        bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.0} GB" : $"{bytes / (double)(1L << 20):0} MB";

    /// <summary>
    /// Asks the core what the new limit would delete, gets consent and has existing clips taken over.
    /// false: do not save.
    /// </summary>
    private async Task<bool> ConfirmStorageLimitAsync(JsonObject stored, JsonObject planned)
    {
        string folder = StorageFolder(planned);
        int gb = planned.Section("output").Get("maxStorageGB", DefaultStorageGB);
        string statusBefore = StatusText.Text;
        StatusText.Text = L.T("Speicherbedarf wird geprüft …");
        try
        {
            JsonObject preview;
            try
            {
                Mouse.OverrideCursor = Cursors.AppStarting;
                preview = await StorageCommandAsync("--storage-preview", folder, gb.ToString(CultureInfo.InvariantCulture));
            }
            catch (Exception ex)
            {
                return !_closed && Fail(L.F("Nicht gespeichert: Die Speichergrenze konnte nicht geprüft werden.\n\n{0}", ex.Message));
            }
            finally
            {
                Mouse.OverrideCursor = null;
            }
            if (_closed) return false;

            long count = preview.Get("count", 0L), adopt = preview.Get("adopt", 0L);
            bool agreed = true;
            if (!preview.Get("reachable", true))
                agreed = AppDialog.Confirm(this, L.T("Grenze bereits überschritten"),
                    L.F("Die Favoriten und benutzten Clips belegen allein schon mehr als {0} GB. Vorerst wird nichts gelöscht.", gb), L.T("Speichern"));
            else if (count > 0)
            {
                string size = FormatBytes(preview.Get("bytes", 0L));
                agreed = AppDialog.Confirm(this, L.T("Alte Clips löschen?"),
                    count == 1 ? L.F("1 Clip ({0}) wird jetzt endgültig gelöscht. Er landet nicht im Papierkorb.", size)
                               : L.F("{0} Clips ({1}) werden jetzt endgültig gelöscht. Sie landen nicht im Papierkorb.", count, size),
                    L.T("Löschen und speichern"), danger: true);  // "Cancel" is preselected
            }
            if (!agreed)
            {
                RevertStorageSettings(stored);
                return false;
            }
            if (adopt > 0)
            {
                try
                {
                    await StorageCommandAsync("--storage-adopt", folder);
                }
                catch (Exception ex)
                {
                    return !_closed && Fail(L.F("Nicht gespeichert: Die vorhandenen Clips konnten nicht übernommen werden.\n\n{0}", ex.Message));
                }
            }
            return !_closed;
        }
        finally
        {
            StatusText.Text = statusBefore;
        }
    }

    /// <summary>Cancelled: switch, size and folder back to the saved state, everything else stays.</summary>
    private void RevertStorageSettings(JsonObject stored)
    {
        JsonObject output = stored.Section("output");
        LimitStorage.IsChecked = output.Get("limitStorage", false);
        MaxStorage.Text = output.Get("maxStorageGB", DefaultStorageGB).ToString();
        string folder = output.Get("folder", "");
        OutputFolder.Text = folder.Length == 0 ? Core.DefaultVideoDir : folder;
        JsonObject now = CollectFromUi().Section("output");
        foreach (string key in new[] { "limitStorage", "maxStorageGB", "folder" })
        {
            _uiState.Section("output")[key] = now[key]?.DeepClone();
            _cfg.Section("output")[key] = now[key]?.DeepClone();
        }
        UpdateSaveBar();
        DebugLog.Write("CONFIG", "Storage limit not confirmed, nothing saved");
    }

    // ------------------------------------------------------------------ videos held open

    /// <summary>
    /// Holds a video open for reading as long as it is in the player, the editor or the export. Renaming and deleting by
    /// others stays allowed (FileShare.Delete), only the core's exclusive open fails.
    /// </summary>
    private sealed class ClipHold : IDisposable
    {
        private FileStream? _stream;

        public ClipHold(string path)
        {
            Path = path;
            Open();
        }

        public string Path { get; set; }

        public void Open()
        {
            Dispose();
            try
            {
                if (File.Exists(Path)) _stream = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            }
            catch (Exception ex)
            {
                DebugLog.Write("FILE", "Clip cannot be held open: " + DebugLog.Msg(ex));
            }
        }

        public void Dispose()
        {
            _stream?.Dispose();
            _stream = null;
        }
    }

    private void HoldForPlayer(string? path)
    {
        _playerHold?.Dispose();
        _playerHold = path == null ? null : new ClipHold(path);
    }

    /// <summary>Before renaming or deleting: close our own accesses to the file. Dispose opens it again if it still exists.</summary>
    private Released ReleaseHolds(string path)
    {
        StopPreview();
        var holds = new[] { _playerHold, _exportHold }.OfType<ClipHold>()
            .Where(h => string.Equals(h.Path, path, StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var hold in holds) hold.Dispose();
        return new Released(holds);
    }

    private sealed class Released(List<ClipHold> holds) : IDisposable
    {
        public void MovedTo(string path)
        {
            foreach (var hold in holds) hold.Path = path;
        }

        public void Dispose()
        {
            foreach (var hold in holds) hold.Open();
        }
    }
}
