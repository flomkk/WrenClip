// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <windows.h>

#include <functional>
#include <memory>
#include <string>
#include <vector>

#include "app/Festive.h"

namespace Gdiplus {
class Bitmap;
class Graphics;
class Rect;
}

namespace wrenclip {

// ClipSaving/ClipSaved: when saving a Replay clip (immediately on key press / finished writing)
// Update/SecurityUpdate: clickable, they lead to the "Updates" page
// SecurityUpdate stays the last kind: ToastSound.cpp counts with it
enum class ToastKind { Info, Recording, Saved, ReplayOn, ReplayOff, Error, ClipSaving, ClipSaved, Update, SecurityUpdate };

// Own notifications at the top left, instead of the Windows messages. They grow out of the left edge of the screen: first a
// short line in the color of the matter (accent = saved, red = running or error, green = update, gray = note), out of it a
// plain dark field with the logo and one sentence. A second line only where it is needed. They go back the same way; up to
// three are stacked. A normal, click-through window like the statistics overlay: never takes focus and does not interfere
// with any other program.
// Only update cards accept clicks: over each of them lies, for that time, a separate, almost
// invisible window, the notifications themselves stay click-through. At rest only a timer to the next expiry runs, without a notification none at all.
//
// Use only on the UI thread.
class Toast {
 public:
  Toast() = default;
  ~Toast() { Destroy(); }
  Toast(const Toast&) = delete;
  Toast& operator=(const Toast&) = delete;

  bool Create(HINSTANCE instance);
  void Destroy();
  void HideFromCapture(bool hide);

  // area = screen area, top = additional distance from the top (e.g. below the statistics bar)
  // text = second line, usually empty
  bool Show(ToastKind kind, const std::wstring& title, const std::wstring& text, const RECT& area, UINT dpi, int top);
  // Swaps kind, title and text of the visible ClipSaving card without growing again. false = none visible anymore
  bool Update(ToastKind kind, const std::wstring& title, const std::wstring& text);
  void SetClickHandler(std::function<void()> handler) { onClick_ = std::move(handler); }
  void DismissUpdates();  // push update cards out immediately (game or recording starts)
  // test image: the cards stacked as BMP (--toast-still), ms after they appeared
  struct Card {
    ToastKind kind;
    std::wstring title, text;
  };
  static int Still(const std::wstring& outFile, const std::vector<Card>& cards, festive::Season season = festive::Season::None, int ms = 2000);

 private:
  struct Item {
    ToastKind kind = ToastKind::Info;
    std::wstring title, text;
    ULONGLONG shown = 0, until = 0;  // start of growing out, start of going back
    ULONGLONG changed = 0;           // time of the last Update, 0 = none
    bool settled = false;            // stands still and is drawn that way
    festive::Season season = festive::Season::None;  // decoration, stays the same while the card is up
    bool lively = false;             // the decoration moves in
    int y = 0, height = 0;
    int width = 0, oldWidth = 0;     // full width, the one before the Update
    std::shared_ptr<Gdiplus::Bitmap> words, oldWords;  // predrawn text, the one before the Update
  };
  // how far a card has come out: line = height of the colored line, open = width of the field, words = logo and text (each 0..1)
  struct Motion {
    double line, open, words;
  };

  static LRESULT CALLBACK WndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp);
  void Tick();
  void Hold(Item& item, ULONGLONG now, ULONGLONG until);
  void Build(Item& item);
  static Motion MotionOf(const Item& item, ULONGLONG now);
  void DrawItem(Gdiplus::Graphics& g, const Item& item, ULONGLONG now) const;
  void DrawFestive(Gdiplus::Graphics& g, const Item& item, int width, ULONGLONG now) const;
  static ULONGLONG SparkOf(const Item& item);
  void Render(ULONGLONG now);
  static ULONGLONG StayOf(ToastKind kind);
  void Promote(ULONGLONG now);
  double PillValue(ULONGLONG now) const;
  void SetPill(bool on, ULONGLONG now);
  void BuildPill(int count);
  void DrawPill(Gdiplus::Graphics& g, ULONGLONG now);
  void ReleaseCanvas();
  static LRESULT CALLBACK ClickProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp);
  void PlaceClickArea(ULONGLONG now);
  void Click(int y);

  HWND hwnd_ = nullptr;
  HWND click_ = nullptr;  // click area over the update cards
  RECT clickBounds_{};
  std::vector<RECT> clickCards_;  // relative to clickBounds_
  std::function<void()> onClick_;
  ULONG_PTR gdiToken_ = 0;
  bool hidden_ = false;
  std::vector<Item> items_;
  std::vector<Item> pending_;  // waiting for a free slot among the at most three visible ones
  bool pillOn_ = false;        // the "+ n more" pill should be up
  ULONGLONG pillStart_ = 0;
  double pillFrom_ = 0;
  std::shared_ptr<Gdiplus::Bitmap> pill_, logo_;
  int pillCount_ = 0, pillY_ = 0;
  UINT pillDpi_ = 0;
  RECT area_{};
  UINT dpi_ = 96;
  int top_ = 0;
  UINT interval_ = 0;  // running animation tick; 0 = no tick
  ULONGLONG lastFrame_ = 0, longestGap_ = 0;  // for the log: does the motion run smoothly?
  int frames_ = 0;
  bool full_ = true;   // redraw everything instead of only the moved area
  COLORREF accent_ = 0;  // accent color the predrawn images were created with
  HDC canvas_ = nullptr;  // drawing surface in window size, exists only while something is visible
  HBITMAP dib_ = nullptr;
  HGDIOBJ oldBitmap_ = nullptr;
  void* bits_ = nullptr;
  SIZE size_{};
};

} // namespace wrenclip
