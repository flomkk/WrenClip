// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "util/Lang.h"

#include <algorithm>
#include <atomic>
#include <cctype>
#include <vector>
#include <unordered_map>

namespace wrenclip {

namespace {

struct Entry {
  std::string_view de;
  std::string_view en;
  std::wstring_view wideDe;
  std::wstring_view wideEn;
};

#define LC_TEXT(de, en) Entry{de, en, L##de, L##en}

// German → English (US). Same placeholders in the same order, otherwise the build breaks below.
constexpr Entry kTexts[] = {
    // tray icon and tray menu
    LC_TEXT("Bereit", "Ready"),
    LC_TEXT("Aufnahme {} ({:.0f} MB)", "Recording {} ({:.0f} MB)"),
    LC_TEXT("Aufnahme läuft", "Recording"),
    LC_TEXT("Keine Aufnahme aktiv", "Not recording"),
    LC_TEXT("Replay läuft", "Replay is running"),
    LC_TEXT("Dauer {}", "Duration {}"),
    LC_TEXT("Letzte {} verfügbar", "Last {} available"),
    LC_TEXT("Aufnahme starten", "Start recording"),
    LC_TEXT("Aufnahme stoppen", "Stop recording"),
    LC_TEXT("Replay einschalten", "Turn on replay"),
    LC_TEXT("Replay ausschalten", "Turn off replay"),
    LC_TEXT("Clip speichern", "Save clip"),
    LC_TEXT("Aufnahmeordner öffnen", "Open recordings folder"),
    LC_TEXT("WrenClip öffnen", "Open WrenClip"),
    LC_TEXT("Mit Windows starten", "Start with Windows"),
    LC_TEXT("Beenden", "Exit"),

    // updates
    LC_TEXT("WrenClip {} ist da", "WrenClip {} is here"),
    LC_TEXT("WrenClip {} (Beta) ist da", "WrenClip {} (beta) is here"),
    LC_TEXT("PawnIO {} ist da", "PawnIO {} is here"),
    LC_TEXT("PawnIO-Module {} sind da", "PawnIO modules {} are here"),
    LC_TEXT("Klicken, um das Update anzusehen", "Click to view the update"),
    LC_TEXT("Vorabversion, klicken zum Ansehen", "Pre-release, click to view it"),
    LC_TEXT("Sicherheitsupdate für PawnIO", "Security update for PawnIO"),
    LC_TEXT("Sicherheitsupdate für WrenClip", "Security update for WrenClip"),
    LC_TEXT("Version {} schließt eine Sicherheitslücke", "Version {} fixes a security flaw"),
    LC_TEXT("Version {} (Beta) schließt eine Sicherheitslücke", "Version {} (beta) fixes a security flaw"),
    LC_TEXT("CPU-Temperatur pausiert bis zum Update", "CPU temperature paused until you update"),
    LC_TEXT("Klicken für Details", "Click for details"),
    LC_TEXT("Sicherheitslücke in PawnIO", "Security flaw in PawnIO"),
    LC_TEXT("Noch kein Update verfügbar", "No update available yet"),
    LC_TEXT("Update-Datei kann nicht gelesen werden", "Can't read the update file"),
    LC_TEXT("Antwort ist zu groß", "Response is too large"),
    LC_TEXT("Server meldet Fehler {}", "Server returned error {}"),
    LC_TEXT("Adresse ist nicht erlaubt (nur https)", "Address not allowed (https only)"),
    LC_TEXT("Unerwartete Antwort vom Server", "Unexpected response from the server"),

    // overlay
    LC_TEXT("Aufnahme", "Recording"),  // also {type} in file names
    LC_TEXT("Verworfen", "Dropped"),

    // standard description under YouTube videos (Config::LocalizeTexts, the same in the UI)
    LC_TEXT("Aufgenommen mit WrenClip", "Recorded with WrenClip"),

    // notifications: startup, settings, hotkeys
    LC_TEXT("WrenClip konnte nicht gestartet werden. Details im Log:\n", "WrenClip couldn't start. See the log for details:\n"),
    LC_TEXT("WrenClip-Fehler", "WrenClip error"),
    LC_TEXT("Fehler: ", "Error: "),
    LC_TEXT("Konfigurationsfehler", "Settings error"),
    LC_TEXT("\nEs werden Standardwerte verwendet.", "\nUsing default settings."),
    LC_TEXT("\nDie bisherigen Einstellungen bleiben aktiv.", "\nYour previous settings stay in effect."),
    LC_TEXT("Autostart nicht geändert", "Startup setting not changed"),
    LC_TEXT("Hotkey-Problem", "Hotkey problem"),
    LC_TEXT("Ungültige Tastenkombination: \"{}\"", "Invalid hotkey: \"{}\""),
    LC_TEXT("\"{}\" wird bereits von einem anderen Programm verwendet", "\"{}\" is already in use by another app"),
    LC_TEXT("Hotkey \"{}\" konnte nicht registriert werden: {}", "Couldn't register hotkey \"{}\": {}"),
    LC_TEXT("Die Einstellungen sind fehlerhaft: {}", "Your settings are damaged: {}"),

    // notifications: recording
    LC_TEXT("{} Min.", "{} min"),
    LC_TEXT("Aufnahme nicht möglich", "Can't record"),
    LC_TEXT("Software-Encoding aktiv", "Using software encoding"),
    LC_TEXT("Kein Hardware-Encoder verfügbar – die CPU-Last ist dadurch höher.",
            "No hardware encoder available, so CPU usage will be higher."),
    LC_TEXT("Zu wenig Speicherplatz", "Not enough disk space"),
    LC_TEXT("Auf dem Ziellaufwerk sind weniger als {} MB frei.", "Less than {} MB free on the output drive."),
    LC_TEXT("{} beendet sie.", "Press {} to stop."),
    LC_TEXT("Das Tray-Menü beendet sie.", "Use the tray menu to stop."),
    LC_TEXT("Aufnahme gespeichert", "Recording saved"),
    LC_TEXT("Aufnahme fehlerhaft", "Recording failed"),
    LC_TEXT("Schreibfehler – Aufnahme abgebrochen.", "Write error. Recording stopped."),
    LC_TEXT("Speicherplatz fast voll – Aufnahme beendet.", "Disk almost full. Recording stopped."),
    LC_TEXT("Der PC geht in den Standby.", "Your PC is going to sleep."),
    LC_TEXT("WrenClip schließt gerade eine Aufnahme ab.", "WrenClip is finishing a recording."),
    LC_TEXT("Das aufgenommene Fenster wurde geschlossen.", "The recorded window was closed."),
    LC_TEXT("Der aufgenommene Monitor ist nicht mehr verfügbar.", "The recorded monitor is no longer available."),

    // notifications: restart after an outage
    LC_TEXT("Recorder neu gestartet", "Recorder restarted"),
    LC_TEXT("Er ist unerwartet ausgefallen. Die Aufnahme geht in einer neuen Datei weiter.", "It stopped unexpectedly. The recording continues in a new file."),
    LC_TEXT("Er ist unerwartet ausgefallen. Das Replay läuft wieder und füllt sich neu.", "It stopped unexpectedly. Replay is running again and filling up from the start."),
    LC_TEXT("Er ist unerwartet ausgefallen und ist jetzt wieder bereit.", "It stopped unexpectedly and is ready again."),

    // notifications: Replay and clips
    LC_TEXT("Replay ist aus", "Replay is off"),
    LC_TEXT("Warte auf Spiel", "Waiting for game"),
    LC_TEXT("WrenClip herunterladen", "Get WrenClip"),
    LC_TEXT("{} mit WrenClip", "{} with WrenClip"),
    LC_TEXT("Nimmt {} auf", "Recording {}"),
    LC_TEXT("Clippt {}", "Clipping {}"),
    LC_TEXT("mit WrenClip", "with WrenClip"),
    LC_TEXT("Bildschirmaufnahme", "Screen recording"),
    LC_TEXT("Clippt den Desktop", "Clipping the desktop"),
    LC_TEXT("Nimmt den Desktop auf", "Recording the desktop"),
    LC_TEXT("Das Replay startet von selbst, sobald ein Spiel läuft.", "Replay starts by itself as soon as a game is running."),
    LC_TEXT("Clips gibt es nur, solange ein Spiel läuft.", "Clips are only available while a game is running."),
    LC_TEXT("Replay startet mit dem Spiel", "Replay starts with the game"),
    LC_TEXT("Es läuft kein Spiel", "No game is running"),
    LC_TEXT("Das Spiel wurde beendet.", "The game was closed."),
    LC_TEXT("Es wird nichts mehr mitgeschnitten.", "Nothing is being kept anymore."),
    LC_TEXT("Die letzten {} werden mitgeschnitten.", "Keeping the last {}."),
    LC_TEXT("Replay nicht möglich", "Replay can't start"),
    LC_TEXT("Replay bleibt aus", "Replay stays off"),
    LC_TEXT("Der automatische Neustart ist mehrmals gescheitert. WrenClip versucht es alle 5 Minuten weiter.", "Restarting it failed several times. WrenClip keeps trying every 5 minutes."),
    LC_TEXT("Der Clip kann nicht umbenannt werden: {}", "Can't rename the clip: {}"),
    LC_TEXT("Replay unterbrochen", "Replay interrupted"),
    LC_TEXT("Replay beginnt neu", "Replay starts over"),
    LC_TEXT("Das Fenster ist größer geworden, aufgenommen wird jetzt in voller Auflösung.", "The window got larger and is now captured at full resolution."),
    LC_TEXT("\nEs wird automatisch neu gestartet.", "\nIt will restart automatically."),
    LC_TEXT("\nWrenClip versucht, es neu zu starten.", "\nWrenClip is trying to restart it."),
    LC_TEXT("Das Replay ist aus.", "Replay is off."),
    LC_TEXT("Clip wird gespeichert", "Saving clip"),
    LC_TEXT("{} speichert einen Clip.", "{} saves a clip."),
    LC_TEXT("1 Sekunde", "1 second"),
    LC_TEXT("{} Sekunden", "{} seconds"),
    LC_TEXT("{} Minuten", "{} minutes"),
    LC_TEXT("{} Stunden", "{} hours"),
    LC_TEXT("{}, {} %", "{}, {}%"),
    LC_TEXT("{:.1Lf} GB", "{:.1Lf} GB"),
    LC_TEXT("{:.0f} MB", "{:.0f} MB"),
    LC_TEXT("Noch nichts zu speichern", "Nothing to save yet"),
    LC_TEXT("Das Replay hat gerade erst neu begonnen. Versuch es gleich noch einmal.",
            "The replay just started over. Try again in a moment."),
    LC_TEXT("Clip gespeichert", "Clip saved"),
    LC_TEXT("Speicherplatz begrenzt", "Storage limit"),
    LC_TEXT("1 alter Clip gelöscht", "1 old clip deleted"),
    LC_TEXT("{} alte Clips gelöscht", "{} old clips deleted"),
    LC_TEXT("Speicherplatz-Grenze überschritten: Kein alter Clip durfte gelöscht werden.",
            "Over the storage limit: no old clip could be deleted."),
    LC_TEXT("+ {} weitere", "+ {} more"),
    LC_TEXT("Clip nicht gespeichert", "Clip not saved"),
    LC_TEXT("Der vorige Clip wird noch gespeichert.", "The previous clip is still being saved."),
    LC_TEXT("Der Clip braucht {:.1Lf} GB, frei sind {:.1Lf} GB.", "The clip needs {:.1Lf} GB, {:.1Lf} GB are free."),
    LC_TEXT("Schreiben der Replay-Datei fehlgeschlagen: {}", "Couldn't write the replay file: {}"),
    LC_TEXT("Lesen der Replay-Datei fehlgeschlagen: {}", "Couldn't read the replay file: {}"),
    LC_TEXT("Zu wenig Speicherplatz für das Replay ({:.1Lf} GB nötig + 1 GB Reserve, {:.1Lf} GB frei)",
            "Not enough disk space for replay ({:.1Lf} GB needed + 1 GB reserve, {:.1Lf} GB free)"),
    LC_TEXT("Replay-Datei kann nicht angelegt werden: {}", "Can't create the replay file: {}"),
    LC_TEXT("Replay-Datei kann nicht reserviert werden: {}", "Can't reserve space for the replay file: {}"),
    LC_TEXT("Das Replay ist noch leer", "The replay is still empty"),
    LC_TEXT("Kein Keyframe im Replay", "No keyframe in the replay"),
    LC_TEXT("Die Replay-Datei wurde während des Speicherns überschrieben", "The replay file was overwritten while saving"),

    // capture, encoder, audio
    LC_TEXT("Fenster-Aufnahme gewählt, aber weder Fenstertitel noch Programm angegeben",
            "Window capture is selected, but no window title or app is set"),
    LC_TEXT("Kein passendes Fenster gefunden (Titel \"{}\", Programm \"{}\")", "No matching window found (title \"{}\", app \"{}\")"),
    LC_TEXT("Das Fenster ist minimiert", "The window is minimized"),
    LC_TEXT("Kein Monitor gefunden", "No monitor found"),
    LC_TEXT("Es läuft keine Aufnahme", "No capture is running"),
    LC_TEXT("Die Aufnahme wurde beendet", "The capture was stopped"),
    LC_TEXT("Kein Bild vom Bildschirm erhalten", "No image received from the screen"),
    LC_TEXT("Screenshot konnte nicht gespeichert werden ({})", "The screenshot couldn't be saved ({})"),
    LC_TEXT("GPU kann nicht nach NV12 konvertieren", "The GPU can't convert to NV12"),
    LC_TEXT("ColorConverter nicht initialisiert", "ColorConverter not initialized"),
    LC_TEXT("Keine Hardware-GPU gefunden", "No hardware GPU found"),
    LC_TEXT("Windows.Graphics.Capture wird von diesem System nicht unterstützt (Windows 10 1903 oder neuer nötig)",
            "This system doesn't support Windows.Graphics.Capture (requires Windows 10 1903 or later)"),
    LC_TEXT("Die GPU wurde zurückgesetzt (Treiber-Neustart)", "The GPU was reset (driver restart)"),
    LC_TEXT("Kein Video-Encoder verfügbar:\n{}", "No video encoder available:\n{}"),
    LC_TEXT("Kein Video-Encoder verfügbar", "No video encoder available"),
    LC_TEXT("nicht in FFmpeg enthalten", "not included in FFmpeg"),
    LC_TEXT("QSV-Gerät ableiten", "Derive QSV device"),
    LC_TEXT("QSV-Frames ableiten", "Derive QSV frames"),
    LC_TEXT("Standard-Mikrofon", "Default microphone"),
    LC_TEXT("Standard-Wiedergabegerät", "Default output device"),
    LC_TEXT("Unbekanntes Gerät", "Unknown device"),
    LC_TEXT("Mix (alle Geräte)", "Mix (all devices)"),
    LC_TEXT("Audio-Parameter", "Audio parameters"),
    LC_TEXT("AAC-Encoder fehlt in FFmpeg", "AAC encoder missing from FFmpeg"),
    LC_TEXT("AAC-Encoder öffnen", "Open AAC encoder"),
    LC_TEXT("Audio-Frame anlegen", "Allocate audio frame"),
    LC_TEXT("AAC kodieren", "Encode AAC"),

    // writing and post-processing files
    LC_TEXT("Zielordner kann nicht angelegt werden: {}", "Can't create the output folder: {}"),
    LC_TEXT("Ausgabeformat bestimmen", "Determine output format"),
    LC_TEXT("Datei öffnen", "Open file"),
    LC_TEXT("Header schreiben", "Write header"),
    LC_TEXT("Paket schreiben", "Write packet"),
    LC_TEXT("Datei abschließen", "Finalize file"),
    LC_TEXT("AV1-Umwandlung läuft", "Converting to AV1"),
    LC_TEXT("{} Datei(en) in Nachbearbeitung", "Files being processed: {}"),
    LC_TEXT("AV1-Umwandlung fehlgeschlagen", "AV1 conversion failed"),
    LC_TEXT("Die Datei bleibt im Originalformat (Details im Log).",
            "The file stays in its original format (see the log for details)."),
    LC_TEXT("AV1-Umwandlung fertig", "AV1 conversion finished"),
    LC_TEXT("Eingabe öffnen", "Open input"),
    LC_TEXT("Streams lesen", "Read streams"),
    LC_TEXT("Videostream suchen", "Find video stream"),
    LC_TEXT("Kein Decoder für das Eingangsvideo", "No decoder for the input video"),
    LC_TEXT("Decoder öffnen", "Open decoder"),
    LC_TEXT("SVT-AV1 ist nicht in FFmpeg enthalten", "SVT-AV1 is not included in FFmpeg"),
    LC_TEXT("SVT-AV1 öffnen", "Open SVT-AV1"),
    LC_TEXT("AV1 kodieren", "Encode AV1"),
    LC_TEXT("Dekodieren", "Decode"),
    LC_TEXT("Eingabe lesen", "Read input"),
    LC_TEXT("Die AV1-Datei ist kürzer als das Original", "The AV1 file is shorter than the original"),

    // edit program, trimming, thumbnails (error texts are shown by the UI)
    LC_TEXT("Die Zieldatei existiert bereits.", "The output file already exists."),
    LC_TEXT("Der Schnittauftrag kann nicht gelesen werden.", "Can't read the edit job."),
    LC_TEXT("Der Schnittauftrag ist beschädigt.", "The edit job is corrupted."),
    LC_TEXT("Datei kann nicht geöffnet werden", "Can't open the file"),
    LC_TEXT("Datei kann nicht gelesen werden", "Can't read the file"),
    LC_TEXT("Tonumwandlung", "Convert audio"),
    LC_TEXT("Eine Tonspur kann nicht dekodiert werden.", "An audio track can't be decoded."),
    LC_TEXT("Der AAC-Encoder fehlt.", "The AAC encoder is missing."),
    LC_TEXT("Tonpuffer", "Audio buffer"),
    LC_TEXT("Ton kodieren", "Encode audio"),
    LC_TEXT("Kein Decoder für dieses Videoformat verfügbar.", "No decoder available for this video format."),
    LC_TEXT("Decoder-Parameter", "Decoder parameters"),
    LC_TEXT("Bildpuffer", "Frame buffer"),
    LC_TEXT("Bild von der Grafikkarte lesen", "Read frame from the GPU"),
    LC_TEXT("Bild übernehmen", "Copy frame"),
    LC_TEXT("Bild zuschneiden", "Crop frame"),
    LC_TEXT("Bild kodieren", "Encode frame"),
    LC_TEXT("Das Bildformat kann nicht umgewandelt werden.", "The frame format can't be converted."),
    LC_TEXT("Es ist kein Segment übrig.", "No segments left."),
    LC_TEXT("Ungültiges Segment.", "Invalid segment."),
    LC_TEXT("Ungültiger Bildausschnitt.", "Invalid crop area."),
    LC_TEXT("Segment {:.2f}–{:.2f} s liegt hinter dem Dateiende ({:.2f} s) und wurde weggelassen", "Segment {:.2f}–{:.2f} s lies past the end of the file ({:.2f} s) and was left out"),
    LC_TEXT("Segment {:.2f}–{:.2f} s ragt über das Dateiende ({:.2f} s) und wurde gekürzt", "Segment {:.2f}–{:.2f} s extended past the end of the file ({:.2f} s) and was trimmed"),
    LC_TEXT("Das GIF bleibt auch verkleinert über der Größengrenze. Kürze den Bereich oder nimm weniger Bilder pro Sekunde.", "The GIF stays above the size limit even when scaled down. Shorten the range or use fewer frames per second."),
    LC_TEXT("Die Datei bleibt trotz niedrigerer Datenrate über der Größengrenze.", "The file stays above the size limit even at a lower bitrate."),
    LC_TEXT("Es ist keine Tonspur eingeschaltet.", "No audio track is enabled."),
    LC_TEXT("Der Titeltext kann nicht gezeichnet werden.", "The title text can't be drawn."),
    LC_TEXT("Die Vorschaudatei kann nicht geschrieben werden.", "The preview file can't be written."),
    LC_TEXT("Die Datei enthält keinen Videostream.", "The file has no video stream."),
    LC_TEXT("Springen in der Datei", "Seek in file"),
    LC_TEXT("Quelldatei lesen", "Read source file"),
    LC_TEXT("Ein Segment liegt hinter dem Ende des Videos.", "A segment is past the end of the video."),
    LC_TEXT("Ungültige Anzahl von Abschnitten.", "Invalid number of sections."),
    LC_TEXT("Die Länge des Videos ist unbekannt.", "The video length is unknown."),
    LC_TEXT("Es ist kein Bereich gewählt.", "No range selected."),
    LC_TEXT("Das Ende liegt nicht hinter dem Anfang.", "The end must be after the start."),
    LC_TEXT("Ausgabeformat nicht erkannt (Endung .mp4 oder .mkv verwenden)", "Unknown output format (use .mp4 or .mkv)"),
    LC_TEXT("Speicher für Stream nicht verfügbar", "Out of memory for stream"),
    LC_TEXT("Stream kopieren", "Copy stream"),
    LC_TEXT("Zieldatei kann nicht angelegt werden", "Can't create the output file"),
    LC_TEXT("Kopfdaten schreiben", "Write header data"),
    LC_TEXT("Schreiben der Zieldatei", "Write output file"),
    LC_TEXT("Der gewählte Bereich liegt hinter dem Ende des Videos.", "The selected range is past the end of the video."),
    LC_TEXT("Im gewählten Bereich liegt kein Video.", "There is no video in the selected range."),
    LC_TEXT("Zieldatei abschließen", "Finalize output file"),
    LC_TEXT("Ungültige Größe oder Anzahl der Vorschaubilder.", "Invalid thumbnail size or count."),
    LC_TEXT("Ungültige Bildgröße.", "Invalid picture size."),
    LC_TEXT("Speicher für Decoder nicht verfügbar.", "Out of memory for decoder."),
    LC_TEXT("Decoder kann nicht geöffnet werden", "Can't open the decoder"),
    LC_TEXT("Es konnte kein Vorschaubild dekodiert werden.", "Couldn't decode any thumbnails."),
    LC_TEXT("Die Bilddatei kann nicht angelegt werden.", "Can't create the image file."),
    LC_TEXT("Die Bilddatei konnte nicht vollständig geschrieben werden.", "Couldn't write the complete image file."),

    // YouTube sign-in
    LC_TEXT("FEHLER: ", "Error: "),
    LC_TEXT("Lokaler Anmelde-Server kann nicht gestartet werden", "Can't start the local sign-in server"),
    LC_TEXT("Zeitüberschreitung bei der Anmeldung (5 Minuten)", "Sign-in timed out (5 minutes)"),
    LC_TEXT("WrenClip ist mit YouTube verbunden ✔", "WrenClip is connected to YouTube ✔"),
    LC_TEXT("Anmeldung nicht abgeschlossen", "Sign-in not completed"),
    LC_TEXT("Dieses Fenster kann geschlossen werden.", "You can close this window."),
    LC_TEXT("Kein OAuth-Client-Secret hinterlegt (Einstellungen → YouTube)", "No OAuth client secret saved (Settings → YouTube)"),
    LC_TEXT("Keine OAuth-Client-ID eingetragen (Einstellungen → YouTube)", "No OAuth client ID entered (Settings → YouTube)"),
    LC_TEXT("Anmeldung abgelehnt: {}", "Sign-in denied: {}"),
    LC_TEXT("Token-Austausch fehlgeschlagen (HTTP {}): {}", "Token exchange failed (HTTP {}): {}"),
    LC_TEXT("Refresh-Token konnte nicht im Credential Manager gespeichert werden",
            "Couldn't save the refresh token in Credential Manager"),
    LC_TEXT("Nicht mit YouTube verbunden", "Not connected to YouTube"),
    LC_TEXT("YouTube-Anmeldung abgelaufen oder widerrufen – bitte neu verbinden ({})",
            "YouTube sign-in expired or revoked. Please reconnect ({})"),
    LC_TEXT("Token-Erneuerung fehlgeschlagen (HTTP {})", "Token refresh failed (HTTP {})"),

    // network
    LC_TEXT("Zeitüberschreitung", "timed out"),
    LC_TEXT("Server nicht gefunden (keine Internetverbindung?)", "server not found (no internet connection?)"),
    LC_TEXT("Verbindung fehlgeschlagen", "connection failed"),
    LC_TEXT("Verbindung abgebrochen", "connection lost"),
    LC_TEXT("abgebrochen", "canceled"),
    LC_TEXT("WinHTTP-Fehler {}", "WinHTTP error {}"),
    LC_TEXT("Ungültige URL", "Invalid URL"),
    LC_TEXT("Verbinden", "Connect"),
    LC_TEXT("Anfrage anlegen", "Create request"),
    LC_TEXT("Weiterleitungen abschalten", "Disable redirects"),
    LC_TEXT("Senden", "Send"),
    LC_TEXT("Antwort empfangen", "Receive response"),
    LC_TEXT("Antwort lesen", "Read response"),
    LC_TEXT("Daten senden", "Send data"),
    LC_TEXT("Hochladen", "Upload"),
    LC_TEXT("Videodatei kann nicht gelesen werden: {}", "Can't read the video file: {}"),

    // YouTube upload
    LC_TEXT("YouTube-Upload gestartet", "YouTube upload started"),
    LC_TEXT("Sichtbarkeit: {}", "Visibility: {}"),
    LC_TEXT("öffentlich", "public"),
    LC_TEXT("nicht gelistet", "unlisted"),
    LC_TEXT("privat", "private"),
    LC_TEXT("{} Upload(s) wartend", "Uploads waiting: {}"),
    LC_TEXT("Upload {} % ({} weitere)", "Upload {}% ({} more)"),
    LC_TEXT("Upload {} %", "Upload {}%"),
    LC_TEXT("Upload fehlgeschlagen", "Upload failed"),
    LC_TEXT("Datei nicht gefunden", "File not found"),
    LC_TEXT("{}: Anmeldung ungültig", "{}: sign-in is invalid"),
    LC_TEXT("YouTube-Tageskontingent erschöpft – neuer Versuch in 1 Stunde",
            "YouTube daily quota used up. Trying again in 1 hour"),
    LC_TEXT("{}: Serverfehler", "{}: server error"),
    LC_TEXT("{} abgelehnt (HTTP {}): {}", "{} rejected (HTTP {}): {}"),
    LC_TEXT("Upload-Sitzung", "Upload session"),
    LC_TEXT("Upload-Status", "Upload status"),
    LC_TEXT("Keine gültige Upload-Sitzung erhalten", "No valid upload session received"),
    LC_TEXT("Upload-Sitzung abgelaufen, starte neu", "Upload session expired, restarting"),
    LC_TEXT("Upload beendet, aber keine Video-ID erhalten", "Upload finished, but no video ID was returned"),
    LC_TEXT("\nLokale Datei in den Papierkorb verschoben.", "\nLocal file moved to the Recycle Bin."),
    LC_TEXT("\nLokale Datei bleibt erhalten (Papierkorb nicht möglich).",
            "\nLocal file kept (couldn't move it to the Recycle Bin)."),
    LC_TEXT("YouTube-Upload fertig", "YouTube upload finished"),
    LC_TEXT("YouTube-Upload wartet", "YouTube upload waiting"),
    LC_TEXT("Upload unterbrochen", "Upload interrupted"),
    LC_TEXT("\nWird automatisch fortgesetzt.", "\nIt will resume automatically."),

    // screenshot, monitor, audio devices, drives
    LC_TEXT("Screenshot aufnehmen", "Take screenshot"),
    LC_TEXT("Bereich aufnehmen", "Capture region"),
    LC_TEXT("Bereichsaufnahme nicht möglich", "Region capture failed"),
    LC_TEXT("Die Auswahl ließ sich nicht öffnen.", "The selection could not be opened."),
    LC_TEXT("Screenshot gespeichert", "Screenshot saved"),
    LC_TEXT("Screenshot nicht gespeichert", "Screenshot not saved"),
    LC_TEXT("Es kam kein Bild an.", "No frame arrived."),
    LC_TEXT("Testbenachrichtigung", "Test notification"),
    LC_TEXT("So sehen die Meldungen von WrenClip aus.", "This is what WrenClip notifications look like."),
    LC_TEXT("Monitor fehlt", "Monitor missing"),
    LC_TEXT("Der gewählte Monitor fehlt, aufgenommen wird der Hauptmonitor", "The selected monitor is missing, capturing the primary monitor"),
    LC_TEXT("Audiogerät fehlt", "Audio device missing"),
    LC_TEXT("Audiogerät getrennt", "Audio device disconnected"),
    LC_TEXT("Audiogerät wieder da", "Audio device is back"),
    LC_TEXT("{} ist nicht verfügbar. Von diesem Gerät wird bis dahin kein Ton aufgenommen.", "{} isn't available. No sound is recorded from it until it is."),
    LC_TEXT("{} wird wieder aufgenommen.", "Recording {} again."),
    LC_TEXT("Ordner oder Laufwerk nicht erreichbar: {}", "Folder or drive not reachable: {}"),
    LC_TEXT("Ordner oder Laufwerk für das Replay nicht erreichbar: {}", "The folder or drive for the replay isn't reachable: {}"),
    LC_TEXT("Kein freier Dateiname im Zielordner", "No free file name in the output folder"),

    // Windows errors
    LC_TEXT("Fehler {}", "Error {}"),
};

#undef LC_TEXT

// compares the placeholders {…} of two format strings
constexpr bool SamePlaceholders(std::string_view a, std::string_view b) {
  for (;;) {
    const size_t i = a.find('{'), j = b.find('{');
    if ((i == a.npos) != (j == b.npos)) return false;
    if (i == a.npos) return a.find('}') == a.npos && b.find('}') == b.npos;
    const size_t m = a.find('}', i), n = b.find('}', j);
    if (m == a.npos || n == b.npos || a.substr(i, m - i) != b.substr(j, n - j)) return false;
    a.remove_prefix(m + 1);
    b.remove_prefix(n + 1);
  }
}

constexpr bool AllPlaceholdersMatch() {
  for (const Entry& e : kTexts)
    if (!SamePlaceholders(e.de, e.en)) return false;
  return true;
}
static_assert(AllPlaceholdersMatch(), "translation with different placeholders than the German text");

struct Index {
  std::unordered_map<std::string_view, std::string_view> narrow;
  std::unordered_map<std::wstring_view, std::wstring_view> wide;
  Index() {
    for (const Entry& e : kTexts) {
      narrow.emplace(e.de, e.en);
      wide.emplace(e.wideDe, e.wideEn);
    }
  }
};

// built on first access and only read afterwards, so thread-safe without a lock
const Index& Texts() {
  static const Index index;
  return index;
}

template <class Char>
struct CommaPoint : std::numpunct<Char> {
 protected:
  Char do_decimal_point() const override { return static_cast<Char>(','); }
};

std::atomic<Language> g_language{Language::English};

} // namespace

namespace lang {

void Set(std::string_view code) { g_language = code == "de" ? Language::German : Language::English; }

Language Current() { return g_language; }

const std::locale& NumberLocale() {
  static const std::locale english = std::locale::classic();
  static const std::locale german(std::locale(english, new CommaPoint<char>), new CommaPoint<wchar_t>);
  return Current() == Language::German ? german : english;
}

std::string_view Lookup(std::string_view german) {
  if (Current() == Language::German) return german;
  const auto& map = Texts().narrow;
  const auto it = map.find(german);
  return it != map.end() ? it->second : german;
}

std::wstring_view Lookup(std::wstring_view german) {
  if (Current() == Language::German) return german;
  const auto& map = Texts().wide;
  const auto it = map.find(german);
  return it != map.end() ? it->second : german;
}

// Log lines are always English: texts that were produced in German via Tr()/TrFormat()
// (e.g. exception texts) are translated back here using the table. Fixed texts are replaced everywhere,
// texts with placeholders via their fixed parts.
std::string ToEnglish(std::string_view text) {
  std::string s(text);
  if (Current() != Language::German) return s;
  struct Pattern {
    std::vector<std::string_view> parts;  // fixed parts of the German text, one placeholder between each
    bool tail;                            // ends with a placeholder
    std::string_view en;
  };
  static const std::vector<Pattern> patterns = [] {
    std::vector<Pattern> list;
    for (const Entry& e : kTexts) {
      if (e.de.find('{') == e.de.npos || e.de.front() == '{') continue;
      Pattern p{{}, false, e.en};
      std::string_view rest = e.de;
      while (!rest.empty()) {
        const size_t i = rest.find('{');
        if (i == rest.npos) { p.parts.push_back(rest); break; }
        p.parts.push_back(rest.substr(0, i));
        const size_t j = rest.find('}', i);
        if (j == rest.npos) break;
        rest.remove_prefix(j + 1);
        if (rest.empty()) p.tail = true;
      }
      if (!p.parts.empty() && p.parts.front().size() >= 5) list.push_back(std::move(p));
    }
    std::sort(list.begin(), list.end(), [](const Pattern& a, const Pattern& b) { return a.parts.front().size() > b.parts.front().size(); });
    return list;
  }();
  static const std::vector<const Entry*> fixed = [] {
    std::vector<const Entry*> list;
    for (const Entry& e : kTexts)
      if (e.de.find('{') == e.de.npos && e.de.size() >= 5) list.push_back(&e);
    std::sort(list.begin(), list.end(), [](const Entry* a, const Entry* b) { return a->de.size() > b->de.size(); });
    return list;
  }();
  auto number = [](std::string v) {  // 1,5 → 1.5
    for (size_t i = 1; i + 1 < v.size(); ++i)
      if (v[i] == ',' && std::isdigit(static_cast<unsigned char>(v[i - 1])) && std::isdigit(static_cast<unsigned char>(v[i + 1]))) v[i] = '.';
    return v;
  };
  for (const Pattern& p : patterns) {
    size_t from = 0;
    for (;;) {
      const size_t start = s.find(p.parts.front(), from);
      if (start == s.npos) break;
      size_t pos = start + p.parts.front().size();
      std::vector<std::string> caps;
      bool ok = true;
      for (size_t k = 1; k < p.parts.size() && ok; ++k) {
        const size_t at = s.find(p.parts[k], pos);
        if (at == s.npos || p.parts[k].empty()) { ok = false; break; }
        caps.push_back(number(s.substr(pos, at - pos)));
        pos = at + p.parts[k].size();
      }
      size_t end = pos;
      if (ok && p.tail) {
        end = s.find_first_of("\r\n", pos);
        if (end == s.npos) end = s.size();
        caps.push_back(number(s.substr(pos, end - pos)));
      }
      if (!ok) { from = start + 1; continue; }
      std::string out;
      size_t ci = 0;
      std::string_view en = p.en;
      while (!en.empty()) {
        const size_t i = en.find('{');
        if (i == en.npos) { out += en; break; }
        out += en.substr(0, i);
        const size_t j = en.find('}', i);
        if (j == en.npos) break;
        if (ci < caps.size()) out += caps[ci++];
        en.remove_prefix(j + 1);
      }
      s.replace(start, end - start, out);
      from = start + out.size();
    }
  }
  for (const Entry* e : fixed) {
    size_t from = 0;
    while ((from = s.find(e->de, from)) != s.npos) {
      s.replace(from, e->de.size(), e->en);
      from += e->en.size();
    }
  }
  return s;
}

} // namespace lang

} // namespace wrenclip
