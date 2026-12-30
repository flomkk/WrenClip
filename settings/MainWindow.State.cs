// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.ComponentModel;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace WrenClip.Settings;

// Settings: unsaved changes (leaving and closing), check before saving and messages at the field
public partial class MainWindow
{
    // From import or reset: values without a control, they are written along when saving
    private JsonObject _pending = new();
    private bool _closeConfirmed, _asking;
    private readonly HashSet<SettingRow> _errorRows = [];

    private bool IsDirty => ClientSecret.Password.Length > 0 || _pending.Count > 0 || !JsonNode.DeepEquals(CollectFromUi(), _uiState);

    /// <summary>Close without asking: restart, update or end of the Windows session.</summary>
    internal void AllowClose() => _closeConfirmed = true;

    private void DiscardChanges()
    {
        try
        {
            _cfg = Core.LoadConfig();
        }
        catch (Exception ex)
        {
            DebugLog.Write("CONFIG", "Not readable, the last loaded state applies: " + DebugLog.Msg(ex));
        }
        ClientSecret.Clear();
        WindowSearch.Clear();  // an old search term would hide the chosen window
        ApplyToUi();
    }

    /// <summary>Save, discard or stay. true = it may go on.</summary>
    private async Task<bool> ResolveChangesAsync()
    {
        if (_asking || _saving) return false;
        _asking = true;
        try
        {
            var choice = AppDialog.Choose(this, L.T("Änderungen speichern?"), L.T("Du hast Einstellungen geändert, aber noch nicht gespeichert."),
                                          L.T("Speichern"), L.T("Verwerfen"));
            if (choice == DialogChoice.Cancel) return false;
            if (choice == DialogChoice.Primary) return await SaveAsync();
            DiscardChanges();
            return true;
        }
        finally
        {
            _asking = false;
        }
    }

