// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <windows.h>

#include <cstdint>
#include <functional>
#include <memory>
#include <string>

#include "config/Config.h"

namespace wrenclip {

// test image with sample values (--overlay-still). state: replay | record | idle | warm | hot; background: BMP or empty.
int RunOverlayStill(const OverlayConfig& config, const std::wstring& outFile, const std::wstring& state,
                    const std::wstring& background);

// Snapshot of the pipeline values that the overlay shows. Supplied by the app on the UI thread on every
// update (once per second, only while the overlay is visible).
struct OverlayInfo {
  bool hasSession = false;        // capture session is running (otherwise there are no dropped frames)
  uint64_t framesLost = 0;        // cumulative since session start: frames skipped by the pipeline
  bool recording = false;
  int recordingSeconds = 0;
  bool replayActive = false;
  int replayBufferedSeconds = 0;
  int replaySeconds = 0;
  bool waitingForGame = false;    // source "game", but none is running
  std::string saveHotkey;         // hotkey for saving a clip (e.g. "Ctrl+Alt+F10")
};

// Statistics overlay at the top or bottom screen edge, click-through, in three styles (OverlayConfig::style:
// card, bar, text only). It appears while a fullscreen game (or a borderless
// fullscreen window) is visible, even if another program has focus, or permanently if OverlayConfig::alwaysShow is set.
//
// Resources: when idle (no game) a timer checks the foreground window every 2 s, nothing more.
// While visible it measures and redraws once per second. With
// OverlayConfig::hideFromCapture the overlay does not appear in the videos.
//
// Use only on the UI thread.
class Overlay {
 public:
  using InfoProvider = std::function<OverlayInfo()>;

  Overlay();
  ~Overlay();
  Overlay(const Overlay&) = delete;
  Overlay& operator=(const Overlay&) = delete;

  bool Create(HINSTANCE instance, InfoProvider provider);
  void Destroy();
  // applies changed settings (enable/disable, position, scope)
  void UpdateConfig(const OverlayConfig& config);
  // hides the overlay via hotkey or shows it again (runtime only; the "enabled" setting stays untouched)
  void ToggleHidden();
  // security vulnerability in PawnIO: do not query the processor temperature and release the sensor service
  void SetCpuPaused(bool paused);
  // monitor of the running fullscreen game; false if none is visible
  bool GameArea(RECT& area, UINT& dpi);
  // distance of the bottom edge of the visible overlay from the (top) edge in pixels, 0 if hidden
  int Bottom() const;

 private:
  struct Impl;
  std::unique_ptr<Impl> impl_;
};

} // namespace wrenclip
