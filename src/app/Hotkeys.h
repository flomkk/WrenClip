// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <windows.h>

#include <optional>
#include <string>
#include <vector>

namespace wrenclip {

struct Hotkey {
  UINT modifiers = 0;  // MOD_ALT | MOD_CONTROL | MOD_SHIFT | MOD_WIN
  UINT vk = 0;
};

// Parses e.g. "Ctrl+Alt+F9", "Alt+Shift+R", "Win+PrintScreen". Case-insensitive.
std::optional<Hotkey> ParseHotkey(const std::string& text);

// Display in the chosen language: "Ctrl+Shift+Delete" → "Strg+Umschalt+Entf" or "Ctrl+Shift+Del". Only for display,
// it is always this notation that is saved and parsed.
std::wstring HotkeyDisplayText(const std::string& text);
// the same as individual keys, e.g. {"Strg", "Alt", "F9"}
std::vector<std::wstring> HotkeyDisplayKeys(const std::string& text);

enum class HotkeyAction : int { ToggleRecording = 1, SaveReplay = 2, ToggleReplay = 3, ToggleOverlay = 4, Screenshot = 5,
                               Region = 6, LastRegion = 7, ActiveWindow = 8 };

// Registers global hotkeys (RegisterHotKey) for a window. Events arrive as WM_HOTKEY
// with wParam = HotkeyAction. No keyboard hook → no load per key press.
class Hotkeys {
 public:
  explicit Hotkeys(HWND hwnd) : hwnd_(hwnd) {}
  ~Hotkeys() { UnregisterAll(); }
  Hotkeys(const Hotkeys&) = delete;
  Hotkeys& operator=(const Hotkeys&) = delete;

  // Returns an error message if the combination is invalid or already taken.
  std::optional<std::string> Register(HotkeyAction action, const std::string& text);
  void UnregisterAll();

 private:
  HWND hwnd_;
  std::vector<int> registered_;
};

} // namespace wrenclip
