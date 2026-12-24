// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <windows.h>

#include <filesystem>
#include <string>
#include <vector>

#include "output/Screenshot.h"

namespace wrenclip {

// A monitor, frozen at the moment of the key press. rect in physical pixels of the virtual desktop.
struct FrozenScreen {
  RECT rect = {};
  bool primary = false;
  BgraImage image;
};

// All monitors at once. Blocks at most about 3 s; a monitor without a picture is missing. Throws if none delivers one.
std::vector<FrozenScreen> FreezeScreens(bool captureCursor);

// Job for the selection in the UI (settings/ShotHost.cs): <dir>\shot-<n>.json and one raw .bgra per monitor.
// The UI deletes the files after reading. Throws on write errors and then leaves nothing behind.
struct ShotRequest {
  std::string mode = "region";  // region | last | window
  RECT window = {};             // visible frame of the active window, empty = none
  std::wstring source;          // program name for the file name
};
std::filesystem::path WriteShotRequest(const std::filesystem::path& dir, const ShotRequest& request,
                                       const std::vector<FrozenScreen>& screens);

} // namespace wrenclip
