// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <filesystem>
#include <string>
#include <vector>

#include "util/Database.h"

namespace wrenclip {

// limits that core (Validate) and settings GUI both observe
inline constexpr int kMinReplaySeconds = 30;
inline constexpr int kMaxReplaySeconds = 7200;  // 2 h; the buffer is on disk
inline constexpr int kMaxAudioTracks = 8;       // audio tracks in the output file
inline constexpr int kMaxAudioSources = 16;     // devices to record

// All strings are UTF-8. Fields missing from the database keep their default values.

// language of the Windows UI if there is a translation for it (de), otherwise "en"
std::string DefaultLanguage();

struct GeneralConfig {
  bool autostart = false;
  bool startReplayOnLaunch = true;   // enable the Replay buffer automatically at startup
  bool startMinimized = false;       // false: the window (gallery) opens at startup; true: tray icon only
  std::string logLevel = "info";     // debug | info | warn | error
  std::string language = DefaultLanguage();  // en | de, language of core and UI (util/Lang.h)
  std::string accentColor = "#FCAF17";  // "#RRGGBB", accent color of UI, banner, overlay and tray menu
  bool festive = true;               // decoration at Christmas and New Year's Eve (app/Festive.h)
  bool festiveMotion = true;         // with falling snow and fireworks
  bool discordPresence = true;       // status in the Discord profile (app/DiscordPresence.h)
};

struct CaptureConfig {
  std::string source = "monitor";    // monitor | window | game (only while a game from the list is running)
  int monitorIndex = 0;              // 0 = primary monitor
  std::string monitorId;             // fixed device path of the monitor; empty = monitorIndex. If it is missing: main monitor
  std::string windowTitle;           // substring of the window title; with windowExe only to choose among its windows
  std::string windowExe;             // process name, e.g. "game.exe"; enough on its own
  bool captureCursor = true;
};

struct VideoConfig {
  std::string codec = "h264";        // h264 | hevc | av1 (without HW AV1: HEVC live + AV1 afterwards)
  std::string encoder = "auto";      // auto | nvenc | amf | qsv | x264
  int fps = 60;                      // 30 | 60 | 120
  int width = 0;                     // 0 = native resolution of the source
  int height = 0;
  std::string rateControl = "vbr";   // cbr | vbr | cqp
  int bitrateKbps = 20000;           // for cbr / vbr
  int quality = 23;                  // for cqp: 0 (best) … 51
  int keyframeIntervalSec = 2;
  bool av1TranscodeOnlyWhenIdle = true;  // AV1 conversion only once no fullscreen game is running
};

// An audio device to record and the track it ends up on.
struct AudioSourceConfig {
  // output = playback device (WASAPI loopback: everything that plays through it, e.g. speakers/headset)
  // input  = recording device (microphone, line-in, virtual cables …)
  // app    = audio of a single program (WASAPI process loopback, only programs from audio/AudioApps.cpp)
  std::string kind = "output";
  std::string deviceId;  // WASAPI endpoint ID; empty = Windows default device
  int track = 1;         // target track 1 … kMaxAudioTracks. Same number = mixed into one track
  std::string name;      // display name (only for the GUI; the core determines it again at startup)
  std::string app;       // program file in lower case, only for kind "app"
  // From here on everything applies live (not in the PipelineKey)
  std::string label;     // custom name, becomes the track title; empty = device/program name
  bool muted = false;
  int gainDb = 0;        // -30 … 12
  int gateDb = -60;      // noise gate -60 (off) … -20, input only
  bool mono = false;     // "On both ears", input only
  int offsetMs = 0;      // -300 … 300, positive = audio comes later
  bool duck = false;     // quieter in the mix while someone is speaking; output/app only
};

struct AudioConfig {
  // Default: the system audio of the default playback device on track 1. Empty list = no audio.
  // Older configs with system/microphone/separateTracks are converted on load.
  std::vector<AudioSourceConfig> sources = {AudioSourceConfig{}};
  // Additionally a track containing all devices mixed. It is the FIRST track in the file
  // (players usually only play the first one), followed by the individual tracks. Skipped
  // if fewer than two devices are selected (the mix would be identical to the only track).
  bool mixTrack = true;
  int bitrateKbps = 160;             // per track
};

struct ReplayConfig {
  int seconds = 120;                 // 30 … 7200 (2 h); a saved clip is as long as the buffer
  std::string bufferDir;             // empty = %LOCALAPPDATA%\WrenClip\replay
};

struct OutputConfig {
  std::string mode = "local";        // local | youtube | both
  std::string folder;                // empty = Videos\WrenClip
  std::string container = "mp4";     // mp4 | mkv
  std::string fileNamePattern = "WrenClip_{type}_{date}_{time}";  // {date} {time} {programm} {source} {type}
  bool deleteAfterUpload = false;
  int minFreeSpaceMB = 2048;         // recording stops when less is free
  bool limitStorage = false;         // delete the oldest clips as soon as they take up more than maxStorageGB in total
  int maxStorageGB = 50;             // 5 … 10000 (GB of 2^30 bytes, as in Explorer)
};

struct YouTubeConfig {
  std::string clientId;              // OAuth client ID (desktop app) from the Google Cloud Console
  // The client secret and the tokens are in the Windows Credential Manager, not here.
  std::string channelName;           // for display only
  std::string titleTemplate = "Clip {date} {time}";
  std::string description = "Recorded with WrenClip";
  std::vector<std::string> tags;
  std::string privacy = "private";   // private | unlisted | public
  int categoryId = 20;               // 20 = Gaming
  int maxUploadKbps = 0;             // 0 = unlimited
};

struct HotkeyConfig {
  std::string toggleRecording = "Ctrl+Alt+F9";  // Alt+F9/F10 is taken by the NVIDIA App
  std::string saveReplay = "Ctrl+Alt+F10";
  std::string toggleReplay = "Ctrl+Alt+F11";
  std::string toggleOverlay = "Ctrl+Alt+F8";  // show/hide the statistics overlay
  std::string screenshot = "Ctrl+Alt+F7";
  std::string region = "Ctrl+Alt+F6";  // select a region, with drawing tools
  std::string lastRegion;              // the last selected region once more
  std::string activeWindow;
};

// What happens with a region capture. The UI handles that (settings/ShotFlow.cs), the core only reads showCursor.
struct ScreenshotsConfig {
  bool edit = true;        // open in the image editor afterwards
  bool save = true;
  bool copyImage = true;
  bool upload = false;
  bool copyLink = true;
  bool openLink = false;
  bool showCursor = false;
  std::string imageUploader, fileUploader, textUploader;  // IDs of the custom uploaders
};

struct NotificationConfig {
  bool enabled = true;
  bool sound = false;
};

// update and security check (docs/UPDATES.md)
struct UpdatesConfig {
  bool check = true;                  // check 2 minutes after startup and then daily
  bool notify = true;                 // report anything new as a notification
  bool paused = false;                // indefinitely: neither look for nor report normal updates
  bool beta = false;                  // also offer versions that are still being tested (pre-releases)
  bool security = true;               // still look for and report security updates and vulnerabilities, regardless of everything above
  bool pauseOnVulnerability = true;   // don't query the CPU temperature if there is a known vulnerability in PawnIO
};

// Statistics overlay. Appears in fullscreen games, with alwaysShow always.
struct OverlayConfig {
  bool enabled = true;
  bool alwaysShow = false;            // show permanently, even without a game (then on the main screen)
  bool hideFromCapture = false;       // don't capture it; off, because anti-cheats may find windows hidden like that suspicious
  std::string style = "card";         // card | bar | text (text only); anything unknown like card
  std::string position = "top-right"; // top-left | top-center | top-right | bottom-left | bottom-center | bottom-right
  int opacity = 85;                   // 20 … 100 (percent, background and text)
  int scale = 100;                    // 70 … 200 (percent)
  bool showCpu = true;
  bool showGpu = true;
  bool showGpuTemp = true;
  bool showCpuTemp = false;           // needs the sensor service with a kernel driver, hence off
  bool showDriveTemp = false;         // drive with Windows
  bool showRam = true;
  bool showStatus = true;             // recording/Replay status
  bool showDrops = true;              // dropped frames of the capture pipeline (only visible when some are missing)
  bool showHistory = false;           // load of the last minute as a curve, in the card instead of the bars
  bool showHotkey = true;             // hotkey for saving a clip (only with the Replay buffer active)
};

// debug log of the GUI (only evaluated by the UI; here so that the values are kept when saving).
struct DebugConfig {
  bool enabled = true;        // logging as a whole
  bool showWindow = false;    // show the debug window
  bool alwaysOnTop = true;    // always on top (like Task Manager)
  bool raiseOnStart = true;   // bring to front at startup, never minimized
  int opacity = 100;          // 30 … 100 (percent)
  int fontSize = 12;          // 9 … 20
  bool autoScroll = true;
  bool logInput = true;       // clicks, keys, selection, switches, sliders, text fields
  bool logLayout = true;      // window/dialog sizes and layout dumps
  bool logCore = true;        // lines of the core log
  bool logFiles = true;       // file events in the output folder and the config
  bool writeFile = true;      // write wrenclip-debug.log
  bool testTab = false;       // "Testing" page in the settings, visible only with "debug": true in debug.json
};

struct Config {
  int version = 1;
  GeneralConfig general;
  CaptureConfig capture;
  VideoConfig video;
  AudioConfig audio;
  ReplayConfig replay;
  OutputConfig output;
  YouTubeConfig youtube;
  HotkeyConfig hotkeys;
  NotificationConfig notifications;
  OverlayConfig overlay;
  ScreenshotsConfig screenshots;
  DebugConfig debug;
  UpdatesConfig updates;

  // Not part of the file: values discarded on load (Validate passes them on with the corrections)
  std::vector<std::string> loadWarnings;

  // From the database; whatever is missing there has the default value. Throws if it can't be read.
  static Config Load(db::Database& db);
  static Config Load() { return Load(db::Shared()); }
  // All settings as one JSON object. Values of the wrong type are discarded individually (loadWarnings); only throws on
  // syntax errors or if the whole thing is not an object.
  static Config Parse(const std::string& text);
  std::string ToJson() const;
  // Only general.language, for short-lived helper processes and messages before loading. Never throws and creates nothing;
  // when in doubt DefaultLanguage().
  static std::string ReadLanguage() noexcept;
  // all or nothing; only writes what has changed
  void Save(db::Database& db) const;
  // The standard description under YouTube videos follows the program language (lang::Current); own texts stay as they are.
  void LocalizeTexts();
  // Corrects invalid values; returns a list of the corrections.
  std::vector<std::string> Validate();

  // fingerprint of all settings that require a restart of the capture pipeline
  std::string PipelineKey() const;

  std::filesystem::path OutputFolder() const;
  std::filesystem::path ReplayBufferDir() const;
};

} // namespace wrenclip
