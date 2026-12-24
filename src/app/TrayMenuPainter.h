// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <windows.h>

#include <deque>
#include <functional>
#include <string>
#include <vector>

namespace wrenclip {

// An entry of the tray menu.
struct TrayMenuEntry {
  enum class Kind { Command, Status, Separator, SheetEnd };  // SheetEnd: end of the content surface, the last entry
  Kind kind = Kind::Command;
  UINT id = 0;
  std::wstring text;
  std::wstring detail;   // Status: second, smaller line, e.g. "Last 1:35 available"
  std::vector<std::wstring> keys;  // hotkey on the right, one field per key as in the settings, e.g. "Strg", "Alt", "F9"
  wchar_t glyph = 0;     // icon from the own font "WrenClip Icons", see app/IconFont.h (0 = none)
  bool enabled = true;
  bool checkable = false;  // switch on the right, as in the settings
  bool checked = false;    // switch on: accent color
  bool danger = false;     // red text (e.g. "Exit")
  COLORREF dot = 0;        // status: theme::kLive = filled dot in red, otherwise an empty ring in this color
  bool keepOpen = false;   // selecting runs the command without closing the menu
  std::wstring widest;     // longest label the entry can take while the menu is open
};

// Draws the tray menu like the window: dark frame with logo and state as head, inside it the lighter content surface with the
// commands, rounded hover area, accent color, own icons and switches. The menu stays a normal Windows menu: keyboard, focus, closing and positioning
// are handled by Windows, only the look of the entries comes from here ("owner-draw").
//
// Flow: create painter → Add() per entry → Finish(menu) → TrackPopupMenuEx. The window that owns
// the menu forwards WM_MEASUREITEM and WM_DRAWITEM to OnMeasure/OnDraw. The painter must
// live as long as the menu is shown (the entries are stored here).
class TrayMenuPainter {
 public:
  explicit TrayMenuPainter(HWND owner);
  ~TrayMenuPainter();
  TrayMenuPainter(const TrayMenuPainter&) = delete;
  TrayMenuPainter& operator=(const TrayMenuPainter&) = delete;

  void Add(HMENU menu, TrayMenuEntry entry);
  void Finish(HMENU menu);

  // Applies changed labels and check marks while the menu is open (same number and order as with Add).
  void Update(HMENU menu, const std::vector<TrayMenuEntry>& entries);

  // Called for entries with keepOpen instead of closing.
  std::function<void(UINT id)> onKeepOpenCommand;

  // From the menu's message loop; true = message is handled, Windows does not get it.
  bool FilterMenuMessage(const MSG& msg);

  // Return true if the message concerned an entry of this menu (then answer with TRUE).
  bool OnMeasure(MEASUREITEMSTRUCT* measure);
  bool OnDraw(DRAWITEMSTRUCT* draw);

  // Test image (--menu-still): opens the menu briefly, moves down entries with the arrow key and saves it as BMP
  static int Still(const std::wstring& outFile, const std::vector<TrayMenuEntry>& entries, int downs);

 private:
  int Px(int value) const { return MulDiv(value, dpi_, 96); }
  void DrawEntry(HDC dc, const RECT& rc, const TrayMenuEntry& e, bool selected);
  void DrawSheet(HDC dc, const RECT& rc, const TrayMenuEntry& e);
  void DrawDot(HDC dc, int centerX, int centerY, COLORREF color) const;  // state dot including pulse
  int KeyWidth(HDC dc, const std::wstring& key) const;
  static void CALLBACK OnPulse(HWND, UINT, UINT_PTR, DWORD);

  HWND owner_;
  HMENU menu_ = nullptr;
  UINT pressed_ = 0;  // entry on which the mouse button was pressed
  HHOOK filterHook_ = nullptr;
  HHOOK hook_ = nullptr;  // styles the frame of the menu window while the painter lives
  int dpi_ = 96;
  HFONT textFont_ = nullptr;
  HFONT statusFont_ = nullptr;  // heading of the status row (semibold)
  HFONT iconFont_ = nullptr;
  HFONT hintFont_ = nullptr;   // detail line
  HFONT keyFont_ = nullptr;    // keys
  ULONGLONG opened_ = 0;       // start of the pulsing
  bool pulse_ = false;         // off if Windows should not show animations
  HICON logo_ = nullptr;
  HBRUSH background_ = nullptr;
  std::deque<TrayMenuEntry> items_;  // deque: addresses stay stable when appending
};

} // namespace wrenclip
