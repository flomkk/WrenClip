// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <windows.h>

#include <optional>
#include <string>
#include <vector>

#include "config/Config.h"

namespace wrenclip {

struct CaptureTarget {
  HMONITOR monitor = nullptr;  // set for monitor capture
  HWND window = nullptr;       // set for window capture
  std::wstring name;           // for file names ({source}) and log
  std::wstring program;        // program name without ".exe" (only for window capture, otherwise empty)
  bool fallback = false;       // configured monitor missing → primary monitor
  bool hdr = false;            // monitor of the target is currently in HDR mode
  // monitor the target is on (for windows: the monitor with the largest overlap)
  HMONITOR HostMonitor() const;
};

struct MonitorInfo {
  HMONITOR handle;
  std::wstring deviceName;  // e.g. \\.\DISPLAY1
  RECT rect;
  bool primary;
  std::wstring id;  // device path, stays stable across reboots and replugging in a different order
  bool hdr = false;
};

// SDR white in scRGB units (1.0 = 80 nits); for HDR monitors according to the Windows brightness slider
float QuerySdrWhiteScale(HMONITOR monitor);
// true if the monitor runs in HDR mode
bool IsHdrMonitor(HMONITOR monitor);

struct WindowInfo {
  HWND handle;
  std::wstring title;
  std::wstring exeName;  // e.g. game.exe
};

// File name of the program file a window belongs to (e.g. "game.exe"); empty if it
// can't be determined (e.g. for protected processes).
std::wstring ExeNameOfWindow(HWND hwnd);
// Full path, e.g. "D:\Games\game.exe"; also without a handle to the program
std::wstring ExePathOfWindow(HWND hwnd);
// Whether a program with this file name is running, from the list of processes: without a handle to the program
bool IsProgramRunning(const std::wstring& path);
// Borderless or exclusive fullscreen: visible, no title bar, covers its monitor
bool CoversMonitor(HWND hwnd);
// "game.exe" → "game"
std::wstring ProgramNameFromExe(const std::wstring& exe);

// Primary monitor first, then in Windows order.
std::vector<MonitorInfo> EnumerateMonitors();
// Visible, capturable top-level windows.
std::vector<WindowInfo> EnumerateWindows();

// Visible area of a window; for minimized windows the size after restoring
int64_t WindowArea(HWND hwnd);

// Determines the target from the config; nullopt with the reason in `error` if not found or minimized.
std::optional<CaptureTarget> ResolveTarget(const CaptureConfig& cfg, std::string& error);

} // namespace wrenclip