    /// <summary>Away from the settings; ask first if there are changes.</summary>
    private void Leave(Action go, Action? stay = null)
    {
        if (Editing && EditDirty)  // Search or tab out of the editor
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (_askingEdit) return;
                if (LeaveEditor()) go();
                else stay?.Invoke();
            });
            return;
        }
        if (SettingsRoot.Visibility != Visibility.Visible || !IsDirty)
        {
            go();
            return;
        }
        MarkTab(NavSettings);  // while asking, the old tab stays selected
        Dispatcher.BeginInvoke(async () =>
        {
            if (!await ResolveChangesAsync()) stay?.Invoke();
            else if (!SwitchLanguage()) go();
        });
    }

    private void OnClosingGuard(object? sender, CancelEventArgs e)
    {
        if (_closeConfirmed || _asleep) return;
        bool settings = _uiState.Count > 0 && IsDirty;
        if (!settings && !(Editing && EditDirty))
        {
            if (!CanHide()) return;
            e.Cancel = true;
            Dispatcher.BeginInvoke(HideWindow);
            return;
        }
        e.Cancel = true;
        if (_asking || _askingEdit || _saving || AppDialog.IsOpen) return;
        // Only after this event: during it the window must be neither shown nor closed
        Dispatcher.BeginInvoke(async () =>
        {
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
            if (!LeaveEditor() || settings && !await ResolveChangesAsync()) return;
            if (CanHide())
            {
                HideWindow();
                return;
            }
            _closeConfirmed = true;
            Close();
        });
    }

    // ------------------------------------------------------------------ messages at the field

    private void ClearErrors()
    {
        foreach (var row in _errorRows) row.Error = "";
        _errorRows.Clear();
        foreach (var source in _audioRows) source.Problem = "";
    }

    /// <summary>Jumps to the page and the field and shows the message there. Always returns false.</summary>
    private bool FieldError(TabItem page, SettingRow row, string message, Control? field = null)
    {
        SettingsSearch.Clear();  // the search could hide the page or row
        if (SettingsRoot.Visibility != Visibility.Visible) ShowView(true);
        Tabs.SelectedItem = page;
        MarkTab(NavSettings);
        row.Error = message;
        _errorRows.Add(row);
        if (field is TextBox box and not HotkeyBox)  // Hotkey boxes check themselves
        {
            void Typed(object sender, TextChangedEventArgs e)
            {
                box.TextChanged -= Typed;
                row.Error = "";
            }
            box.TextChanged += Typed;
        }
        Dispatcher.BeginInvoke(() =>
        {
            row.BringIntoView();
            field?.Focus();
        }, DispatcherPriority.Background);
        DebugLog.Write("CONFIG", "Not saved, invalid value on page " + page.Name);
        return false;
    }

    // ------------------------------------------------------------------ check before saving

    // Limits as in src/config/Config.cpp
    private bool ValidateUi()
    {
        ClearErrors();
        if (SrcWindow.IsChecked == true && string.IsNullOrWhiteSpace(WindowTitle.Text) && _windowExe.Length == 0)
            return FieldError(RecordingTab, SourceRow, L.T("Wähle ein Fenster aus oder tippe ein Programm ein und klick es an."), WindowSearch);
        var seenSources = new HashSet<(string, string, string, double)>();
        foreach (var row in _audioRows)
            if (!seenSources.Add((row.Kind, row.DeviceId, row.App, row.Track)))
            {
                SettingsSearch.Clear();
                if (SettingsRoot.Visibility != Visibility.Visible) ShowView(true);
                Tabs.SelectedItem = AudioTab;
                MarkTab(NavSettings);
                row.Problem = L.F("„{0}“ ist doppelt auf Spur {1} eingetragen.", row.Title, TrackNumber(row));
                ShowAudioProblem(row);
                return false;
            }
        if (_replaySeconds is < MinReplaySeconds or > MaxReplaySeconds)
            return FieldError(ReplayTab, ReplayLengthRow, L.T("Die Replay-Länge muss zwischen 0,5 und 120 Minuten liegen."),
                              ReplayLengths.Children.OfType<RadioButton>().FirstOrDefault(r => r.IsChecked == true));
        if (FileNamePattern.Text.Trim().Length == 0)
            return FieldError(OutputTab, PatternRow, L.T("Gib einen Dateinamen ein."), FileNamePattern);
        if (!TryGetMinFreeMB(out _))
            return FieldError(OutputTab, MinFreeRow, L.T("Gib eine Zahl von 0,25 bis 1024 GB ein."), MinFree);
        if (LimitStorage.IsChecked == true && !TryGetStorageGB(out _))
            return FieldError(OutputTab, LimitRow, L.F("Die Höchstgröße muss eine ganze Zahl von {0} bis {1} GB sein.", MinStorageGB, MaxStorageGB), MaxStorage);
        if (!int.TryParse(MaxUpload.Text, out int maxUpload) || maxUpload is < 0 or > 1 << 20)
            return FieldError(YouTubeTab, MaxUploadRow, L.F("Gib eine Zahl von 0 bis {0} ein.", 1 << 20), MaxUpload);
        foreach (var (_, box, row) in HotkeyRows)
            if (box.Value.Length > 0 && HotkeyRows.Count(other => other.Box.Value == box.Value) > 1)
            {
                UpdateHotkeyErrors();
                return FieldError(HotkeysTab, row, row.Error, box);
            }
        return true;
    }

    /// <summary>Changed folders must be creatable and writable. An unchanged one (e.g. USB drive missing) does not hold up saving.</summary>
    private async Task<bool> ValidateFoldersAsync()
    {
        JsonObject ui = CollectFromUi();
        foreach (var (section, key, fallback, page, row, field) in new[]
        {
            ("output", "folder", Core.DefaultVideoDir, OutputTab, FolderRow, OutputFolder),
            ("replay", "bufferDir", Path.Combine(Core.LocalDir, "replay"), ReplayTab, ReplayDirRow, ReplayDir),
        })
        {
            if (JsonNode.DeepEquals(ui.Section(section)[key], _uiState.Section(section)[key])) continue;
            string dir = ui.Section(section).Get(key, "");
            if (dir.Length == 0) dir = fallback;
            if (await Task.Run(() => FolderProblem(dir)) is { } problem) return FieldError(page, row, problem, field);
        }
        return true;
    }

    private static string? FolderProblem(string dir)
    {
        try
        {
            string full = Environment.ExpandEnvironmentVariables(dir);
            if (!Path.IsPathFullyQualified(full)) return L.T("Gib einen vollständigen Pfad an, z. B. D:\\Clips.");
            Directory.CreateDirectory(full);
            string probe = Path.Combine(full, ".wrenclip-" + Guid.NewGuid().ToString("N")[..8]);
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return L.F("In diesem Ordner kann nicht gespeichert werden: {0}", ex.Message);
        }
    }

    private bool TryGetMinFreeMB(out int megabytes)
    {
        megabytes = 0;
        if (!double.TryParse(MinFree.Text.Trim().Replace(',', '.'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double gb)
            || !(gb >= 0.25 && gb <= 1024)) return false;
        megabytes = (int)Math.Round(gb * 1024);
        return true;
    }

    /// <summary>Was something changed that only applies after the current recording?</summary>
    private bool ChangesWaitForRecording(JsonObject ui) =>
        new[] { "capture", "video", "replay" }.Any(s => _pending.ContainsKey(s) || !JsonNode.DeepEquals(ui.Section(s), _uiState.Section(s)))
        || _pending.ContainsKey("audio") || AudioPipelineKey(ui.Section("audio")) != AudioPipelineKey(_uiState.Section("audio"));

    // ------------------------------------------------------------------ output: dependent rows

    private void OnModeChanged(object sender, RoutedEventArgs e) => UpdateOutputRows();

    private void UpdateOutputRows()
    {
        if (DialogHost == null) return;
        DeleteUploadRow.Visibility = ModeBoth.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        // A sentence only if there is something to know: that things get deleted or the sign-in is missing
        string hint = ModeYouTube.IsChecked == true ? L.T("Die lokale Datei wird nach dem Hochladen gelöscht.") : "";
        if (ModeLocal.IsChecked != true && !Credentials.Exists(Credentials.RefreshToken))
            hint = (hint + " " + L.T("YouTube ist noch nicht verbunden, das geht auf der Seite YouTube.")).TrimStart();
        ModeRow.Hint = hint;
    }

    private void OnContainerChanged(object sender, RoutedEventArgs e) => OnPatternChanged(this, null!);

    private string ContainerValue => FormatMkv.IsChecked == true ? "mkv" : "mp4";

    /// <summary>The same rules as SanitizeFileName in the core (src/output/FileNamer.cpp).</summary>
    private static string CleanFileName(string name)
    {
        name = new string(name.Select(c => c < 32 || "<>:\"/\\|?*".Contains(c) ? '_' : c).ToArray()).TrimEnd(' ', '.');
        if (name.Length > 150) name = name[..150];
        return name.Length == 0 ? "WrenClip" : name;
    }
}
