// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <windows.h>

#include <condition_variable>
#include <filesystem>
#include <functional>
#include <map>
#include <memory>
#include <mutex>
#include <optional>
#include <string>
#include <utility>
#include <vector>

#include "audio/WasapiSource.h"
#include "app/DiscordPresence.h"
#include "app/ForegroundTracker.h"
#include "app/Games.h"
#include "app/Hotkeys.h"
#include "app/Overlay.h"
#include "app/Toast.h"
#include "app/TrayMenuPainter.h"
#include "app/Updates.h"
#include "pipeline/CaptureSession.h"
#include "pipeline/Recorder.h"
#include "pipeline/ReplayBuffer.h"
#include "output/FileNamer.h"
#include "output/PostProcessor.h"
#include "upload/YouTubeUploader.h"
#include "util/Paths.h"

#include <atomic>
#include <thread>
#include "app/Supervision.h"
#include "app/TrayIcon.h"
#include "config/Config.h"

namespace wrenclip {

// window class name and registered messages – the settings GUI uses them
// to find the running core and to ask it to reload.
inline constexpr wchar_t kMsgReloadConfig[] = L"WrenClip.ReloadConfig";
// wParam: HotkeyAction – the same actions as via hotkey (buttons in the gallery)
inline constexpr wchar_t kMsgAction[] = L"WrenClip.Action";
// query via SendMessageTimeout; structure of the reply: see App::QueryStatus and CoreWindow in settings/Native.cs
inline constexpr wchar_t kMsgQueryStatus[] = L"WrenClip.QueryStatus";
// which game is being captured right now: FNV-1a of its key in the list, 1 = the desktop, 0 = none (CoreWindow.QueryGame)
inline constexpr wchar_t kMsgQueryGame[] = L"WrenClip.QueryGame";
// wParam: number of a value, reply: value + 1, 0 = unknown. Only counters of WrenClip itself, see App::QueryPerformance
// and settings/PerfTrace.cs
inline constexpr wchar_t kMsgPerformance[] = L"WrenClip.Performance";
// wParam 0 = normal, 1 = hotkeys unregistered, 2 = test (only report pressed hotkeys); lParam = window of the GUI.
// 1 and 2 expire by themselves 3 s after the last message.
inline constexpr wchar_t kMsgHotkeyMode[] = L"WrenClip.HotkeyMode";
// reply 0x100 | bits; bit (action-1) set = hotkey could not be registered
inline constexpr wchar_t kMsgHotkeyStatus[] = L"WrenClip.HotkeyStatus";
// core → GUI in test mode, wParam = HotkeyAction
inline constexpr wchar_t kMsgHotkeyPressed[] = L"WrenClip.HotkeyPressed";
// wParam 1 = with sound: sample notification, even if notifications are off
inline constexpr wchar_t kMsgTestNotice[] = L"WrenClip.TestNotice";
// WM_COPYDATA with this ID: upload file path (UTF-16) to YouTube
inline constexpr ULONG_PTR kCopyDataUpload = 0x4C435550;  // "LCUP"
inline constexpr ULONG_PTR kCopyDataNotice = 0x4C434E54;  // "LCNT", text "kind\ntitle\ntext"
inline constexpr ULONG_PTR kCopyDataShot = 0x4C435348;    // "LCSH", path of a job for the region selection
inline constexpr wchar_t kShotHostTitle[] = L"WrenClip.ShotHost";  // invisible window of settings/ShotHost.cs

struct ClipResult;

// how the main process started the recorder
struct StartOptions {
  bool supervised = false;  // --supervised: a main process keeps watch and opens the UI
  bool recovered = false;   // --recovered <state> <exit code>: restart after a failure
  LPARAM state = 0;         // what was running before (kState…)
  unsigned long exitCode = 0;
};

class App {
 public:
  App(HINSTANCE instance, const StartOptions& start);
  ~App();
  App(const App&) = delete;
  App& operator=(const App&) = delete;

  bool Init();
  // wrenclip.exe --menu-still: test image of the tray menu; state: idle, replay or recording
  static int MenuStill(const std::wstring& outFile, const std::wstring& state, int downs);
  int Run();  // message loop, returns on "Exit"

 private:
  static LRESULT CALLBACK WndProcThunk(HWND, UINT, WPARAM, LPARAM);
  LRESULT WndProc(HWND, UINT, WPARAM, LPARAM);

  void LoadConfig(bool initial);
  void ApplyConfig();
  void RegisterHotkeys(bool notify = true);
  void SetHotkeyMode(WPARAM mode, HWND gui);
  void TestNotice(bool sound, int kind);

