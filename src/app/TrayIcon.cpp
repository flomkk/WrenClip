// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "app/TrayIcon.h"

#include <algorithm>
#include <cmath>
#include <cstdint>
#include <vector>

#include "app/Theme.h"
#include "util/Log.h"
#include "util/Paths.h"

namespace wrenclip {

namespace {

// Deliberately uID instead of GUID: Windows binds a GUID to the exe path, which prevents creating the icon when
// the exe is moved (or with debug/release builds side by side).
constexpr UINT kTrayId = 1;

struct Rgb { uint8_t r, g, b; };

struct Pt { float x, y; };

// outline of the "look back" logo (small version) on a 64 grid, the same shape as in tools/logo.ps1
std::vector<Pt> BirdOutline() {
  std::vector<Pt> p = {{5, 11}, {12.5f, 11}, {19.5f, 32}, {38, 32}};
  constexpr float kPi = 3.14159265f;
  constexpr int kSteps = 12;
  for (int i = 0; i <= kSteps; ++i) {  // head
    const float a = kPi * i / kSteps;
    p.push_back({48.5f - 10.5f * std::cos(a), 23 - 10.5f * std::sin(a)});
  }
  for (int i = 0; i <= kSteps; ++i) {  // breast
    const float a = kPi / 2 * i / kSteps;
    p.push_back({36 + 23 * std::cos(a), 33 + 23 * std::sin(a)});
  }
  for (int i = 1; i <= kSteps; ++i) {  // belly down to the tail
    const float t = static_cast<float>(i) / kSteps, u = 1 - t;
    p.push_back({u * u * u * 36 + 3 * u * u * t * 19 + 3 * u * t * t * 11 + t * t * t * 9.2f,
                 u * u * u * 56 + 3 * u * u * t * 56 + 3 * u * t * t * 47 + t * t * t * 34});
  }
  return p;
}

// inside the area or at most 1 unit beside it (round corners)
bool Covers(const std::vector<Pt>& poly, float x, float y) {
  bool inside = false;
  for (size_t i = 0, j = poly.size() - 1; i < poly.size(); j = i++) {
    const Pt a = poly[j], b = poly[i];
    if ((a.y > y) != (b.y > y) && x < (b.x - a.x) * (y - a.y) / (b.y - a.y) + a.x) inside = !inside;
    const float dx = b.x - a.x, dy = b.y - a.y, len = dx * dx + dy * dy;
    const float t = len > 0 ? std::clamp(((x - a.x) * dx + (y - a.y) * dy) / len, 0.0f, 1.0f) : 0.0f;
    if (std::hypot(x - a.x - t * dx, y - a.y - t * dy) <= 1.0f) return true;
  }
  return inside;
}

// draws the logo antialiased and without a tile: body in the color of the state, beak set off
HICON MakeIcon(int size, Rgb body, Rgb beak) {
  BITMAPV5HEADER bi = {};
  bi.bV5Size = sizeof(bi);
  bi.bV5Width = size;
  bi.bV5Height = -size;  // top-down
  bi.bV5Planes = 1;
  bi.bV5BitCount = 32;
  bi.bV5Compression = BI_BITFIELDS;
  bi.bV5RedMask = 0x00FF0000;
  bi.bV5GreenMask = 0x0000FF00;
  bi.bV5BlueMask = 0x000000FF;
  bi.bV5AlphaMask = 0xFF000000;

  void* bits = nullptr;
  HDC dc = GetDC(nullptr);
  HBITMAP color = CreateDIBSection(dc, reinterpret_cast<BITMAPINFO*>(&bi), DIB_RGB_COLORS, &bits,
                                   nullptr, 0);
  ReleaseDC(nullptr, dc);
  if (!color) return nullptr;

  auto* px = static_cast<uint32_t*>(bits);
  const std::vector<Pt> bird = BirdOutline();
  const std::vector<Pt> bill = {{34, 16}, {23.5f, 23}, {34, 30}};
  constexpr int kSub = 6;               // sample points per direction and pixel
  const float unit = 58.0f / size;      // the bird is 56 units wide
  for (int y = 0; y < size; ++y) {
    for (int x = 0; x < size; ++x) {
      int nBody = 0, nBeak = 0;
      for (int s = 0; s < kSub * kSub; ++s) {
        const float ux = 3.0f + (x + (s % kSub + 0.5f) / kSub) * unit;
        const float uy = 4.5f + (y + (s / kSub + 0.5f) / kSub) * unit;
        if (Covers(bill, ux, uy)) ++nBeak;
        else if (std::hypot(ux - 47, uy - 23) > 4.6f && Covers(bird, ux, uy)) ++nBody;
      }
      // premultiplied alpha
      constexpr float kAll = kSub * kSub;
      const auto ch = [&](uint8_t a, uint8_t b) { return static_cast<uint32_t>((a * nBody + b * nBeak) / kAll + 0.5f); };
      px[y * size + x] = (ch(255, 255) << 24) | (ch(body.r, beak.r) << 16) | (ch(body.g, beak.g) << 8) | ch(body.b, beak.b);
    }
  }

  HBITMAP mask = CreateBitmap(size, size, 1, 1, nullptr);
  ICONINFO ii = {};
  ii.fIcon = TRUE;
  ii.hbmColor = color;
  ii.hbmMask = mask;
  HICON icon = CreateIconIndirect(&ii);
  DeleteObject(color);
  DeleteObject(mask);
  return icon;
}

} // namespace

HICON MakeLogoIcon(int size, COLORREF body, COLORREF beak) {
  const auto rgb = [](COLORREF c) { return Rgb{GetRValue(c), GetGValue(c), GetBValue(c)}; };
  return MakeIcon(size, rgb(body), rgb(beak));
}

TrayIcon::~TrayIcon() {
  Destroy();
  for (HICON& i : icons_)
    if (i) DestroyIcon(i), i = nullptr;
}

void TrayIcon::LoadIcons() {
  if (icons_[0]) return;
  UINT dpi = GetDpiForWindow(hwnd_);
  int size = GetSystemMetricsForDpi(SM_CXSMICON, dpi ? dpi : 96);
  // red = running; whether recording or only Replay buffer is told by tooltip and menu
  const auto rgb = [](COLORREF c) { return Rgb{GetRValue(c), GetGValue(c), GetBValue(c)}; };
  const Rgb live = rgb(theme::kLive), idle = rgb(theme::kMuted);
  const Rgb bill{0xFC, 0xAF, 0x17};
  icons_[static_cast<int>(TrayState::Idle)] = MakeIcon(size, idle, {112, 113, 120});
  icons_[static_cast<int>(TrayState::Replay)] = MakeIcon(size, live, bill);
  icons_[static_cast<int>(TrayState::Recording)] = MakeIcon(size, live, bill);
  icons_[static_cast<int>(TrayState::Error)] = MakeIcon(size, {241, 196, 15}, {168, 128, 0});
}

bool TrayIcon::GetScreenRect(RECT& rect) const {
  if (!hwnd_ || !added_) return false;
  NOTIFYICONIDENTIFIER id{};
  id.cbSize = sizeof(id);
  id.hWnd = hwnd_;
  id.uID = kTrayId;
  return SUCCEEDED(Shell_NotifyIconGetRect(&id, &rect)) && rect.right > rect.left;
}

NOTIFYICONDATAW TrayIcon::BaseData() const {
  NOTIFYICONDATAW nid = {};
  nid.cbSize = sizeof(nid);
  nid.hWnd = hwnd_;
  nid.uID = kTrayId;
  return nid;
}

bool TrayIcon::Create(HWND hwnd, UINT callbackMsg) {
  hwnd_ = hwnd;
  callbackMsg_ = callbackMsg;
  LoadIcons();

  NOTIFYICONDATAW nid = BaseData();
  nid.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP;
  nid.uCallbackMessage = callbackMsg_;
  nid.hIcon = icons_[static_cast<int>(state_)];
  wcsncpy_s(nid.szTip, tooltip_.c_str(), _TRUNCATE);

  if (!Shell_NotifyIconW(NIM_ADD, &nid)) {
    log::Error("Tray icon could not be created");
    return false;
  }
  nid.uVersion = NOTIFYICON_VERSION_4;
  Shell_NotifyIconW(NIM_SETVERSION, &nid);
  added_ = true;
  return true;
}

void TrayIcon::Recreate() {
  added_ = false;
  Create(hwnd_, callbackMsg_);
}

void TrayIcon::KeepVisible() {
  const std::wstring own = paths::OwnExe().wstring(), old = (paths::ExeDir() / L"wrenclip.exe").wstring();
  HKEY root = nullptr;
  if (RegOpenKeyExW(HKEY_CURRENT_USER, L"Control Panel\\NotifyIconSettings", 0, KEY_READ, &root) != ERROR_SUCCESS) return;  // Windows 10
  bool wasVisible = false;
  std::wstring entry;  // ours, as long as nothing has been chosen for it
  wchar_t name[128];
  for (DWORD i = 0, size = 128; RegEnumKeyExW(root, i, name, &size, nullptr, nullptr, nullptr, nullptr) == ERROR_SUCCESS; ++i, size = 128) {
    wchar_t path[1024] = {};
    DWORD bytes = sizeof(path), promoted = 0, length = sizeof(promoted);
    if (RegGetValueW(root, name, L"ExecutablePath", RRF_RT_REG_SZ, nullptr, path, &bytes) != ERROR_SUCCESS) continue;
    const bool chosen = RegGetValueW(root, name, L"IsPromoted", RRF_RT_REG_DWORD, nullptr, &promoted, &length) == ERROR_SUCCESS;
    if (_wcsicmp(path, old.c_str()) == 0 && promoted) wasVisible = true;
    if (_wcsicmp(path, own.c_str()) == 0 && !chosen) entry = name;
  }
  if (wasVisible && !entry.empty()) {
    const DWORD on = 1;
    if (RegSetKeyValueW(root, entry.c_str(), L"IsPromoted", REG_DWORD, &on, sizeof(on)) == ERROR_SUCCESS) log::Info("Tray icon stays visible");
  }
  RegCloseKey(root);
}

void TrayIcon::Destroy() {
  if (!added_) return;
  NOTIFYICONDATAW nid = BaseData();
  Shell_NotifyIconW(NIM_DELETE, &nid);
  added_ = false;
}

void TrayIcon::SetState(TrayState state, const std::wstring& tooltip) {
  state_ = state;
  tooltip_ = tooltip;
  if (!added_) return;
  NOTIFYICONDATAW nid = BaseData();
  nid.uFlags = NIF_ICON | NIF_TIP | NIF_SHOWTIP;
  nid.hIcon = icons_[static_cast<int>(state)];
  wcsncpy_s(nid.szTip, tooltip.c_str(), _TRUNCATE);
  Shell_NotifyIconW(NIM_MODIFY, &nid);
}

void TrayIcon::Notify(const std::wstring& title, const std::wstring& text, bool isError,
                      bool sound) {
  if (!added_) return;
  NOTIFYICONDATAW nid = BaseData();
  nid.uFlags = NIF_INFO;
  wcsncpy_s(nid.szInfoTitle, title.c_str(), _TRUNCATE);
  wcsncpy_s(nid.szInfo, text.c_str(), _TRUNCATE);
  nid.dwInfoFlags = (isError ? NIIF_WARNING : NIIF_INFO) | NIIF_RESPECT_QUIET_TIME;
  if (!sound) nid.dwInfoFlags |= NIIF_NOSOUND;
  Shell_NotifyIconW(NIM_MODIFY, &nid);
}

} // namespace wrenclip
