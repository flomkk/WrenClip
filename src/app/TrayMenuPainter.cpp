// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "app/TrayMenuPainter.h"

#include <algorithm>
using std::max;  // gdiplus.h uses min/max although NOMINMAX is set
using std::min;
#include <objidl.h>
#include <gdiplus.h>
#include <commctrl.h>
#include <dwmapi.h>

#include "app/IconFont.h"
#include "app/Theme.h"
#include "app/TrayIcon.h"
#include "app/UiFont.h"

namespace wrenclip {

namespace {

// colors of the app's design system (see app/Theme.h)
using theme::kDanger;
using theme::kMuted;
using theme::kOnAccent;
using theme::kText;
constexpr COLORREF kBackground = theme::kShell;
constexpr COLORREF kSheet = theme::kGround;
constexpr COLORREF kFrame = theme::kEdge;  // line around the whole menu
constexpr COLORREF kStroke = theme::kLine;
constexpr COLORREF kHover = theme::kRow;
constexpr COLORREF kFaint = RGB(0x6E, 0x6F, 0x75);
constexpr COLORREF kGlyphDisabled = RGB(0x5A, 0x5B, 0x61);
constexpr COLORREF kDangerHover = RGB(0x3A, 0x23, 0x27);  // DangerSoftBrush on the content surface
constexpr COLORREF kSwitchOff = RGB(0x50, 0x51, 0x57), kSwitchOffHover = RGB(0x5E, 0x5F, 0x65);
constexpr wchar_t kRecordGlyph = 0xE7C8;  // "Start recording": red dot like the record button in the main window

constexpr wchar_t kStopGlyph = 0xE71A;

constexpr int kSheetInset = 4;   // frame between menu edge and content surface
constexpr int kSheetPad = 6;     // distance of the entries from the edge of the content surface
constexpr int kSheetRadius = 10;
constexpr int kRowLeft = kSheetInset + kSheetPad;
constexpr int kIconCenter = kRowLeft + 21;  // center of the icon column
constexpr int kTextLeft = kRowLeft + 42;    // left edge of the labels, as in the menus of the window
constexpr int kTextRight = kRowLeft + 14;
constexpr int kLogoSize = 28;
// keys as in the settings (HotkeyBox.ShowCaps), only smaller so they fit into the row
constexpr int kKeyHeight = 24, kKeyMinWidth = 27, kKeyPad = 8, kKeyGap = 4, kKeyRadius = 6, kKeyEdge = 2;
constexpr COLORREF kKeyFace = RGB(0x48, 0x4A, 0x52);  // SurfaceRaisedBrush
constexpr COLORREF kKeyShade = RGB(0x10, 0x11, 0x13);  // bottom edge; darker than in the settings because the surface is darker too

// pulse as in the Replay panel of the gallery (MainWindow.Shell.cs, UpdatePulse)
constexpr int kDotRadius = 6;
constexpr ULONGLONG kPulseMs = 1700;
constexpr double kPulseScale = 2.4, kPulseAlpha = 0.7;
constexpr UINT_PTR kPulseTimer = 0x5743;

constexpr int kSwitchWidth = 36, kSwitchHeight = 20, kSwitchKnob = 14;

// GDI+ is needed for the antialiased hover area and is started once per process.
struct GdiPlusSession {
  ULONG_PTR token = 0;
  GdiPlusSession() {
    Gdiplus::GdiplusStartupInput input;
    Gdiplus::GdiplusStartup(&token, &input, nullptr);
  }
  ~GdiPlusSession() {
    if (token) Gdiplus::GdiplusShutdown(token);
  }
};

void EnsureGdiPlus() {
  static GdiPlusSession session;
  (void)session;
}

// Dark frame theme for menus of this process. There is no documented interface for this;
// the same entry points are used as in other dark Windows programs (uxtheme,
// ordinal 135 = SetPreferredAppMode, 136 = FlushMenuThemes). If they are missing, the frame stays light, and
// everything else works unchanged.
void EnableDarkMenus() {
  static bool done = false;
  if (done) return;
  done = true;
  HMODULE uxtheme = LoadLibraryExW(L"uxtheme.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
  if (!uxtheme) return;
  using SetPreferredAppModeFn = int(WINAPI*)(int);
  using FlushMenuThemesFn = void(WINAPI*)();
  void* setModeAddress = reinterpret_cast<void*>(GetProcAddress(uxtheme, MAKEINTRESOURCEA(135)));
  void* flushAddress = reinterpret_cast<void*>(GetProcAddress(uxtheme, MAKEINTRESOURCEA(136)));
  auto setMode = reinterpret_cast<SetPreferredAppModeFn>(setModeAddress);
  auto flush = reinterpret_cast<FlushMenuThemesFn>(flushAddress);
  if (setMode) setMode(2);  // 2 = ForceDark
  if (flush) flush();
}

Gdiplus::Color ToColor(COLORREF c) { return Gdiplus::Color(255, GetRValue(c), GetGValue(c), GetBValue(c)); }

void FillRoundRect(HDC dc, const RECT& r, int radius, COLORREF color) {
  Gdiplus::Graphics g(dc);
  g.SetSmoothingMode(Gdiplus::SmoothingModeAntiAlias);
  g.SetPixelOffsetMode(Gdiplus::PixelOffsetModeHalf);  // otherwise the straight edges lie between two pixels
  const Gdiplus::REAL x = static_cast<Gdiplus::REAL>(r.left), y = static_cast<Gdiplus::REAL>(r.top);
  const Gdiplus::REAL w = static_cast<Gdiplus::REAL>(r.right - r.left), h = static_cast<Gdiplus::REAL>(r.bottom - r.top);
  const Gdiplus::REAL d = static_cast<Gdiplus::REAL>(radius * 2);
  Gdiplus::GraphicsPath path;
  path.AddArc(x, y, d, d, 180, 90);
  path.AddArc(x + w - d, y, d, d, 270, 90);
  path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
  path.AddArc(x, y + h - d, d, d, 90, 90);
  path.CloseFigure();
  Gdiplus::SolidBrush brush(ToColor(color));
  g.FillPath(&brush, &path);
}

void FillDot(HDC dc, int centerX, int centerY, int radius, COLORREF color) {
  Gdiplus::Graphics g(dc);
  g.SetSmoothingMode(Gdiplus::SmoothingModeAntiAlias);
  g.SetPixelOffsetMode(Gdiplus::PixelOffsetModeHalf);
  Gdiplus::SolidBrush brush(ToColor(color));
  g.FillEllipse(&brush, static_cast<Gdiplus::REAL>(centerX - radius), static_cast<Gdiplus::REAL>(centerY - radius),
                static_cast<Gdiplus::REAL>(radius * 2), static_cast<Gdiplus::REAL>(radius * 2));
}

// Windows draws its own light frame around every menu. Here it is painted over with the menu background;
// from Windows 11 on the window manager takes care of the fine outline and the round corners.
void PaintMenuFrame(HWND menu, HDC dc, bool ownLine) {
  RECT window{}, client{};
  GetWindowRect(menu, &window);
  GetClientRect(menu, &client);
  MapWindowPoints(menu, nullptr, reinterpret_cast<POINT*>(&client), 2);
  OffsetRect(&client, -window.left, -window.top);
  OffsetRect(&window, -window.left, -window.top);
  const int saved = SaveDC(dc);
  ExcludeClipRect(dc, client.left, client.top, client.right, client.bottom);
  HBRUSH back = CreateSolidBrush(kBackground);
  FillRect(dc, &window, back);
  DeleteObject(back);
  if (ownLine) {
    HBRUSH line = CreateSolidBrush(kFrame);
    FrameRect(dc, &window, line);
    DeleteObject(line);
  }
  RestoreDC(dc, saved);
}

COLORREF Mix(COLORREF back, COLORREF front, double part) {
  const auto mix = [part](int b, int f) { return static_cast<int>(b + (f - b) * part + 0.5); };
  return RGB(mix(GetRValue(back), GetRValue(front)), mix(GetGValue(back), GetGValue(front)), mix(GetBValue(back), GetBValue(front)));
}

constexpr UINT_PTR kMenuSubclass = 1;
HWND g_menuWindow = nullptr;  // open menu window (UI thread only)
TrayMenuPainter* g_painter = nullptr;

// Round corners and outline from the window manager (from Windows 11); false: the line has to be drawn ourselves.
bool StyleMenuFrame(HWND hwnd) {
  constexpr DWORD kCornerPreference = 33, kBorderColor = 34;
  const int round = 2;
  const COLORREF color = kFrame;
  return SUCCEEDED(DwmSetWindowAttribute(hwnd, kCornerPreference, &round, sizeof(round))) &&
         SUCCEEDED(DwmSetWindowAttribute(hwnd, kBorderColor, &color, sizeof(color)));
}

LRESULT CALLBACK MenuWindowProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp, UINT_PTR id, DWORD_PTR) {
  static bool ownLine = true;  // there is always only one tray menu open
  // only here, not already at creation: before that the window manager does not know the window yet
  if (msg == WM_WINDOWPOSCHANGING || msg == WM_SHOWWINDOW) ownLine = !StyleMenuFrame(hwnd);
  if (msg == WM_NCDESTROY) {
    RemoveWindowSubclass(hwnd, &MenuWindowProc, id);
    if (g_menuWindow == hwnd) g_menuWindow = nullptr;
  }
  const LRESULT result = DefSubclassProc(hwnd, msg, wp, lp);
  if (msg == WM_NCPAINT) {
    if (HDC dc = GetWindowDC(hwnd)) {
      PaintMenuFrame(hwnd, dc, ownLine);
      ReleaseDC(hwnd, dc);
    }
  } else if (msg == WM_PRINT && (lp & PRF_NONCLIENT)) {
    PaintMenuFrame(hwnd, reinterpret_cast<HDC>(wp), ownLine);
  }
  return result;
}

// Catches the menu window at creation (class "#32768"), that is before it is visible for the first time.
LRESULT CALLBACK MenuHook(int code, WPARAM wp, LPARAM lp) {
  if (code == HCBT_CREATEWND) {
    HWND hwnd = reinterpret_cast<HWND>(wp);
    wchar_t name[16] = {};
    if (GetClassNameW(hwnd, name, 16) > 0 && wcscmp(name, L"#32768") == 0) {
      SetWindowSubclass(hwnd, &MenuWindowProc, kMenuSubclass, 0);
      g_menuWindow = hwnd;
    }
  }
  return CallNextHookEx(nullptr, code, wp, lp);
}

// Sees every message of the menu loop before Windows.
LRESULT CALLBACK MenuFilterHook(int code, WPARAM wp, LPARAM lp) {
  if (code == MSGF_MENU && g_painter && g_painter->FilterMenuMessage(*reinterpret_cast<const MSG*>(lp))) return 1;
  return CallNextHookEx(nullptr, code, wp, lp);
}

} // namespace

TrayMenuPainter::TrayMenuPainter(HWND owner) : owner_(owner) {
  EnsureGdiPlus();
  EnableDarkMenus();
  g_painter = this;
  hook_ = SetWindowsHookExW(WH_CBT, &MenuHook, nullptr, GetCurrentThreadId());
  filterHook_ = SetWindowsHookExW(WH_MSGFILTER, &MenuFilterHook, nullptr, GetCurrentThreadId());
  const UINT dpi = owner ? GetDpiForWindow(owner) : 0;
  dpi_ = dpi > 0 ? static_cast<int>(dpi) : 96;
  hintFont_ = CreateFontW(-Px(12), 0, 0, 0, FW_NORMAL, FALSE, FALSE, FALSE, DEFAULT_CHARSET, OUT_DEFAULT_PRECIS,
                          CLIP_DEFAULT_PRECIS, CLEARTYPE_QUALITY, DEFAULT_PITCH, UiFontName());
  const wchar_t* const iconFace = icons::GdiFace();
  logo_ = MakeLogoIcon(Px(kLogoSize), kText, theme::Accent());
  statusFont_ = CreateFontW(-Px(15), 0, 0, 0, FW_SEMIBOLD, FALSE, FALSE, FALSE, DEFAULT_CHARSET,
                            OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS, CLEARTYPE_QUALITY, DEFAULT_PITCH, UiFontName(true));
  textFont_ = CreateFontW(-Px(13), 0, 0, 0, FW_NORMAL, FALSE, FALSE, FALSE, DEFAULT_CHARSET,
                          OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS, CLEARTYPE_QUALITY, DEFAULT_PITCH, UiFontName());
  iconFont_ = CreateFontW(-Px(14), 0, 0, 0, FW_NORMAL, FALSE, FALSE, FALSE, DEFAULT_CHARSET,
                          OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS, CLEARTYPE_QUALITY, DEFAULT_PITCH, iconFace);
  keyFont_ = CreateFontW(-Px(12), 0, 0, 0, FW_SEMIBOLD, FALSE, FALSE, FALSE, DEFAULT_CHARSET, OUT_DEFAULT_PRECIS,
                         CLIP_DEFAULT_PRECIS, CLEARTYPE_QUALITY, DEFAULT_PITCH, UiFontName());
  background_ = CreateSolidBrush(kBackground);
  BOOL animations = TRUE;
  SystemParametersInfoW(SPI_GETCLIENTAREAANIMATION, 0, &animations, 0);
  pulse_ = animations && owner_;
  opened_ = GetTickCount64();
  if (pulse_) SetTimer(owner_, kPulseTimer, 30, &TrayMenuPainter::OnPulse);
}

TrayMenuPainter::~TrayMenuPainter() {
  if (g_painter == this) g_painter = nullptr;
  if (pulse_) KillTimer(owner_, kPulseTimer);
  if (keyFont_) DeleteObject(keyFont_);
  if (filterHook_) UnhookWindowsHookEx(filterHook_);
  if (hook_) UnhookWindowsHookEx(hook_);
  if (textFont_) DeleteObject(textFont_);
  if (statusFont_) DeleteObject(statusFont_);
  if (iconFont_) DeleteObject(iconFont_);
  if (hintFont_) DeleteObject(hintFont_);
  if (logo_) DestroyIcon(logo_);
  if (background_) DeleteObject(background_);
}

void TrayMenuPainter::Add(HMENU menu, TrayMenuEntry entry) {
  items_.push_back(std::move(entry));
  const TrayMenuEntry* e = &items_.back();
  MENUITEMINFOW info{};
  info.cbSize = sizeof(info);
  info.fMask = MIIM_FTYPE | MIIM_ID | MIIM_STATE | MIIM_DATA;
  // status row and separators are not selectable, the arrow keys skip them
  info.fType = MFT_OWNERDRAW | (e->kind == TrayMenuEntry::Kind::Command ? 0u : MFT_SEPARATOR);
  const bool selectable = e->kind == TrayMenuEntry::Kind::Command && e->enabled;
  info.fState = selectable ? MFS_ENABLED : MFS_DISABLED;
  info.wID = e->id;
  info.dwItemData = reinterpret_cast<ULONG_PTR>(e);
  InsertMenuItemW(menu, static_cast<UINT>(GetMenuItemCount(menu)), TRUE, &info);
}

void TrayMenuPainter::Finish(HMENU menu) {
  // background behind the entries and no reserved space for check marks (we draw those ourselves)
  MENUINFO info{};
  info.cbSize = sizeof(info);
  info.fMask = MIM_BACKGROUND | MIM_STYLE | MIM_APPLYTOSUBMENUS;
  info.dwStyle = MNS_NOCHECK;
  info.hbrBack = background_;
  SetMenuInfo(menu, &info);
  menu_ = menu;
}

void TrayMenuPainter::Update(HMENU menu, const std::vector<TrayMenuEntry>& entries) {
  if (entries.size() != items_.size()) return;
  for (size_t i = 0; i < entries.size(); ++i) {
    items_[i] = entries[i];
    if (entries[i].kind == TrayMenuEntry::Kind::Command)
      EnableMenuItem(menu, static_cast<UINT>(i), MF_BYPOSITION | (entries[i].enabled ? MF_ENABLED : MF_GRAYED));
  }
  if (g_menuWindow) InvalidateRect(g_menuWindow, nullptr, FALSE);
}

bool TrayMenuPainter::FilterMenuMessage(const MSG& msg) {
  if (!menu_ || !onKeepOpenCommand) return false;
  const auto keepOpen = [this](int position) {
    return position >= 0 && position < static_cast<int>(items_.size()) && items_[static_cast<size_t>(position)].keepOpen &&
           items_[static_cast<size_t>(position)].enabled;
  };
  if (msg.message == WM_KEYDOWN && (msg.wParam == VK_RETURN || msg.wParam == VK_SPACE)) {
    for (int i = 0; i < GetMenuItemCount(menu_); ++i) {
      if (!(GetMenuState(menu_, static_cast<UINT>(i), MF_BYPOSITION) & MF_HILITE) || !keepOpen(i)) continue;
      if (!(msg.lParam & (1 << 30))) onKeepOpenCommand(items_[static_cast<size_t>(i)].id);  // not while a button is held
      return true;
    }
    return false;
  }
  const bool down = msg.message == WM_LBUTTONDOWN || msg.message == WM_LBUTTONDBLCLK || msg.message == WM_RBUTTONDOWN || msg.message == WM_RBUTTONDBLCLK;
  const bool up = msg.message == WM_LBUTTONUP || msg.message == WM_RBUTTONUP;
  if (!down && !up) return false;
  const int position = MenuItemFromPoint(nullptr, menu_, msg.pt);
  if (!keepOpen(position)) {
    pressed_ = 0;
    return false;
  }
  const UINT id = items_[static_cast<size_t>(position)].id;
  if (down) pressed_ = id;
  else if (pressed_ == id) {
    pressed_ = 0;
    onKeepOpenCommand(id);
  }
  return true;
}

bool TrayMenuPainter::OnMeasure(MEASUREITEMSTRUCT* measure) {
  if (!measure || measure->CtlType != ODT_MENU) return false;
  const auto* e = reinterpret_cast<const TrayMenuEntry*>(measure->itemData);
  if (!e) return false;

  if (e->kind == TrayMenuEntry::Kind::Separator || e->kind == TrayMenuEntry::Kind::SheetEnd) {
    measure->itemWidth = 1;
    measure->itemHeight = static_cast<UINT>(Px(e->kind == TrayMenuEntry::Kind::Separator ? 13 : kSheetPad + kSheetInset));
    return true;
  }

  HDC dc = GetDC(owner_);
  HGDIOBJ previous = SelectObject(dc, textFont_);
  SIZE text{};
  const std::wstring& widest = e->widest.empty() ? e->text : e->widest;
  GetTextExtentPoint32W(dc, widest.c_str(), static_cast<int>(widest.size()), &text);
  SelectObject(dc, keyFont_);
  int keys = 0;
  for (const std::wstring& key : e->keys) keys += KeyWidth(dc, key) + Px(kKeyGap);
  SelectObject(dc, previous);
  ReleaseDC(owner_, dc);

  const int hintWidth = e->checkable ? Px(kSwitchWidth + 24) : e->keys.empty() ? 0 : keys + Px(24);
  const int width = Px(kTextLeft) + text.cx + hintWidth + Px(kTextRight);
  const bool status = e->kind == TrayMenuEntry::Kind::Status;
  const bool first = items_.size() > 1 && e == &items_[1];  // the content surface starts above this
  measure->itemWidth = static_cast<UINT>(max(width, Px(296)));  // Windows adds the margin
  measure->itemHeight = static_cast<UINT>(Px(status ? 62 : first ? 34 + kSheetPad : 34));
  return true;
}

bool TrayMenuPainter::OnDraw(DRAWITEMSTRUCT* draw) {
  if (!draw || draw->CtlType != ODT_MENU) return false;
  const auto* e = reinterpret_cast<const TrayMenuEntry*>(draw->itemData);
  if (!e) return false;
  const RECT& at = draw->rcItem;
  const RECT rc{0, 0, at.right - at.left, at.bottom - at.top};
  const bool selected = e->kind == TrayMenuEntry::Kind::Command && e->enabled && (draw->itemState & (ODS_SELECTED | ODS_HOTLIGHT)) != 0;
  // compose in memory first: during a running recording the open menu is redrawn every second and would otherwise flicker
  HDC memory = CreateCompatibleDC(draw->hDC);
  HBITMAP canvas = memory ? CreateCompatibleBitmap(draw->hDC, rc.right, rc.bottom) : nullptr;
  if (canvas) {
    const HGDIOBJ previous = SelectObject(memory, canvas);
    DrawEntry(memory, rc, *e, selected);
    GdiFlush();
    BitBlt(draw->hDC, at.left, at.top, rc.right, rc.bottom, memory, 0, 0, SRCCOPY);
    SelectObject(memory, previous);
    DeleteObject(canvas);
  }
  if (memory) DeleteDC(memory);
  return true;
}

int TrayMenuPainter::KeyWidth(HDC dc, const std::wstring& key) const {
  SIZE size{};
  GetTextExtentPoint32W(dc, key.c_str(), static_cast<int>(key.size()), &size);
  return max(static_cast<int>(size.cx) + 2 * Px(kKeyPad), Px(kKeyMinWidth));
}

void TrayMenuPainter::DrawDot(HDC dc, int centerX, int centerY, COLORREF color) const {
  if (color != theme::kLive) {
    FillDot(dc, centerX, centerY, Px(kDotRadius), color);
    FillDot(dc, centerX, centerY, Px(kDotRadius) - max(1, Px(2)), kBackground);
    return;
  }
  if (pulse_) {
    const double t = static_cast<double>((GetTickCount64() - opened_) % kPulseMs) / kPulseMs;
    const double eased = 1 - (1 - t) * (1 - t) * (1 - t);  // Motion.Out
    const auto radius = static_cast<Gdiplus::REAL>(Px(kDotRadius) * (1 + (kPulseScale - 1) * eased));
    Gdiplus::Graphics g(dc);
    g.SetSmoothingMode(Gdiplus::SmoothingModeAntiAlias);
    g.SetPixelOffsetMode(Gdiplus::PixelOffsetModeHalf);
    const Gdiplus::SolidBrush ring(ToColor(Mix(kBackground, color, kPulseAlpha * (1 - eased))));
    g.FillEllipse(&ring, static_cast<Gdiplus::REAL>(centerX) - radius, static_cast<Gdiplus::REAL>(centerY) - radius, radius * 2, radius * 2);
  }
  FillDot(dc, centerX, centerY, Px(kDotRadius), color);
}

// Redraws only the dot, not the menu: this runs about 30 times per second while it is open
void CALLBACK TrayMenuPainter::OnPulse(HWND, UINT, UINT_PTR, DWORD) {
  TrayMenuPainter* const p = g_painter;
  RECT item{};
  if (!p || !g_menuWindow || !IsWindowVisible(g_menuWindow) || p->items_.empty() || p->items_[0].dot != theme::kLive) return;
  if (!GetMenuItemRect(nullptr, p->menu_, 0, &item)) return;
  MapWindowPoints(nullptr, g_menuWindow, reinterpret_cast<POINT*>(&item), 2);
  const int half = p->Px(kDotRadius) * 5 / 2 + 1;  // space for the largest ring
  const int x = item.right - p->Px(kTextRight + kDotRadius), y = (item.top + item.bottom) / 2;
  const RECT area{0, 0, half * 2, half * 2};
  HDC window = GetDC(g_menuWindow);
  HDC memory = CreateCompatibleDC(window);
  if (HBITMAP canvas = CreateCompatibleBitmap(window, area.right, area.bottom)) {
    const HGDIOBJ previous = SelectObject(memory, canvas);
    FillRect(memory, &area, p->background_);
    p->DrawDot(memory, half, half, p->items_[0].dot);
    GdiFlush();
    BitBlt(window, x - half, y - half, area.right, area.bottom, memory, 0, 0, SRCCOPY);
    SelectObject(memory, previous);
    DeleteObject(canvas);
  }
  DeleteDC(memory);
  ReleaseDC(g_menuWindow, window);
}

// The part of the content surface behind this entry. Only the first and the last have round corners, otherwise the shape extends
// beyond the entry and is cut off by the edge of the image.
void TrayMenuPainter::DrawSheet(HDC dc, const RECT& rc, const TrayMenuEntry& e) {
  const int over = Px(kSheetRadius) * 2;
  RECT sheet{rc.left + Px(kSheetInset), rc.top - over, rc.right - Px(kSheetInset), rc.bottom + over};
  if (items_.size() > 1 && &e == &items_[1]) sheet.top = rc.top;
  if (e.kind == TrayMenuEntry::Kind::SheetEnd) sheet.bottom = rc.bottom - Px(kSheetInset);
  // the radius is larger than the end piece: the rounding already starts in the last command
  if (items_.size() > 1 && &e == &items_[items_.size() - 2]) sheet.bottom = rc.bottom + Px(kSheetPad);
  FillRoundRect(dc, sheet, Px(kSheetRadius), kSheet);
}

void TrayMenuPainter::DrawEntry(HDC dc, const RECT& rc, const TrayMenuEntry& e, bool selected) {
  FillRect(dc, &rc, background_);
  SetBkMode(dc, TRANSPARENT);
  auto drawText = [&](const std::wstring& text, HFONT font, COLORREF color, RECT box, UINT flags) {
    HGDIOBJ previous = SelectObject(dc, font);
    SetTextColor(dc, color);
    DrawTextW(dc, text.c_str(), -1, &box, DT_SINGLELINE | DT_NOPREFIX | flags);
    SelectObject(dc, previous);
  };

  if (e.kind == TrayMenuEntry::Kind::Status) {
    // head like the title bar of the window: logo and state on the frame, on the right the dot (running) or an empty ring
    const int middle = (rc.top + rc.bottom) / 2, size = Px(kLogoSize);
    if (logo_) DrawIconEx(dc, rc.left + Px(kIconCenter) - size / 2, middle - size / 2, logo_, size, size, 0, nullptr, DI_NORMAL);
    const int dot = rc.right - Px(kTextRight + kDotRadius);
    DrawDot(dc, dot, middle, e.dot);
    const RECT box{rc.left + Px(kTextLeft), rc.top, dot - Px(16), rc.bottom};  // flush with the commands
    drawText(e.text, statusFont_, kText, RECT{box.left, box.top, box.right, middle + Px(2)}, DT_BOTTOM | DT_LEFT | DT_END_ELLIPSIS);
    drawText(e.detail, hintFont_, kMuted, RECT{box.left, middle + Px(3), box.right, box.bottom}, DT_TOP | DT_LEFT | DT_END_ELLIPSIS);
    return;
  }

  DrawSheet(dc, rc, e);
  if (e.kind == TrayMenuEntry::Kind::SheetEnd) return;
  if (e.kind == TrayMenuEntry::Kind::Separator) {
    const int y = (rc.top + rc.bottom) / 2;
    const RECT line{rc.left + Px(kRowLeft + 8), y, rc.right - Px(kRowLeft + 8), y + 1};
    HBRUSH brush = CreateSolidBrush(kStroke);
    FillRect(dc, &line, brush);
    DeleteObject(brush);
    return;
  }

  RECT row{rc.left + Px(kRowLeft), rc.top, rc.right - Px(kRowLeft), rc.bottom};
  if (items_.size() > 1 && &e == &items_[1]) row.top += Px(kSheetPad);
  const int middle = (row.top + row.bottom) / 2;
  const COLORREF back = !selected ? kSheet : e.danger ? kDangerHover : kHover;
  if (selected) {
    FillRoundRect(dc, row, Px(8), back);
    const RECT bar{row.left, middle - Px(8), row.left + Px(3), middle + Px(8)};
    FillRoundRect(dc, bar, max(1, Px(1)), e.danger ? kDanger : theme::Accent());
  }

  const int iconX = rc.left + Px(kIconCenter);
  if (e.glyph == kRecordGlyph && e.enabled) {
    // dot in the ring as in the "Recording" banner
    FillDot(dc, iconX, middle, Px(7), theme::kLive);
    FillDot(dc, iconX, middle, Px(7) - max(1, Px(1)), back);
    FillDot(dc, iconX, middle, Px(4), theme::kLive);
  } else if (e.glyph != 0) {
    const COLORREF color = !e.enabled ? kGlyphDisabled : e.danger ? kDanger : e.glyph == kStopGlyph ? theme::kLive : selected ? theme::Accent() : kMuted;
    drawText(std::wstring(1, e.glyph), iconFont_, color, RECT{iconX - Px(10), row.top, iconX + Px(10), row.bottom}, DT_VCENTER | DT_CENTER);
  }

  // label on the left, hotkey or switch on the right
  RECT text{rc.left + Px(kTextLeft), row.top, rc.right - Px(kTextRight), row.bottom};
  if (e.checkable) {
    const RECT track{text.right - Px(kSwitchWidth), middle - Px(kSwitchHeight) / 2, text.right, middle - Px(kSwitchHeight) / 2 + Px(kSwitchHeight)};
    FillRoundRect(dc, track, Px(kSwitchHeight) / 2, e.checked ? theme::Accent() : selected ? kSwitchOffHover : kSwitchOff);
    const int knob = Px(kSwitchKnob) / 2, edge = Px(kSwitchHeight) / 2;
    FillDot(dc, e.checked ? track.right - edge : track.left + edge, middle, knob, e.checked ? kOnAccent : RGB(0xFF, 0xFF, 0xFF));
    text.right = track.left - Px(12);
  } else if (!e.keys.empty()) {
    const double part = e.enabled ? 1 : 0.45;  // like disabled entries in the window
    const int top = middle - Px(kKeyHeight) / 2;
    int right = text.right;
    for (auto key = e.keys.rbegin(); key != e.keys.rend(); ++key) {
      const HGDIOBJ previous = SelectObject(dc, keyFont_);
      const int width = KeyWidth(dc, *key);
      SelectObject(dc, previous);
      const RECT cap{right - width, top, right, top + Px(kKeyHeight)};
      const RECT face{cap.left, cap.top, cap.right, cap.bottom - Px(kKeyEdge)};
      FillRoundRect(dc, cap, Px(kKeyRadius), Mix(back, kKeyShade, part));
      FillRoundRect(dc, face, Px(kKeyRadius), Mix(back, kKeyFace, part));
      drawText(*key, keyFont_, Mix(back, kText, part), face, DT_VCENTER | DT_CENTER);
      right = cap.left - Px(kKeyGap);
    }
    text.right = right - Px(8);
  }
  drawText(e.text, textFont_, !e.enabled ? kFaint : e.danger && !selected ? kDanger : kText, text, DT_VCENTER | DT_LEFT | DT_END_ELLIPSIS);
}

namespace {

struct StillJob {
  TrayMenuPainter* painter = nullptr;
  std::wstring file;
  int downs = 0;
  int result = 1;
};

bool SaveMenuPicture(HWND window, const std::wstring& file) {
  RECT rc{};
  if (!window || !GetWindowRect(window, &rc)) return false;
  const int width = rc.right - rc.left, height = rc.bottom - rc.top;
  BITMAPINFO info{};
  info.bmiHeader = {sizeof(BITMAPINFOHEADER), width, -height, 1, 32, BI_RGB};
  void* bits = nullptr;
  HDC dc = CreateCompatibleDC(nullptr);
  HBITMAP canvas = CreateDIBSection(dc, &info, DIB_RGB_COLORS, &bits, nullptr, 0);
  bool ok = false;
  if (canvas) {
    const HGDIOBJ previous = SelectObject(dc, canvas);
    // from the screen and only the area of the menu: PrintWindow sometimes returns a half-drawn image for menus
    HDC screen = GetDC(nullptr);
    BitBlt(dc, 0, 0, width, height, screen, rc.left, rc.top, SRCCOPY);
    ReleaseDC(nullptr, screen);
    GdiFlush();
    const DWORD size = static_cast<DWORD>(width) * height * 4;
    BITMAPFILEHEADER head{};
    head.bfType = 0x4D42;
    head.bfOffBits = sizeof(head) + sizeof(BITMAPINFOHEADER);
    head.bfSize = head.bfOffBits + size;
    HANDLE out = CreateFileW(file.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    DWORD written = 0;
    ok = out != INVALID_HANDLE_VALUE && WriteFile(out, &head, sizeof(head), &written, nullptr) &&
         WriteFile(out, &info.bmiHeader, sizeof(BITMAPINFOHEADER), &written, nullptr) && WriteFile(out, bits, size, &written, nullptr);
    if (out != INVALID_HANDLE_VALUE) CloseHandle(out);
    SelectObject(dc, previous);
    DeleteObject(canvas);
  }
  DeleteDC(dc);
  return ok;
}

LRESULT CALLBACK StillProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp) {
  auto* job = reinterpret_cast<StillJob*>(GetWindowLongPtrW(hwnd, GWLP_USERDATA));
  if (job && msg == WM_MEASUREITEM && job->painter->OnMeasure(reinterpret_cast<MEASUREITEMSTRUCT*>(lp))) return TRUE;
  if (job && msg == WM_DRAWITEM && job->painter->OnDraw(reinterpret_cast<DRAWITEMSTRUCT*>(lp))) return TRUE;
  if (job && msg == WM_TIMER) {
    if (job->downs > 0) {
      --job->downs;
      PostMessageW(hwnd, WM_KEYDOWN, VK_DOWN, 0);
    } else {
      KillTimer(hwnd, 1);
      job->result = SaveMenuPicture(g_menuWindow, job->file) ? 0 : 1;
      EndMenu();
    }
    return 0;
  }
  return DefWindowProcW(hwnd, msg, wp, lp);
}

} // namespace

int TrayMenuPainter::Still(const std::wstring& outFile, const std::vector<TrayMenuEntry>& entries, int downs) {
  WNDCLASSW wc{};
  wc.lpfnWndProc = &StillProc;
  wc.hInstance = GetModuleHandleW(nullptr);
  wc.lpszClassName = L"WrenClipMenuStill";
  RegisterClassW(&wc);
  HWND owner = CreateWindowExW(WS_EX_TOOLWINDOW, wc.lpszClassName, L"", WS_POPUP, 0, 0, 1, 1, nullptr, nullptr, wc.hInstance, nullptr);
  if (!owner) return 1;
  StillJob job;
  job.file = outFile;
  job.downs = downs;
  HMENU menu = CreatePopupMenu();
  {
    TrayMenuPainter painter(owner);
    for (const TrayMenuEntry& entry : entries) painter.Add(menu, entry);
    painter.Finish(menu);
    job.painter = &painter;
    SetWindowLongPtrW(owner, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(&job));
    SetTimer(owner, 1, 80, nullptr);
    TrackPopupMenuEx(menu, TPM_RETURNCMD | TPM_NOANIMATION | TPM_LEFTALIGN | TPM_TOPALIGN, 40, 40, owner, nullptr);
    SetWindowLongPtrW(owner, GWLP_USERDATA, 0);
  }
  DestroyMenu(menu);
  DestroyWindow(owner);
  return job.result;
}

} // namespace wrenclip
