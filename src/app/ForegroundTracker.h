// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <windows.h>

#include <functional>
#include <string>
#include <utility>
#include <vector>

namespace wrenclip {

// Remembers which program was last in the foreground – for the file name placeholder
// {programm} with monitor capture (with window capture the program is fixed anyway).
//
// Why not simply ask GetForegroundWindow() when saving? When clicking the
// tray menu, focus is briefly on the taskbar or on WrenClip itself, not on the
// game. So every focus change is noted event-driven (SetWinEventHook, no
// polling, no load when idle); taskbar, Start menu and WrenClip are skipped.
//
// Use only on the UI thread (the hook callbacks arrive through its message loop).
class ForegroundTracker {
 public:
  ForegroundTracker() = default;
  ~ForegroundTracker() { Stop(); }
  ForegroundTracker(const ForegroundTracker&) = delete;
  ForegroundTracker& operator=(const ForegroundTracker&) = delete;

  void Start();
  void Stop();

  // On every focus change, on the UI thread. Must not throw or do anything long.
  void SetListener(std::function<void()> listener) { listener_ = std::move(listener); }

  // Program name without ".exe" (e.g. "Cyberpunk2077"); empty if none is known yet.
  std::wstring Current();

  // For the game detection, most likely first: the window in front, then the last one that filled a monitor and still does
  // (Discord on the second monitor does not take the game away). monitor: only programs on it, nullptr = all.
  std::vector<std::wstring> Seen(HMONITOR monitor);

 private:
  static void CALLBACK OnForegroundChanged(HWINEVENTHOOK hook, DWORD event, HWND hwnd,
                                           LONG idObject, LONG idChild, DWORD thread, DWORD time);
  void Remember(HWND hwnd);

  HWINEVENTHOOK hook_ = nullptr;
  std::wstring last_;
  HWND lastWindow_ = nullptr;
  HWND lastFullscreen_ = nullptr;
  std::function<void()> listener_;
};

} // namespace wrenclip
