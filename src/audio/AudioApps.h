// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <windows.h>

#include <string>
#include <string_view>
#include <vector>

namespace wrenclip::audio {

// Individual programs as an audio source: only a fixed allow list (voice chat, music, browsers, video players,
// conferencing). Never games or launchers. Processes are only read via the snapshot, never opened.
struct AppInfo {
  std::string exe;   // lower case
  std::string name;  // display name
};

// Display name, empty = not allowed. exe in lower case.
std::string AppName(std::string_view exe);
// allowed programs that are currently running (in the order of the list)
std::vector<AppInfo> RunningApps();
// Root process of the program (parent process is not the same exe); 0 = not running or not allowed.
// prefer: keep this PID as long as it is still a root.
DWORD FindAppProcess(std::string_view exe, DWORD prefer = 0);

} // namespace wrenclip::audio
