// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <windows.h>

#include <algorithm>
#include <string>

// agreement between main process (src/launcher/main.cpp), recorder (App) and UI (settings/Native.cs)
namespace wrenclip {

inline constexpr wchar_t kMainWindowClass[] = L"WrenClipMainWindow";
inline constexpr wchar_t kCoreWindowClass[] = L"WrenClipCoreWindow";
inline constexpr wchar_t kMsgOpenSettings[] = L"WrenClip.OpenSettings";
// recorder → main process: wParam = what should run again after a failure
inline constexpr wchar_t kMsgState[] = L"WrenClip.State";
inline constexpr LPARAM kStateRecording = 1, kStateReplay = 2;
// WM_COPYDATA with this ID: open the UI with these arguments (UTF-16)
inline constexpr ULONG_PTR kCopyDataReopen = 0x4C435250;  // "LCRP"
// exit code of the recorder: start failed and already reported, a restart does not help
inline constexpr int kExitInitFailed = 20;
inline constexpr int kDatabaseNotReady = 3;  // reply of --migrate

// a job can come from any program: only simple switches, words and numbers
inline bool PlainArguments(const std::wstring& text) {
  return std::all_of(text.begin(), text.end(), [](wchar_t c) {
    return (c >= L'a' && c <= L'z') || (c >= L'0' && c <= L'9') || c == L'-' || c == L',' || c == L'.' || c == L' ';
  });
}

} // namespace wrenclip
