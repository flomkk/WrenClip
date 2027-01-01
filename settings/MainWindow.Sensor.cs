// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.ComponentModel;
using System.Text.Json.Nodes;
using System.Windows;

namespace WrenClip.Settings;

// Overlay page, "Processor" row: the CPU temperature needs a service with a kernel driver that the user orders themselves
public partial class MainWindow
{
    private bool _sensorBusy;  // Setup or removal in progress

    /// <summary>"On" only if the config wants it and the service is set up.</summary>
    private void ApplyCpuTemp(JsonObject overlay)
    {
        if (_sensorBusy) return;
        OvCpuTemp.IsChecked = overlay.Get("showCpuTemp", false) && SensorSetup.IsInstalled();
        UpdateSensorRow();
    }

    /// <summary>Locks the row while working and shows "Remove" as long as the service is set up.</summary>
    private void UpdateSensorRow(string? status = null)
    {
        OvTempRow.Hint = status ?? "";
        OvCpuTemp.ToolTip = SensorSetup.IsInstalled() ? L.T("Rot ab 90 °C") : L.T("Rot ab 90 °C, die Temperatur braucht einen Kernel-Treiber");
        OvCpuTemp.IsEnabled = OvSensorRemove.IsEnabled = !_sensorBusy;
        OvSensorRemove.Visibility = SensorSetup.IsInstalled() ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OnCpuTempChanged(object sender, RoutedEventArgs e)
    {
        UpdateOverlayPreview();
        // Only when the user switches it on, never when the settings load
        if (_loading || _sensorBusy || OvCpuTemp.IsChecked != true || SensorSetup.IsInstalled()) return;
        if (!AppDialog.Confirm(this, L.T("CPU-Temperatur einrichten?"),
                L.T("WrenClip installiert dafür den Kernel-Treiber PawnIO (von namazso, pawnio.eu) und einen kleinen Dienst. Windows fragt einmal nach Adminrechten.\n\nAnti-Cheats können solche Treiber blockieren, FACEIT hat das bei älteren Versionen getan. Ein Risiko lässt sich nicht ausschließen.\n\nDu kannst das jederzeit wieder entfernen."),
                L.T("Einrichten")))
        {
            OvCpuTemp.IsChecked = false;
            return;
        }
        int? code = await RunSensorAsync("--install", L.T("Wird eingerichtet …"));
        bool ok = code is 0 or 3010;
        OvCpuTemp.IsChecked = ok;
        if (ok) SaveCpuTemp(true);

        if (code == 0)
            AppDialog.Notify(this, L.T("CPU-Temperatur eingerichtet"), L.T("Das Overlay zeigt jetzt die Temperatur des Prozessors."), DialogKind.Info);
        else if (code == 3010)
            AppDialog.Notify(this, L.T("Windows neu starten"), L.T("Fast fertig: Die CPU-Temperatur erscheint nach einem Neustart von Windows."), DialogKind.Info);
        else if (code == null)
            AppDialog.Notify(this, L.T("Nicht eingerichtet"), L.T("Ohne Adminrechte wurde nichts eingerichtet."), DialogKind.Info);
        else
            AppDialog.Notify(this, L.T("CPU-Temperatur nicht eingerichtet"), code switch
            {
                10 => L.T("Dein Prozessor wird nicht unterstützt."),
                11 => L.T("Der Treiber ließ sich nicht einrichten. Möglicherweise blockiert ihn Windows, ein Virenschutz oder ein Anti-Cheat."),
                12 => L.T("Der Dienst ließ sich nicht einrichten."),
                13 => L.T("Im Ordner „sensor“ fehlt eine Datei oder sie wurde verändert. Bitte WrenClip neu installieren."),
                14 => L.T("Auf diesem PC kommen keine Messwerte an."),
                _ => L.F("Die Einrichtung ist fehlgeschlagen (Fehler {0}).", code),
            });
    }

    private async void OnRemoveSensor(object sender, RoutedEventArgs e)
    {
        if (_sensorBusy || !AppDialog.Confirm(this, L.T("CPU-Temperatur entfernen?"),
                L.T("Entfernt den Dienst und, falls WrenClip ihn installiert hat, den Treiber PawnIO. Windows fragt nach Adminrechten."),
                L.T("Entfernen"), danger: true))
            return;
        int? code = await RunSensorAsync("--remove", L.T("Wird entfernt …"));
        if (code is 0 or 3010)
        {
            OvCpuTemp.IsChecked = false;
            SaveCpuTemp(false);
        }
        if (code == 0) StatusText.Text = L.T("CPU-Temperatur entfernt.");
        else if (code == 3010)
            AppDialog.Notify(this, L.T("Windows neu starten"), L.T("Das Entfernen ist erst nach einem Neustart von Windows abgeschlossen."), DialogKind.Info);
        else if (code == null)
            AppDialog.Notify(this, L.T("Nicht entfernt"), L.T("Ohne Adminrechte wurde nichts entfernt."), DialogKind.Info);
        else
            AppDialog.Notify(this, L.T("Nicht entfernt"), L.F("Das Entfernen ist fehlgeschlagen (Fehler {0}).", code));
    }

    /// <summary>Returns the exit code; null if the admin prompt was declined, -1 for any other start error.</summary>
    private async Task<int?> RunSensorAsync(string argument, string status)
    {
        _sensorBusy = true;
        StatusText.Text = "";
        UpdateSensorRow(status);
        DebugLog.Write("SENSOR", $"Running wrenclip-sensor {argument}");
        int? code;
        try
        {
            code = await SensorSetup.Run(argument);
            DebugLog.Write("SENSOR", $"wrenclip-sensor {argument} finished with exit code {code}");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            code = null;
            DebugLog.Write("SENSOR", "Administrator prompt declined");
        }
        catch (Exception ex)
        {
            code = -1;
            DebugLog.Write("SENSOR", "Could not run wrenclip-sensor: " + DebugLog.Msg(ex));
        }
        _sensorBusy = false;
        UpdateSensorRow();
        return code;
    }

    /// <summary>Saves only this one value right away; the other unsaved changes stay.</summary>
    private void SaveCpuTemp(bool on)
    {
        try
        {
            JsonObject config = Core.LoadConfig();  // read fresh: the core may have changed it meanwhile
            config.Section("overlay")["showCpuTemp"] = on;
            Core.SaveConfig(config);
        }
        catch (Exception ex)
        {
            Fail(L.F("Nicht gespeichert: {0}", ex.Message));
            return;
        }
        _cfg.Section("overlay")["showCpuTemp"] = on;
        _uiState.Section("overlay")["showCpuTemp"] = on;
        DebugLog.Write("CONFIG", "CPU temperature in the overlay: " + (on ? "on" : "off"));
    }
}
