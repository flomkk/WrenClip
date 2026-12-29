// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <windows.h>

#include <functional>
#include <memory>
#include <string>
#include <vector>

#include "app/Festive.h"
#include "util/Picture.h"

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

// Own notifications at the top left in the app's design, instead of the Windows messages. They all look like the
// cards of the UI: on the left a colored tile with an icon (red = running, accent = saved, green = update, gray = info,
// dark red = error), next to it title and text. Clips and recordings show a small picture of it on the right; while a
// clip is being written, it fills with color. A normal,
// click-through window like the statistics overlay: never takes focus and does not interfere with any other program.
// They slide in from the left monitor edge and back there; up to
// three are stacked. Only update cards accept clicks: over each of them lies, for that time, a separate, almost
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
  // value = time on the right in the card, e.g. "10:00"; empty = none. picture = space for an image, SetPicture delivers it later
  bool Show(ToastKind kind, const std::wstring& title, const std::wstring& text, const std::wstring& value, const RECT& area, UINT dpi, int top,
            bool picture = false);
  // image for all cards still waiting for one; nullptr = none is coming, the space is dropped
  void SetPicture(const std::shared_ptr<const Picture>& picture);
  // where the ClipSaving card takes its progress (0..1) from
  void SetProgressSource(std::function<double()> source) { progressSource_ = std::move(source); }
  // Swaps kind, title and text of the visible ClipSaving card without sliding in again. false = none visible anymore
  bool Update(ToastKind kind, const std::wstring& title, const std::wstring& text);
  void SetClickHandler(std::function<void()> handler) { onClick_ = std::move(handler); }
  void DismissUpdates();  // push update cards out immediately (game or recording starts)
  // test image: the cards stacked in resting position as BMP (--toast-still)
  struct Card {
    ToastKind kind;
    std::wstring title, text, value;
    double progress = -1;  // from 0: with image, colored this far
  };
  static int Still(const std::wstring& outFile, const std::vector<Card>& cards, const std::wstring& pictureFile,
                   festive::Season season = festive::Season::None);

 private:
  struct Item {
    ToastKind kind = ToastKind::Info;
    bool withPicture = false;                 // has space for an image on the right
    std::shared_ptr<const Picture> picture;   // null = not there yet
    ULONGLONG pictured = 0;                   // since when it is there (fades in)
    double progress = 1, progressFrom = 1;    // colored part of the image; From = state at Update
    int percent = 0;                          // number in the text while saving
    ULONGLONG counted = 0;                    // when it was last drawn
    std::wstring title, text, value;
    ULONGLONG shown = 0, until = 0;  // start of sliding in, start of sliding out
    ULONGLONG changed = 0;           // time of the last Update, 0 = none
    bool settled = false;            // stands still and is drawn that way
    festive::Season season = festive::Season::None;  // decoration, stays the same while the card is up
    bool lively = false;             // the decoration moves in
    int y = 0, width = 0, height = 0;
    std::shared_ptr<Gdiplus::Bitmap> sheet, face, oldFace;  // shadow, card, card before the Update
    std::shared_ptr<Gdiplus::Bitmap> colored, dimmed;      // image in color and dark gray, in target size
  };

  static LRESULT CALLBACK WndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp);
  void Tick();
  void Hold(Item& item, ULONGLONG now, ULONGLONG until);
  void Build(Item& item);
  void BuildPicture(Item& item);
  void Advance(Item& item, ULONGLONG now);
  Gdiplus::Rect PictureOf(const Item& item) const;
  static int ShiftOf(const Item& item, ULONGLONG now);
  void DrawShadow(Gdiplus::Graphics& g, const Item& item, ULONGLONG now);
  void DrawItem(Gdiplus::Graphics& g, Item& item, ULONGLONG now);
  void DrawFestive(Gdiplus::Graphics& g, const Item& item, int x, ULONGLONG now) const;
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
  std::function<double()> progressSource_;
  ULONG_PTR gdiToken_ = 0;
  bool hidden_ = false;
  std::vector<Item> items_;
  std::vector<Item> pending_;  // waiting for a free slot among the at most three visible ones
  bool pillOn_ = false;        // the "+ n more" pill should be up
  ULONGLONG pillStart_ = 0;
  double pillFrom_ = 0;
  std::shared_ptr<Gdiplus::Bitmap> pill_;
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
