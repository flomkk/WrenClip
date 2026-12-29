// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <windows.h>
#include <shellapi.h>

#include <string>

namespace wrenclip {

// the logo without a tile as an icon with transparent background; the caller releases it with DestroyIcon
HICON MakeLogoIcon(int size, COLORREF body, COLORREF beak);

enum class TrayState { Idle, Replay, Recording, Error };

// Tray icon with status icons drawn at runtime (no image files needed).
// Notifications go through NIF_INFO → on Windows 10/11 as a small toast message.
class TrayIcon {
 public:
  TrayIcon() = default;
  ~TrayIcon();
  TrayIcon(const TrayIcon&) = delete;
  TrayIcon& operator=(const TrayIcon&) = delete;

  // callbackMsg receives the mouse/keyboard events in lParam (NOTIFYICON_VERSION_4).
  bool Create(HWND hwnd, UINT callbackMsg);
  // Create again after an Explorer restart (message "TaskbarCreated").
  void Recreate();
  // Windows remembers per program file whether the icon is always visible. Takes that over from the recorder's old
  // file name (up to 0.6.29). Call a little later: Windows only creates its entry after the icon is there.
  static void KeepVisible();
  void Destroy();

  // Screen rectangle of the tray icon (for the fixed position of the menu); false if it cannot be determined.
  bool GetScreenRect(RECT& rect) const;

  void SetState(TrayState state, const std::wstring& tooltip);
  void Notify(const std::wstring& title, const std::wstring& text, bool isError = false,
              bool sound = false);

 private:
  void LoadIcons();
  NOTIFYICONDATAW BaseData() const;

  HWND hwnd_ = nullptr;
  UINT callbackMsg_ = 0;
  bool added_ = false;
  TrayState state_ = TrayState::Idle;
  std::wstring tooltip_ = L"WrenClip";
  HICON icons_[4] = {};
};

} // namespace wrenclip
