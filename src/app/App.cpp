// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "app/App.h"
#include "app/DiscordIcons.h"

#include "app/Festive.h"
#include "app/Theme.h"
#include "app/ToastSound.h"

#include <dwmapi.h>
#include <shellapi.h>
#include <psapi.h>
#include <shlobj.h>

#include <algorithm>
#include <chrono>
#include <format>

#include "audio/AudioDevices.h"
#include "capture/CaptureTarget.h"
#include "encode/VideoEncoder.h"
#include "output/FileNamer.h"
#include "output/ScreenFreeze.h"
#include "output/Screenshot.h"
#include <nlohmann/json.hpp>

#include "util/DataStore.h"
#include "util/Lang.h"
#include "util/Log.h"
#include "util/PriorityThread.h"
#include "util/Paths.h"
#include "util/Strings.h"

namespace wrenclip {

namespace fs = std::filesystem;

namespace {

constexpr UINT WM_TRAY = WM_APP + 1;
// only wake-up signals without pointers, the data is in App::sessionErrors_, sourceClosed_, notices_ and savedClips_
constexpr UINT WM_SESSION_ERROR = WM_APP + 2;
constexpr UINT WM_SOURCE_CLOSED = WM_APP + 3;
constexpr UINT WM_NOTICE = WM_APP + 4;
constexpr UINT WM_CLIP_SAVED = WM_APP + 5;
constexpr UINT WM_TRAY_COMMAND = WM_APP + 6;  // command from the tray menu that stays open, wParam = ID
constexpr UINT WM_SCREENSHOT_DONE = WM_APP + 7;
constexpr UINT WM_REGION_DONE = WM_APP + 40;
constexpr UINT WM_AUDIO_DEVICE = WM_APP + 8;
constexpr UINT_PTR kTimerHotkeyMode = 6;     // UI mode is running out
constexpr UINT_PTR kTimerDisplay = 7;        // screens changed, debounced
constexpr UINT_PTR kTimerRegion = 40;
constexpr UINT_PTR kTimerScreenshot = 8;     // first the tray menu is gone
constexpr UINT_PTR kTimerForeground = 9;     // the window being looked for may not be ready yet
constexpr UINT_PTR kTimerRecordingWatch = 2;
constexpr UINT_PTR kTimerStatus = 3;          // tooltip (Replay/upload) every 5 s
constexpr UINT_PTR kTimerReplayRestart = 4;
constexpr UINT_PTR kTimerPicture = 5;         // picks up the still frame for a notification
constexpr ULONGLONG kPictureWait = 2'000;     // this long a card waits for it (the capture is only just starting)
constexpr wchar_t kRunKey[] = L"Software\\Microsoft\\Windows\\CurrentVersion\\Run";
constexpr wchar_t kRunValue[] = L"WrenClip";

enum MenuId : UINT {
  ID_TOGGLE_RECORDING = 100,
  ID_TOGGLE_REPLAY,
  ID_SAVE_REPLAY,
  ID_SCREENSHOT,
  ID_REGION,
  ID_OPEN_FOLDER,
  ID_SETTINGS,
  ID_AUTOSTART,
  ID_EXIT,
};

log::Level ParseLevel(const std::string& s) {
  if (s == "debug") return log::Level::Debug;
  if (s == "warn") return log::Level::Warn;
  if (s == "error") return log::Level::Error;
  return log::Level::Info;
}

// 95 → "1:35", 3725 → "1:02:05" (more readable than plain seconds for long Replay buffers)
std::wstring FormatDuration(int totalSeconds) {
  totalSeconds = std::max(totalSeconds, 0);
  const int h = totalSeconds / 3600, m = totalSeconds / 60 % 60, s = totalSeconds % 60;
  return h > 0 ? std::format(L"{}:{:02}:{:02}", h, m, s) : std::format(L"{}:{:02}", m, s);
}

// length in words for notifications: "90 s", "20 min", otherwise "1:35:10"
std::wstring DescribeLength(int seconds) {
  if (seconds < 120) return std::format(L"{} s", seconds);
  if (seconds % 60 == 0) return TrFormat(L"{} Min.", seconds / 60);
  return FormatDuration(seconds);
}

// for the notifications about clips and recordings: "45 seconds", "1:24 minutes"
std::wstring DescribeTime(double seconds) {
  const int whole = static_cast<int>(seconds + 0.5);
  if (whole <= 1) return Tr(L"1 Sekunde");
  if (whole < 60) return TrFormat(L"{} Sekunden", whole);
  return whole < 3600 ? TrFormat(L"{} Minuten", FormatDuration(whole)) : TrFormat(L"{} Stunden", FormatDuration(whole));
}

// for the notification after saving: "1:24 minutes, 268 MB". File names are deliberately not shown in any notification.
std::wstring DescribeSaved(double seconds, const fs::path& file) {
  std::error_code ec;
  const uintmax_t bytes = fs::file_size(file, ec);
  if (ec) return DescribeTime(seconds);
  const double mb = bytes / 1048576.0;
  return DescribeTime(seconds) + L", " + (mb >= 1024 ? TrFormat(L"{:.1Lf} GB", mb / 1024) : TrFormat(L"{:.0f} MB", std::max(mb, 1.0)));
}

std::wstring DescribeDeleted(int count) {
  return count == 1 ? std::wstring(Tr(L"1 alter Clip gelöscht")) : TrFormat(L"{} alte Clips gelöscht", count);
}

} // namespace

namespace {

// Intermediate result of a screenshot. The callback keeps it alive itself and does not know the app.
struct ShotState {
  std::mutex mutex;
  std::condition_variable cv;
  bool done = false;
  std::vector<uint8_t> bgra;
  UINT width = 0, height = 0;
  std::string error;
};

std::wstring UnreachableText(const fs::path& dir) {
  return TrFormat(L"Ordner oder Laufwerk nicht erreichbar: {}", dir.wstring());
}

// Writes the PNG without ever overwriting a file; on errors nothing half-done is left behind. Empty = saved.
std::wstring SaveScreenshot(const fs::path& dir, const std::string& pattern, const NameContext& name, const ShotState& shot) {
  const uint64_t needed = shot.bgra.size() + (16ull << 20);
  auto space = [&]() -> std::wstring {
    const auto free = FreeDiskBytes(dir);
    if (!free) return UnreachableText(dir);
    if (*free < needed) return Tr(L"Zu wenig Speicherplatz");
    return {};
  };
  if (std::wstring problem = space(); !problem.empty()) return problem;
  fs::path tmp;
  std::string reason;
  try {
    fs::path file = MakeFilePath(dir, pattern, name, L".png");
    tmp = file;
    tmp.replace_extension(L".shot-tmp.png");
    SavePng(tmp, shot.bgra, shot.width, shot.height);
    for (int attempt = 0;; ++attempt) {
      if (MoveFileExW(tmp.c_str(), file.c_str(), MOVEFILE_WRITE_THROUGH)) {
        log::Info("Screenshot saved: {}", WideToUtf8(file.wstring()));
        return {};
      }
      const DWORD error = GetLastError();
      if (attempt >= 3 || (error != ERROR_ALREADY_EXISTS && error != ERROR_FILE_EXISTS))
        throw std::runtime_error(LastErrorMessage(error));
      file = MakeFilePath(dir, pattern, name, L".png");
    }
  } catch (const winrt::hresult_error& e) {
    reason = NoteSystemText(WideToUtf8(e.message()), static_cast<DWORD>(e.code()));
  } catch (const std::exception& e) {
    reason = e.what();
  }
  std::error_code ec;
  if (!tmp.empty()) fs::remove(tmp, ec);
  log::Error("Screenshot: {}", reason);
  const std::wstring problem = space();  // full disk or unplugged drive instead of the system message
  return problem.empty() ? Utf8ToWide(reason) : problem;
}

} // namespace

struct ClipResult {
  fs::path file;
  NameContext name;
  double seconds = 0;
  bool av1 = false;
  std::string error;
  int deleted = 0;          // old clips that were deleted for it (limit storage space)
  bool withinLimit = true;
};

App::App(HINSTANCE instance, const StartOptions& start) : instance_(instance), start_(start) {}

App::~App() {
  updates_.Stop();
  foreground_.SetListener({});
  Shutdown();
  WasapiSource::SetEventHandler({});  // the sources are finished now
  if (powerNotify_) UnregisterSuspendResumeNotification(powerNotify_);
  if (backupThread_.joinable()) backupThread_.join();
  hotkeys_.reset();
  overlay_.Destroy();
  toast_.Destroy();
  tray_.Destroy();
  if (hwnd_) DestroyWindow(hwnd_);
}

bool App::Init() {
  msgTaskbarCreated_ = RegisterWindowMessageW(L"TaskbarCreated");
  msgReloadConfig_ = RegisterWindowMessageW(kMsgReloadConfig);
  msgOpenSettings_ = RegisterWindowMessageW(kMsgOpenSettings);
  msgAction_ = RegisterWindowMessageW(kMsgAction);
  msgQueryStatus_ = RegisterWindowMessageW(kMsgQueryStatus);
  msgQueryGame_ = RegisterWindowMessageW(kMsgQueryGame);
  msgPerformance_ = RegisterWindowMessageW(kMsgPerformance);
  msgHotkeyMode_ = RegisterWindowMessageW(kMsgHotkeyMode);
  msgHotkeyStatus_ = RegisterWindowMessageW(kMsgHotkeyStatus);
  msgHotkeyPressed_ = RegisterWindowMessageW(kMsgHotkeyPressed);
  msgTestNotice_ = RegisterWindowMessageW(kMsgTestNotice);

  WNDCLASSEXW wc = {};
  wc.cbSize = sizeof(wc);
  wc.lpfnWndProc = &App::WndProcThunk;
  wc.hInstance = instance_;
  wc.lpszClassName = kCoreWindowClass;
  if (!RegisterClassExW(&wc)) {
    log::Error("RegisterClassEx: {}", LastErrorMessage());
    return false;
  }
  // Invisible top-level window (not a message-only window, because those
  // do not receive the broadcast message "TaskbarCreated" after an Explorer restart).
  hwnd_ = CreateWindowExW(WS_EX_TOOLWINDOW, kCoreWindowClass, L"WrenClip", WS_POPUP, 0, 0, 0, 0,
                          nullptr, nullptr, instance_, this);
  if (!hwnd_) {
    log::Error("CreateWindowEx: {}", LastErrorMessage());
    return false;
  }
  // The GUI may run without admin rights, the core possibly with them – allow messages anyway.
  ChangeWindowMessageFilterEx(hwnd_, msgReloadConfig_, MSGFLT_ALLOW, nullptr);
  ChangeWindowMessageFilterEx(hwnd_, msgOpenSettings_, MSGFLT_ALLOW, nullptr);
  ChangeWindowMessageFilterEx(hwnd_, msgAction_, MSGFLT_ALLOW, nullptr);
  ChangeWindowMessageFilterEx(hwnd_, msgQueryStatus_, MSGFLT_ALLOW, nullptr);
  ChangeWindowMessageFilterEx(hwnd_, msgQueryGame_, MSGFLT_ALLOW, nullptr);
  ChangeWindowMessageFilterEx(hwnd_, msgPerformance_, MSGFLT_ALLOW, nullptr);
  ChangeWindowMessageFilterEx(hwnd_, msgHotkeyMode_, MSGFLT_ALLOW, nullptr);
  ChangeWindowMessageFilterEx(hwnd_, msgHotkeyStatus_, MSGFLT_ALLOW, nullptr);
  ChangeWindowMessageFilterEx(hwnd_, msgTestNotice_, MSGFLT_ALLOW, nullptr);

  hotkeys_ = std::make_unique<Hotkeys>(hwnd_);
  foreground_.Start();
  foreground_.SetListener([this] { OnForegroundChanged(); });
  WasapiSource::SetEventHandler([this](WasapiSource::Kind kind, const std::wstring& id, WasapiSource::DeviceEvent event) {
    {
      std::lock_guard lock(inboxMutex_);
      audioEvents_.push_back({kind == WasapiSource::Kind::Microphone, id, event});
    }
    PostMessageW(hwnd_, WM_AUDIO_DEVICE, 0, 0);
  });
  // the overlay is optional: if creating it fails, WrenClip carries on without it
  toast_.Create(instance_);
  if (!overlay_.Create(instance_, [this] { return MakeOverlayInfo(); }))
    log::Warn("Statistics overlay not available");
  // Tray first, so that errors while loading the config can appear as notifications.
  if (!tray_.Create(hwnd_, WM_TRAY)) return false;
  LoadConfig(/*initial=*/true);
  pipelineKey_ = config_.PipelineKey();
  updates_.Start(config_.updates);
  toast_.SetProgressSource([this] { return replay_.ClipProgress(); });
  toast_.SetClickHandler([this] { OpenSettings(L"--page updates"); });
  PollUpdates(/*notify=*/false);  // before ApplyConfig: a pause already applies to the first frame of the overlay

  // background services: notifications come from worker threads → UI thread
  auto notice = [this](const YouTubeUploader::Notice& n) { PostNotice(n); };
  CleanLeftovers();
  uploader_.UpdateConfig(config_.youtube);
  uploader_.Start(notice);
  post_.UpdateConfig(config_);
  post_.Start(uploader_, storage_, notice);
  storage_.Start([this] { return post_.BusyFiles(); },
                 [this](int count) { PostNotice({Tr(L"Speicherplatz begrenzt"), DescribeDeleted(count), false}); });

  games_.Start();

  ApplyConfig();
  // on devices with Modern Standby WM_POWERBROADCAST only arrives after registering; duplicate messages do no harm
  powerNotify_ = RegisterSuspendResumeNotification(hwnd_, DEVICE_NOTIFY_WINDOW_HANDLE);
  SetTimer(hwnd_, kTimerStatus, 5000, nullptr);

  if (start_.recovered) {
    log::Warn("Recorder restarted after an unexpected exit (code 0x{:08X}), resuming: replay {}, recording {}", start_.exitCode,
              (start_.state & kStateReplay) != 0, (start_.state & kStateRecording) != 0);
    if (start_.state & kStateReplay) StartReplayOrRetry();
    if (start_.state & kStateRecording) StartRecording();
    Notify(Tr(L"Recorder neu gestartet"),
           Tr(recording_      ? L"Er ist unerwartet ausgefallen. Die Aufnahme geht in einer neuen Datei weiter."
              : replayActive_ ? L"Er ist unerwartet ausgefallen. Das Replay läuft wieder und füllt sich neu."
                              : L"Er ist unerwartet ausgefallen und ist jetzt wieder bereit."),
           true);
  } else if (SetupOpen()) {
    log::Info("First start: the replay begins after the setup");
  } else if (config_.general.startReplayOnLaunch) {
    StartReplayOrRetry();
  }
  UpdateTray();
  log::Info("WrenClip {} started", WRENCLIP_VERSION);
  // On startup the window (gallery) opens, as with other clip programs; whoever prefers only the
  // tray icon chooses "Start minimized". A second start of wrenclip.exe opens it too.
  if (!config_.general.startMinimized && !start_.recovered) OpenSettings();
  return true;
}

bool App::SetupOpen() const {
  try {
    return db::Shared().Get(datastore::kSetup).has_value();
  } catch (const std::exception&) {
    return false;
  }
}

int App::Run() {
  // hotkeys and notifications: rarely anything to do, but then at once, even if a game uses the whole CPU
  const PriorityThread priority;
  MSG msg;
  for (;;) {
    MsgWaitForMultipleObjectsEx(0, nullptr, INFINITE, QS_ALLINPUT, MWMO_INPUTAVAILABLE);
    while (PeekMessageW(&msg, nullptr, 0, 0, PM_REMOVE)) {
      if (msg.message == WM_QUIT) return static_cast<int>(msg.wParam);
      TranslateMessage(&msg);
      DispatchMessageW(&msg);
      if (quitting_) return 0;
    }
  }
}

// ---------------------------------------------------------------------------------------------
// Configuration

void App::LoadConfig(bool initial) {
  try {
    databaseVersion_ = db::Shared().Number("PRAGMA data_version");  // before reading: this way a later change is always noticed
    const std::string text = datastore::ReadSettings(db::Shared()).dump(-1, ' ', false, nlohmann::json::error_handler_t::replace);
    Config cfg = Config::Parse(text);
    settingsRead_ = text;
    for (const auto& fix : cfg.Validate()) log::Warn("Config: {}", fix);
    config_ = std::move(cfg);
    configLoaded_ = true;
    lang::Set(config_.general.language);
    config_.LocalizeTexts();
    theme::SetAccent(config_.general.accentColor);
    festive::Set(config_.general.festive, config_.general.festiveMotion);
    log::SetLevel(ParseLevel(config_.general.logLevel));
    log::Info("Settings loaded");
  } catch (const std::exception& e) {
    log::Error("{}", e.what());
    if (initial) config_ = Config{};  // use default values, do NOT overwrite what is saved
    Notify(Tr(L"Konfigurationsfehler"),
           Utf8ToWide(e.what()) + Tr(initial ? L"\nEs werden Standardwerte verwendet."
                                             : L"\nDie bisherigen Einstellungen bleiben aktiv."),
           true);
  }
}

void App::ApplyConfig() {
  uploader_.UpdateConfig(config_.youtube);
  post_.UpdateConfig(config_);
  storage_.UpdateConfig(config_);
  // capture/encoder settings changed → restart the Replay pipeline (not during
  // a recording; then they apply from the next one)
  std::string key = config_.PipelineKey();
  if (key != pipelineKey_ && !recording_ && (replayActive_ || replayWanted_)) {
    log::Info("Capture settings changed -> restarting replay");
    StopReplay();
    replayRestartTries_ = 0;
    StartReplayOrRetry();
  }
  if (!recording_) pipelineKey_ = key;
  // volume, mute, offset etc. take effect without a restart, even during a recording
  if (session_ && session_->UpdateAudio(config_.audio) && replayActive_) replay_.Retitle(session_->Streams());
  RegisterHotkeys();
  if (configLoaded_) ApplyAutostart();  // default values must not remove a set-up autostart
  updates_.UpdateConfig(config_.updates);
  PollUpdates(/*notify=*/false);
  overlay_.UpdateConfig(config_.overlay);
  toast_.HideFromCapture(config_.overlay.hideFromCapture);
  UpdateTray();
}

void App::RegisterHotkeys(bool notify) {
  hotkeys_->UnregisterAll();
  failedHotkeys_ = 0;
  std::wstring errors;
  auto reg = [&](HotkeyAction a, const std::string& text) {
    if (auto err = hotkeys_->Register(a, text)) {
      errors += Utf8ToWide(*err) + L"\n";
      failedHotkeys_ |= 1u << (static_cast<int>(a) - 1);
    }
  };
  reg(HotkeyAction::ToggleRecording, config_.hotkeys.toggleRecording);
  reg(HotkeyAction::SaveReplay, config_.hotkeys.saveReplay);
  reg(HotkeyAction::ToggleReplay, config_.hotkeys.toggleReplay);
  reg(HotkeyAction::ToggleOverlay, config_.hotkeys.toggleOverlay);
  reg(HotkeyAction::Screenshot, config_.hotkeys.screenshot);  // last: older assignments keep priority
  reg(HotkeyAction::Region, config_.hotkeys.region);
  reg(HotkeyAction::LastRegion, config_.hotkeys.lastRegion);
  reg(HotkeyAction::ActiveWindow, config_.hotkeys.activeWindow);
  // settings reloaded while the UI has the hotkeys paused: they are checked, they stay free
  if (hotkeyMode_ == 1) hotkeys_->UnregisterAll();
  if (notify && !errors.empty()) Notify(Tr(L"Hotkey-Problem"), errors, true);
}

void App::SetHotkeyMode(WPARAM mode, HWND gui) {
  const int next = (mode == 1 || (mode == 2 && IsWindow(gui))) ? static_cast<int>(mode) : 0;
  if (next != 0) {
    hotkeyGui_ = gui;
    SetTimer(hwnd_, kTimerHotkeyMode, 3000, nullptr);  // every message extends it
  } else {
    KillTimer(hwnd_, kTimerHotkeyMode);
    hotkeyGui_ = nullptr;
  }
  if (next == hotkeyMode_) return;
  const int previous = std::exchange(hotkeyMode_, next);
  log::Debug("Hotkey mode {} -> {}", previous, next);
  if (next == 1) hotkeys_->UnregisterAll();
  else if (previous == 1) RegisterHotkeys(/*notify=*/false);
}

// kind = ToastKind from the "Testing" page or kBetaSample, -1 = the general sample notification
void App::TestNotice(bool sound, int kind) {
  RECT area{};
  UINT dpi = 96;
  int top = 0;
  ToastPlace(area, dpi, top);
  Toast::Card card{ToastKind::ClipSaved, Tr(L"Testbenachrichtigung"), Tr(L"So sehen die Meldungen von WrenClip aus."), {}};
  if (kind == kBetaSample) card = BetaSample();
  else if (kind >= 0)
    for (Toast::Card& sample : SampleNotices())
      if (static_cast<int>(sample.kind) == kind && sample.kind != ToastKind::ClipSaving) {  // that one needs a save in progress
        card = std::move(sample);
        break;
      }
  if (!toast_.Show(card.kind, card.title, card.text, card.value, area, dpi, top)) tray_.Notify(card.title, card.text, card.kind == ToastKind::Error, sound);
  else if (sound) PlayToastSound(card.kind);
}

void App::ApplyAutostart() {
  HKEY key;
  if (RegOpenKeyExW(HKEY_CURRENT_USER, kRunKey, 0, KEY_SET_VALUE | KEY_QUERY_VALUE, &key) != ERROR_SUCCESS) return;
  const std::wstring cmd = L"\"" + paths::MainExe().wstring() + L"\" --autostart";
  if (config_.general.autostart) {
    RegSetValueExW(key, kRunValue, 0, REG_SZ, reinterpret_cast<const BYTE*>(cmd.c_str()),
                   static_cast<DWORD>((cmd.size() + 1) * sizeof(wchar_t)));
  } else {
    // remove only our own entry, not that of a second copy in another folder
    wchar_t current[MAX_PATH * 2 + 32] = {};
    DWORD size = sizeof(current) - sizeof(wchar_t);
    if (RegGetValueW(key, nullptr, kRunValue, RRF_RT_REG_SZ, nullptr, current, &size) == ERROR_SUCCESS && _wcsicmp(current, cmd.c_str()) == 0)
      RegDeleteValueW(key, kRunValue);
  }
  RegCloseKey(key);
}

void App::ToggleAutostart() {
  const bool on = !config_.general.autostart;
  try {
    db::Shared().Set("settings.general.autostart", on ? "true" : "false");
  } catch (const std::exception& e) {
    log::Error("Autostart: {}", e.what());
    Notify(Tr(L"Autostart nicht geändert"), Utf8ToWide(e.what()), true);
    return;
  }
  config_.general.autostart = on;
  ApplyAutostart();
}

void App::CheckDatabase() {
  if (!configLoaded_) {  // locked or unreadable at startup: keep trying, until then default values apply
    std::vector<std::string> notes;
    if (datastore::Prepare(datastore::UserPlaces(), notes) != datastore::Result::Ok) return;
    for (const std::string& note : notes) log::Info("{}", note);
    LoadConfig(false);
    if (configLoaded_) ApplyConfig();
    return;
  }
  try {
    if (const int64_t version = db::Shared().Number("PRAGMA data_version"); version != databaseVersion_) {
      databaseVersion_ = version;
      if (datastore::ReadSettings(db::Shared()).dump(-1, ' ', false, nlohmann::json::error_handler_t::replace) != settingsRead_) {
        LoadConfig(false);
        ApplyConfig();
      }
    }
  } catch (const std::exception& e) {
    log::Debug("Database: {}", e.what());  // busy right now, next time
  }
  const ULONGLONG now = GetTickCount64();
  if (now < nextBackup_) return;
  nextBackup_ = now + 3'600'000;  // check hourly: the time does not advance during sleep
  std::error_code ec;
  const auto last = fs::last_write_time(datastore::UserPlaces().LocalBackup(), ec);
  if (ec || fs::file_time_type::clock::now() - last > std::chrono::hours(24)) BackupDatabase(/*wait=*/false);
}

void App::BackupDatabase(bool wait) {
  if (!configLoaded_) return;  // default values should not replace a good backup
  if (backupThread_.joinable()) backupThread_.join();
  const auto run = [folder = config_.OutputFolder()] {
    if (const auto db = db::TryShared()) datastore::Backup(*db, datastore::UserPlaces(), folder);
  };
  if (wait) return run();
  backupThread_ = std::thread([run] {
    SetThreadPriority(GetCurrentThread(), THREAD_MODE_BACKGROUND_BEGIN);
    run();
  });
}

// ---------------------------------------------------------------------------------------------
// Tray

void App::UpdateTray() {
  TrayState state = recording_ ? TrayState::Recording
                    : replayActive_ ? TrayState::Replay
                                    : TrayState::Idle;
  std::wstring tip = L"WrenClip – ";
  if (recording_) {
    int secs = static_cast<int>(recorder_.DurationSec());
    tip += TrFormat(L"Aufnahme {} ({:.0f} MB)", FormatDuration(secs),
                       recorder_.BytesWritten() / 1048576.0);
  }
  else if (replayActive_)
    tip += std::format(L"Replay {}/{}", FormatDuration(static_cast<int>(replay_.BufferedSeconds())),
                       FormatDuration(replay_.Seconds()));
  else tip += Tr(WaitingForGame() ? L"Warte auf Spiel" : L"Bereit");
  if (std::wstring up = post_.StatusText(); !up.empty()) tip += L"\n" + up;
  if (std::wstring up = uploader_.StatusText(); !up.empty()) tip += L"\n" + up;
  tray_.SetState(state, tip);
  RefreshTrayMenu();
  ShowInDiscord();
  ReportState();
}

// The game being clipped, only from the own list. Never the name of another program, a window or a clip: everyone who sees
// the profile can read it.
static constexpr char kDesktop[] = "-desktop";  // no key of the list looks like this

std::optional<Game> App::CapturedGame() {
  constexpr ULONGLONG kKeep = 120'000;  // out of the game for a moment, but it is still running
  if (!recording_ && !replayActive_) return std::nullopt;
  const ULONGLONG now = GetTickCount64();
  for (const std::wstring& path : SeenPrograms()) {
    if (auto game = GameOfProgram(path)) {
      discordGameSeen_ = now;
      discordProgram_ = path;
      return game;
    }
  }
  if (discordGame_ && discordGame_->key != kDesktop && now - discordGameSeen_ < kKeep && IsProgramRunning(discordProgram_)) return discordGame_;
  // A whole screen is captured: without a game that is the desktop. A single window is not mentioned
  if (config_.capture.source == "monitor") return Game{kDesktop, "Screen recording"};
  return std::nullopt;
}

// Always in English, whatever the language of WrenClip: other people read it.
// Nothing at all while WrenClip only waits for a game or neither Replay nor a recording is running.
void App::ShowInDiscord() {
  if (quitting_) return;
  const std::optional<Game> game = config_.general.discordPresence ? CapturedGame() : std::nullopt;
  if (game && (!discordGame_ || discordGame_->key != game->key || discordRecording_ != recording_)) {
    discordSince_ = std::chrono::duration_cast<std::chrono::seconds>(std::chrono::system_clock::now().time_since_epoch()).count();
    discordRecording_ = recording_;
  }
  discordGame_ = game;
  if (!game) return discord_.Set(std::nullopt);
  DiscordPresence::Activity activity;
  activity.title = std::format("{} with WrenClip", game->name);
  if (game->key == kDesktop) activity.text = recording_ ? "Recording the desktop" : "Clipping the desktop";
  else activity.text = recording_ ? std::format("Recording {}", game->name) : std::format("Clipping {}", game->name);
  activity.second = "with WrenClip";
  activity.game = game->name;
  if (game->key == kDesktop) activity.picture = "https://cdn.discordapp.com/app-assets/1587827268296904829/1587834405500485743.png?size=512";  // stored with the application at Discord as "desktop"
  else if (const std::string_view picture = DiscordIconOf(game->key); !picture.empty()) activity.picture = std::format("https://cdn.discordapp.com/app-icons/{}.png?size=512", picture);
  activity.button = "Get WrenClip";
  activity.since = discordSince_;
  discord_.Set(std::move(activity));
}

int App::State() const { return (recording_ ? kStateRecording : 0) | (replayWanted_ ? kStateReplay : 0); }

void App::ReportState() {
  if (!start_.supervised) return;
  if (const HWND main = FindWindowW(kMainWindowClass, nullptr)) PostMessageW(main, RegisterWindowMessageW(kMsgState), State(), 0);
}

// Ending only the main process in Task Manager therefore loses neither buffer nor recording. It only comes back the second time
// (5 to 10 s): if the whole group is ended, this process is gone by then too.
void App::CheckSupervisor() {
  if (!start_.supervised || quitting_) return;
  if (FindWindowW(kMainWindowClass, nullptr)) {
    supervisorMissing_ = 0;
    return;
  }
  if (++supervisorMissing_ < 2) return;
  supervisorMissing_ = 0;
  log::Warn("Main process is gone, starting it again");
  // with the state: if this process crashes before its next report, replay and recording still resume
  ShellExecuteW(nullptr, L"open", paths::MainExe().c_str(), (L"--adopt " + std::to_wstring(State())).c_str(), nullptr, SW_SHOWNORMAL);
}

OverlayInfo App::MakeOverlayInfo() {
  OverlayInfo info;
  info.hasSession = session_ && session_->Running();
  if (info.hasSession) {
    info.framesLost = session_->FramesLost();
  }
  info.saveHotkey = config_.hotkeys.saveReplay;
  info.recording = recording_;
  if (recording_) info.recordingSeconds = static_cast<int>(recorder_.DurationSec());
  info.replayActive = replayActive_;
  info.waitingForGame = WaitingForGame();
  if (replayActive_) {
    info.replayBufferedSeconds = static_cast<int>(replay_.BufferedSeconds());
    info.replaySeconds = replay_.Seconds();
  }
  return info;
}

void App::ToastPlace(RECT& area, UINT& dpi, int& top) {
  // top left on the game's monitor, otherwise where work is currently going on
  if (!overlay_.GameArea(area, dpi)) {
    HWND foreground = GetForegroundWindow();
    MONITORINFO mi{sizeof(mi)};
    GetMonitorInfoW(MonitorFromWindow(foreground, MONITOR_DEFAULTTOPRIMARY), &mi);
    area = mi.rcWork;
    dpi = foreground ? GetDpiForWindow(foreground) : 96;
  }
  // if the statistics overlay is also at the top left, the notification slides below it
  const bool below = config_.overlay.enabled && config_.overlay.position == "top-left";
  // the notification itself starts 88 px (at 96 dpi) below the edge; only what the overlay reaches further down is added
  const int overlayBottom = below ? overlay_.Bottom() : 0;
  top = overlayBottom > 0 ? (std::max)(0, overlayBottom + MulDiv(8 - 88, static_cast<int>(dpi), 96)) : 0;
}

void App::PollUpdates(bool notify) {
  updates_.Poll();
  overlay_.SetCpuPaused(updates_.CpuPaused());
  RECT area{};
  UINT dpi = 96;
  // never during a fullscreen game or a recording: then next time
  if (recording_ || overlay_.GameArea(area, dpi)) {
    toast_.DismissUpdates();
    return;
  }
  if (!notify) return;  // what should be reported is decided by Updates::Pending
  const std::vector<UpdateNotice> pending = updates_.Pending();
  for (const UpdateNotice& n : pending) {
    // if notifications are off, only the important ones get through, as with errors
    if (!config_.notifications.enabled && n.kind != ToastKind::SecurityUpdate) continue;
    int top = 0;
    ToastPlace(area, dpi, top);
    if (!toast_.Show(n.kind, n.title, n.text, {}, area, dpi, top)) return;
    PlaySoundFor(n.kind);
    updates_.MarkNotified(n);
  }
}

void App::Notify(const std::wstring& title, const std::wstring& text, bool isError, ToastKind kind, const std::wstring& value, bool picture) {
  if (!config_.notifications.enabled && !isError) return;
  RECT area{};
  UINT dpi = 96;
  int top = 0;
  ToastPlace(area, dpi, top);
  if (!toast_.Show(isError ? ToastKind::Error : kind, title, text, value, area, dpi, top, picture)) {
    tray_.Notify(value.empty() ? title : title + L" (" + value + L")", text, isError, config_.notifications.sound);
    return;
  }
  PlaySoundFor(isError ? ToastKind::Error : kind);
}

void App::PlaySoundFor(ToastKind kind) {
  if (config_.notifications.sound) PlayToastSound(kind);
}

// request the still frame for the next notification: on key press, before the card even appears
bool App::RequestPicture() {
  if (!config_.notifications.enabled || !session_ || !session_->Running()) return false;
  session_->RequestPicture();
  pictureUntil_ = GetTickCount64() + kPictureWait;
  SetTimer(hwnd_, kTimerPicture, 15, nullptr);
  return true;
}

// the frame from now, before the session may end: at most 50 ms, after that it goes without
std::shared_ptr<const Picture> App::LastPicture() {
  if (!RequestPicture()) return nullptr;
  KillTimer(hwnd_, kTimerPicture);
  auto picture = std::make_shared<Picture>();
  bool taken = false;
  for (const ULONGLONG end = GetTickCount64() + 50; !(taken = session_->TakePicture(*picture)) && session_->PicturePending() && GetTickCount64() < end;) Sleep(1);
  if (!taken) picture.reset();
  toast_.SetPicture(picture);  // also for cards whose image was replaced by this request
  return picture;
}

// if it is ready, all waiting cards get it; if none comes, it goes without
void App::PollPicture() {
  auto picture = std::make_shared<Picture>();
  if (session_ && session_->TakePicture(*picture)) picture_ = std::move(picture);
  else if (session_ && session_->PicturePending() && GetTickCount64() < pictureUntil_) return;
  else picture_.reset();
  KillTimer(hwnd_, kTimerPicture);
  toast_.SetPicture(picture_);
  if (recording_ && picture_ && !recordingPicture_) recordingPicture_ = picture_;
}

std::vector<TrayMenuEntry> App::TrayMenuEntries() const {
  const int seconds = static_cast<int>(recording_ ? recorder_.DurationSec() : replayActive_ ? replay_.BufferedSeconds() : 0);
  return TrayMenuEntriesFor(config_, recording_, replayActive_, seconds, WaitingForGame());
}

int App::MenuStill(const std::wstring& outFile, const std::wstring& state, int downs) {
  Config config;
  config.general.autostart = state != L"idle";
  return TrayMenuPainter::Still(outFile, TrayMenuEntriesFor(config, state == L"recording", state != L"idle" && state != L"waiting", state == L"recording" ? 754 : 95, state == L"waiting"), downs);
}

std::vector<TrayMenuEntry> App::TrayMenuEntriesFor(const Config& config, bool recording, bool replay, int seconds, bool waiting) {
  const auto& hk = config.hotkeys;
  std::vector<TrayMenuEntry> entries;
  using Kind = TrayMenuEntry::Kind;

  TrayMenuEntry status;
  status.kind = Kind::Status;
  status.text = Tr(recording ? L"Aufnahme läuft" : replay ? L"Replay läuft" : waiting ? L"Warte auf Spiel" : L"Bereit");
  if (recording)
    status.detail = TrFormat(L"Dauer {}", FormatDuration(seconds));
  else if (replay)
    status.detail = TrFormat(L"Letzte {} verfügbar", FormatDuration(seconds));
  else
    status.detail = Tr(waiting ? L"Replay startet mit dem Spiel" : L"Keine Aufnahme aktiv");
  status.dot = recording || replay ? theme::kLive : theme::kMuted;
  entries.push_back(status);

  auto separator = [&] {
    TrayMenuEntry entry;
    entry.kind = Kind::Separator;
    entries.push_back(entry);
  };
  auto command = [&](UINT id, wchar_t glyph, const wchar_t* text, const std::string& hotkey, bool enabled = true,
                     bool checked = false, bool danger = false) {
    TrayMenuEntry entry;
    entry.id = id;
    entry.glyph = glyph;
    entry.text = Tr(text);
    entry.keys = HotkeyDisplayKeys(hotkey);
    entry.enabled = enabled;
    entry.checked = checked;
    entry.checkable = id == ID_AUTOSTART;
    entry.danger = danger;
    // only what opens something else or exits WrenClip closes the menu
    entry.keepOpen = id != ID_OPEN_FOLDER && id != ID_SETTINGS && id != ID_EXIT && id != ID_SCREENSHOT && id != ID_REGION;  // menu not in the frame
    if (id == ID_TOGGLE_REPLAY) entry.widest = Tr(L"Replay ausschalten");
    entries.push_back(entry);
  };

  command(ID_TOGGLE_RECORDING, recording ? 0xE71A : 0xE7C8, recording ? L"Aufnahme stoppen" : L"Aufnahme starten",
          hk.toggleRecording);
  command(ID_TOGGLE_REPLAY, 0xE81C, replay || waiting ? L"Replay ausschalten" : L"Replay einschalten",
          hk.toggleReplay);
  command(ID_SAVE_REPLAY, 0xE74E, L"Clip speichern", hk.saveReplay, /*enabled=*/replay);
  command(ID_SCREENSHOT, 0xE722, L"Screenshot aufnehmen", hk.screenshot);
  command(ID_REGION, 0xE740, L"Bereich aufnehmen", hk.region);
  separator();
  command(ID_OPEN_FOLDER, 0xE838, L"Aufnahmeordner öffnen", "");
  command(ID_SETTINGS, 0xE8B9, L"WrenClip öffnen", "");  // opens the window with gallery and settings
  command(ID_AUTOSTART, 0xE7E8, L"Mit Windows starten", "", /*enabled=*/true, /*checked=*/config.general.autostart);
  separator();
  command(ID_EXIT, 0xE711, L"Beenden", "", /*enabled=*/true, /*checked=*/false, /*danger=*/true);
  TrayMenuEntry end;
  end.kind = Kind::SheetEnd;
  entries.push_back(end);
  return entries;
}

void App::RefreshTrayMenu() {
  if (trayMenu_ && menuPainter_) menuPainter_->Update(trayMenu_, TrayMenuEntries());
}

void App::ShowTrayMenu() {
  // While the menu is open, Windows keeps processing messages. A second call would free the painter including
  // entries while the first menu is still drawing them (result: empty menu).
  if (menuPainter_) return;
  HMENU menu = CreatePopupMenu();

  // The menu is drawn in the app's design (see TrayMenuPainter); operation and positioning
  // remain those of the normal Windows menu.
  menuPainter_ = std::make_unique<TrayMenuPainter>(hwnd_);
  TrayMenuPainter& painter = *menuPainter_;
  for (TrayMenuEntry& entry : TrayMenuEntries()) painter.Add(menu, std::move(entry));
  painter.onKeepOpenCommand = [this](UINT id) { PostMessageW(hwnd_, WM_TRAY_COMMAND, id, 0); };
  painter.Finish(menu);
  trayMenu_ = menu;
  SetMenuDefaultItem(menu, ID_SETTINGS, FALSE);

  // Fixed position: the menu always sits at the tray icon, right at the taskbar, and does not follow the mouse.
  // The edge of the taskbar follows from comparing monitor area and work area.
  POINT pt;
  GetCursorPos(&pt);
  UINT align = TPM_RIGHTALIGN | TPM_BOTTOMALIGN;
  if (RECT icon{}; tray_.GetScreenRect(icon)) {
    const POINT center{(icon.left + icon.right) / 2, (icon.top + icon.bottom) / 2};
    MONITORINFO mi{sizeof(mi)};
    if (GetMonitorInfoW(MonitorFromPoint(center, MONITOR_DEFAULTTONEAREST), &mi)) {
      const RECT& mon = mi.rcMonitor;
      const RECT& work = mi.rcWork;
      const bool onBottom = work.bottom < mon.bottom;
      const bool onTop = work.top > mon.top;
      const bool onLeft = work.left > mon.left;
      const bool onRight = work.right < mon.right;
      constexpr int kGap = 8;
      if (onBottom) {
        pt = {center.x, work.bottom - kGap};
        align = TPM_CENTERALIGN | TPM_BOTTOMALIGN;
      } else if (onTop) {
        pt = {center.x, work.top + kGap};
        align = TPM_CENTERALIGN | TPM_TOPALIGN;
      } else if (onLeft) {
        pt = {work.left + kGap, center.y};
        align = TPM_LEFTALIGN | TPM_VCENTERALIGN;
      } else if (onRight) {
        pt = {work.right - kGap, center.y};
        align = TPM_RIGHTALIGN | TPM_VCENTERALIGN;
      }
    }
  }
  // Without SetForegroundWindow the menu does not close when clicking next to it.
  SetForegroundWindow(hwnd_);
  // Without TPM_NONOTIFY: Windows needs WM_MEASUREITEM/WM_DRAWITEM to have the entries drawn.
  UINT cmd = TrackPopupMenuEx(menu, TPM_RETURNCMD | TPM_RIGHTBUTTON | TPM_NOANIMATION | align, pt.x, pt.y, hwnd_, nullptr);
  PostMessageW(hwnd_, WM_NULL, 0, 0);
  trayMenu_ = nullptr;
  DestroyMenu(menu);
  menuPainter_.reset();

  RunTrayCommand(cmd);
}

void App::RunTrayCommand(UINT cmd) {
  switch (cmd) {
    case ID_TOGGLE_RECORDING: ToggleRecording(); break;
    case ID_TOGGLE_REPLAY: ToggleReplay(); break;
    case ID_SAVE_REPLAY: SaveReplay(); break;
    case ID_SCREENSHOT: SetTimer(hwnd_, kTimerScreenshot, 250, nullptr); break;
    case ID_REGION: SetTimer(hwnd_, kTimerRegion, 250, nullptr); break;
    case ID_OPEN_FOLDER: OpenOutputFolder(); break;
    case ID_SETTINGS: OpenSettings(); break;
    case ID_AUTOSTART: ToggleAutostart(); break;
    case ID_EXIT:
      Quit();
      break;
    default: break;
  }
}

// ---------------------------------------------------------------------------------------------
// Pipeline

bool App::EnsureSession(bool automatic) {
  if (session_ && session_->Running()) return true;
  session_ = std::make_unique<CaptureSession>();
  Take(sessionErrors_);  // messages of the previous session do not apply to the new one
  sourceClosed_ = false;
  CaptureSession::Callbacks cb;
  // callbacks come from worker threads → redirect to the UI thread
  cb.onError = [this](const std::string& msg) {
    {
      std::lock_guard lock(inboxMutex_);
      sessionErrors_.push_back(msg);
    }
    PostMessageW(hwnd_, WM_SESSION_ERROR, 0, 0);
  };
  cb.onSourceClosed = [this] {
    sourceClosed_ = true;
    PostMessageW(hwnd_, WM_SOURCE_CLOSED, 0, 0);
  };
  try {
    session_->Start(config_, std::move(cb));
  } catch (const winrt::hresult_error& e) {
    session_.reset();
    log::Error("Session start: {}", EnglishHResultMessage(e.code()));
    if (!automatic) Notify(Tr(L"Aufnahme nicht möglich"), std::wstring(e.message()), true);
    return false;
  } catch (const std::exception& e) {
    session_.reset();
    log::Error("Session start: {}", e.what());
    if (!automatic) Notify(Tr(L"Aufnahme nicht möglich"), Utf8ToWide(e.what()), true);
    return false;
  }
  if (!IsHardware(session_->Video().Choice().backend))
    Notify(Tr(L"Software-Encoding aktiv"),
           Tr(L"Kein Hardware-Encoder verfügbar – die CPU-Last ist dadurch höher."), true);
  sessionTarget_ = SnapshotTarget();
  if (sessionTarget_ && sessionTarget_->fallback) {
    log::Warn("Selected monitor is missing, capturing the primary monitor");
    Notify(Tr(L"Monitor fehlt"), Tr(L"Der gewählte Monitor fehlt, aufgenommen wird der Hauptmonitor"), true);
  }
  return true;
}

std::optional<App::TargetSnapshot> App::SnapshotTarget() const {
  std::string error;
  const auto target = ResolveTarget(config_.capture, error);
  if (!target) return std::nullopt;
  TargetSnapshot snapshot;
  snapshot.hdr = target->hdr;
  snapshot.fallback = target->fallback;
  if (target->monitor)
    for (const MonitorInfo& m : EnumerateMonitors())
      if (m.handle == target->monitor) snapshot.id = m.id.empty() ? m.deviceName : m.id;
  return snapshot;
}

// only the target counts: a game that changes resolution must not empty the buffer
void App::CheckDisplays() {
  KillTimer(hwnd_, kTimerDisplay);
  if (recording_ || savingClip_) {  // never right in the middle, try again later
    SetTimer(hwnd_, kTimerDisplay, 5'000, nullptr);
    return;
  }
  if (!session_ || !session_->Running()) {
    if (replayWanted_ && !replayActive_) SetTimer(hwnd_, kTimerReplayRestart, 1'000, nullptr);
    return;
  }
  const auto now = SnapshotTarget();
  if (!now) return;
  // the running session handles HDR on or off itself (WgcCapture)
  if (sessionTarget_ && now->id == sessionTarget_->id && now->fallback == sessionTarget_->fallback) return;
  if (!replayActive_) return;
  log::Info("Displays changed -> restarting replay");
  StopReplay();
  replayRestartTries_ = 0;
  if (!StartReplay(/*notify=*/false, /*automatic=*/true)) ScheduleReplayRestart();
}

void App::OnForegroundChanged() {
  if (!targetMissing_ || !replayWanted_ || replayActive_) return;
  foregroundTries_ = 0;
  SetTimer(hwnd_, kTimerForeground, 1'000, nullptr);  // not inside the Windows callback itself
}

// many games are in front before their window is visible and has a title: a few attempts
void App::CheckForeground() {
  KillTimer(hwnd_, kTimerForeground);
  if (!targetMissing_ || !replayWanted_ || replayActive_ || config_.capture.source == "monitor") return;
  if (config_.capture.source == "game" && !IsGameProgram(ExePathOfWindow(GetForegroundWindow()))) return;  // the next change comes by itself
  std::string error;
  const auto target = ResolveTarget(config_.capture, error);
  if (!target || target->window != GetForegroundWindow()) {
    if (++foregroundTries_ < 4) SetTimer(hwnd_, kTimerForeground, 2'000, nullptr);
    return;
  }
  targetMissing_ = false;
  log::Info("The wanted window is in the foreground, starting replay now");
  SetTimer(hwnd_, kTimerReplayRestart, 100, nullptr);
}

void App::OnAudioEvents() {
  using Event = WasapiSource::DeviceEvent;
  for (const AudioEvent& e : Take(audioEvents_)) {
    AudioNotice& notice = audioNotices_[{e.capture, e.deviceId}];
    if (e.event != Event::Back) notice.pending = e.event;
    else if (notice.told) notice.pending = e.event;
    else notice.pending.reset();  // back again before anything was reported
  }
  DeliverAudioNotices();
}

void App::DeliverAudioNotices() {
  using Event = WasapiSource::DeviceEvent;
  if (std::none_of(audioNotices_.begin(), audioNotices_.end(), [](const auto& n) { return n.second.pending.has_value(); }))
    return;
  RECT area{};
  UINT dpi = 96;
  if (overlay_.GameArea(area, dpi)) return;  // after the game (status tick)
  const ULONGLONG now = GetTickCount64();
  for (auto& [key, notice] : audioNotices_) {
    if (!notice.pending) continue;
    const Event event = *notice.pending;
    const auto& [capture, id] = key;
    if (event != Event::Back) {
      // New sessions (e.g. restarts) report the same missing device again: do not pass it on every time.
      // If the user does not know about the failure yet, the notification just waits.
      const ULONGLONG quiet = notice.told ? 600'000 : 60'000;
      if (notice.goneAt && now - notice.goneAt < quiet) {
        if (notice.told) notice.pending.reset();
        continue;
      }
      notice.goneAt = now;
    }
    notice.pending.reset();
    notice.told = event != Event::Back;
    std::wstring name;
    const std::string deviceId = WideToUtf8(id);
    std::wstring label;
    for (const AudioSourceConfig& s : config_.audio.sources) {
      if (s.kind == "app" || s.deviceId != deviceId || (s.kind == "input") != capture) continue;
      if (!s.label.empty()) label = Utf8ToWide(s.label);
      if (!s.name.empty()) name = Utf8ToWide(s.name);
    }
    if (name.empty() || deviceId.empty()) name = Utf8ToWide(audio::DeviceName(deviceId, capture));
    if (!label.empty()) name = label;  // own name takes precedence
    if (event == Event::Back)
      Notify(Tr(L"Audiogerät wieder da"), TrFormat(L"{} wird wieder aufgenommen.", name));
    else
      Notify(Tr(event == Event::Missing ? L"Audiogerät fehlt" : L"Audiogerät getrennt"),
             TrFormat(L"{} ist nicht verfügbar. Von diesem Gerät wird bis dahin kein Ton aufgenommen.", name), true);
  }
}

// ---------------------------------------------------------------------------------------------
// Screenshot

void App::TakeScreenshot() {
  if (quitting_) return;
  if (screenshotBusy_) {
    log::Debug("Screenshot: the previous one is still being saved");
    return;
  }
  const bool running = session_ && session_->Running();
  NameContext name = MakeNameContext(L"Screenshot");
  CaptureConfig capture = config_.capture;
  if (!running) {
    std::string error;
    if (capture.source == "game" && !ResolveTarget(capture, error)) capture.source = "monitor";  // screenshots also work without a game
    if (const auto target = ResolveTarget(capture, error)) {
      name.source = target->name;
      if (!target->program.empty()) name.program = target->program;
    }
  }
  if (screenshotThread_.joinable()) screenshotThread_.join();

  auto shot = std::make_shared<ShotState>();
  auto done = [shot](std::vector<uint8_t> bgra, UINT width, UINT height, std::string error) {
    {
      std::lock_guard lock(shot->mutex);
      if (shot->done) return;
      shot->bgra = std::move(bgra);
      shot->width = width;
      shot->height = height;
      shot->error = std::move(error);
      shot->done = true;
    }
    shot->cv.notify_all();
  };
  cancelScreenshot_ = [done] { done({}, 0, 0, Tr("Es kam kein Bild an.")); };  // no effect if it is already there
  if (running) session_->RequestScreenshot(done);
  screenshotThread_ = std::thread([this, shot, done, name, running, capture,
                                   dir = paths::ScreenshotDir(), pattern = config_.output.fileNamePattern] {
    ShotResult result;
    try {
      std::string reason;
      try {
        if (!running) CaptureOnce(capture, done);
      } catch (const winrt::hresult_error& e) {
        reason = NoteSystemText(WideToUtf8(e.message()), static_cast<DWORD>(e.code()));
      }
      std::unique_lock lock(shot->mutex);
      const bool arrived = reason.empty() && shot->cv.wait_for(lock, std::chrono::seconds(6), [&] { return shot->done; });
      if (arrived) reason = shot->error;
      else if (reason.empty()) reason = Tr("Es kam kein Bild an.");
      if (reason.empty() && (!shot->width || !shot->height || shot->bgra.size() < 4ull * shot->width * shot->height))
        reason = Tr("Es kam kein Bild an.");
      if (reason.empty()) {
        result.width = shot->width;
        result.height = shot->height;
        result.error = SaveScreenshot(dir, pattern, name, *shot);
      } else {
        log::Error("Screenshot: {}", reason);
        result.error = Utf8ToWide(reason);
      }
    } catch (const std::exception& e) {
      log::Error("Screenshot: {}", e.what());
      result.error = Utf8ToWide(e.what());
    } catch (...) {
      log::Error("Screenshot: unknown error");
      result.error = Tr(L"Es kam kein Bild an.");
    }
    {
      std::lock_guard lock(inboxMutex_);
      shotResult_ = std::move(result);
    }
    PostMessageW(hwnd_, WM_SCREENSHOT_DONE, 0, 0);
  });
  screenshotBusy_ = true;
}

void App::OnScreenshotDone() {
  std::optional<ShotResult> result;
  {
    std::lock_guard lock(inboxMutex_);
    result = std::exchange(shotResult_, std::nullopt);
  }
  if (!result) return;
  if (screenshotThread_.joinable()) screenshotThread_.join();
  screenshotBusy_ = false;
  if (result->error.empty())
    Notify(Tr(L"Screenshot gespeichert"), std::format(L"{} × {}", result->width, result->height), false, ToastKind::Saved);
  else
    Notify(Tr(L"Screenshot nicht gespeichert"), result->error, true);
}

// ---------------------------------------------------------------------------------------------
// Region capture

namespace {

// Hands the job to the region selection. It runs in its own process of the UI, which stays ready for a while
// after use; if it is not there yet, it has just been started.
std::wstring HandToShotHost(const fs::path& manifest, const std::atomic<bool>& quitting) {
  std::wstring text = manifest.wstring();
  COPYDATASTRUCT data = {kCopyDataShot, static_cast<DWORD>((text.size() + 1) * sizeof(wchar_t)), text.data()};
  const uint64_t until = GetTickCount64() + 10000;
  while (!quitting && GetTickCount64() < until) {
    if (const HWND host = FindWindowW(nullptr, kShotHostTitle)) {
      DWORD_PTR reply = 0;
      if (SendMessageTimeoutW(host, WM_COPYDATA, 0, reinterpret_cast<LPARAM>(&data), SMTO_ABORTIFHUNG, 3000, &reply)) {
        if (reply == 1) return {};
        if (reply == 2) {  // a selection is already open
          log::Debug("Region capture: a selection is already open");
          return L"-";
        }
      }
    }
    std::this_thread::sleep_for(std::chrono::milliseconds(15));
  }
  return Tr(L"Die Auswahl ließ sich nicht öffnen.");
}

bool StartShotHost() {
  if (FindWindowW(nullptr, kShotHostTitle)) return true;
  const fs::path gui = paths::AppDir() / L"settings" / L"wrenclip.exe";
  return reinterpret_cast<INT_PTR>(ShellExecuteW(nullptr, L"open", gui.c_str(), L"--shot-host", nullptr, SW_SHOWNORMAL)) > 32;
}

} // namespace

void App::TakeRegion(HotkeyAction mode) {
  if (quitting_) return;
  if (regionBusy_) return;  // is being frozen right now
  ShotRequest request;
  request.mode = mode == HotkeyAction::LastRegion ? "last" : mode == HotkeyAction::ActiveWindow ? "window" : "region";
  request.source = foreground_.Current();
  if (const HWND active = GetForegroundWindow(); active && !IsIconic(active) && active != GetShellWindow()) {
    if (FAILED(DwmGetWindowAttribute(active, DWMWA_EXTENDED_FRAME_BOUNDS, &request.window, sizeof(RECT)))) GetWindowRect(active, &request.window);
  }
  if (regionThread_.joinable()) regionThread_.join();
  AllowSetForegroundWindow(ASFW_ANY);  // the selection needs mouse and keyboard
  if (!StartShotHost()) {
    log::Error("Region capture: the interface could not be started");
    Notify(Tr(L"Bereichsaufnahme nicht möglich"), Tr(L"Die Auswahl ließ sich nicht öffnen."), true);
    return;
  }
  regionBusy_ = true;
  regionThread_ = std::thread([this, request, cursor = config_.screenshots.showCursor, dir = paths::LocalDataDir() / L"temp"] {
    std::wstring problem;
    std::string reason;
    fs::path manifest;
    try {
      const uint64_t start = GetTickCount64();
      const std::vector<FrozenScreen> screens = FreezeScreens(cursor);
      const uint64_t frozen = GetTickCount64();
      manifest = WriteShotRequest(dir, request, screens);
      const uint64_t stored = GetTickCount64();
      problem = HandToShotHost(manifest, quitting_);
      log::Info("Region capture ({}): {} monitors frozen in {} ms, stored in {} ms, handed over in {} ms", request.mode, screens.size(),
                frozen - start, stored - frozen, GetTickCount64() - stored);
    } catch (const winrt::hresult_error& e) {
      reason = NoteSystemText(WideToUtf8(e.message()), static_cast<DWORD>(e.code()));
    } catch (const std::exception& e) {
      reason = e.what();
    }
    if (!reason.empty()) {
      log::Error("Region capture: {}", lang::ToEnglish(reason));
      problem = Utf8ToWide(reason);
    }
    if (!problem.empty() && !manifest.empty()) {  // nobody picks up the files
      std::error_code ec;
      for (int i = 0; i < 16; ++i) {
        fs::path part = manifest;
        part.replace_filename(manifest.stem().wstring() + L"-" + std::to_wstring(i) + L".bgra");
        fs::remove(part, ec);
      }
      fs::remove(manifest, ec);
    }
    {
      std::lock_guard lock(inboxMutex_);
      regionError_ = problem == L"-" ? std::wstring() : problem;
    }
    PostMessageW(hwnd_, WM_REGION_DONE, 0, 0);
  });
}

void App::OnRegionDone() {
  if (regionThread_.joinable()) regionThread_.join();
  regionBusy_ = false;
  std::wstring error;
  {
    std::lock_guard lock(inboxMutex_);
    error = std::exchange(regionError_, {});
  }
  if (!error.empty() && !quitting_) Notify(Tr(L"Bereichsaufnahme nicht möglich"), error, true);
}

bool App::ShowNotice(const COPYDATASTRUCT* data) {
  if (!data->lpData || data->cbData < sizeof(wchar_t) || data->cbData > 4096) return false;
  std::wstring text(static_cast<const wchar_t*>(data->lpData), data->cbData / sizeof(wchar_t));
  while (!text.empty() && text.back() == L'\0') text.pop_back();
  const size_t first = text.find(L'\n');
  const size_t second = first == std::wstring::npos ? first : text.find(L'\n', first + 1);
  if (second == std::wstring::npos) return false;
  const std::wstring kind = text.substr(0, first);
  const bool error = kind == L"error";
  Notify(text.substr(first + 1, second - first - 1), text.substr(second + 1), error,
         error ? ToastKind::Error : kind == L"saved" ? ToastKind::Saved : ToastKind::Info);
  return true;
}

void App::StopSessionIfUnused() {
  // The Replay buffer needs the session permanently, recordings only while they run.
  if (!recording_ && !replayActive_ && session_) {
    session_->Stop();
    session_.reset();
  }
}

void App::StartRecording() {
  const fs::path dir = config_.OutputFolder();
  const uint64_t minFree = static_cast<uint64_t>(config_.output.minFreeSpaceMB) * 1024 * 1024;
  const auto free = FreeDiskBytes(dir);
  if (!free) {
    Notify(Tr(L"Aufnahme nicht möglich"), UnreachableText(dir), true);
    return;
  }
  if (*free < minFree) {
    Notify(Tr(L"Zu wenig Speicherplatz"),
           TrFormat(L"Auf dem Ziellaufwerk sind weniger als {} MB frei.",
                       config_.output.minFreeSpaceMB), true);
    return;
  }
  if (!EnsureSession()) return;
  try {
    // {programm} is set at the start; the name stays the same even if the window changes
    const NameContext name = MakeNameContext(Tr(L"Aufnahme"));
    fs::path file = MakeOutputPath(config_, name);
    recorder_.Start(*session_, file);
    recordingName_ = name;
    recordingFile_ = file;
    recordingSeen_ = SeenPrograms();
  } catch (const std::exception& e) {
    log::Error("Recording start: {}", e.what());
    Notify(Tr(L"Aufnahme nicht möglich"), Utf8ToWide(e.what()), true);
    StopSessionIfUnused();
    return;
  }
  recording_ = true;
  recordingPicture_.reset();
  toast_.DismissUpdates();
  pipelineKey_ = config_.PipelineKey();
  UpdateShutdownBlock();
  SetTimer(hwnd_, kTimerRecordingWatch, 2000, nullptr);
  const std::wstring hotkey = HotkeyDisplayText(config_.hotkeys.toggleRecording);
  const bool picture = RequestPicture();
  Notify(Tr(L"Aufnahme läuft"), hotkey.empty() ? std::wstring(Tr(L"Das Tray-Menü beendet sie.")) : TrFormat(L"{} beendet sie.", hotkey), false,
         ToastKind::Recording, {}, picture);
  UpdateTray();
}

void App::StopRecording(const std::wstring& reason) {
  if (!recording_) return;
  KillTimer(hwnd_, kTimerRecordingWatch);
  recording_ = false;
  try {
    double secs = recorder_.DurationSec();
    fs::path file = recorder_.Stop();
    std::wstring text = DescribeSaved(secs, file);
    // Only now that the file is finished: the last frame while the session is still running, otherwise the one from the start.
    // Before standby and exit it is not waited for.
    const std::shared_ptr<const Picture> last = !quitting_ && reason.empty() ? LastPicture() : nullptr;
    const std::shared_ptr<const Picture> picture = last ? last : std::move(recordingPicture_);
    recordingPicture_.reset();
    if (!reason.empty()) text = reason + L"\n" + text;
    Notify(Tr(L"Aufnahme gespeichert"), text, !reason.empty(), ToastKind::Saved, {}, picture != nullptr);
    toast_.SetPicture(picture);
    const bool av1 = session_ && session_->Video().Choice().transcodeToAv1;
    // started on the desktop and only then into the game: what is in front at the end counts too
    std::vector<std::wstring> seen = std::move(recordingSeen_);
    for (std::wstring& later : SeenPrograms())
      if (std::find(seen.begin(), seen.end(), later) == seen.end()) seen.push_back(std::move(later));
    recordingSeen_.clear();
    games_.Submit(file, std::move(seen));
    post_.Submit(file, recordingName_, av1);
  } catch (const std::exception& e) {
    log::Error("Recording end: {}", e.what());
    Notify(Tr(L"Aufnahme fehlerhaft"), (reason.empty() ? L"" : reason + L"\n") + Utf8ToWide(e.what()),
           true);
  }
  UpdateShutdownBlock();
  StopSessionIfUnused();
  // now apply the settings changed during the recording
  if (!quitting_ && config_.PipelineKey() != pipelineKey_) ApplyConfig();
  UpdateTray();
}

void App::CheckRecording() {
  if (!recording_) return;
  if (recorder_.Failed()) {
    StopRecording(Tr(L"Schreibfehler – Aufnahme abgebrochen."));
    return;
  }
  const uint64_t minFree = static_cast<uint64_t>(config_.output.minFreeSpaceMB) * 1024 * 1024;
  // briefly unreachable does not mean full: if writing really fails, recorder_.Failed() reports it
  if (const auto free = FreeDiskBytes(recordingFile_.parent_path()); free && *free < minFree / 2) {
    StopRecording(Tr(L"Speicherplatz fast voll – Aufnahme beendet."));
    return;
  }
  UpdateTray();
}

void App::Quit() {
  quitting_ = true;
  EndMenu();  // an open tray menu has its own message loop, which can swallow WM_QUIT
  Shutdown();
  PostQuitMessage(0);
}

void App::Shutdown() {
  if (const HWND host = FindWindowW(nullptr, kShotHostTitle)) PostMessageW(host, WM_CLOSE, 0, 0);  // otherwise it waits for the next recording
  replay_.FinishCut();
  if (recording_) StopRecording();  // first: during shutdown Windows allows only a few seconds
  if (screenshotThread_.joinable()) {  // an existing image is still saved, a missing one is not waited for
    if (cancelScreenshot_) cancelScreenshot_();
    screenshotThread_.join();
  }
  if (regionThread_.joinable()) regionThread_.join();  // with quitting_ aborts the wait for the UI
  if (clipThread_.joinable()) clipThread_.join();  // wait for a running clip save
  OnClipsSaved();  // the message for it would no longer arrive; still queue upload and AV1 conversion
  replay_.Stop();
  replayActive_ = false;
  if (session_) {
    session_->Stop();
    session_.reset();
  }
  discord_.Stop();
  games_.Stop();
  storage_.Stop();
  post_.Stop();      // aborts a running AV1 conversion (the original is kept), the rest on the next start
  uploader_.Stop();  // upload is resumed on the next start
  BackupDatabase(/*wait=*/true);
}

bool App::StartReplay(bool notify, bool automatic) {
  replayWanted_ = true;
  if (replayActive_) return true;
  if (config_.capture.source == "game" && !(session_ && session_->Running())) {
    std::string error;
    if (!ResolveTarget(config_.capture, error)) {  // no game is running: normal, not an error
      if (!std::exchange(targetMissing_, true)) log::Info("Replay is waiting for a game");
      if (notify && !automatic) Notify(Tr(L"Warte auf Spiel"), Tr(L"Das Replay startet von selbst, sobald ein Spiel läuft."), false, ToastKind::ReplayOn);
      UpdateTray();
      return false;
    }
  }
  if (!EnsureSession(automatic)) {
    std::string error;
    targetMissing_ = config_.capture.source != "monitor" && !ResolveTarget(config_.capture, error);
    UpdateTray();
    return false;
  }
  targetMissing_ = false;
  const auto& v = config_.video;
  const bool cqp = v.rateControl == "cqp";
  // constant quality has no bitrate: upper limit by resolution and quality, the VBR peaks then drop out
  const AVCodecContext* encoder = session_->Video().Context();
  int videoKbps = v.bitrateKbps;
  if (cqp) {
    videoKbps = std::max(EstimateKbps(v, encoder->width, encoder->height), 8000);
    // the estimate is generous: with it the buffer may take up at most a good half of the free space
    if (const auto free = FreeDiskBytes(config_.ReplayBufferDir()))
      videoKbps = std::clamp(static_cast<int>(std::min<uint64_t>(*free / 1000 * 8 / static_cast<uint64_t>(config_.replay.seconds) * 6 / 10, 800'000)), 8000, videoKbps);
  }
  // Streams()[0] is the video, all further ones are audio tracks (the size of the ring file depends on it)
  const int audioTracks = std::max(static_cast<int>(session_->Streams().size()) - 1, 0);
  const int audioKbps = config_.audio.bitrateKbps * audioTracks;
  try {
    replay_.Start(*session_, config_.replay.seconds, videoKbps, audioKbps,
                  config_.ReplayBufferDir(), cqp ? 1.0 : 1.5);
  } catch (const std::exception& e) {
    log::Error("Replay start: {}", e.what());
    if (!automatic) {
      Notify(Tr(L"Replay nicht möglich"), Utf8ToWide(e.what()), true);
      replayWanted_ = false;
    }
    StopSessionIfUnused();
    UpdateTray();
    return false;
  }
  replayActive_ = true;
  replayStarted_ = GetTickCount64();
  // during a recording the session keeps running with the old settings
  if (!recording_) pipelineKey_ = config_.PipelineKey();
  if (notify) {
    const std::wstring hotkey = HotkeyDisplayText(config_.hotkeys.saveReplay);
    Notify(Tr(L"Replay läuft"),
           hotkey.empty() ? TrFormat(L"Die letzten {} werden mitgeschnitten.", DescribeLength(config_.replay.seconds))
                          : TrFormat(L"{} speichert einen Clip.", hotkey),
           false, ToastKind::ReplayOn, FormatDuration(config_.replay.seconds));
  }
  UpdateTray();
  return true;
}

void App::StopReplay() {
  replay_.FinishCut();
  if (clipThread_.joinable()) clipThread_.join();
  replay_.Stop();
  replayActive_ = false;
  StopSessionIfUnused();
  UpdateTray();
}

void App::StartReplayOrRetry() {
  if (StartReplay(/*notify=*/false)) return;
  replayWanted_ = true;
  ScheduleReplayRestart();
}

void App::CleanLeftovers() {
  std::error_code ec;
  // ring file after a power failure. Open exclusively: a file that someone else is still using stays untouched
  for (fs::directory_iterator it(config_.ReplayBufferDir(), fs::directory_options::skip_permission_denied, ec), end; !ec && it != end; it.increment(ec)) {
    const std::wstring name = it->path().filename().wstring();
    if (!name.starts_with(L"replay-") || !name.ends_with(L".ring")) continue;
    const HANDLE file = CreateFileW(it->path().c_str(), DELETE, 0, nullptr, OPEN_EXISTING, FILE_FLAG_DELETE_ON_CLOSE, nullptr);
    if (file == INVALID_HANDLE_VALUE) continue;
    CloseHandle(file);
    log::Info("Removed leftover replay file: {}", WideToUtf8(name));
  }
  for (fs::directory_iterator it(paths::ScreenshotDir(), fs::directory_options::skip_permission_denied, ec), end;
       !ec && it != end; it.increment(ec))
    if (it->path().filename().wstring().find(L".shot-tmp.png") != std::wstring::npos) {  // also the side file of SavePng
      std::error_code removeError;
      fs::remove(it->path(), removeError);
    }
  for (fs::directory_iterator it(paths::LocalDataDir() / L"temp", fs::directory_options::skip_permission_denied, ec), end;
       !ec && it != end; it.increment(ec)) {
    const std::wstring name = it->path().filename().wstring();
    std::error_code fileError;
    // work files of the UI only after a day: after a restart of the recorder an export may still be running there
    const bool old = (name.starts_with(L"export-") || name.starts_with(L"fx-")) &&
                     fs::file_time_type::clock::now() - it->last_write_time(fileError) > std::chrono::hours(24) && !fileError;
    if (old || name.starts_with(L"shot-")) fs::remove(it->path(), fileError);  // shot-: frozen screens that nobody picked up
  }
  std::vector<fs::path> unfinished;
  for (fs::directory_iterator it(config_.OutputFolder(), fs::directory_options::skip_permission_denied, ec), end; !ec && it != end; it.increment(ec)) {
    const std::wstring marker = it->path().stem().extension().wstring();
    if (marker == kClipTmp || marker == L".av1-tmp") unfinished.push_back(it->path());
  }
  for (const fs::path& file : unfinished) {
    // Half an MKV can be played up to where it broke off, it becomes a normal clip. Half an MP4 cannot, and
    // with the AV1 conversion the original still exists.
    fs::path clip = file;
    clip.replace_extension().replace_extension(file.extension());
    if (file.stem().extension() == kClipTmp && file.extension() == L".mkv" && fs::file_size(file, ec) > 0 && MoveFileExW(file.c_str(), clip.c_str(), 0)) {
      log::Warn("Unfinished clip recovered: {}", WideToUtf8(clip.filename().wstring()));
    } else if (fs::remove(file, ec)) {
      log::Info("Removed leftover file: {}", WideToUtf8(file.filename().wstring()));
    }
  }
}

void App::ScheduleReplayRestart() {
  // Only a buffer that runs stably resets the counter (CheckReplay), so that an encoder that fails again
  // right away does not result in an endless loop.
  static constexpr UINT kDelaysMs[] = {3'000, 10'000, 30'000, 60'000, 120'000, 300'000};
  if (!replayWanted_ || replayActive_) return;
  // after that every 5 minutes, for instance until the captured window or monitor is back
  const int step = std::min(replayRestartTries_, static_cast<int>(std::size(kDelaysMs)) - 1);
  SetTimer(hwnd_, kTimerReplayRestart, kDelaysMs[step], nullptr);
  if (++replayRestartTries_ != static_cast<int>(std::size(kDelaysMs))) return;
  if (targetMissing_) return;  // only the chosen program is not open, that is not an error
  log::Error("Replay: {} automatic restarts failed, trying again every 5 minutes", replayRestartTries_ - 1);
  Notify(Tr(L"Replay bleibt aus"), Tr(L"Der automatische Neustart ist mehrmals gescheitert. WrenClip versucht es alle 5 Minuten weiter."),
         true);
}

void App::CheckReplay() {
  if (!replayActive_ || savingClip_) return;  // StopReplay would wait for the running clip
  if (const std::string error = replay_.Error(); !error.empty()) {
    StopReplay();
    Notify(Tr(L"Replay unterbrochen"), Utf8ToWide(error) + Tr(L"\nEs wird automatisch neu gestartet."), true);
    ScheduleReplayRestart();
  } else if (GetTickCount64() - replayStarted_ > 60'000) {
    replayRestartTries_ = 0;
  }
}

// Many games first show only a small launch window: if the window gets clearly larger or a larger one of the same
// program appears, the Replay buffer starts over in the new resolution. Otherwise everything would stay at the launch window's size.
void App::CheckWindowSize() {
  const std::pair<HWND, int64_t> before = std::exchange(windowSeen_, {});
  if (!replayActive_ || recording_ || savingClip_ || !session_ || !session_->Running() || !session_->CapturesWindow()) return;
  std::string error;
  const auto target = ResolveTarget(config_.capture, error);
  if (!target || !target->window) return;
  // another game is in front now: the clips should show that one
  if (config_.capture.source == "game" && target->program != session_->Program()) {
    if (target->window != GetForegroundWindow()) return;
    windowSeen_ = {target->window, -1};
    if (before != windowSeen_) return;  // not while just switching through the windows
    log::Info("Another game is in front now -> restarting replay");
    StopReplay();
    replayRestartTries_ = 0;
    if (!StartReplay(/*notify=*/false, /*automatic=*/true)) ScheduleReplayRestart();
    return;
  }
  const int64_t area = WindowArea(target->window);
  int64_t current = WindowArea(session_->Window());
  if (target->window == session_->Window()) {
    if (config_.video.width || config_.video.height) return;  // fixed resolution
    const AVCodecContext* encoder = session_->Video().Context();
    current = static_cast<int64_t>(encoder->width) * encoder->height;
  }
  if (area * 2 <= current * 3) return;
  windowSeen_ = {target->window, area};
  if (before != windowSeen_) return;           // only once the size has settled
  if (windowRestart_ == windowSeen_) return;   // already restarted for this
  windowRestart_ = windowSeen_;
  log::Info("Captured window is much larger now -> restarting replay");
  const bool lost = GetTickCount64() - replayStarted_ > 60'000;
  StopReplay();
  replayRestartTries_ = 0;
  if (!StartReplay(/*notify=*/false, /*automatic=*/true)) ScheduleReplayRestart();
  else if (lost) Notify(Tr(L"Replay beginnt neu"), Tr(L"Das Fenster ist größer geworden, aufgenommen wird jetzt in voller Auflösung."));
}

void App::OnSuspend() {
  log::Info("Standby: pausing recording and replay");
  if (recording_) StopRecording(Tr(L"Der PC geht in den Standby."));
  // the session first: a clip still running only reads the ring file, StopReplay waits for it
  if (session_) session_->Stop();
  if (replayActive_) StopReplay();
  // restart after PBT_APMRESUMEAUTOMATIC; the timer kicks in if this message does not arrive
  if (replayWanted_) {
    replayRestartTries_ = 0;
    SetTimer(hwnd_, kTimerReplayRestart, 30'000, nullptr);
  }
}

void App::OnClipsSaved() {
  const std::vector<ClipResult> results = Take(savedClips_);
  UpdateShutdownBlock();
  for (const ClipResult& res : results) {
    if (!res.error.empty()) {
      // recolor the banner from the key press; only if it is already gone, show a separate notification
      const std::wstring reason = Utf8ToWide(res.error);
      if (toast_.Update(ToastKind::Error, Tr(L"Clip nicht gespeichert"), reason)) PlaySoundFor(ToastKind::Error);
      else
        Notify(Tr(L"Clip nicht gespeichert"), reason, true);
      continue;
    }
    std::wstring saved = DescribeSaved(res.seconds, res.file);
    if (res.deleted > 0) saved += L"\n" + DescribeDeleted(res.deleted);
    if (!res.withinLimit) saved += std::wstring(L"\n") + Tr(L"Speicherplatz-Grenze überschritten: Kein alter Clip durfte gelöscht werden.");
    if (toast_.Update(ToastKind::ClipSaved, Tr(L"Clip gespeichert"), saved)) PlaySoundFor(ToastKind::ClipSaved);
    else
      Notify(Tr(L"Clip gespeichert"), saved, false, ToastKind::ClipSaved);
    post_.Submit(res.file, res.name, res.av1);
  }
}

void App::UpdateShutdownBlock() {
  if (recording_ || savingClip_) ShutdownBlockReasonCreate(hwnd_, Tr(L"WrenClip schließt gerade eine Aufnahme ab."));
  else ShutdownBlockReasonDestroy(hwnd_);
}

void App::PostNotice(const YouTubeUploader::Notice& n) {
  {
    std::lock_guard lock(inboxMutex_);
    notices_.push_back(n);
  }
  PostMessageW(hwnd_, WM_NOTICE, 0, 0);
}

std::vector<std::wstring> App::SeenPrograms() {
  if (session_ && session_->Target().window) return {ExePathOfWindow(session_->Target().window)};  // window capture: only this one counts
  return foreground_.Seen(session_ ? session_->Target().monitor : nullptr);
}

NameContext App::MakeNameContext(const std::wstring& type) {
  NameContext name;
  name.type = type;
  if (session_) {
    name.source = session_->SourceName();
    // Window capture: the captured program is fixed. Monitor capture: the program
    // that is currently (or was last, if focus is on the tray menu) in the foreground.
    name.program = session_->Program();
  }
  if (name.program.empty()) name.program = foreground_.Current();
  return name;
}

// ---------------------------------------------------------------------------------------------
// Actions

void App::ToggleRecording() {
  if (recording_) StopRecording();
  else StartRecording();
}

void App::ToggleReplay() {
  if (replayActive_ || WaitingForGame()) {
    replayWanted_ = false;
    StopReplay();
    Notify(Tr(L"Replay ist aus"), Tr(L"Es wird nichts mehr mitgeschnitten."), false, ToastKind::ReplayOff);
  } else {
    replayRestartTries_ = 0;
    // the chosen program is not running yet: keep checking, not only on the next window change
    if (!StartReplay(/*notify=*/true) && targetMissing_) ScheduleReplayRestart();
  }
}

void App::SaveReplay() {
  const DWORD pressed = static_cast<DWORD>(GetMessageTime());
  if (WaitingForGame()) {
    Notify(Tr(L"Warte auf Spiel"), Tr(L"Clips gibt es nur, solange ein Spiel läuft."), false, ToastKind::ReplayOff);
    return;
  }
  if (!replayActive_) {
    Notify(Tr(L"Clip nicht gespeichert"), Tr(L"Das Replay ist aus."), true);
    return;
  }
  if (savingClip_) {
    replay_.Hurry();  // somebody is waiting for the next one
    Notify(Tr(L"Clip nicht gespeichert"), Tr(L"Der vorige Clip wird noch gespeichert."), true);
    return;
  }
  const uint64_t clipBytes = replay_.ClipBytes();
  // {programm}: the program that is in the foreground when saving (not the tray/WrenClip)
  const NameContext name = MakeNameContext(L"Clip");
  if (clipThread_.joinable()) clipThread_.join();
  // from here on everything else already belongs to the next clip
  const double seconds = replay_.RequestCut();
  if (seconds <= 0) {
    if (const std::string error = replay_.Error(); !error.empty())
      Notify(Tr(L"Clip nicht gespeichert"), Utf8ToWide(error), true);
    else
      Notify(Tr(L"Noch nichts zu speichern"),
             Tr(L"Das Replay hat gerade erst neu begonnen. Versuch es gleich noch einmal."));
    return;
  }
  savingClip_ = true;
  UpdateShutdownBlock();
  ClipResult pending{{}, name, 0, session_->Video().Choice().transcodeToAv1, {}};
  // after the key press the clip still runs for up to one keyframe interval, plus the file's container overhead
  const uint64_t expected = clipBytes + clipBytes / 50 + (32ull << 20);
  // The card first, everything that touches the disk after it: in a game the disk may be busy for seconds
  const bool picture = RequestPicture();
  Notify(Tr(L"Clip wird gespeichert"), DescribeTime(seconds), false, ToastKind::ClipSaving, {}, picture);
  log::Info("Clip requested, notification up after {} ms", GetTickCount() - pressed);
  // Write in the background, but not in Windows' background mode: a game leaves so little over then that a clip takes up to
  // a minute. SaveClip itself writes slowly while a game needs the CPU.
  clipThread_ = std::thread([this, expected, clipBytes, config = config_, seen = SeenPrograms(), result = std::move(pending)]() mutable {
    try {
      // the clip has to fit entirely, otherwise it breaks off in the middle
      const uint64_t minFree = std::max<uint64_t>(static_cast<uint64_t>(config.output.minFreeSpaceMB) * 1024 * 1024,
                                                  clipBytes + (256ull << 20));
      const auto free = FreeDiskBytes(config.OutputFolder());
      if (!free) throw std::runtime_error(WideToUtf8(UnreachableText(config.OutputFolder())));
      if (*free < minFree)
        throw std::runtime_error(WideToUtf8(TrFormat(L"Der Clip braucht {:.1Lf} GB, frei sind {:.1Lf} GB.",
                                                     minFree / 1073741824.0, *free / 1073741824.0)));
      result.file = MakeOutputPath(config, result.name);
      result.deleted = storage_.MakeRoom(expected).deleted;
      {
        const PriorityThread priority;
        result.seconds = replay_.SaveClip(result.file);
      }
      const auto after = storage_.ClipSaved(result.file);
      result.deleted += after.deleted;
      result.withinLimit = after.withinLimit;
      games_.Submit(result.file, std::move(seen));
    } catch (const std::exception& e) {
      replay_.CancelCut();
      result.error = e.what();
      log::Error("Clip: {}", e.what());
    }
    {
      std::lock_guard lock(inboxMutex_);
      savedClips_.push_back(std::move(result));
    }
    savingClip_ = false;
    PostMessageW(hwnd_, WM_CLIP_SAVED, 0, 0);
  });
}

void App::OpenOutputFolder() {
  fs::path dir = config_.OutputFolder();
  std::error_code ec;
  fs::create_directories(dir, ec);
  ShellExecuteW(nullptr, L"open", dir.c_str(), nullptr, nullptr, SW_SHOWNORMAL);
}

// bits 0–7: 1 = recording, 2 = Replay, 4 = clip is being saved, 8 = always set (answer valid)
// bits 8–11: encoder + 1 (0 = no session), 12–15: codec + 1, 16–29: buffer fill (s),
// bits 30–43: buffer length (s), 44–62: recording duration (s), 63: Replay is waiting for a game
LRESULT App::QueryStatus() {
  auto field = [](double seconds, int bits) {
    const uint64_t limit = (1ull << bits) - 1;
    return std::min(static_cast<uint64_t>(std::max(seconds, 0.0)), limit);
  };
  uint64_t v = 8;
  if (recording_) v |= 1 | field(recorder_.DurationSec(), 19) << 44;
  if (replayActive_) v |= 2 | field(replay_.BufferedSeconds(), 14) << 16 | field(replay_.Seconds(), 14) << 30;
  if (savingClip_) v |= 4;
  if (WaitingForGame()) v |= 1ull << 63;
  if (session_ && session_->Running()) {
    const EncoderChoice& choice = session_->Video().Choice();
    v |= (static_cast<uint64_t>(choice.backend) + 1) << 8;
    v |= (static_cast<uint64_t>(choice.codec) + 1) << 12;
  }
  return static_cast<LRESULT>(v);
}

LRESULT App::QueryGame() {
  const std::optional<Game> game = CapturedGame();
  if (!game) return 0;
  if (game->key == kDesktop) return 1;
  uint32_t hash = 2166136261u;
  for (const char c : game->key) hash = (hash ^ static_cast<unsigned char>(c)) * 16777619u;
  return static_cast<LRESULT>(hash);
}

// The recorder reports its own values, so the GUI does not have to open any process.
LRESULT App::QueryPerformance(WPARAM value) {
  const bool live = session_ && session_->Running();
  const CaptureSession::Counters t = live ? session_->Totals() : CaptureSession::Counters{};
  PROCESS_MEMORY_COUNTERS_EX memory{};
  uint64_t v = 0;
  switch (value) {
    case 1: v = GetCurrentProcessId(); break;
    case 2: {  // CPU time in 100 ns
      FILETIME created, ended, kernel, user;
      GetProcessTimes(GetCurrentProcess(), &created, &ended, &kernel, &user);
      auto ticks = [](const FILETIME& f) { return static_cast<uint64_t>(f.dwHighDateTime) << 32 | f.dwLowDateTime; };
      v = ticks(kernel) + ticks(user);
      break;
    }
    case 3:
    case 4:
      GetProcessMemoryInfo(GetCurrentProcess(), reinterpret_cast<PROCESS_MEMORY_COUNTERS*>(&memory), sizeof(memory));
      v = value == 3 ? memory.WorkingSetSize : memory.PrivateUsage;
      break;
    case 5: {
      DWORD handles = 0;
      GetProcessHandleCount(GetCurrentProcess(), &handles);
      v = handles;
      break;
    }
    case 6: v = live ? session_->FramesCaptured() : 0; break;
    case 7: v = t.submitted; break;
    case 8: v = t.submitUs; break;
    case 9: v = t.late; break;
    case 10: v = t.queueDrops; break;
    case 11: v = t.writeDrops; break;
    default: return 0;
  }
  return static_cast<LRESULT>(v + 1);
}

bool App::EnqueueUpload(const COPYDATASTRUCT* data) {
  if (!data || data->dwData != kCopyDataUpload || !data->lpData || data->cbData < sizeof(wchar_t) ||
      data->cbData > 65536)
    return false;
  std::wstring text(static_cast<const wchar_t*>(data->lpData), data->cbData / sizeof(wchar_t));
  while (!text.empty() && text.back() == L'\0') text.pop_back();
  // accept only finished videos from the output folder, not arbitrary files
  std::error_code ec;
  const fs::path file(text);
  const std::wstring ext = file.extension().wstring();
  const bool video = _wcsicmp(ext.c_str(), L".mp4") == 0 || _wcsicmp(ext.c_str(), L".mkv") == 0;
  if (!video || !fs::is_regular_file(file, ec) || !fs::equivalent(file.parent_path(), config_.OutputFolder(), ec)) {
    log::Warn("Upload job rejected: {}", WideToUtf8(text));
    return false;
  }
  NameContext name;
  name.type = L"Clip";
  uploader_.Enqueue(file, name, /*deleteAfter=*/false);
  // The job can come from any program → make it visible. Via the queue, so that the reply
  // goes out immediately.
  const std::string& privacy = config_.youtube.privacy;
  PostNotice({Tr(L"YouTube-Upload gestartet"),
              TrFormat(L"Sichtbarkeit: {}",
                       Tr(privacy == "public" ? L"öffentlich" : privacy == "unlisted" ? L"nicht gelistet" : L"privat")),
              false});
  return true;
}

bool App::ReopenSettings(const COPYDATASTRUCT* data) {
  if (!data->lpData || data->cbData < sizeof(wchar_t) || data->cbData > 1024) return false;
  std::wstring text(static_cast<const wchar_t*>(data->lpData), data->cbData / sizeof(wchar_t));
  while (!text.empty() && text.back() == L'\0') text.pop_back();
  if (!PlainArguments(text)) {
    log::Warn("Request to reopen the window rejected");
    return false;
  }
  log::Info("Reopening the window on request");
  return OpenSettings(text.c_str());
}

bool App::OpenSettings(const wchar_t* arguments) {
  // The closed window is only hidden. Waking it directly takes no time, starting its program first would
  const std::wstring_view wanted = arguments ? arguments : L"";
  if (wanted.empty() || wanted == L"--page updates") {
    if (const HANDLE show = OpenEventW(EVENT_MODIFY_STATE, FALSE, wanted.empty() ? L"Local\\WrenClip.Settings.Show" : L"Local\\WrenClip.Settings.Show.Updates")) {
      AllowSetForegroundWindow(ASFW_ANY);
      const bool told = SetEvent(show) != FALSE;
      CloseHandle(show);
      if (told) return true;
    }
  }
  // The main process opens it: Task Manager only combines processes into one group if file name and
  // ancestry match, and this way it stays in the group even after a restart of the recorder.
  AllowSetForegroundWindow(ASFW_ANY);
  if (const HWND main = FindWindowW(kMainWindowClass, nullptr)) {
    std::wstring text = arguments ? arguments : L"";
    COPYDATASTRUCT data = {kCopyDataReopen, static_cast<DWORD>((text.size() + 1) * sizeof(wchar_t)), text.data()};
    DWORD_PTR reply = 0;
    if (SendMessageTimeoutW(main, WM_COPYDATA, 0, reinterpret_cast<LPARAM>(&data), SMTO_ABORTIFHUNG, 3000, &reply) && reply) return true;
  }
  std::error_code ec;
  const fs::path gui = paths::AppDir() / L"settings" / L"wrenclip.exe";
  if (fs::exists(gui, ec)) {
    // The GUI is its own process: it only takes up resources once it has been opened.
    return reinterpret_cast<INT_PTR>(ShellExecuteW(nullptr, L"open", gui.c_str(), arguments, nullptr, SW_SHOWNORMAL)) > 32;
  }
  log::Error("The window is missing: {}", WideToUtf8(gui.wstring()));
  return false;
}

// ---------------------------------------------------------------------------------------------
// Window procedure

LRESULT CALLBACK App::WndProcThunk(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp) {
  App* self = nullptr;
  if (msg == WM_NCCREATE) {
    self = static_cast<App*>(reinterpret_cast<CREATESTRUCTW*>(lp)->lpCreateParams);
    SetWindowLongPtrW(hwnd, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(self));
  } else {
    self = reinterpret_cast<App*>(GetWindowLongPtrW(hwnd, GWLP_USERDATA));
  }
  if (!self) return DefWindowProcW(hwnd, msg, wp, lp);
  try {
    return self->WndProc(hwnd, msg, wp, lp);
  } catch (const std::exception& e) {
    // an error in a single action must not end the whole process and with it buffer and recording
    log::Error("Unexpected error in message 0x{:X}: {}", msg, e.what());
    return 0;
  } catch (const winrt::hresult_error& e) {
    log::Error("Unexpected error in message 0x{:X}: {}", msg, EnglishHResultMessage(e.code()));
    return 0;
  } catch (...) {
    log::Error("Unexpected error in message 0x{:X}", msg);
    return 0;
  }
}

LRESULT App::WndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp) {
  if (msg == msgTaskbarCreated_ && msg != 0) {
    tray_.Recreate();
    UpdateTray();
    return 0;
  }
  if (msg == msgReloadConfig_ && msg != 0) {
    LoadConfig(false);
    ApplyConfig();
    return 0;
  }
  if (msg == msgOpenSettings_ && msg != 0) {
    OpenSettings();
    return 0;
  }
  if (msg == msgQueryStatus_ && msg != 0) return QueryStatus();
  if (msg == msgQueryGame_ && msg != 0) return QueryGame();
  if (msg == msgPerformance_ && msg != 0) return QueryPerformance(wp);
  if (msg == msgHotkeyMode_ && msg != 0) {
    SetHotkeyMode(wp, reinterpret_cast<HWND>(lp));
    return 0;
  }
  if (msg == msgHotkeyStatus_ && msg != 0) return static_cast<LRESULT>(0x100 | failedHotkeys_);
  if (msg == msgTestNotice_ && msg != 0) {
    TestNotice(wp != 0, static_cast<int>(lp) - 1);
    return 1;
  }
  // only real key presses, not the GUI's buttons (below): while being changed they are paused, in the test they are reported
  if (msg == WM_HOTKEY && hotkeyMode_ != 0) {
    if (hotkeyMode_ == 1) return 0;
    if (IsWindow(hotkeyGui_)) {
      PostMessageW(hotkeyGui_, msgHotkeyPressed_, wp, 0);
      return 0;
    }
    SetHotkeyMode(0, nullptr);  // UI is gone
  }
  if (msg == msgAction_ && msg != 0) msg = WM_HOTKEY;  // GUI buttons act like the hotkey

  switch (msg) {
    case WM_COPYDATA:
      if (const auto* data = reinterpret_cast<const COPYDATASTRUCT*>(lp); data && data->dwData == kCopyDataReopen)
        return ReopenSettings(data) ? TRUE : FALSE;
      if (const auto* data = reinterpret_cast<const COPYDATASTRUCT*>(lp); data && data->dwData == kCopyDataNotice)
        return ShowNotice(data) ? TRUE : FALSE;
      return EnqueueUpload(reinterpret_cast<const COPYDATASTRUCT*>(lp)) ? TRUE : FALSE;

    case WM_HOTKEY:
      switch (static_cast<HotkeyAction>(wp)) {
        case HotkeyAction::ToggleRecording: ToggleRecording(); break;
        case HotkeyAction::SaveReplay: SaveReplay(); break;
        case HotkeyAction::ToggleReplay: ToggleReplay(); break;
        case HotkeyAction::ToggleOverlay: overlay_.ToggleHidden(); break;
        case HotkeyAction::Screenshot: TakeScreenshot(); break;
        case HotkeyAction::Region:
        case HotkeyAction::LastRegion:
        case HotkeyAction::ActiveWindow: TakeRegion(static_cast<HotkeyAction>(wp)); break;
      }
      return 0;

    case WM_MEASUREITEM:  // entries of the tray menu (wParam 0 = menu, not a control)
      if (wp == 0 && menuPainter_ && menuPainter_->OnMeasure(reinterpret_cast<MEASUREITEMSTRUCT*>(lp))) return TRUE;
      break;
    case WM_DRAWITEM:
      if (wp == 0 && menuPainter_ && menuPainter_->OnDraw(reinterpret_cast<DRAWITEMSTRUCT*>(lp))) return TRUE;
      break;

    case WM_TRAY:
      // NOTIFYICON_VERSION_4: event in LOWORD(lParam)
      switch (LOWORD(lp)) {
        // WM_CONTEXTMENU only: on a right-click Windows additionally sends WM_RBUTTONUP.
        case WM_CONTEXTMENU: ShowTrayMenu(); break;
        case NIN_SELECT:
        case NIN_KEYSELECT:
        case WM_LBUTTONDBLCLK: OpenSettings(); break;
        default: break;
      }
      return 0;

    case WM_SESSION_ERROR: {
      const std::vector<std::string> errors = Take(sessionErrors_);
      if (errors.empty()) return 0;
      const std::wstring text = Utf8ToWide(errors.front());
      // encoder thread has ended → finish the recording, discard the session
      if (recording_) StopRecording(Tr(L"Fehler: ") + text);
      else Notify(Tr(L"WrenClip-Fehler"), text, true);
      const bool wanted = replayWanted_;
      StopReplay();
      if (session_) {
        session_->Stop();
        session_.reset();
      }
      // e.g. after a driver reset: restart Replay automatically
      replayWanted_ = wanted;
      ScheduleReplayRestart();
      UpdateTray();
      return 0;
    }

    case WM_TRAY_COMMAND:
      RunTrayCommand(static_cast<UINT>(wp));
      RefreshTrayMenu();
      return 0;
    case WM_SOURCE_CLOSED: {
      if (!sourceClosed_.exchange(false)) return 0;
      const bool game = config_.capture.source == "game" && session_ && session_->CapturesWindow();
      const std::wstring what = game ? Tr(L"Das Spiel wurde beendet.") : session_ && session_->CapturesWindow()
                                    ? Tr(L"Das aufgenommene Fenster wurde geschlossen.")
                                    : Tr(L"Der aufgenommene Monitor ist nicht mehr verfügbar.");
      if (recording_) StopRecording(what);
      const bool restart = replayActive_;
      if (replayActive_) {
        StopReplay();
        if (game) {
          log::Info("The game has ended, replay is waiting for the next one");
          targetMissing_ = true;
          replayRestartTries_ = 0;
        } else Notify(Tr(L"Replay unterbrochen"), what + Tr(L"\nWrenClip versucht, es neu zu starten."), true);
      }
      if (session_) {
        session_->Stop();
        session_.reset();
      }
      if (restart) ScheduleReplayRestart();
      UpdateTray();
      return 0;
    }

    case WM_NOTICE:
      for (const auto& n : Take(notices_)) Notify(n.title, n.text, n.isError);
      UpdateTray();
      return 0;

    case WM_CLIP_SAVED:
      OnClipsSaved();
      return 0;

    case WM_REGION_DONE:
      OnRegionDone();
      return 0;

    case WM_SCREENSHOT_DONE:
      OnScreenshotDone();
      return 0;

    case WM_AUDIO_DEVICE:
      OnAudioEvents();
      return 0;

    case WM_DISPLAYCHANGE:  // monitor plugged in or out, HDR toggled …
      SetTimer(hwnd, kTimerDisplay, 2'000, nullptr);
      return 0;

    case WM_POWERBROADCAST:
      if (wp == PBT_APMSUSPEND) OnSuspend();
      else if (wp == PBT_APMRESUMEAUTOMATIC && replayWanted_ && !replayActive_)
        SetTimer(hwnd, kTimerReplayRestart, 3'000, nullptr);  // let graphics card and audio devices become ready first
      return TRUE;

    case WM_TIMER:
      if (wp == kTimerRecordingWatch) {
        CheckRecording();
        return 0;
      }
      if (wp == kTimerStatus) {
        if (trayChecks_ < 3 && ++trayChecks_) TrayIcon::KeepVisible();
        CheckReplay();
        CheckWindowSize();
        UpdateTray();
        CheckSupervisor();
        CheckDatabase();
        PollUpdates(/*notify=*/true);
        DeliverAudioNotices();
        return 0;
      }
      if (wp == kTimerHotkeyMode) {
        SetHotkeyMode(0, nullptr);  // the UI has not reported back
        return 0;
      }
      if (wp == kTimerDisplay) {
        CheckDisplays();
        return 0;
      }
      if (wp == kTimerForeground) {
        CheckForeground();
        return 0;
      }
      if (wp == kTimerRegion) {
        KillTimer(hwnd, kTimerRegion);
        TakeRegion(HotkeyAction::Region);
        return 0;
      }
      if (wp == kTimerScreenshot) {
        KillTimer(hwnd, kTimerScreenshot);
        TakeScreenshot();
        return 0;
      }
      if (wp == kTimerPicture) {
        PollPicture();
        return 0;
      }
      if (wp == kTimerReplayRestart) {
        KillTimer(hwnd, kTimerReplayRestart);
        if (replayWanted_ && !replayActive_ && !StartReplay(/*notify=*/true, /*automatic=*/true))
          ScheduleReplayRestart();
        return 0;
      }
      return 0;

    case WM_QUERYENDSESSION:
      return TRUE;

    case WM_ENDSESSION:
      // Windows is shutting down: still finalize the recording, otherwise the file is incomplete
      if (wp) {
        Quit();
      }
      return 0;

    case WM_CLOSE:  // e.g. from an installer/updater: exit cleanly
      Quit();
      return 0;

    default: break;
  }
  return DefWindowProcW(hwnd, msg, wp, lp);
}

} // namespace wrenclip
