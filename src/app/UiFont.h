// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <windows.h>

namespace wrenclip {

// Font of the window (settings/App.xaml: UiFont) for overlay, notifications and tray menu. Onest comes with the program
// (res/wrenclip.rc) and is only registered for this process; if that fails, the font of Windows steps in.
inline const wchar_t* UiFontName() {
  static const bool own = [] {
    bool all = true;
    for (const wchar_t* name : {L"WRENCLIP_FONT", L"WRENCLIP_FONT_BOLD"}) {
      HRSRC info = FindResourceW(nullptr, name, MAKEINTRESOURCEW(10));  // 10 = RT_RCDATA
      HGLOBAL handle = info ? LoadResource(nullptr, info) : nullptr;
      void* data = handle ? LockResource(handle) : nullptr;
      DWORD count = 0;
      all = data && AddFontMemResourceEx(data, SizeofResource(nullptr, info), nullptr, &count) && count > 0 && all;
    }
    return all;
  }();
  return own ? L"Onest" : L"Segoe UI";
}

} // namespace wrenclip
