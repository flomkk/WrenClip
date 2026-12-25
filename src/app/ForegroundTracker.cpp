// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "app/ForegroundTracker.h"

#include <algorithm>
#include <cwchar>
#include <cwctype>
#include <iterator>

#include "capture/CaptureTarget.h"

namespace wrenclip {

namespace {

ForegroundTracker* g_instance = nullptr;  // the hook callback is a free function

// windows that get focus when clicking the taskbar, desktop or tray overflow.
bool IsShellWindow(HWND hwnd) {
  static const wchar_t* const kShellClasses[] = {
      L"Shell_TrayWnd",          L"Shell_SecondaryTrayWnd",
      L"Progman",                L"WorkerW",
      L"NotifyIconOverflowWindow", L"TopLevelWindowForOverflowXamlIsland",
      L"XamlExplorerHostIslandWindow"};
  wchar_t cls[128] = {};
  GetClassNameW(hwnd, cls, static_cast<int>(std::size(cls)));
  for (const wchar_t* shell : kShellClasses)
    if (wcscmp(cls, shell) == 0) return true;
  return false;
}

// programs that can never be meant as the "captured program".
bool IsIgnoredProgram(std::wstring exe) {
  std::transform(exe.begin(), exe.end(), exe.begin(),
                 [](wchar_t c) { return static_cast<wchar_t>(std::towlower(c)); });
  if (exe.rfind(L"wrenclip", 0) == 0) return true;  // core and settings GUI
  static const wchar_t* const kIgnored[] = {
      L"searchhost.exe",           L"searchui.exe",     L"startmenuexperiencehost.exe",
      L"shellexperiencehost.exe",  L"lockapp.exe",      L"textinputhost.exe"};
  for (const wchar_t* name : kIgnored)
    if (exe == name) return true;
  return false;
}

// program name of the window; empty if it does not qualify or is unknown.
std::wstring ProgramOf(HWND hwnd) {
  if (!hwnd || !IsWindow(hwnd) || IsShellWindow(hwnd)) return {};
  const std::wstring exe = ExeNameOfWindow(hwnd);
  if (exe.empty() || IsIgnoredProgram(exe)) return {};
  return ProgramNameFromExe(exe);
}

} // namespace

void ForegroundTracker::Start() {
  Stop();
  g_instance = this;
  // WINEVENT_SKIPOWNPROCESS: windows of WrenClip (tray menu) do not count
  hook_ = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, nullptr,
                          &ForegroundTracker::OnForegroundChanged, 0, 0,
                          WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
  // If the hook is not available, Current() still asks for the current window directly.
  Remember(GetForegroundWindow());
}

void ForegroundTracker::Stop() {
  if (hook_) {
    UnhookWinEvent(hook_);
    hook_ = nullptr;
  }
  if (g_instance == this) g_instance = nullptr;
}

void CALLBACK ForegroundTracker::OnForegroundChanged(HWINEVENTHOOK, DWORD, HWND hwnd,
                                                     LONG idObject, LONG, DWORD, DWORD) {
  if (!g_instance || !hwnd || idObject != OBJID_WINDOW) return;
  try {  // no exception may escape from a Windows callback
    g_instance->Remember(hwnd);
    if (g_instance->listener_) g_instance->listener_();
  } catch (...) {
  }
}

void ForegroundTracker::Remember(HWND hwnd) {
  std::wstring program = ProgramOf(hwnd);
  if (program.empty()) return;
  if (hwnd != lastWindow_ && CoversMonitor(lastWindow_)) lastFullscreen_ = lastWindow_;  // a game often fills the monitor only after it came to the front
  if (CoversMonitor(hwnd)) lastFullscreen_ = hwnd;
  lastWindow_ = hwnd;
  last_ = std::move(program);
}

std::vector<std::wstring> ForegroundTracker::Seen(HMONITOR monitor) {
  Remember(GetForegroundWindow());
  std::vector<std::wstring> out;
  const auto add = [&](HWND hwnd) {
    if (!IsWindow(hwnd) || (monitor && MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST) != monitor)) return;
    if (std::wstring path = ExePathOfWindow(hwnd); !path.empty()) out.push_back(std::move(path));
  };
  add(lastWindow_);
  if (lastFullscreen_ != lastWindow_ && CoversMonitor(lastFullscreen_)) add(lastFullscreen_);
  return out;
}

std::wstring ForegroundTracker::Current() {
  // first the current foreground window (e.g. on a hotkey in the game), otherwise the last known one
  Remember(GetForegroundWindow());
  return last_;
}

} // namespace wrenclip