  void TakeScreenshot();
  void OnScreenshotDone();
  void TakeRegion(HotkeyAction mode);  // freezes the monitors and opens the UI's selection
  void OnRegionDone();
  bool ShowNotice(const COPYDATASTRUCT* data);  // notification from the UI
  // what the running session captures, to detect changes to the screens
  struct TargetSnapshot {
    std::wstring id;  // device path of the monitor (empty for window capture)
    bool hdr = false;
    bool fallback = false;
  };
  std::optional<TargetSnapshot> SnapshotTarget() const;
  void CheckDisplays();
  void OnAudioEvents();
  void DeliverAudioNotices();
  void OnForegroundChanged();
  void CheckForeground();
  void ApplyAutostart();
  void ToggleAutostart();
  void CheckDatabase();  // apply settings changed by others, trigger a due backup
  void BackupDatabase(bool wait);

  void ShowTrayMenu();
  std::vector<TrayMenuEntry> TrayMenuEntries() const;
  static std::vector<TrayMenuEntry> TrayMenuEntriesFor(const Config& config, bool recording, bool replay, int seconds, bool waiting = false);
  void RunTrayCommand(UINT cmd);
  void RefreshTrayMenu();  // update check marks and labels while the menu is open
  void UpdateTray();
  void ShowInDiscord();
  std::optional<Game> CapturedGame();
  LRESULT QueryGame();
  void ReportState();     // report to the main process what should run again after a failure
  int State() const;  // kStateRecording, kStateReplay
  void CheckSupervisor();  // if the main process is missing, start one again
  OverlayInfo MakeOverlayInfo();  // values for the statistics overlay
  void Notify(const std::wstring& title, const std::wstring& text, bool isError = false, ToastKind kind = ToastKind::Info,
              const std::wstring& value = {}, bool picture = false);  // value: time shown large in the card; picture: space for the still frame
  bool RequestPicture();
  void PollPicture();
  void PlaySoundFor(ToastKind kind);
  std::shared_ptr<const Picture> LastPicture();
  void ToastPlace(RECT& area, UINT& dpi, int& top);  // monitor and offset for the next notification
  void PollUpdates(bool notify);  // apply the result of the update check; notify: report news if neither a game nor a recording is running

  // Pipeline
  // starts the capture session if needed; false + notification on error (automatic: errors only to the log)
  bool EnsureSession(bool automatic = false);
  void StopSessionIfUnused();
  void StartRecording();
  void StopRecording(const std::wstring& reason = {});
  void CheckRecording();  // periodic: write errors, free space, tooltip
  void Quit();  // exit cleanly, even with an open tray menu
  std::atomic<bool> quitting_{false};
  StartOptions start_;
  int trayChecks_ = 0;
  int supervisorMissing_ = 0;
  void Shutdown();        // finish a running recording cleanly
  bool StartReplay(bool notify, bool automatic = false);  // automatic: restart attempt after a fault
  void StopReplay();
  void ScheduleReplayRestart();
  bool SetupOpen() const;  // first start: the user is still choosing what to record
  bool WaitingForGame() const { return replayWanted_ && !replayActive_ && targetMissing_ && config_.capture.source == "game"; }
  void StartReplayOrRetry();  // without a notification; if it fails, try again later
  void CleanLeftovers();  // leftovers of a crash or power failure  // next attempt with growing delay, gives up at some point
  void CheckReplay();            // periodic: write errors in the buffer
  void CheckWindowSize();        // periodic: the launch window turned into the game
  void OnSuspend();              // before standby: finish the recording, end the session
  void OnClipsSaved();
  void UpdateShutdownBlock();    // Windows should wait for running writes on shutdown
  void PostNotice(const YouTubeUploader::Notice& n);  // from any thread
  // values for file name/YouTube title ({source}, {programm}, {type}) of the currently active session
  std::vector<std::wstring> SeenPrograms();  // what could be the game right now
  NameContext MakeNameContext(const std::wstring& type);

  // actions (hotkeys / tray menu)
  void ToggleRecording();
  void ToggleReplay();
  void SaveReplay();
  void OpenOutputFolder();
  LRESULT QueryStatus();                  // live status for the GUI, packed into 64 bits
  bool EnqueueUpload(const COPYDATASTRUCT* data);  // upload job from the GUI; false = rejected
  bool OpenSettings(const wchar_t* arguments = nullptr);  // true = UI started
  bool ReopenSettings(const COPYDATASTRUCT* data);  // restart on behalf of the UI; false = rejected

