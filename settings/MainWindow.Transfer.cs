// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace WrenClip.Settings;

// Export, import and reset settings. The import only fills the UI, saving is done with "Save".
// Reset applies immediately after the confirmation.
public partial class MainWindow
{
    private void OnExportSettings(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog { Title = L.T("Einstellungen exportieren"), FileName = "WrenClip-Settings.json", Filter = "JSON|*.json" };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            SettingsTransfer.Export(dlg.FileName, Core.LoadConfig());
            Okay(IsDirty ? L.T("Exportiert. Noch nicht gespeicherte Änderungen sind nicht enthalten.") : L.T("Einstellungen exportiert"));
        }
        catch (Exception ex)
        {
            Fail(L.F("Die Datei konnte nicht gespeichert werden: {0}", ex.Message));
        }
    }

    private void OnImportSettings(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Title = L.T("Einstellungen importieren"), Filter = "JSON|*.json" };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            JsonObject imported = SettingsTransfer.Import(dlg.FileName);
            if (!AppDialog.Confirm(this, L.T("Einstellungen importieren?"),
                    L.T("Die Werte aus der Datei ersetzen deine Einstellungen in diesem Fenster. Gespeichert wird erst mit „Speichern“."),
                    L.T("Importieren"), danger: true)) return;
            FillFrom(imported);
            StatusText.Text = L.T("Importiert. Mit „Speichern“ übernehmen.");
        }
        catch (FormatException ex)
        {
            Fail(ex.Message);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)  // duplicate keys in a section
        {
            DebugLog.Write("CONFIG", "Import failed: " + DebugLog.Msg(ex));
            Fail(L.T("Die Datei enthält keine Einstellungen von WrenClip."));
        }
    }

    // After the confirmation the reset applies immediately. Unsaved items on other pages stay as they are.

    private async void OnResetPage(object sender, RoutedEventArgs e)
    {
        if (Tabs.SelectedItem is not TabItem page || ResetParts(page) is not { Length: > 0 } parts || _saving) return;
        string tab = page.Header + "";
        string keeps = page == OutputTab ? L.T("Der Zielordner bleibt.")
            : page == ScreenshotsTab ? L.T("Deine Uploader bleiben.")
            : page == GeneralTab ? L.T("Die Sprache richtet sich wieder nach Windows.")
            : page == AudioTab ? L.T("Deine Quellen und Spuren werden dabei entfernt.") : "";
        if (!AppDialog.Confirm(this, L.F("Tab „{0}“ auf Standard zurücksetzen?", tab),
                string.Join(' ', new[] { L.T("Nur die Einstellungen in diesem Tab werden zurückgesetzt, alle anderen Tabs bleiben unverändert."), keeps, L.T("Das gilt sofort.") }.Where(t => t.Length > 0)),
                L.T("Zurücksetzen"), danger: true)) return;
        await ResetAsync(parts, L.F("Tab „{0}“ auf Standard zurückgesetzt", tab));
    }

    private async void OnResetAll(object sender, RoutedEventArgs e)
    {
        if (_saving || !AppDialog.Confirm(this, L.T("Alle Tabs auf Standard zurücksetzen?"),
                L.T("Alle Einstellungen gehen auf Standard, auch Farbe, Ordner, Hotkeys und Audio-Quellen. YouTube-Zugang und eigene Uploader werden entfernt und müssen neu eingerichtet werden. Die Sprache richtet sich wieder nach Windows, sonst Englisch. Deine Clips und Screenshots werden nicht gelöscht. Das gilt sofort."),
                L.T("Zurücksetzen"), danger: true)) return;
        await ResetAsync(null, L.T("Alle Tabs auf Standard zurückgesetzt"));
    }

    /// <summary>parts null = everything, including the YouTube access and custom uploaders.</summary>
    private async Task ResetAsync((string Section, string[]? Keys)[]? parts, string done)
    {
        _saving = true;
        var hotkeys = (JsonObject)_cfg.Section("hotkeys").DeepClone();
        try
        {
            JsonObject defaults;
            try
            {
                defaults = _defaults = await SettingsTransfer.DefaultsAsync();
            }
            catch (Exception ex)
            {
                NotSaved(L.F("Die Standardwerte sind nicht verfügbar: {0}", ex.Message));
                return;
            }
            var values = new JsonObject();
            foreach (var (section, keys) in parts ?? defaults.Where(p => p.Value is JsonObject).Select(p => (p.Key, (string[]?)null)).ToArray())
                foreach (var (key, value) in defaults.Section(section))
                    if (keys == null || keys.Contains(key)) values.Section(section)[key] = value?.DeepClone();
            if (!StoreReset(values)) return;
            DebugLog.Write("CONFIG", parts == null ? "All settings reset to defaults" : "Page reset to defaults: " + string.Join(", ", parts.Select(p => p.Section)));
            if (parts == null && await ForgetAccountsAsync() is { } problem)
            {
                NotSaved(problem);
                return;
            }
            Okay(done);
        }
        finally
        {
            _saving = false;
            UpdateSaveBar();
        }
        // With open changes the language only switches on the next save, otherwise they would be lost
        if (!IsDirty && SwitchLanguage(parts == null ? "--reset-all" : "--reset-tab")) return;
        await NewHotkeyConflictAsync(hotkeys);
    }

    /// <summary>Saves only these values and shows them.</summary>
    private bool StoreReset(JsonObject values)
    {
        if (LoadConfigForSave() is not { } config) return false;
        foreach (var (name, node) in values)
            foreach (var (key, value) in (JsonObject)node!) config.Section(name)[key] = value?.DeepClone();
        config["version"] = 1;
        try
        {
            Core.SaveConfig(config);
        }
        catch (Exception ex)
        {
            return NotSaved(L.F("Speichern fehlgeschlagen: {0}", ex.Message));
        }
        bool waits = new[] { "capture", "video", "replay" }.Any(s => values.ContainsKey(s) && !JsonNode.DeepEquals(config[s], _cfg[s]))
            || AudioPipelineKey(config.Section("audio")) != AudioPipelineKey(_cfg.Section("audio"));
        _cfg = config;
        if (values.ContainsKey("hotkeys")) _heldByOthers = [];
        FillFrom(values);
        // Reset means saved: these values are the new comparison state
        JsonObject shown = CollectFromUi();
        foreach (var (name, node) in values)
            foreach (var (key, _) in (JsonObject)node!)
            {
                if (shown.Section(name)[key] is { } value) _uiState.Section(name)[key] = value.DeepClone();
                _pending.Section(name).Remove(key);
            }
        foreach (string empty in _pending.Where(p => p.Value is JsonObject { Count: 0 }).Select(p => p.Key).ToList()) _pending.Remove(empty);
        UpdateHotkeyErrors();
        DebugSettings.Apply(DebugSettings.From(_cfg.Section("debug")));
        DebugLog.WatchOutputFolder(EffectiveOutputFolder());
        WatchFolder(EffectiveOutputFolder());
        if (waits && QueryRecording())
            AppDialog.Notify(this, L.T("Gespeichert"), L.T("Die Aufnahme läuft weiter wie bisher. Änderungen an Aufnahme, Audio und Replay gelten erst danach."), DialogKind.Info);
        return true;
    }

    /// <summary>Remove YouTube access and custom uploaders. Returns a message if some of it did not work.</summary>
    private async Task<string?> ForgetAccountsAsync()
    {
        var problems = new List<string>();
        ClientSecret.Clear();
        if (Credentials.Exists(Credentials.RefreshToken))
            try
            {
                var (code, _) = await Core.RunAsync(["--youtube-logout"], TimeSpan.FromSeconds(30));
                if (code != 0) throw new InvalidOperationException(L.F("WrenClipEncoder.exe antwortete nicht (Exitcode {0}).", code));
            }
            catch (Exception ex)
            {
                problems.Add(L.F("Die Verbindung konnte nicht getrennt werden: {0}", ex.Message));
            }
        try
        {
            Credentials.Delete(Credentials.ClientSecret);
            UploaderStore.Clear();
        }
        catch (Exception ex)
        {
            problems.Add(L.F("Die Zugangsdaten konnten nicht vollständig entfernt werden: {0}", ex.Message));
        }
        SecretRow.Hint = SecretHint();
        RefreshUploaderList();
        UpdateConnectionState();
        return problems.Count == 0 ? null : string.Join(' ', problems);
    }

    /// <summary>Enter values into the UI without saving them. The comparison state stays, so they count as a change.</summary>
    private void FillFrom(JsonObject values)
    {
        var target = (JsonObject)_cfg.DeepClone();
        MergeInto(target, CollectFromUi());  // previous changes of the other pages stay
        foreach (var (name, node) in values)
            if (node is JsonObject section)
                foreach (var (key, value) in section) target.Section(name)[key] = value?.DeepClone();

        JsonObject baseline = _uiState;
        ClearErrors();
        FillUi(target);
        _uiState = baseline;

        JsonObject shown = CollectFromUi();
        _pending = new JsonObject();
        foreach (var (name, node) in target)
            if (node is JsonObject section)
                foreach (var (key, value) in section)
                    if (!shown.Section(name).ContainsKey(key) && !JsonNode.DeepEquals(value, _cfg.Section(name)[key]))
                        _pending.Section(name)[key] = value?.DeepClone();
        RefreshAudioNames();
        UpdateSaveBar();
    }
}
