// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include <windows.h>
#include <objbase.h>
#include <shellapi.h>
#include <winrt/base.h>

#include <string>
#include <vector>

#include "app/Theme.h"
#include "app/App.h"
#include "app/Games.h"
#include "app/Updates.h"
#include "config/Config.h"
#include "encode/FFmpeg.h"
#include "output/Transcoder.h"
#include "tools/Commands.h"
#include "tools/SelfTest.h"
#include "util/DataStore.h"
#include "util/Lang.h"
#include "util/Log.h"
#include "util/Paths.h"
#include "util/Strings.h"

using namespace wrenclip;

namespace {

void PrintLine(const std::string& text) {
  const std::string line = text + "\n";
  DWORD written = 0;
  const HANDLE h = GetStdHandle(STD_OUTPUT_HANDLE);
  if (h && h != INVALID_HANDLE_VALUE) WriteFile(h, line.data(), static_cast<DWORD>(line.size()), &written, nullptr);
}

// Short-lived helper processes (GUI commands, tests, AV1 conversion). Returns -1 if args is not
// such a command.
int RunCommand(const std::vector<std::wstring>& args) {
  if (args.size() < 2) return -1;
  const std::wstring& cmd = args[1];
  auto arg = [&](size_t i) { return i < args.size() ? args[i] : std::wstring(); };
  auto initLog = [](const wchar_t* name, log::Level level) {
    log::Init(paths::LogDir() / name, level);
    InstallFFmpegLogger();
  };

  int rc = -1;
  if (cmd == L"--test-capture") {
    winrt::init_apartment(winrt::apartment_type::multi_threaded);
    initLog(L"selftest.log", log::Level::Debug);
    int s = _wtoi(arg(2).c_str());
    rc = RunCaptureSelfTest(s > 0 ? s : 5);
  } else if (cmd == L"--test-record") {
    winrt::init_apartment(winrt::apartment_type::multi_threaded);
    initLog(L"selftest.log", log::Level::Debug);
    int s = _wtoi(arg(2).c_str());
    rc = RunRecordSelfTest(s > 0 ? s : 5, WideToUtf8(arg(3)), WideToUtf8(arg(4)));
  } else if (cmd == L"--test-replay") {
    winrt::init_apartment(winrt::apartment_type::multi_threaded);
    initLog(L"selftest.log", log::Level::Debug);
    int b = _wtoi(arg(2).c_str()), r = _wtoi(arg(3).c_str());
    rc = RunReplaySelfTest(b > 0 ? b : 10, r > 0 ? r : 15);
  } else if (cmd == L"--test-decode" && args.size() >= 3) {
    rc = RunDecodeTest(args[2], args.size() >= 4 ? _wtof(args[3].c_str()) : -1);
  } else if (cmd == L"--test-mf" && args.size() >= 3) {
    rc = RunMfDecodeTest(args[2], args.size() >= 4 && args[3] == L"hw");
  } else if (cmd == L"--transcode-av1" && args.size() >= 4) {
    initLog(L"transcode.log", log::Level::Info);
    rc = RunTranscodeAv1(args[2], args[3]);
  } else if (cmd == L"--list-devices") {
    av_log_set_level(AV_LOG_QUIET);  // probe failures are normal here
    rc = RunListDevices();
  } else if (cmd == L"--trim" && args.size() >= 6) {
    av_log_set_level(AV_LOG_QUIET);
    // numbers come with a dot as decimal separator (the process's default locale is "C")
    rc = RunTrim(args[2], args[3], _wtof(args[4].c_str()), _wtof(args[5].c_str()));
  } else if (cmd == L"--filmstrip" && args.size() >= 7) {
    av_log_set_level(AV_LOG_QUIET);
    rc = RunFilmStrip(args[2], args[3], _wtoi(args[4].c_str()), _wtoi(args[5].c_str()), _wtoi(args[6].c_str()), args.size() >= 8 ? args[7] : L"");
  } else if (cmd == L"--scrub" && args.size() >= 5) {
    av_log_set_level(AV_LOG_QUIET);
    rc = RunScrub(args[2], _wtoi(args[3].c_str()), _wtoi(args[4].c_str()));
  } else if (cmd == L"--edit-audio" && args.size() >= 3) {
    av_log_set_level(AV_LOG_QUIET);
    rc = RunEditAudio(args[2]);
  } else if (cmd == L"--edit" && args.size() >= 5) {
    av_log_set_level(AV_LOG_QUIET);
    rc = RunEdit(args[2], args[3], args[4]);
  } else if (cmd == L"--edit-still" && args.size() >= 7) {
    av_log_set_level(AV_LOG_QUIET);
    rc = RunEditStill(args[2], args[3], args[4], _wtof(args[5].c_str()), _wtoi(args[6].c_str()));
  } else if (cmd == L"--waveform" && args.size() >= 4) {
    av_log_set_level(AV_LOG_QUIET);
    rc = RunWaveform(args[2], _wtoi(args[3].c_str()));
  } else if (cmd == L"--overlay-still" && args.size() >= 4) {
    // <style> <out.bmp> [de|en] [size %] [replay|record|idle|warm|hot] [background.bmp] [position] [history]
    OverlayConfig overlay;
    overlay.style = WideToUtf8(args[2]);
    overlay.showDriveTemp = true;
    overlay.showCpuTemp = true;
    if (args.size() >= 5) lang::Set(WideToUtf8(args[4]));
    if (args.size() >= 6) overlay.scale = _wtoi(args[5].c_str());
    if (args.size() >= 9) overlay.position = WideToUtf8(args[8]);
    overlay.showHistory = args.size() >= 10;
    rc = RunOverlayStill(overlay, args[3], arg(6), arg(7));
  } else if (cmd == L"--check-updates") {
    initLog(L"updates.log", log::Level::Info);
    rc = RunCheckUpdates(arg(2) == L"security");
  } else if (cmd == L"--test-updates") {
    rc = RunUpdatesSelfTest();
  } else if (cmd == L"--toast-still" && args.size() >= 3) {
    // <out.bmp> [de|en] [#RRGGBB] [-|christmas|newyear] [milliseconds after appearing]
    if (args.size() >= 4) lang::Set(WideToUtf8(args[3]));
    if (args.size() >= 5) theme::SetAccent(WideToUtf8(args[4]));
    rc = RunToastStill(args[2], arg(5), arg(6).empty() ? 2000 : _wtoi(arg(6).c_str()));
  } else if (cmd == L"--menu-still" && args.size() >= 3) {
    // <out.bmp> [de|en] [#RRGGBB] [idle|waiting|replay|recording] [entries further down with the arrow key]
    if (args.size() >= 4) lang::Set(WideToUtf8(args[3]));
    if (args.size() >= 5) theme::SetAccent(WideToUtf8(args[4]));
    rc = App::MenuStill(args[2], args.size() >= 6 ? args[5] : L"idle", _wtoi(arg(6).c_str()));
  } else if (cmd == L"--test-hdr") {
    winrt::init_apartment(winrt::apartment_type::multi_threaded);
    initLog(L"selftest.log", log::Level::Debug);
    rc = RunHdrTest();
  } else if (cmd == L"--test-config") {
    rc = RunConfigSelfTest();
  } else if (cmd == L"--test-audio") {
    rc = RunAudioSelfTest();
  } else if (cmd == L"--audio-test") {
    // end here even with arguments missing, never start as recorder
    initLog(L"audiotest.log", log::Level::Info);
    rc = RunAudioTest(arg(2), arg(3), _wtoi(arg(4).c_str()));
  } else if (cmd == L"--default-config") {
    rc = RunDefaultConfig();
  } else if (cmd == L"--test-storage") {
    rc = RunStorageSelfTest();
  } else if (cmd == L"--migrate") {  // the UI, in case it starts before the recorder
    std::vector<std::string> notes;
    // always end here with a result: -1 would go on and start the recorder
    rc = datastore::Prepare(datastore::UserPlaces(), notes) == datastore::Result::Ok ? 0 : kDatabaseNotReady;
    for (const std::string& note : notes) PrintLine(note);
  } else if (cmd == L"--prepare-database" && args.size() >= 5) {  // <Roaming> <Local> <Videos>, for tests in their own folders
    std::vector<std::string> notes;
    const std::filesystem::path roaming = args[2];
    rc = datastore::Prepare({roaming / L"wrenclip.db", roaming, args[3], args[4]}, notes) == datastore::Result::Ok ? 0 : kDatabaseNotReady;
    for (const std::string& note : notes) PrintLine(note);
  } else if (cmd == L"--test-games") {
    rc = RunGamesSelfTest();
  } else if (cmd == L"--test-discord") {
    rc = RunDiscordSelfTest();
  } else if (cmd == L"--identify" && args.size() >= 3) {
    rc = RunIdentify(args[2]);
  } else if (cmd == L"--test-database") {
    rc = RunDatabaseSelfTest();
  } else if (cmd == L"--storage-preview" && args.size() >= 4) {
    rc = RunStoragePreview(args[2], _wtoi(args[3].c_str()));
  } else if (cmd == L"--storage-adopt" && args.size() >= 3) {
    rc = RunStorageAdopt(args[2]);
  } else if (cmd == L"--youtube-login") {
    winrt::init_apartment(winrt::apartment_type::multi_threaded);
    initLog(L"youtube.log", log::Level::Info);
    rc = RunYouTubeLogin();
  } else if (cmd == L"--youtube-logout") {
    initLog(L"youtube.log", log::Level::Info);
    rc = RunYouTubeLogout();
  } else {
    return -1;  // e.g. --autostart → normal start
  }
  log::Shutdown();
  return rc;
}

} // namespace

