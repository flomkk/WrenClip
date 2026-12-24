// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "app/IconFont.h"

#include <algorithm>
#include <cwchar>
using std::max;  // gdiplus.h uses min/max although NOMINMAX is set
using std::min;
#include <objidl.h>
#include <gdiplus.h>

#include "util/Log.h"

namespace wrenclip::icons {

namespace {

constexpr wchar_t kResource[] = L"WRENCLIP_ICONS";
constexpr wchar_t kName[] = L"WrenClip Icons";

// "Segoe Fluent Icons" is missing on Windows 10
const wchar_t* SystemFace() {
  return Gdiplus::FontFamily(L"Segoe Fluent Icons").IsAvailable() ? L"Segoe Fluent Icons" : L"Segoe MDL2 Assets";
}

struct Loaded {
  Gdiplus::PrivateFontCollection collection;
  Gdiplus::FontFamily family;
  Gdiplus::FontFamily* fallback = nullptr;
  bool gdi = false, gdiPlus = false;

  Loaded() {
    HRSRC info = FindResourceW(nullptr, kResource, MAKEINTRESOURCEW(10));  // 10 = RT_RCDATA
    HGLOBAL handle = info ? LoadResource(nullptr, info) : nullptr;
    void* data = handle ? LockResource(handle) : nullptr;
    const DWORD size = info ? SizeofResource(nullptr, info) : 0;
    if (data && size) {
      DWORD count = 0;
      gdi = AddFontMemResourceEx(data, size, nullptr, &count) != nullptr && count > 0;
      INT found = 0;
      gdiPlus = collection.AddMemoryFont(data, static_cast<INT>(size)) == Gdiplus::Ok &&
                collection.GetFamilies(1, &family, &found) == Gdiplus::Ok && found == 1;
    }
    if (!gdiPlus) fallback = new Gdiplus::FontFamily(SystemFace());
    if (!gdi || !gdiPlus) log::Warn("Icons: own icon font could not be loaded, using the Windows icon font");
  }
};

// Once and deliberately never released: banner and menu use the font until the program ends. Its own
// GdiplusStartup keeps GDI+ open as long as the font collection lives.
Loaded& Get() {
  static Loaded* loaded = [] {
    ULONG_PTR token = 0;
    Gdiplus::GdiplusStartupInput input;
    Gdiplus::GdiplusStartup(&token, &input, nullptr);
    return new Loaded();
  }();
  return *loaded;
}

} // namespace

const wchar_t* GdiFace() { return Get().gdi ? kName : SystemFace(); }

const Gdiplus::FontFamily& Family() {
  Loaded& loaded = Get();
  return loaded.gdiPlus ? loaded.family : *loaded.fallback;
}

} // namespace wrenclip::icons
