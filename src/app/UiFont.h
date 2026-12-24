// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <windows.h>

namespace wrenclip {

// Font of the window (settings/App.xaml: UiFont, DisplayFont) for notifications and tray menu. It does not exist on
// Windows 10, GDI would then pick any.
inline const wchar_t* UiFontName(bool display = false) {
  static const bool variable = [] {
    const HDC dc = CreateCompatibleDC(nullptr);
    LOGFONTW want{};
    want.lfCharSet = DEFAULT_CHARSET;
    wcscpy_s(want.lfFaceName, L"Segoe UI Variable Text");
    bool found = false;
    EnumFontFamiliesExW(dc, &want, [](const LOGFONTW*, const TEXTMETRICW*, DWORD, LPARAM out) { *reinterpret_cast<bool*>(out) = true; return 0; },
                        reinterpret_cast<LPARAM>(&found), 0);
    DeleteDC(dc);
    return found;
  }();
  return !variable ? L"Segoe UI" : display ? L"Segoe UI Variable Display" : L"Segoe UI Variable Text";
}

} // namespace wrenclip
