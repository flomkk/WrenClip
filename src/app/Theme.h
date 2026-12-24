// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <windows.h>

#include <atomic>
#include <cmath>
#include <string>

// Shared colors of banner, overlay and tray menu (see settings/App.xaml). The surfaces are neutral gray,
// only the accent color is selectable (general.accentColor) and is therefore read when drawing, never stored.
namespace wrenclip::theme {

inline constexpr COLORREF kShell = RGB(0x0B, 0x0C, 0x0D);   // frame around the content (FrameBrush)
inline constexpr COLORREF kGround = RGB(0x1C, 0x1D, 0x20);  // window background (BgBrush)
inline constexpr COLORREF kCard = RGB(0x29, 0x2A, 0x2F);    // card (PanelBrush)
inline constexpr COLORREF kEdge = RGB(0x3E, 0x40, 0x48);    // edge of floating surfaces (CardEdgeBrush)
inline constexpr COLORREF kLine = RGB(0x38, 0x3A, 0x40);    // separator (StrokeBrush)
inline constexpr COLORREF kRow = RGB(0x38, 0x3A, 0x41);     // row under the mouse, key (ControlBrush)
inline constexpr COLORREF kText = RGB(0xF4, 0xF4, 0xF5);
inline constexpr COLORREF kMuted = RGB(0xB4, 0xB5, 0xBB);
inline constexpr COLORREF kLive = RGB(0xFF, 0x5F, 0x54);    // running: recording or Replay
inline constexpr COLORREF kLiveFill = RGB(0xD9, 0x2D, 0x35);  // red surface with white icon (LiveBrush)
inline constexpr COLORREF kDangerFill = RGB(0x45, 0x23, 0x26);  // dark red surface for errors, so it does not look like a recording
inline constexpr COLORREF kUpdateFill = RGB(0x2F, 0xA8, 0x5C);  // green surface: an update is there
inline constexpr COLORREF kDanger = RGB(0xF0, 0x63, 0x6A);  // errors and danger
inline constexpr COLORREF kOnAccent = RGB(0x17, 0x12, 0x0A);  // on the accent color (OnAccentBrush)
inline constexpr COLORREF kDefaultAccent = RGB(0xFC, 0xAF, 0x17);

inline std::atomic<COLORREF> g_accent{kDefaultAccent};

inline COLORREF Accent() { return g_accent.load(std::memory_order_relaxed); }

inline COLORREF Lighten(COLORREF c, double part) {
  const auto mix = [part](int v) { return static_cast<int>(std::lround(v + (255 - v) * part)); };
  return RGB(mix(GetRValue(c)), mix(GetGValue(c)), mix(GetBValue(c)));
}

// light accent (18 % white)
inline COLORREF AccentLight() { return Lighten(Accent(), 0.18); }

// brightens until the color has at least 4.5:1 contrast on the dark background (like Accent.Readable in the UI)
inline COLORREF Readable(COLORREF c) {
  const auto luminance = [](COLORREF color) {
    const auto linear = [](int v) {
      const double x = v / 255.0;
      return x <= 0.04045 ? x / 12.92 : std::pow((x + 0.055) / 1.055, 2.4);
    };
    return 0.2126 * linear(GetRValue(color)) + 0.7152 * linear(GetGValue(color)) + 0.0722 * linear(GetBValue(color));
  };
  const double ground = luminance(kGround) + 0.05;
  for (int i = 0; i < 30 && (luminance(c) + 0.05) / ground < 4.5; ++i) c = Lighten(c, 0.1);
  return c;
}

// "#RRGGBB"; anything else gives the default color
inline void SetAccent(const std::string& hex) {
  COLORREF color = kDefaultAccent;
  if (hex.size() == 7 && hex[0] == '#' && hex.find_first_not_of("0123456789abcdefABCDEF", 1) == std::string::npos) {
    const unsigned long rgb = std::stoul(hex.substr(1), nullptr, 16);
    color = RGB((rgb >> 16) & 0xFF, (rgb >> 8) & 0xFF, rgb & 0xFF);
  }
  g_accent.store(Readable(color), std::memory_order_relaxed);
}

} // namespace wrenclip::theme
