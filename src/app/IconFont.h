// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <windows.h>

namespace Gdiplus {
class FontFamily;
}

namespace wrenclip::icons {

// The own filled icon font "WrenClip Icons" (same code points as Segoe Fluent Icons) is stored as RCDATA
// in the exe (res/wrenclip.rc) and is loaded from memory for this process only: nothing is installed or
// written to disk. If it is missing, both functions return the Windows icon font.

// font name for CreateFontW
const wchar_t* GdiFace();

// font family for GDI+; GDI+ must be started
const Gdiplus::FontFamily& Family();

} // namespace wrenclip::icons