int WINAPI wWinMain(HINSTANCE instance, HINSTANCE, PWSTR, int) {
  StartOptions start;
  // Before everything else, so that the helper commands and startup errors also answer in the chosen language
  lang::Set(Config::ReadLanguage());
  {
    int argc = 0;
    wchar_t** argv = CommandLineToArgvW(GetCommandLineW(), &argc);
    std::vector<std::wstring> args(argv, argv + argc);
    LocalFree(argv);
    int rc = RunCommand(args);
    if (rc >= 0) return rc;
    for (size_t i = 1; i < args.size(); ++i) {
      if (args[i] == L"--supervised") start.supervised = true;
      if (args[i] == L"--recovered" && i + 2 < args.size()) {
        start.recovered = true;
        start.state = _wtoi(args[i + 1].c_str());
        start.exitCode = wcstoul(args[i + 2].c_str(), nullptr, 10);
      }
    }
  }

  // Only one instance: a second start opens the settings of the running one instead.
  HANDLE mutex = CreateMutexW(nullptr, TRUE, L"Local\\WrenClip.SingleInstance");
  if (GetLastError() == ERROR_ALREADY_EXISTS) {
    if (HWND other = FindWindowW(kCoreWindowClass, nullptr))
      PostMessageW(other, RegisterWindowMessageW(kMsgOpenSettings), 0, 0);
    if (mutex) CloseHandle(mutex);
    return 0;
  }

  // Windows 11 slows down programs without a visible window and makes their timers coarser. That would cost frames.
  PROCESS_POWER_THROTTLING_STATE power = {PROCESS_POWER_THROTTLING_CURRENT_VERSION};
  power.ControlMask = PROCESS_POWER_THROTTLING_EXECUTION_SPEED | PROCESS_POWER_THROTTLING_IGNORE_TIMER_RESOLUTION;  // StateMask 0 = off
  if (!SetProcessInformation(GetCurrentProcess(), ProcessPowerThrottling, &power, sizeof(power))) {
    power.ControlMask = PROCESS_POWER_THROTTLING_EXECUTION_SPEED;  // Windows 10 only knows this one
    SetProcessInformation(GetCurrentProcess(), ProcessPowerThrottling, &power, sizeof(power));
  }

  // before the first access to the data folders, otherwise they would be created empty
  std::vector<std::string> notes;
  // if that fails, the recorder runs with default values and keeps trying (App::CheckDatabase)
  datastore::Prepare(datastore::UserPlaces(), notes);
  lang::Set(Config::ReadLanguage());

  // Multithreaded apartment: capture (WinRT) and WASAPI run in their own threads.
  CoInitializeEx(nullptr, COINIT_MULTITHREADED);

  log::Init(paths::LogDir() / L"wrenclip.log");
  InstallFFmpegLogger();
  for (const std::string& note : notes) log::Info("{}", note);

  int rc = kExitInitFailed;
  {
    App app(instance, start);
    if (app.Init()) rc = app.Run();
    else MessageBoxW(nullptr, (std::wstring(Tr(L"WrenClip konnte nicht gestartet werden. Details im Log:\n")) +
                               L"%LOCALAPPDATA%\\WrenClip\\logs\\wrenclip.log").c_str(),
                     L"WrenClip", MB_ICONERROR);
  }

  log::Info("WrenClip exited");
  log::Shutdown();
  CoUninitialize();
  if (mutex) {
    ReleaseMutex(mutex);
    CloseHandle(mutex);
  }
  return rc;
}