  HINSTANCE instance_;
  HWND hwnd_ = nullptr;
  UINT msgTaskbarCreated_ = 0;
  UINT msgReloadConfig_ = 0;
  UINT msgOpenSettings_ = 0;
  UINT msgAction_ = 0;
  LRESULT QueryPerformance(WPARAM value);  // for the performance recording of the GUI
  UINT msgQueryStatus_ = 0;
  UINT msgQueryGame_ = 0;
  UINT msgPerformance_ = 0;
  std::string settingsRead_;     // last loaded settings
  int64_t databaseVersion_ = -1;  // PRAGMA data_version: changes as soon as someone else writes
  ULONGLONG nextBackup_ = 0;
  std::thread backupThread_;
  HPOWERNOTIFY powerNotify_ = nullptr;

  // Results from worker threads. The window message is only the wake-up signal and carries no pointer:
  // any program of the same user can send WM_APP messages.
  std::mutex inboxMutex_;
  std::vector<std::string> sessionErrors_;
  std::vector<YouTubeUploader::Notice> notices_;
  std::shared_ptr<const Picture> picture_, recordingPicture_;  // last fetched still frame; the one from the start of the recording
  ULONGLONG pictureUntil_ = 0;
  std::vector<ClipResult> savedClips_;
  struct AudioEvent {
    bool capture;
    std::wstring deviceId;
    WasapiSource::DeviceEvent event;
  };
  std::vector<AudioEvent> audioEvents_;
  struct ShotResult {
    std::wstring error;  // empty = saved
    UINT width = 0, height = 0;
  };
  std::optional<ShotResult> shotResult_;
  std::atomic<bool> sourceClosed_{false};
  template <class T>
  std::vector<T> Take(std::vector<T>& list) {
    std::lock_guard lock(inboxMutex_);
    return std::exchange(list, {});
  }

  Config config_;
  bool configLoaded_ = false;  // false: the settings have never been readable, default values apply
  TrayIcon tray_;
  std::unique_ptr<Hotkeys> hotkeys_;
  Toast toast_;
  Updates updates_;
  DiscordPresence discord_;
  int64_t discordSince_ = 0;  // start of the game or of the running recording
  std::optional<Game> discordGame_;
  std::wstring discordProgram_;  // its program
  ULONGLONG discordGameSeen_ = 0;
  bool discordRecording_ = false;
  HMENU trayMenu_ = nullptr;  // only while the menu is open
  std::unique_ptr<TrayMenuPainter> menuPainter_;  // draws the tray menu while it is shown
  Overlay overlay_;               // statistics overlay (with fullscreen games or permanently)
  ForegroundTracker foreground_;  // last active program for {programm} (monitor capture)

  std::unique_ptr<CaptureSession> session_;
  Recorder recorder_;
  NameContext recordingName_;    // name values of the running recording (for post-processing/upload)
  ReplayBuffer replay_;
  YouTubeUploader uploader_;
  StorageKeeper storage_{paths::DatabaseFile()};        // before post_: its thread uses it
  PostProcessor post_;
  Games games_{paths::DatabaseFile()};
  std::vector<std::wstring> recordingSeen_;  // at the start of the running recording
  std::thread screenshotThread_;
  bool screenshotBusy_ = false;  // UI thread only: further key presses do not pile up
  std::thread regionThread_;
  bool regionBusy_ = false;
  std::wstring regionError_;  // under inboxMutex_
  std::function<void()> cancelScreenshot_;  // on exit do not wait for an image that is still missing
  int foregroundTries_ = 0;
  // hotkeys: mode of the UI and what could not be registered
  int hotkeyMode_ = 0;
  HWND hotkeyGui_ = nullptr;
  unsigned failedHotkeys_ = 0;
  UINT msgHotkeyMode_ = 0;
  UINT msgHotkeyStatus_ = 0;
  UINT msgHotkeyPressed_ = 0;
  UINT msgTestNotice_ = 0;
  std::optional<TargetSnapshot> sessionTarget_;
  std::pair<HWND, int64_t> windowSeen_{}, windowRestart_{};  // window and area: last seen, restarted for it
  bool targetMissing_ = false;  // window or game capture: the window being looked for is missing
  std::filesystem::path recordingFile_;
  // reported audio devices, per (capture device, ID)
  struct AudioNotice {
    std::optional<WasapiSource::DeviceEvent> pending;  // waits until no fullscreen game is running anymore
    bool told = false;                                 // failure reported, "back again" still pending
    ULONGLONG goneAt = 0;
  };
  std::map<std::pair<bool, std::wstring>, AudioNotice> audioNotices_;
  std::thread clipThread_;
  std::atomic<bool> savingClip_{false};
  std::string pipelineKey_;      // to detect changes to capture/video/audio/Replay
  bool replayWanted_ = false;    // Replay should be running (even if it is just restarting)
  int replayRestartTries_ = 0;
  ULONGLONG replayStarted_ = 0;  // GetTickCount64 at buffer start
  bool recording_ = false;
  bool replayActive_ = false;
};

} // namespace wrenclip
