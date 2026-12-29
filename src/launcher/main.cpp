// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
// WrenClip main process: very small, records nothing itself. It starts the recorder (recorder\WrenClipEncoder.exe) and the UI
// (settings\wrenclip.exe) and brings the recorder back if it crashes or gets killed. Main process and UI have the
// same name, so Task Manager shows them as one group "WrenClip"; the recorder appears on its own as "WrenClipEncoder".
//
//   wrenclip.exe                start the recorder; if it is already running, open the window
//   wrenclip.exe --autostart    the same at sign-in
//   wrenclip.exe --adopt        only from the recorder: take over a running recorder
//   wrenclip.exe --<command> …  is passed on to the recorder unchanged (e.g. --list-devices)
#include <windows.h>
#include <shellapi.h>
#include <shlobj.h>

#include <algorithm>
#include <deque>
#include <filesystem>
#include <fstream>
#include <iterator>
#include <string>

#include "app/Supervision.h"

namespace fs = std::filesystem;
using namespace wrenclip;

namespace {

constexpr UINT_PTR kTimerRestart = 1;
constexpr DWORD kRestartDelayMs = 1000;
constexpr size_t kMaxRestarts = 3;           // more often within kRestartWindowMs: give up
constexpr ULONGLONG kRestartWindowMs = 5 * 60 * 1000;

HANDLE g_recorder = nullptr;
LPARAM g_state = 0;          // last reported: kStateRecording, kStateReplay
DWORD g_lastExit = 0;
bool g_sessionEnding = false, g_quit = false;
std::deque<ULONGLONG> g_restarts;
UINT g_msgState = 0;

fs::path Folder() {
  std::wstring path(32768, L'\0');
  path.resize(GetModuleFileNameW(nullptr, path.data(), static_cast<DWORD>(path.size())));
  return fs::path(path).parent_path();
}

HANDLE Launch(const fs::path& exe, const std::wstring& arguments, bool passHandles = false) {
  std::wstring command = L"\"" + exe.wstring() + L"\"" + (arguments.empty() ? L"" : L" " + arguments);
  STARTUPINFOW startup = {sizeof(startup)};
  if (passHandles) {
    startup.dwFlags = STARTF_USESTDHANDLES;
    startup.hStdInput = GetStdHandle(STD_INPUT_HANDLE);
    startup.hStdOutput = GetStdHandle(STD_OUTPUT_HANDLE);
    startup.hStdError = GetStdHandle(STD_ERROR_HANDLE);
  }
  PROCESS_INFORMATION process = {};
  if (!CreateProcessW(exe.c_str(), command.data(), nullptr, nullptr, passHandles, 0, nullptr, exe.parent_path().c_str(), &startup, &process))
    return nullptr;
  CloseHandle(process.hThread);
  return process.hProcess;
}

fs::path RecorderExe() { return Folder() / L"recorder" / L"WrenClipEncoder.exe"; }

void StartRecorder(const std::wstring& arguments) {
  if (g_recorder) return;
  g_recorder = Launch(RecorderExe(), arguments);
}

// if a recorder is already running (the main process was ended), just watch over it
bool Adopt() {
  const HWND window = FindWindowW(kCoreWindowClass, nullptr);
  DWORD id = 0;
  if (!window || !GetWindowThreadProcessId(window, &id)) return false;
  g_recorder = OpenProcess(SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION, FALSE, id);
  return g_recorder != nullptr;
}

// Language from the database. SQLite comes from Windows and is loaded only for this one message.
std::string Language() {
  std::string out;
  PWSTR roaming = nullptr;
  const HMODULE sqlite = LoadLibraryExW(L"winsqlite3.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
  if (sqlite && SUCCEEDED(SHGetKnownFolderPath(FOLDERID_RoamingAppData, 0, nullptr, &roaming))) {
    const auto open = reinterpret_cast<int(WINAPI*)(const wchar_t*, void**)>(GetProcAddress(sqlite, "sqlite3_open16"));
    const auto prepare = reinterpret_cast<int(WINAPI*)(void*, const char*, int, void**, const char**)>(GetProcAddress(sqlite, "sqlite3_prepare_v2"));
    const auto step = reinterpret_cast<int(WINAPI*)(void*)>(GetProcAddress(sqlite, "sqlite3_step"));
    const auto text = reinterpret_cast<const unsigned char*(WINAPI*)(void*, int)>(GetProcAddress(sqlite, "sqlite3_column_text"));
    const auto finalize = reinterpret_cast<int(WINAPI*)(void*)>(GetProcAddress(sqlite, "sqlite3_finalize"));
    const auto close = reinterpret_cast<int(WINAPI*)(void*)>(GetProcAddress(sqlite, "sqlite3_close"));
    const fs::path file = fs::path(roaming) / L"WrenClip" / L"wrenclip.db";
    std::error_code ec;
    void *db = nullptr, *row = nullptr;
    if (open && prepare && step && text && finalize && close && fs::exists(file, ec)) {  // open would otherwise create it
      if (open(file.c_str(), &db) == 0 && prepare(db, "SELECT value FROM key_values WHERE key = 'settings.general.language'", -1, &row, nullptr) == 0 &&
          step(row) == 100)
        if (const unsigned char* value = text(row, 0)) out = reinterpret_cast<const char*>(value);
      finalize(row);
      close(db);
    }
  }
  CoTaskMemFree(roaming);
  if (sqlite) FreeLibrary(sqlite);
  return out;
}

bool German() {
  const std::string value = Language();
  if (value == "\"de\"") return true;
  if (value == "\"en\"") return false;
  return PRIMARYLANGID(GetUserDefaultUILanguage()) == LANG_GERMAN;
}

void GiveUp() {
  g_quit = true;
  MessageBoxW(nullptr,
              German() ? L"Der Recorder ist mehrmals hintereinander ausgefallen und wird nicht noch einmal gestartet.\n\n"
                         L"Details stehen in %LOCALAPPDATA%\\WrenClip\\logs\\wrenclip.log. Über das Startmenü kannst du WrenClip neu starten."
                       : L"The recorder failed several times in a row and won't be restarted again.\n\n"
                         L"See %LOCALAPPDATA%\\WrenClip\\logs\\wrenclip.log for details. You can restart WrenClip from the Start menu.",
              L"WrenClip", MB_ICONERROR | MB_SETFOREGROUND);
}

void OnRecorderExit(HWND window) {
  DWORD code = 0;
  GetExitCodeProcess(g_recorder, &code);
  CloseHandle(g_recorder);
  g_recorder = nullptr;
  // 0 = ended via the tray menu, the installer or on shutdown
  if (code == 0 || code == kExitInitFailed || g_sessionEnding) {
    g_quit = true;
    return;
  }
  g_lastExit = code;
  const ULONGLONG now = GetTickCount64();
  while (!g_restarts.empty() && now - g_restarts.front() > kRestartWindowMs) g_restarts.pop_front();
  if (g_restarts.size() >= kMaxRestarts) {
    GiveUp();
    return;
  }
  g_restarts.push_back(now);
  // wait briefly: if the whole group is ended in Task Manager, nothing should come back
  SetTimer(window, kTimerRestart, kRestartDelayMs, nullptr);
}

bool OpenInterface(const COPYDATASTRUCT* data) {
  if (!data || data->dwData != kCopyDataReopen || data->cbData > 1024 || (data->cbData && !data->lpData)) return false;
  std::wstring arguments(static_cast<const wchar_t*>(data->lpData), data->cbData / sizeof(wchar_t));
  while (!arguments.empty() && arguments.back() == L'\0') arguments.pop_back();
  if (!PlainArguments(arguments)) return false;
  const HANDLE process = Launch(Folder() / L"settings" / L"wrenclip.exe", arguments);
  if (process) CloseHandle(process);
  return process != nullptr;
}

LRESULT CALLBACK WndProc(HWND window, UINT msg, WPARAM wp, LPARAM lp) {
  if (msg == g_msgState && msg != 0) {
    g_state = static_cast<LPARAM>(wp);
    return 0;
  }
  switch (msg) {
    case WM_COPYDATA:
      return OpenInterface(reinterpret_cast<const COPYDATASTRUCT*>(lp)) ? TRUE : FALSE;
    case WM_TIMER:
      if (wp == kTimerRestart) {
        KillTimer(window, kTimerRestart);
        if (!g_sessionEnding && !Adopt()) {
          StartRecorder(L"--supervised --recovered " + std::to_wstring(g_state) + L" " + std::to_wstring(g_lastExit));
          if (!g_recorder) GiveUp();
        }
      }
      return 0;
    case WM_CLOSE:  // installer: if the recorder is already gone, there is nothing left to do here (also during the message in GiveUp)
      if (!g_recorder) ExitProcess(0);
      return 0;
    case WM_QUERYENDSESSION:
      return TRUE;
    case WM_ENDSESSION:
      g_sessionEnding = wp != 0;
      return 0;
    default:
      return DefWindowProcW(window, msg, wp, lp);
  }
}

} // namespace

int WINAPI wWinMain(HINSTANCE instance, HINSTANCE, PWSTR commandLine, int) {
  int count = 0;
  wchar_t** list = CommandLineToArgvW(GetCommandLineW(), &count);
  const std::wstring first = count > 1 ? list[1] : L"";
  const bool adopt = first == L"--adopt";
  if (adopt && count > 2) g_state = _wtoi(list[2]);
  LocalFree(list);
  if (!first.empty() && !adopt && first != L"--autostart") {
    const HANDLE process = Launch(RecorderExe(), commandLine, /*passHandles=*/true);
    if (!process) return 1;
    WaitForSingleObject(process, INFINITE);
    DWORD code = 1;
    GetExitCodeProcess(process, &code);
    return static_cast<int>(code);
  }

  const HANDLE mutex = CreateMutexW(nullptr, TRUE, L"Local\\WrenClip.Main");
  const bool second = GetLastError() == ERROR_ALREADY_EXISTS;
  const HWND running = FindWindowW(kCoreWindowClass, nullptr);
  if (running && !adopt) {
    AllowSetForegroundWindow(ASFW_ANY);  // the window should appear in front
    PostMessageW(running, RegisterWindowMessageW(kMsgOpenSettings), 0, 0);
  }
  if (second || !mutex) return 0;

  g_msgState = RegisterWindowMessageW(kMsgState);
  WNDCLASSEXW wc = {sizeof(wc)};
  wc.lpfnWndProc = WndProc;
  wc.hInstance = instance;
  wc.lpszClassName = kMainWindowClass;
  RegisterClassExW(&wc);
  const HWND window = CreateWindowExW(WS_EX_TOOLWINDOW, kMainWindowClass, L"WrenClip", WS_POPUP, 0, 0, 0, 0, nullptr, nullptr, instance, nullptr);
  if (!window) return 1;

  if (!Adopt() && !adopt) StartRecorder(first.empty() ? L"--supervised" : L"--supervised --autostart");
  if (!g_recorder) {
    if (!adopt) GiveUp();
    return 1;
  }

  while (!g_quit) {
    const DWORD handles = g_recorder ? 1 : 0;
    const DWORD r = MsgWaitForMultipleObjectsEx(handles, &g_recorder, INFINITE, QS_ALLINPUT, MWMO_INPUTAVAILABLE);
    if (handles && r == WAIT_OBJECT_0) {
      OnRecorderExit(window);
      continue;
    }
    MSG msg;
    while (PeekMessageW(&msg, nullptr, 0, 0, PM_REMOVE)) DispatchMessageW(&msg);
  }
  return 0;
}
