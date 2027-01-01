// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "app/Overlay.h"

#include <algorithm>
using std::max;  // gdiplus.h uses min/max although NOMINMAX is set
using std::min;
#include <objidl.h>
#include <gdiplus.h>
#include <pdh.h>
#include <pdhmsg.h>
#include <dwmapi.h>

#include <array>
#include <chrono>
#include <cmath>
#include <cwctype>
#include <format>
#include <fstream>
#include <map>
#include <memory>
#include <string>
#include <unordered_map>
#include <vector>

#include "app/Hotkeys.h"
#include "app/Temperatures.h"
#include "app/Theme.h"
#include "app/UiFont.h"
#include "capture/CaptureTarget.h"
#include "util/Lang.h"
#include "util/Log.h"
#include "util/Strings.h"

namespace wrenclip {

namespace {

constexpr wchar_t kOverlayClass[] = L"WrenClipOverlayWindow";
constexpr UINT_PTR kTimerTick = 1;
constexpr UINT kIntervalHiddenMs = 2000;  // no game: check only rarely
constexpr UINT kIntervalVisibleMs = 1000; // game active: measure and draw
constexpr UINT_PTR kTimerMotion = 2;
constexpr UINT kMotionFrameMs = 10;       // Windows rounds to about 16 ms
constexpr double kMotionMs = 500;         // this long bars and numbers glide to the new reading

// colors of the app's design system (see app/Theme.h)
using theme::kDanger;
using theme::kMuted;
using theme::kText;
constexpr COLORREF kField = RGB(0x10, 0x10, 0x10);  // surface, as in the notifications (Toast.cpp)
constexpr COLORREF kHot = RGB(0xFF, 0x45, 0x3A);    // too hot or too busy

// from these temperatures on a value is fully red
constexpr double kCpuHot = 90, kGpuHot = 85, kDriveHot = 75;
constexpr double kWarmUp = 8;  // the color begins to turn this many degrees earlier

Gdiplus::Color ToColor(COLORREF c, int alpha) {
  return Gdiplus::Color(static_cast<BYTE>(alpha), GetRValue(c), GetGValue(c), GetBValue(c));
}

// 95 → "1:35", 3725 → "1:02:05"
std::wstring FormatDuration(int totalSeconds) {
  totalSeconds = std::max(totalSeconds, 0);
  const int h = totalSeconds / 3600, m = totalSeconds / 60 % 60, s = totalSeconds % 60;
  return h > 0 ? std::format(L"{}:{:02}:{:02}", h, m, s) : std::format(L"{}:{:02}", m, s);
}

// windows that are never a game (desktop, taskbar, Start menu …)
bool IsShellWindow(HWND hwnd) {
  static const wchar_t* const kShellClasses[] = {
      L"Shell_TrayWnd", L"Shell_SecondaryTrayWnd", L"Progman", L"WorkerW",
      L"NotifyIconOverflowWindow", L"TopLevelWindowForOverflowXamlIsland",
      L"XamlExplorerHostIslandWindow"};
  wchar_t cls[128] = {};
  GetClassNameW(hwnd, cls, static_cast<int>(std::size(cls)));
  for (const wchar_t* shell : kShellClasses)
    if (wcscmp(cls, shell) == 0) return true;
  return false;
}

bool IsIgnoredExe(std::wstring exe) {
  std::transform(exe.begin(), exe.end(), exe.begin(),
                 [](wchar_t c) { return static_cast<wchar_t>(std::towlower(c)); });
  const bool isWrenClip = exe.rfind(L"wrenclip", 0) == 0;
  if (isWrenClip) return true;
  static const wchar_t* const kIgnored[] = {
      L"explorer.exe", L"searchhost.exe", L"searchui.exe", L"startmenuexperiencehost.exe",
      L"shellexperiencehost.exe", L"lockapp.exe", L"textinputhost.exe"};
  for (const wchar_t* name : kIgnored)
    if (exe == name) return true;
  return false;
}

// Load of the GPU's 3D engine via the Windows performance counters (as in Task Manager).
// Returns -1 if the counters are not available (older drivers/WDDM). Is only opened
// while the overlay is visible.
class GpuLoad {
 public:
  ~GpuLoad() { Close(); }

  double Sample() {
    if (unavailable_) return -1;
    if (!query_) {
      const bool opened = PdhOpenQueryW(nullptr, 0, &query_) == ERROR_SUCCESS;
      const bool added = opened && PdhAddEnglishCounterW(query_, L"\\GPU Engine(*)\\Utilization Percentage",
                                                         0, &counter_) == ERROR_SUCCESS;
      if (!added) {
        Close();
        unavailable_ = true;
        return -1;
      }
      PdhCollectQueryData(query_);  // first value only as the basis for the difference
      return -1;
    }
    if (PdhCollectQueryData(query_) != ERROR_SUCCESS) return -1;

    DWORD size = 0, count = 0;
    const PDH_STATUS probe =
        PdhGetFormattedCounterArrayW(counter_, PDH_FMT_DOUBLE, &size, &count, nullptr);
    if (probe != static_cast<PDH_STATUS>(PDH_MORE_DATA) || size == 0) return -1;
    std::vector<BYTE> buffer(size);
    auto* items = reinterpret_cast<PDH_FMT_COUNTERVALUE_ITEM_W*>(buffer.data());
    if (PdhGetFormattedCounterArrayW(counter_, PDH_FMT_DOUBLE, &size, &count, items) != ERROR_SUCCESS)
      return -1;

    // Instance name: pid_123_luid_0x0_0xABCD_phys_0_eng_0_engtype_3D. Per engine (luid…eng_N)
    // all processes are added up; the total load is the busiest 3D engine.
    std::map<std::wstring, double> perEngine;
    for (DWORD i = 0; i < count; ++i) {
      const std::wstring name = items[i].szName ? items[i].szName : L"";
      const bool is3d = name.find(L"engtype_3D") != std::wstring::npos;
      const size_t keyStart = name.find(L"luid_");
      const bool usable = is3d && keyStart != std::wstring::npos;
      if (usable) perEngine[name.substr(keyStart)] += items[i].FmtValue.doubleValue;
    }
    double load = 0;
    for (const auto& entry : perEngine) load = std::max(load, entry.second);
    return std::min(load, 100.0);
  }

  void Close() {
    if (query_) PdhCloseQuery(query_);
    query_ = nullptr;
    counter_ = nullptr;
  }

 private:
  PDH_HQUERY query_ = nullptr;
  PDH_HCOUNTER counter_ = nullptr;
  bool unavailable_ = false;
};

// ── Data ─────────────────────────────────────────────────────────────────────
// What is shown, independent of the style; drawing happens in the three functions below.

// number with a small, muted unit ("23" + "%")
struct Value {
  std::wstring number, unit;
  COLORREF color = kText;
  bool empty() const { return number.empty(); }
};

enum RowId { kRowCpu, kRowGpu, kRowRam, kRowDrive, kRowDrops };

// loads of the last minute (0 … 1, one per second), the newest one last; for the curve instead of the bar
class History {
 public:
  static constexpr size_t kSize = 62;  // one minute and the one that is just being pushed out on the left
  void Add(float load) {
    if (count_ == kSize) std::move(values_.begin() + 1, values_.end(), values_.begin());
    else ++count_;
    values_[count_ - 1] = load;
  }
  size_t size() const { return count_; }
  float operator[](size_t i) const { return values_[i]; }

 private:
  std::array<float, kSize> values_{};
  size_t count_ = 0;
};

struct Histories {
  History cpu, gpu, ram;
  double slide = 1;  // 0 … 1: how far the newest value has come in on the right
};

struct Row {
  RowId id = kRowCpu;
  std::wstring name;
  float load = -1;          // 0 … 1 for the bar of the card, < 0 = no bar
  Value first, second;      // load column and temperature/GB column respectively
  float heat = 0;           // 0 … 1: how critical load or temperature are; name, bar and curve turn red with it
  const History* history = nullptr;  // curve instead of the bar
};

struct Model {
  std::vector<Row> rows;
  bool hasStatus = false;
  bool recording = false;
  COLORREF dot = kMuted;
  std::wstring statusName;
  Value status;
  std::wstring key;         // hotkey for saving a clip
  double slide = 1;         // of the curves, see Histories
  bool empty() const { return rows.empty() && !hasStatus && key.empty(); }
};

// readings of one tick, -1 = not available
struct Readings {
  double cpu = -1, gpu = -1, gpuTemp = -1, driveTemp = -1, ramUsedGb = -1, ramTotalGb = 0, cpuTemp = -1;
};

double Eased(double t) { return 1 - std::pow(1 - std::clamp(t, 0.0, 1.0), 3); }

// Intermediate state on the way from from to to, t = 0 … 1. The colors follow the readings and therefore glide with them.
Readings Between(const Readings& from, const Readings& to, double t) {
  const double eased = Eased(t);
  auto mix = [&](double a, double b) { return a < 0 || b < 0 ? b : a + (b - a) * eased; };  // -1 = no value: do not glide
  Readings r = to;
  r.cpu = mix(from.cpu, to.cpu);
  r.gpu = mix(from.gpu, to.gpu);
  r.ramUsedGb = mix(from.ramUsedGb, to.ramUsedGb);
  r.cpuTemp = mix(from.cpuTemp, to.cpuTemp);
  r.gpuTemp = mix(from.gpuTemp, to.gpuTemp);
  r.driveTemp = mix(from.driveTemp, to.driveTemp);
  return r;
}

// Is the motion worth it? A small fluctuation would be barely a pixel and only costs computing time.
bool WorthMoving(const Readings& from, const Readings& to) {
  auto moves = [](double a, double b, double least) { return a >= 0 && b >= 0 && std::abs(b - a) >= least; };
  // a temperature only where its color changes
  auto warms = [&](double a, double b, double hot) { return moves(a, b, 1) && std::max(a, b) > hot - kWarmUp; };
  return moves(from.cpu, to.cpu, 2) || moves(from.gpu, to.gpu, 2) || moves(from.ramUsedGb, to.ramUsedGb, to.ramTotalGb / 50) ||
         warms(from.cpuTemp, to.cpuTemp, kCpuHot) || warms(from.gpuTemp, to.gpuTemp, kGpuHot) || warms(from.driveTemp, to.driveTemp, kDriveHot);
}

float Ramp(double value, double from, double to) {
  const double x = std::clamp((value - from) / (to - from), 0.0, 1.0);
  return static_cast<float>(x * x * (3 - 2 * x));
}

// critical load: from 80 % the color softly turns into red, from 95 % it is fully red
constexpr double kBusyFrom = 0.80, kBusy = 0.95;
float LoadHeat(double load) { return Ramp(load, kBusyFrom, kBusy); }
float TempHeat(double celsius, double hot) { return celsius < 0 ? 0 : Ramp(celsius, hot - kWarmUp, hot); }

COLORREF Heated(COLORREF normal, double heat) {
  auto mix = [&](int shift) {
    const int a = (normal >> shift) & 0xFF, b = (kHot >> shift) & 0xFF;
    return static_cast<COLORREF>(std::lround(a + (b - a) * heat)) << shift;
  };
  return mix(0) | mix(8) | mix(16);
}

Value Percent(double value) {
  return {value >= 0 ? std::format(L"{:.0f}", value) : L"–", value >= 0 ? L"%" : L""};
}

// temperature, softly red toward the warning threshold
Value Degrees(double celsius, double hot) {
  if (celsius < 0) return {};
  return {std::format(L"{:.0f}", celsius), L"°C", Heated(kText, TempHeat(celsius, hot))};
}

Model BuildModel(const OverlayConfig& c, const OverlayInfo& info, const Readings& r, const Histories& histories) {
  Model model;
  model.slide = histories.slide;
  auto load = [](double percent) { return percent >= 0 ? static_cast<float>(percent / 100) : 0.0f; };
  // load or temperature, whichever is worse, colors the whole row
  auto add = [&](RowId id, const wchar_t* name, bool showLoad, double percent, const Value& temperature, float heat, const History& history) {
    if (!showLoad && temperature.empty()) return;
    Row row{id, name, -1, {}, temperature, temperature.empty() ? 0 : heat};
    if (showLoad) {
      row.load = load(percent);
      row.first = Percent(percent);
      row.first.color = Heated(kText, LoadHeat(row.load));
      row.heat = std::max(row.heat, LoadHeat(row.load));
      if (c.showHistory) row.history = &history;
    }
    model.rows.push_back(std::move(row));
  };
  add(kRowCpu, L"CPU", c.showCpu, r.cpu, c.showCpuTemp ? Degrees(r.cpuTemp, kCpuHot) : Value{}, TempHeat(r.cpuTemp, kCpuHot), histories.cpu);
  add(kRowGpu, L"GPU", c.showGpu, r.gpu, c.showGpuTemp ? Degrees(r.gpuTemp, kGpuHot) : Value{}, TempHeat(r.gpuTemp, kGpuHot), histories.gpu);
  if (c.showRam) {
    const bool known = r.ramUsedGb >= 0 && r.ramTotalGb > 0;
    add(kRowRam, L"RAM", true, known ? 100 * r.ramUsedGb / r.ramTotalGb : -1,
        known ? Value{std::format(lang::NumberLocale(), L"{:.1Lf}", r.ramUsedGb), L"GB"} : Value{}, 0, histories.ram);
  }
  add(kRowDrive, L"SSD", false, -1, c.showDriveTemp ? Degrees(r.driveTemp, kDriveHot) : Value{}, TempHeat(r.driveTemp, kDriveHot), histories.cpu);
  // only if frames are really missing
  if (c.showDrops && info.hasSession && info.framesLost > 0)
    model.rows.push_back({kRowDrops, Tr(L"Verworfen"), -1, {}, {std::format(L"{}", info.framesLost), L"", kDanger}});

  if (c.showStatus) {
    model.hasStatus = true;
    if (info.recording) {
      model.recording = true;
      model.dot = theme::kLive;
      model.statusName = Tr(L"Aufnahme");
      model.status = {FormatDuration(info.recordingSeconds)};
    } else if (info.replayActive) {
      model.dot = theme::kLive;
      model.statusName = L"Replay";
      model.status = {FormatDuration(info.replayBufferedSeconds), L"/ " + FormatDuration(info.replaySeconds)};
    } else {
      model.statusName = L"WrenClip";
      model.status = {Tr(info.waitingForGame ? L"Warte auf Spiel" : L"Bereit")};
    }
  }
  // only useful while the Replay buffer is running
  if (c.showHotkey && info.replayActive && !info.saveHotkey.empty()) model.key = HotkeyDisplayText(info.saveHotkey);
  return model;
}

// ── Drawing ──────────────────────────────────────────────────────────────────

// largest widths so far, so nothing twitches when a number gets one digit longer ("9 %" → "10 %")
struct Reserved {
  std::array<float, 8> width{};
  unsigned layout = 0;
  float Keep(size_t slot, float value) { return width[slot] = std::max(width[slot], value); }
  // if a row, the key or another status is added or drops out, the old widths no longer apply
  void Match(unsigned current) {
    if (current != layout) width = {};
    layout = current;
  }
};

struct Picture {
  Gdiplus::Bitmap* bitmap = nullptr;  // belongs to the Painter
  int inset = 0;  // transparent margin around the visible content (halo in the "Text only" style)
};

void RoundedPath(Gdiplus::GraphicsPath& path, float x, float y, float w, float h, float r) {
  const float d = r * 2;
  path.AddArc(x, y, d, d, 180, 90);
  path.AddArc(x + w - d, y, d, d, 270, 90);
  path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
  path.AddArc(x, y + h - d, d, d, 90, 90);
  path.CloseFigure();
}

// Text via GDI: on transparent images GDI+ smooths only gray and blurry (as earlier with the notifications).
// GDI has no opacity, so it draws white on black and uses the result as coverage per color channel. The same few numbers come
// again and again, so every text is only drawn once by GDI.
class GlyphFont {
 public:
  GlyphFont(float size, int weight, bool subpixel, float scale) : dc_(CreateCompatibleDC(nullptr)), scale_(scale) {
    font_ = CreateFontW(-static_cast<int>(std::lround(size)), 0, 0, 0, weight, FALSE, FALSE, FALSE, DEFAULT_CHARSET, OUT_DEFAULT_PRECIS,
                        CLIP_DEFAULT_PRECIS, subpixel ? CLEARTYPE_QUALITY : ANTIALIASED_QUALITY, DEFAULT_PITCH, UiFontName());
    oldFont_ = SelectObject(dc_, font_);
    TEXTMETRICW metric{};
    GetTextMetricsW(dc_, &metric);
    ascent_ = metric.tmAscent;
    height_ = metric.tmHeight;
  }
  ~GlyphFont() {
    SelectObject(dc_, oldFont_);
    DeleteObject(font_);
    DeleteDC(dc_);
  }
  GlyphFont(const GlyphFont&) = delete;
  GlyphFont& operator=(const GlyphFont&) = delete;

  int Width(const std::wstring& text) const { return Find(text).width; }

  void Draw(Gdiplus::Bitmap& image, const std::wstring& text, int x, int baseline, COLORREF color, double opacity) const {
    const Glyphs& glyphs = Find(text);
    const int alpha = static_cast<int>(std::lround(std::clamp(opacity, 0.0, 1.0) * 256));
    const int ink[3] = {GetBValue(color), GetGValue(color), GetRValue(color)};
    Each(image, x - kSide, baseline - ascent_, glyphs.width + kSide * 2, height_, [&](BYTE* to, size_t at) {
      const BYTE* from = &glyphs.cover[at * 3];
      const int most = std::max({from[0], from[1], from[2]}) * alpha;  // 0 … 255 * 256
      if (most == 0) return;
      for (int c = 0; c < 3; ++c) to[c] = Mix(to[c], ink[c], from[c] * alpha);
      // opacity by the strongest channel: premultiplied colors must never exceed it
      to[3] = Mix(to[3], 255, most);
    });
  }

  // Soft dark halo behind the same text ("Text only" style), drawn before it
  void DrawHalo(Gdiplus::Bitmap& image, const std::wstring& text, int x, int baseline, double opacity) const {
    Glyphs& glyphs = Find(text);
    const int room = Room(), w = glyphs.width + kSide * 2 + room * 2, h = height_ + room * 2;
    if (glyphs.halo.empty()) glyphs.halo = Halo(glyphs, w, h, room);
    const int alpha = static_cast<int>(std::lround(std::clamp(opacity, 0.0, 1.0) * 256));
    Each(image, x - kSide - room, baseline - ascent_ - room, w, h, [&](BYTE* to, size_t at) {
      to[3] = std::max(to[3], static_cast<BYTE>(glyphs.halo[at] * alpha >> 8));  // neighbors do not add up
    });
  }

 private:
  static constexpr int kSide = 2;  // the smoothing extends slightly beyond the glyphs at the sides
  struct Glyphs {
    int width = 0;
    std::vector<BYTE> cover;  // blue, green, red
    std::vector<BYTE> halo;   // only on request
  };

  static BYTE Mix(int from, int to, int part) {  // part: 0 … 255 * 256
    return static_cast<BYTE>((from * (255 * 256 - part) + to * part + 255 * 128) / (255 * 256));
  }

  // calls apply for every pixel of the rectangle that lies in the image
  template <typename Apply>
  static void Each(Gdiplus::Bitmap& image, int left, int top, int w, int h, const Apply& apply) {
    const int x0 = std::max(left, 0), y0 = std::max(top, 0);
    const int x1 = std::min(left + w, static_cast<int>(image.GetWidth())), y1 = std::min(top + h, static_cast<int>(image.GetHeight()));
    if (x1 <= x0 || y1 <= y0) return;
    const Gdiplus::Rect target(x0, y0, x1 - x0, y1 - y0);
    Gdiplus::BitmapData data;
    if (image.LockBits(&target, Gdiplus::ImageLockModeRead | Gdiplus::ImageLockModeWrite, PixelFormat32bppPARGB, &data) != Gdiplus::Ok) return;
    for (int y = y0; y < y1; ++y) {
      BYTE* to = static_cast<BYTE*>(data.Scan0) + static_cast<ptrdiff_t>(y - y0) * data.Stride;
      size_t at = static_cast<size_t>(y - top) * w + (x0 - left);
      for (int x = x0; x < x1; ++x, to += 4, ++at) apply(to, at);
    }
    image.UnlockBits(&data);
  }

  Glyphs& Find(const std::wstring& text) const {
    const auto known = cache_.find(text);
    if (known != cache_.end()) return known->second;
    if (cache_.size() >= 400) cache_.clear();  // the running times are always new
    Glyphs glyphs;
    SIZE size{};
    GetTextExtentPoint32W(dc_, text.c_str(), static_cast<int>(text.size()), &size);
    glyphs.width = size.cx;
    const int w = glyphs.width + kSide * 2;
    glyphs.cover.resize(static_cast<size_t>(w) * height_ * 3);
    BITMAPINFO info{};
    info.bmiHeader = {sizeof(BITMAPINFOHEADER), w, -height_, 1, 32, BI_RGB};
    void* bits = nullptr;
    if (HBITMAP canvas = CreateDIBSection(dc_, &info, DIB_RGB_COLORS, &bits, nullptr, 0)) {
      const HGDIOBJ oldCanvas = SelectObject(dc_, canvas);  // new surfaces are black
      SetBkMode(dc_, TRANSPARENT);
      SetTextColor(dc_, RGB(255, 255, 255));
      TextOutW(dc_, kSide, 0, text.c_str(), static_cast<int>(text.size()));
      GdiFlush();
      const BYTE* from = static_cast<const BYTE*>(bits);
      for (size_t i = 0; i < glyphs.cover.size() / 3; ++i) std::copy_n(from + i * 4, 3, &glyphs.cover[i * 3]);
      SelectObject(dc_, oldCanvas);
      DeleteObject(canvas);
    }
    return cache_.emplace(text, std::move(glyphs)).first->second;
  }

  int Room() const { return static_cast<int>(std::ceil(9 * scale_)); }

  // the coverage is blurred and strengthened
  std::vector<BYTE> Halo(const Glyphs& glyphs, int w, int h, int room) const {
    std::vector<float> alpha(static_cast<size_t>(w) * h), temp(alpha.size());
    const int inner = w - room * 2;
    for (int y = 0; y < height_; ++y)
      for (int x = 0; x < inner; ++x) {
        const BYTE* c = &glyphs.cover[(static_cast<size_t>(y) * inner + x) * 3];
        alpha[static_cast<size_t>(y + room) * w + x + room] = std::max({c[0], c[1], c[2]}) / 255.0f;
      }
    // box filter with a running sum: equally fast for every radius
    auto blur = [&](int radius) {
      std::vector<float> out = alpha;
      const float div = 1.0f / (2 * radius + 1);
      auto line = [&](const float* from, float* to, int count, int step) {
        auto at = [&](int i) { return from[static_cast<ptrdiff_t>(std::clamp(i, 0, count - 1)) * step]; };
        float sum = 0;
        for (int d = -radius; d <= radius; ++d) sum += at(d);
        for (int i = 0; i < count; ++i) {
          to[static_cast<ptrdiff_t>(i) * step] = sum * div;
          sum += at(i + radius + 1) - at(i - radius);
        }
      };
      for (int pass = 0; pass < 2; ++pass) {
        for (int y = 0; y < h; ++y) line(&out[static_cast<size_t>(y) * w], &temp[static_cast<size_t>(y) * w], w, 1);
        for (int x = 0; x < w; ++x) line(&temp[x], &out[x], h, w);
      }
      return out;
    };
    const std::vector<float> tight = blur(std::max(1, static_cast<int>(std::lround(scale_))));
    const std::vector<float> wide = blur(std::max(2, static_cast<int>(std::lround(3 * scale_))));
    const int drop = std::max(1, static_cast<int>(std::lround(scale_)));  // offset slightly downward
    std::vector<BYTE> halo(alpha.size());
    for (int y = 0; y < h; ++y)
      for (int x = 0; x < w; ++x) {
        const size_t i = static_cast<size_t>(y) * w + x, above = static_cast<size_t>(std::max(y - drop, 0)) * w + x;
        halo[i] = static_cast<BYTE>(std::min(1.0f, std::max(tight[i], tight[above]) * 2.6f + wide[i] * 1.6f) * 0.92f * 255);
      }
    return halo;
  }

  HDC dc_;
  const float scale_;
  HFONT font_ = nullptr;
  HGDIOBJ oldFont_ = nullptr;
  int ascent_ = 0, height_ = 0;
  mutable std::unordered_map<std::wstring, Glyphs> cache_;
};

// Image that goes to the window without a copy; kept as long as the size fits
class Surface {
 public:
  ~Surface() { Free(); }
  Surface() = default;
  Surface(const Surface&) = delete;
  Surface& operator=(const Surface&) = delete;

  Gdiplus::Bitmap* Get(int width, int height) {
    if (bitmap_ && static_cast<int>(bitmap_->GetWidth()) == width && static_cast<int>(bitmap_->GetHeight()) == height) return bitmap_.get();
    Free();
    BITMAPINFO info{};
    info.bmiHeader = {sizeof(BITMAPINFOHEADER), width, -height, 1, 32, BI_RGB};
    void* bits = nullptr;
    dc_ = CreateCompatibleDC(nullptr);
    image_ = CreateDIBSection(dc_, &info, DIB_RGB_COLORS, &bits, nullptr, 0);
    if (!image_) return nullptr;
    old_ = SelectObject(dc_, image_);
    bitmap_ = std::make_unique<Gdiplus::Bitmap>(width, height, width * 4, PixelFormat32bppPARGB, static_cast<BYTE*>(bits));
    return bitmap_.get();
  }
  HDC Dc() const { return dc_; }

 private:
  void Free() {
    bitmap_.reset();
    if (image_) {
      SelectObject(dc_, old_);
      DeleteObject(image_);
    }
    if (dc_) DeleteDC(dc_);
    image_ = nullptr;
    dc_ = nullptr;
  }
  HDC dc_ = nullptr;
  HBITMAP image_ = nullptr;
  HGDIOBJ old_ = nullptr;
  std::unique_ptr<Gdiplus::Bitmap> bitmap_;
};

// Fonts, measuring and output. Text is aligned at the baseline so that number and smaller unit line up.
// Is kept from frame to frame and only created anew if size, opacity, style or font change.
class Painter {
 public:
  // textOpacity: on a surface the text stays fully opaque, only the surface lets the game show through
  Painter(float scale, double opacity, double textOpacity, float fontPx)
      : s(scale), opacity_(opacity), textOpacity_(textOpacity), px_(fontPx * scale), subpixel_(opacity >= kSubpixelFrom),
        name_(px_, FW_NORMAL, subpixel_, scale), strong_(px_, FW_SEMIBOLD, subpixel_, scale), unit_(px_ * 0.85f, FW_NORMAL, subpixel_, scale) {}

  const float s;

  Gdiplus::Bitmap* Begin(float width, float height) {
    target_ = surface_.Get(static_cast<int>(std::ceil(width)), static_cast<int>(std::ceil(height)));
    return target_;
  }
  HDC Dc() const { return surface_.Dc(); }
  // while it is on, everything draws only its dark halo
  void Shade(bool on) { shade_ = on; }

  Gdiplus::Color Color(COLORREF c, int alpha = 255) const { return ToColor(c, static_cast<int>(alpha * opacity_)); }
  // lines and areas in front of the surface are as opaque as the text
  Gdiplus::Color Ink(COLORREF c, int alpha = 255) const { return ToColor(c, static_cast<int>(alpha * textOpacity_)); }
  float NameWidth(const std::wstring& text) { return Width(text, name_); }
  float StrongWidth(const std::wstring& text) { return Width(text, strong_); }
  float ValueWidth(const Value& v) { return Width(v.number, strong_) + (v.unit.empty() ? 0 : UnitGap(v) + Width(v.unit, unit_)); }
  float KeyWidth(const std::wstring& key) { return Width(key, unit_); }

  // centerY = middle of the row
  void Name(Gdiplus::Graphics& g, const std::wstring& text, float x, float centerY, COLORREF color) {
    Text(g, text, name_, x, Baseline(centerY), color);
  }
  void Strong(Gdiplus::Graphics& g, const std::wstring& text, float x, float centerY, COLORREF color) {
    Text(g, text, strong_, x, Baseline(centerY), color);
  }
  void Number(Gdiplus::Graphics& g, const Value& v, float x, float centerY, COLORREF unitColor = kMuted) {
    Text(g, v.number, strong_, x, Baseline(centerY), v.color);
    if (!v.unit.empty()) Text(g, v.unit, unit_, x + Width(v.number, strong_) + UnitGap(v), Baseline(centerY), unitColor);
  }
  void Key(Gdiplus::Graphics& g, const std::wstring& key, float x, float centerY, COLORREF color = kMuted) {
    Text(g, key, unit_, x, Baseline(centerY), color);
  }
  void Dot(Gdiplus::Graphics& g, float x, float centerY, COLORREF color) {
    const float more = shade_ ? 2 * s : 0;
    Gdiplus::SolidBrush brush(shade_ ? Ink(0, 190) : Ink(color));
    g.FillEllipse(&brush, x - more, centerY - 4 * s - more, 8 * s + more * 2, 8 * s + more * 2);
  }

  // load of the last minute; the newest value slides in on the right. Red where it was too much, all red as long as it is too much
  void Curve(Gdiplus::Graphics& g, const Row& row, double slide, float x, float centerY, float w, bool filled) {
    const History& values = *row.history;
    if (values.size() < 2) return;
    const float h = std::round(17 * s), top = std::round(centerY - h / 2), step = w / (History::kSize - 2);
    const float right = x + w + step * static_cast<float>(1 - slide);
    std::array<Gdiplus::PointF, History::kSize + 2> points;
    const int n = static_cast<int>(values.size());
    float most = 0;
    for (int i = 0; i < n; ++i) {
      most = std::max(most, values[i]);
      points[i] = {right - step * (n - 1 - i), top + h - s - std::clamp(values[i], 0.0f, 1.0f) * (h - 2 * s)};
    }
    const Gdiplus::GraphicsState state = g.Save();
    g.SetClip(Gdiplus::RectF(x, top - 2 * s, w, h + 4 * s), Gdiplus::CombineModeIntersect);
    if (shade_) {
      Gdiplus::Pen wide(Ink(0, 90), 5 * s), tight(Ink(0, 150), 3 * s);
      wide.SetLineJoin(Gdiplus::LineJoinRound);
      tight.SetLineJoin(Gdiplus::LineJoinRound);
      g.DrawLines(&wide, points.data(), n);
      g.DrawLines(&tight, points.data(), n);
    } else {
      const COLORREF normal = Heated(theme::Accent(), row.heat);
      const auto stroke = [&](const Gdiplus::Brush& brush, const Gdiplus::Brush& ground) {
        if (filled) {
          points[n] = {points[n - 1].X, top + h};
          points[n + 1] = {points[0].X, top + h};
          g.FillPolygon(&ground, points.data(), n + 2);
        }
        Gdiplus::Pen pen(&brush, 1.5f * s);
        pen.SetLineJoin(Gdiplus::LineJoinRound);
        g.DrawLines(&pen, points.data(), n);
      };
      constexpr int kFill = 56;
      if (most > kBusyFrom && row.heat < 1) {
        // one brush that is red at the height of a critical load
        const Gdiplus::PointF from(0, top + s), to(0, top + h - s);
        Gdiplus::LinearGradientBrush line(from, to, Ink(kHot), Ink(normal)), ground(from, to, Ink(kHot, kFill), Ink(normal, kFill));
        constexpr Gdiplus::REAL kAt[] = {0, static_cast<float>(1 - kBusy), static_cast<float>(1 - kBusyFrom), 1};
        const Gdiplus::Color colors[] = {Ink(kHot), Ink(kHot), Ink(normal), Ink(normal)};
        const Gdiplus::Color grounds[] = {Ink(kHot, kFill), Ink(kHot, kFill), Ink(normal, kFill), Ink(normal, kFill)};
        for (auto* brush : {&line, &ground}) brush->SetWrapMode(Gdiplus::WrapModeTileFlipXY);
        line.SetInterpolationColors(colors, kAt, 4);
        ground.SetInterpolationColors(grounds, kAt, 4);
        stroke(line, ground);
      } else {
        stroke(Gdiplus::SolidBrush(Ink(normal)), Gdiplus::SolidBrush(Ink(normal, kFill)));
      }
    }
    g.Restore(state);
  }

  // load right now
  void Meter(Gdiplus::Graphics& g, const Row& row, float x, float centerY, float w) {
    const float h = std::round(4 * s), y = std::round(centerY - h / 2);
    Gdiplus::SolidBrush track(Ink(RGB(255, 255, 255), 41)), fill(Ink(Heated(theme::Accent(), row.heat)));
    g.FillRectangle(&track, x, y, w, h);
    g.FillRectangle(&fill, x, y, w * std::clamp(row.load, 0.0f, 1.0f), h);
  }

 private:
  static float Width(const std::wstring& text, const GlyphFont& font) { return static_cast<float>(font.Width(text)); }
  float UnitGap(const Value& v) const { return std::round((v.unit[0] == L'/' ? 4 : 2) * s); }
  float Baseline(float centerY) const { return std::round(centerY + px_ * 0.35f); }  // half the height of the capital letters
  void Text(Gdiplus::Graphics& g, const std::wstring& text, const GlyphFont& font, float x, float baseline, COLORREF color) {
    g.Flush(Gdiplus::FlushIntentionSync);
    const int left = static_cast<int>(std::lround(x)), line = static_cast<int>(std::lround(baseline));
    if (shade_) font.DrawHalo(*target_, text, left, line, textOpacity_);
    else font.Draw(*target_, text, left, line, color, textOpacity_);
  }

  // colored antialiasing assumes a dark background; if much of the game shows through, it smooths in gray
  static constexpr double kSubpixelFrom = 0.7;

  const double opacity_, textOpacity_;
  const float px_;
  const bool subpixel_;
  const GlyphFont name_, strong_, unit_;
  Surface surface_;
  Gdiplus::Bitmap* target_ = nullptr;
  bool shade_ = false;
};

void Prepare(Gdiplus::Graphics& g) {
  g.Clear(Gdiplus::Color(0, 0, 0, 0));
  g.SetSmoothingMode(Gdiplus::SmoothingModeAntiAlias);
  g.SetPixelOffsetMode(Gdiplus::PixelOffsetModeHalf);  // edges on whole pixels, round corners even
}

void Panel(Gdiplus::Graphics& g, Painter& p, float width, float height) {
  Gdiplus::GraphicsPath path;
  RoundedPath(path, 0, 0, width, height, 5 * p.s);
  Gdiplus::SolidBrush brush(p.Color(kField));
  g.FillPath(&brush, &path);
}

COLORREF NameColor(const Row& row) { return row.id == kRowDrops ? kDanger : Heated(theme::Readable(theme::Accent()), row.heat); }

// "Bar" style: everything in one line
Picture DrawBar(const Model& model, Painter& p, Reserved& reserved) {
  const float s = p.s, pad = 13 * s, gap = 8 * s, between = 18 * s, curve = 48 * s;
  const float height = std::round(32 * s);
  // RAM: the used GB are enough here
  auto first = [](const Row& row) { return row.id == kRowRam ? Value{} : row.first; };
  auto hasCurve = [](const Row& row) { return row.history && row.id != kRowRam; };
  std::vector<float> widths;
  for (const Row& row : model.rows) {
    float w = p.StrongWidth(row.name);
    if (hasCurve(row)) w += gap + curve;
    for (const Value& v : {first(row), row.second})
      if (!v.empty()) w += gap + p.ValueWidth(v);
    widths.push_back(reserved.Keep(row.id, w));
  }
  if (model.hasStatus) widths.push_back(reserved.Keep(5, 8 * s + 7 * s + p.ValueWidth(model.status)));
  if (!model.key.empty()) widths.push_back(reserved.Keep(6, p.KeyWidth(model.key)));
  float total = pad * 2 + between * (widths.size() - 1);
  for (float w : widths) total += w;

  Picture picture{p.Begin(total, height)};
  if (!picture.bitmap) return picture;
  Gdiplus::Graphics g(picture.bitmap);
  Prepare(g);
  Panel(g, p, static_cast<float>(picture.bitmap->GetWidth()), height);
  const float cy = height / 2;
  float x = pad;
  size_t part = 0;
  for (const Row& row : model.rows) {
    float at = x;
    p.Strong(g, row.name, at, cy, NameColor(row));
    at += p.StrongWidth(row.name) + gap;
    if (hasCurve(row)) {
      p.Curve(g, row, model.slide, std::round(at), cy, curve, true);
      at += curve + gap;
    }
    for (const Value& v : {first(row), row.second}) {
      if (v.empty()) continue;
      p.Number(g, v, at, cy);
      at += p.ValueWidth(v) + gap;
    }
    x += widths[part++] + between;
  }
  if (model.hasStatus) {
    p.Dot(g, x, cy, model.dot);
    p.Number(g, model.status, x + 15 * s, cy);
    x += widths[part++] + between;
  }
  if (!model.key.empty()) p.Key(g, model.key, x, cy);
  return picture;
}

// "Card" style: name | bar or curve | load | temperature or GB, below that status and key
Picture DrawCard(const Model& model, Painter& p, Reserved& reserved) {
  const float s = p.s, side = 13 * s, gap = 8 * s, rowHeight = 22 * s;
  float nameWidth = 34 * s, firstWidth = 36 * s, secondWidth = 52 * s, wideRow = 0;
  for (const Row& row : model.rows) {
    if (row.id != kRowDrops) nameWidth = std::max(nameWidth, p.StrongWidth(row.name));
    firstWidth = std::max(firstWidth, p.ValueWidth(row.first));
    secondWidth = std::max(secondWidth, p.ValueWidth(row.second));
    // rows without a bar may extend with the name into its column
    if (row.load < 0) wideRow = std::max(wideRow, p.StrongWidth(row.name) + gap + p.ValueWidth(row.first.empty() ? row.second : row.first));
  }
  nameWidth = reserved.Keep(0, nameWidth);
  firstWidth = reserved.Keep(1, firstWidth);
  secondWidth = reserved.Keep(2, secondWidth);

  const bool footer = model.hasStatus || !model.key.empty();
  float footerWidth = 0;
  if (model.hasStatus) footerWidth = 15 * s + p.NameWidth(model.statusName) + 6 * s + p.ValueWidth(model.status);
  if (!model.key.empty()) footerWidth += (footerWidth > 0 ? 18 * s : 0) + p.KeyWidth(model.key);

  float inner = 256 * s - side * 2;
  const bool hasBar = std::any_of(model.rows.begin(), model.rows.end(), [](const Row& r) { return r.load >= 0; });
  if (hasBar) inner = std::max(inner, nameWidth + firstWidth + secondWidth + gap * 3 + 60 * s);
  inner = reserved.Keep(3, std::max({inner, wideRow, footerWidth}));
  const float width = std::ceil(inner + side * 2);
  const float top = 9 * s, rowsHeight = rowHeight * model.rows.size();
  const float footerTop = top + rowsHeight + (model.rows.empty() ? 0 : 5 * s);
  const float height = std::round((footer ? footerTop + rowHeight : top + rowsHeight) + 9 * s);

  Picture picture{p.Begin(width, height)};
  if (!picture.bitmap) return picture;
  Gdiplus::Graphics g(picture.bitmap);
  Prepare(g);
  Panel(g, p, width, height);
  const float right = width - side, firstRight = right - secondWidth - gap;
  float y = top;
  for (const Row& row : model.rows) {
    const float cy = y + rowHeight / 2;
    p.Strong(g, row.name, side, cy, NameColor(row));
    if (row.load >= 0) {
      const float x = std::round(side + nameWidth + gap), w = std::floor(firstRight - firstWidth - gap - x);
      if (row.history) p.Curve(g, row, model.slide, x, cy, w, true);
      else p.Meter(g, row, x, cy, w);
    }
    // a single number without a bar (Dropped) is at the far right
    if (!row.first.empty()) p.Number(g, row.first, firstRight - p.ValueWidth(row.first), cy);
    if (!row.second.empty()) p.Number(g, row.second, right - p.ValueWidth(row.second), cy);
    y += rowHeight;
  }
  if (footer) {
    const float cy = footerTop + rowHeight / 2;
    if (model.hasStatus) {
      p.Dot(g, side, cy, model.dot);
      p.Name(g, model.statusName, side + 15 * s, cy, kText);
      p.Number(g, model.status, side + 15 * s + p.NameWidth(model.statusName) + 6 * s, cy);
    }
    if (!model.key.empty()) p.Key(g, model.key, right - p.KeyWidth(model.key), cy);
  }
  return picture;
}

// "Text only" style: no box, a dark halo behind everything; numbers in columns
Picture DrawText(const Model& model, Painter& p, Reserved& reserved, bool alignRight) {
  const float s = p.s, rowHeight = 23 * s, gap = 12 * s;
  const float inset = std::ceil(9 * s);
  float nameWidth = 46 * s, firstWidth = 0, secondWidth = 0;
  bool curves = false;
  for (const Row& row : model.rows) {
    nameWidth = std::max(nameWidth, p.StrongWidth(row.name));
    firstWidth = std::max(firstWidth, p.ValueWidth(row.first));
    secondWidth = std::max(secondWidth, p.ValueWidth(row.second));
    curves = curves || row.history;
  }
  const float dotWidth = model.recording ? 14 * s : 0, curve = curves ? 76 * s : 0;
  float statusWidth = 0;
  if (model.hasStatus) {
    nameWidth = std::max(nameWidth, p.StrongWidth(model.statusName) + dotWidth);
    statusWidth = p.ValueWidth(model.status);
  }
  nameWidth = reserved.Keep(0, nameWidth);
  firstWidth = reserved.Keep(1, firstWidth);
  secondWidth = reserved.Keep(2, secondWidth);
  float values = firstWidth + (secondWidth > 0 ? (firstWidth > 0 ? gap : 0) + secondWidth : 0) + (curves ? curve + gap : 0);
  const float keyWidth = model.key.empty() ? 0 : p.KeyWidth(model.key);
  values = reserved.Keep(3, std::max({values, statusWidth, keyWidth - nameWidth - gap}));
  const float width = nameWidth + gap + values;
  const size_t lines = model.rows.size() + (model.hasStatus ? 1 : 0) + (model.key.empty() ? 0 : 1);

  Picture picture{p.Begin(width + inset * 2, rowHeight * lines + inset * 2), static_cast<int>(inset)};
  if (!picture.bitmap) return picture;
  Gdiplus::Graphics g(picture.bitmap);
  Prepare(g);
  constexpr COLORREF kUnit = RGB(0xE2, 0xE2, 0xE4);
  const float left = inset, column = inset + nameWidth + gap, right = inset + width;
  const float firstAt = right - (secondWidth > 0 ? secondWidth + gap : 0) - firstWidth;
  // on the right of the screen the numbers are right-aligned in their columns, on the left left-aligned
  auto place = [&](const Value& v, float from, float w) { return alignRight ? from + w - p.ValueWidth(v) : from; };
  // all halos first, so that none lies over a neighboring text
  for (const bool shade : {true, false}) {
    p.Shade(shade);
    float y = inset;
    for (const Row& row : model.rows) {
      const float cy = y + rowHeight / 2;
      p.Strong(g, row.name, left, cy, NameColor(row));
      if (row.history) p.Curve(g, row, model.slide, std::round(column), cy, curve, false);
      if (!row.first.empty()) p.Number(g, row.first, place(row.first, firstAt, firstWidth), cy, kUnit);
      if (!row.second.empty()) p.Number(g, row.second, place(row.second, right - secondWidth, secondWidth), cy, kUnit);
      y += rowHeight;
    }
    if (model.hasStatus) {
      const float cy = y + rowHeight / 2;
      if (model.recording) p.Dot(g, left, cy, theme::kLive);
      p.Strong(g, model.statusName, left + dotWidth, cy, model.recording ? theme::kLive : theme::Readable(theme::Accent()));
      p.Number(g, model.status, place(model.status, column, values), cy, kUnit);
      y += rowHeight;
    }
    if (!model.key.empty()) p.Key(g, model.key, alignRight ? right - keyWidth : left, y + rowHeight / 2, kUnit);
  }
  return picture;
}

// Painter of the last frame and what it was made for
struct Studio {
  std::unique_ptr<Painter> painter;
  std::wstring made;
};

Picture Draw(const Model& model, const OverlayConfig& config, UINT dpi, Reserved& reserved, Studio& studio) {
  unsigned layout = dpi << 10;
  for (const Row& row : model.rows) layout |= 1u << row.id;
  if (model.hasStatus) layout |= model.recording ? 1u << 5 : model.dot == theme::kLive ? 1u << 6 : 1u << 7;
  if (!model.key.empty()) layout |= 1u << 8;
  reserved.Match(layout);
  const bool text = config.style == "text";
  const std::wstring made = std::format(L"{} {} {} {} {}", dpi, config.scale, config.opacity, text, UiFontName());
  if (!studio.painter || studio.made != made) {
    const float s = static_cast<float>(((dpi ? dpi : 96) / 96.0) * (config.scale / 100.0));
    const double opacity = config.opacity / 100.0;
    studio.painter = std::make_unique<Painter>(s, opacity, text ? opacity : 1.0, text ? 15.0f : 14.0f);
    studio.made = made;
  }
  Painter& painter = *studio.painter;
  if (config.style == "bar") return DrawBar(model, painter, reserved);
  if (text) return DrawText(model, painter, reserved, config.position.find("left") == std::string::npos);
  return DrawCard(model, painter, reserved);
}

} // namespace

struct Overlay::Impl {
  HWND hwnd = nullptr;
  ULONG_PTR gdiToken = 0;
  InfoProvider provider;
  OverlayConfig config;
  bool visible = false;
  bool hiddenFromCapture = false;
  bool userHidden = false;  // hidden via hotkey (runtime only)
  bool cpuPaused = false;   // do not query the processor temperature because of a security vulnerability
  HWND gameWindow = nullptr;  // last detected game; stays remembered when another program has focus

  // readings
  GpuLoad gpu;
  ULONGLONG lastIdle = 0, lastKernel = 0, lastUser = 0;
  bool haveCpuBase = false;
  double cpuPercent = -1;
  Reserved reserved;
  Histories histories;     // only filled while the curves are shown
  ULONGLONG lastHistory = 0;
  Studio studio;
  int frames = 0;          // drawn since the overlay appeared, for the log
  double drawMs = 0;
  int lowerEdge = 0;  // visible height plus margin in pixels

  // gliding from one reading to the next
  Readings shown, from, target;  // currently shown, start and target of the motion
  std::chrono::steady_clock::time_point motionStart;
  OverlayInfo info;  // state of the last tick, applies to all intermediate frames
  RECT screenArea = {};
  UINT areaDpi = 96;

  static LRESULT CALLBACK WndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp);
  void SetInterval(UINT ms) { SetTimer(hwnd, kTimerTick, ms, nullptr); }
  void Tick();
  bool IsFullscreenGame(HWND window, RECT& area, UINT& dpi) const;
  bool FindGameWindow(RECT& area, UINT& dpi);
  bool FindDesktopArea(RECT& area, UINT& dpi);
  void Hide();
  void ResetSamples();
  void Sample();
  Readings Read();
  void Move();
  void Render(const Model& model, UINT windowDpi, const RECT& monitorRect, bool raise);
};

Overlay::Overlay() : impl_(std::make_unique<Impl>()) {}
Overlay::~Overlay() { Destroy(); }

bool Overlay::Create(HINSTANCE instance, InfoProvider provider) {
  impl_->provider = std::move(provider);
  Gdiplus::GdiplusStartupInput input;
  Gdiplus::GdiplusStartup(&impl_->gdiToken, &input, nullptr);

  WNDCLASSEXW wc = {};
  wc.cbSize = sizeof(wc);
  wc.lpfnWndProc = &Impl::WndProc;
  wc.hInstance = instance;
  wc.lpszClassName = kOverlayClass;
  const bool registered = RegisterClassExW(&wc) != 0 || GetLastError() == ERROR_CLASS_ALREADY_EXISTS;
  if (!registered) {
    log::Error("Overlay: RegisterClassEx failed");
    return false;
  }
  // Layered + Transparent = click-through; NoActivate = never takes focus from the game
  const DWORD exStyle =
      WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOPMOST | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW;
  impl_->hwnd = CreateWindowExW(exStyle, kOverlayClass, L"WrenClip Overlay", WS_POPUP, 0, 0, 1, 1,
                                nullptr, nullptr, instance, impl_.get());
  if (!impl_->hwnd) {
    log::Error("Overlay: CreateWindowEx failed");
    return false;
  }
  return true;
}

void Overlay::Destroy() {
  if (impl_->hwnd) {
    KillTimer(impl_->hwnd, kTimerTick);
    DestroyWindow(impl_->hwnd);
    impl_->hwnd = nullptr;
  }
  impl_->gpu.Close();
  ReleaseCpuTemperature(true);
  impl_->studio = {};  // before GDI+ ends
  if (impl_->gdiToken) {
    Gdiplus::GdiplusShutdown(impl_->gdiToken);
    impl_->gdiToken = 0;
  }
}

void Overlay::ToggleHidden() {
  impl_->userHidden = !impl_->userHidden;
  if (!impl_->hwnd || !impl_->config.enabled) return;
  impl_->Tick();  // show or hide immediately
}

void Overlay::SetCpuPaused(bool paused) {
  if (paused == impl_->cpuPaused) return;
  impl_->cpuPaused = paused;
  if (paused) ReleaseCpuTemperature(false);
  log::Info("CPU temperature: {}", paused ? "paused because of a PawnIO security issue" : "no longer paused");
}

int Overlay::Bottom() const { return impl_->visible ? impl_->lowerEdge : 0; }

bool Overlay::GameArea(RECT& area, UINT& dpi) { return impl_->FindGameWindow(area, dpi); }

void Overlay::UpdateConfig(const OverlayConfig& config) {
  impl_->config = config;
  impl_->reserved = {};  // switched-off values should no longer take up space
  if (!config.showHistory) impl_->histories = {};
  if (!impl_->hwnd) return;
  if (!config.showCpuTemp) ReleaseCpuTemperature(false);
  // exclude from captures (Windows 10 2004+) only on request: cheat overlays also hide from an anti-cheat's
  // screenshots this way, a window without this attribute is less suspicious.
  if (config.hideFromCapture != impl_->hiddenFromCapture) {
    if (SetWindowDisplayAffinity(impl_->hwnd, config.hideFromCapture ? WDA_EXCLUDEFROMCAPTURE : WDA_NONE))
      impl_->hiddenFromCapture = config.hideFromCapture;
    else
      log::Warn("Overlay: cannot be excluded from capture (needs Windows 10 2004 or newer)");
  }
  if (config.enabled) {
    impl_->SetInterval(impl_->visible ? kIntervalVisibleMs : kIntervalHiddenMs);
    impl_->Tick();  // make changes visible immediately
  } else {
    KillTimer(impl_->hwnd, kTimerTick);
    impl_->Hide();
  }
}

LRESULT CALLBACK Overlay::Impl::WndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp) {
  Impl* self = nullptr;
  if (msg == WM_NCCREATE) {
    self = static_cast<Impl*>(reinterpret_cast<CREATESTRUCTW*>(lp)->lpCreateParams);
    SetWindowLongPtrW(hwnd, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(self));
  } else {
    self = reinterpret_cast<Impl*>(GetWindowLongPtrW(hwnd, GWLP_USERDATA));
  }
  switch (msg) {
    case WM_TIMER:
      if (self && wp == kTimerTick) self->Tick();
      if (self && wp == kTimerMotion) self->Move();
      return 0;
    case WM_NCHITTEST: return HTTRANSPARENT;
    case WM_MOUSEACTIVATE: return MA_NOACTIVATE;
    default: break;
  }
  return DefWindowProcW(hwnd, msg, wp, lp);
}

// Is the window a fullscreen game? Criteria: visible, non-minimized window of a foreign
// program without a title bar that covers its monitor completely (true fullscreen and borderless).
bool Overlay::Impl::IsFullscreenGame(HWND fg, RECT& area, UINT& dpi) const {
  const bool usable = fg && fg != hwnd && IsWindowVisible(fg) && !IsIconic(fg) && !IsShellWindow(fg);
  if (!usable) return false;

  // on another virtual desktop a window stays "visible" but is not shown
  DWORD cloaked = 0;
  DwmGetWindowAttribute(fg, DWMWA_CLOAKED, &cloaked, sizeof(cloaked));
  if (cloaked != 0) return false;

  DWORD pid = 0;
  GetWindowThreadProcessId(fg, &pid);
  if (pid == GetCurrentProcessId()) return false;

  const bool hasCaption = (GetWindowLongPtrW(fg, GWL_STYLE) & WS_CAPTION) == WS_CAPTION;
  if (hasCaption) return false;  // a normal window (even maximized) is not a game

  HMONITOR monitor = MonitorFromWindow(fg, MONITOR_DEFAULTTONEAREST);
  MONITORINFO mi = {sizeof(mi)};
  RECT rect = {};
  const bool haveGeometry = GetMonitorInfoW(monitor, &mi) && GetWindowRect(fg, &rect);
  if (!haveGeometry) return false;
  const bool coversMonitor = rect.left <= mi.rcMonitor.left && rect.top <= mi.rcMonitor.top &&
                             rect.right >= mi.rcMonitor.right && rect.bottom >= mi.rcMonitor.bottom;
  if (!coversMonitor) return false;

  const std::wstring exe = ExeNameOfWindow(fg);
  const bool knownProgram = !exe.empty() && !IsIgnoredExe(exe);
  if (!knownProgram) return false;

  dpi = GetDpiForWindow(fg);
  area = mi.rcMonitor;
  return true;
}

// A game is detected as soon as it is in the foreground. After that only whether it is still visible in fullscreen counts:
// a click into Discord on the second monitor does not hide the bar, minimizing or closing does.
bool Overlay::Impl::FindGameWindow(RECT& area, UINT& dpi) {
  HWND foreground = GetForegroundWindow();
  if (IsFullscreenGame(foreground, area, dpi)) {
    gameWindow = foreground;
    return true;
  }
  if (gameWindow && IsFullscreenGame(gameWindow, area, dpi)) return true;
  // minimized games stay remembered, so that the bar is back right away on return
  if (gameWindow && !IsWindow(gameWindow)) gameWindow = nullptr;
  return false;
}

// permanent display without a game: work area of the primary screen (the taskbar stays free)
bool Overlay::Impl::FindDesktopArea(RECT& area, UINT& dpi) {
  MONITORINFO mi = {sizeof(mi)};
  if (!GetMonitorInfoW(MonitorFromPoint(POINT{0, 0}, MONITOR_DEFAULTTOPRIMARY), &mi)) return false;
  area = mi.rcWork;
  // the desktop window is on the primary screen and provides its scaling
  dpi = GetDpiForWindow(GetDesktopWindow());
  return true;
}

void Overlay::Impl::Hide() {
  if (visible) {
    ShowWindow(hwnd, SW_HIDE);
    visible = false;
    if (frames > 0) log::Debug("Overlay: {} frames drawn, {:.2f} ms each", frames, drawMs / frames);
    frames = 0;
    drawMs = 0;
    studio = {};  // needs no memory while no game is running
  }
  ResetSamples();
}

void Overlay::Impl::ResetSamples() {
  gpu.Close();
  haveCpuBase = false;
  reserved = {};
  histories = {};
  cpuPercent = -1;
  shown = {};
  if (hwnd) KillTimer(hwnd, kTimerMotion);
  ReleaseCpuTemperature(false);
}

void Overlay::Impl::Tick() {
  const bool suppressed = !config.enabled || userHidden;
  if (suppressed) {
    if (visible) Hide();
    return;
  }
  areaDpi = 96;
  const bool show = FindGameWindow(screenArea, areaDpi) || (config.alwaysShow && FindDesktopArea(screenArea, areaDpi));
  if (!show) {
    if (visible) {
      Hide();
      SetInterval(kIntervalHiddenMs);
    }
    return;
  }
  if (!visible) SetInterval(kIntervalVisibleMs);

  info = provider ? provider() : OverlayInfo{};
  Sample();
  target = Read();
  bool pushed = false;
  // a changed setting also leads here, the curve only gets one value per second
  if (const ULONGLONG now = GetTickCount64(); config.showHistory && now - lastHistory > kIntervalVisibleMs * 7 / 10) {
    lastHistory = now;
    const auto add = [](History& history, double load) {
      if (load >= 0) history.Add(static_cast<float>(load));
    };
    add(histories.cpu, target.cpu / 100);
    add(histories.gpu, target.gpu / 100);
    if (target.ramTotalGb > 0) add(histories.ram, target.ramUsedGb / target.ramTotalGb);
    pushed = true;
  }
  // whoever has turned off animations in Windows gets the new value immediately
  BOOL animate = TRUE;
  SystemParametersInfoW(SPI_GETCLIENTAREAANIMATION, 0, &animate, 0);
  if (visible && animate && WorthMoving(shown, target)) {
    from = shown;
    motionStart = std::chrono::steady_clock::now();
    SetTimer(hwnd, kTimerMotion, kMotionFrameMs, nullptr);
    shown = Between(from, target, 0);
    histories.slide = pushed ? 0 : 1;
  } else {
    KillTimer(hwnd, kTimerMotion);
    shown = target;
    histories.slide = 1;
  }
  Render(BuildModel(config, info, shown, histories), areaDpi, screenArea, true);
}

// an intermediate frame; measures nothing, only draws the next state of the motion
void Overlay::Impl::Move() {
  const double t = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - motionStart).count() / kMotionMs;
  if (t >= 1 || !visible) KillTimer(hwnd, kTimerMotion);
  if (!visible) return;
  const Readings next = Between(from, target, t);
  // toward the end hardly anything moves: redraw only from about a third of a pixel
  const bool same = std::abs(next.cpu - shown.cpu) < 0.5 && std::abs(next.gpu - shown.gpu) < 0.5 &&
                    std::abs(next.ramUsedGb - shown.ramUsedGb) < next.ramTotalGb / 200 && std::abs(next.cpuTemp - shown.cpuTemp) < 0.2 &&
                    std::abs(next.gpuTemp - shown.gpuTemp) < 0.2 && std::abs(next.driveTemp - shown.driveTemp) < 0.2;
  if (same && t < 1) return;
  shown = next;
  histories.slide = std::max(histories.slide, Eased(t));
  Render(BuildModel(config, info, shown, histories), areaDpi, screenArea, false);
}

void Overlay::Impl::Sample() {
  // CPU: difference of the system times since the last measurement
  FILETIME idleFt, kernelFt, userFt;
  if (GetSystemTimes(&idleFt, &kernelFt, &userFt)) {
    auto to64 = [](const FILETIME& f) {
      return (static_cast<ULONGLONG>(f.dwHighDateTime) << 32) | f.dwLowDateTime;
    };
    const ULONGLONG idle = to64(idleFt), kernel = to64(kernelFt), user = to64(userFt);
    if (haveCpuBase) {
      const ULONGLONG total = (kernel - lastKernel) + (user - lastUser);  // kernel includes idle
      const ULONGLONG busy = total - (idle - lastIdle);
      if (total > 0) cpuPercent = 100.0 * static_cast<double>(busy) / static_cast<double>(total);
    }
    lastIdle = idle;
    lastKernel = kernel;
    lastUser = user;
    haveCpuBase = true;
  }
}

Readings Overlay::Impl::Read() {
  Readings r;
  r.cpu = cpuPercent;
  if (config.showGpu) r.gpu = gpu.Sample();
  if (config.showGpuTemp) r.gpuTemp = GpuTemperature();
  if (config.showDriveTemp) r.driveTemp = DriveTemperature();
  if (config.showCpuTemp && !cpuPaused) r.cpuTemp = CpuTemperature();
  MEMORYSTATUSEX mem = {sizeof(mem)};
  if (config.showRam && GlobalMemoryStatusEx(&mem)) {
    constexpr double kGiB = 1024.0 * 1024 * 1024;
    r.ramTotalGb = static_cast<double>(mem.ullTotalPhys) / kGiB;
    r.ramUsedGb = r.ramTotalGb - static_cast<double>(mem.ullAvailPhys) / kGiB;
  }
  return r;
}

void Overlay::Impl::Render(const Model& model, UINT windowDpi, const RECT& monitorRect, bool raise) {
  if (model.empty()) {
    if (visible) Hide();
    return;
  }
  const UINT dpi = windowDpi ? windowDpi : 96;
  const auto began = std::chrono::steady_clock::now();
  Picture picture = Draw(model, config, dpi, reserved, studio);
  if (!picture.bitmap) return;
  Gdiplus::Bitmap& bitmap = *picture.bitmap;
  // dimensions of the visible content, the halo extends beyond it
  const int width = static_cast<int>(bitmap.GetWidth()) - picture.inset * 2;
  const int height = static_cast<int>(bitmap.GetHeight()) - picture.inset * 2;
  const int margin = static_cast<int>(16 * (dpi / 96.0) * (config.scale / 100.0));
  lowerEdge = margin + height;

  // position: corner or center of the game monitor
  const bool right = config.position.find("right") != std::string::npos;
  const bool center = config.position.find("center") != std::string::npos;
  const bool bottom = config.position.find("bottom") != std::string::npos;
  POINT pos;
  if (center) pos.x = monitorRect.left + ((monitorRect.right - monitorRect.left) - width) / 2;
  else pos.x = right ? monitorRect.right - margin - width : monitorRect.left + margin;
  pos.y = bottom ? monitorRect.bottom - margin - height : monitorRect.top + margin;
  pos.x -= picture.inset;
  pos.y -= picture.inset;

  // hand to the window as an image with alpha channel (premultiplied → antialiased)
  SIZE size = {static_cast<LONG>(bitmap.GetWidth()), static_cast<LONG>(bitmap.GetHeight())};
  POINT src = {0, 0};
  BLENDFUNCTION blend = {AC_SRC_OVER, 0, 255, AC_SRC_ALPHA};
  UpdateLayeredWindow(hwnd, nullptr, &pos, &size, studio.painter->Dc(), &src, 0, &blend, ULW_ALPHA);
  ++frames;
  drawMs += std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - began).count();

  // keep above the game without taking focus
  if (raise) SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
  visible = true;
}

int RunOverlayStill(const OverlayConfig& config, const std::wstring& outFile, const std::wstring& state,
                    const std::wstring& background) {
  ULONG_PTR token = 0;
  Gdiplus::GdiplusStartupInput input;
  if (Gdiplus::GdiplusStartup(&token, &input, nullptr) != Gdiplus::Ok) return 1;
  int result = 1;
  {
    OverlayInfo info;
    info.hasSession = state != L"idle";
    info.recording = state == L"record";
    info.recordingSeconds = 3725;
    info.replayActive = state != L"idle" && !info.recording;
    info.replayBufferedSeconds = 252;
    info.replaySeconds = 600;
    info.framesLost = info.recording ? 37 : 0;
    info.saveHotkey = "Ctrl+Alt+F10";
    // hot graphics card and processor during recording, to see the warning color
    Readings readings{23, 71, info.recording ? 91.0 : 64.0, 41, 12.3, 32, info.recording ? 93.0 : 58.0};
    if (state == L"warm") readings = {88, 84, 81, 41, 12.3, 32, 86};
    if (state == L"hot") readings = {97, 99, 88, 41, 12.3, 32, 93};
    // a minute that ends with these readings and had a peak of the processor
    Histories histories;
    for (int i = 0; i <= 60; ++i) {
      const double waves = std::sin(i * 0.9) * 2 + std::sin(i * 2.3) * 2, rise = std::min(1.0, i / 52.0);
      histories.cpu.Add(static_cast<float>(i == 60 ? readings.cpu : i > 17 && i < 22 ? 92 : 20 + (readings.cpu - 23) * rise * rise * rise + waves) / 100);
      histories.gpu.Add(static_cast<float>(i == 60 ? readings.gpu : (i < 10 ? 35 : i > 30 && i < 34 ? 52 : 70 + (readings.gpu - 71) * rise) + waves) / 100);
      histories.ram.Add(static_cast<float>(0.36 + i * 0.0004));
    }

    Reserved reserved;
    Studio studio;
    Picture picture = Draw(BuildModel(config, info, readings, histories), config, 96, reserved, studio);
    const int gapPx = 16 * config.scale / 100;
    const int w = static_cast<int>(picture.bitmap->GetWidth()) - picture.inset * 2 + gapPx * 2;
    const int h = static_cast<int>(picture.bitmap->GetHeight()) - picture.inset * 2 + gapPx * 2;
    Gdiplus::Bitmap canvas(w, h, PixelFormat24bppRGB);
    {
      Gdiplus::Graphics g(&canvas);
      g.Clear(ToColor(RGB(0x60, 0x66, 0x70), 255));
      if (!background.empty()) {
        Gdiplus::Bitmap scene(background.c_str());  // section at the top right, as on the screen
        if (scene.GetLastStatus() == Gdiplus::Ok)
          g.DrawImage(&scene, Gdiplus::Rect(0, 0, w, h), static_cast<int>(scene.GetWidth()) - w, 0, w, h, Gdiplus::UnitPixel);
      }
      g.DrawImage(picture.bitmap, gapPx - picture.inset, gapPx - picture.inset,
                  static_cast<int>(picture.bitmap->GetWidth()), static_cast<int>(picture.bitmap->GetHeight()));
    }
    Gdiplus::BitmapData data;
    Gdiplus::Rect all(0, 0, w, h);
    if (canvas.LockBits(&all, Gdiplus::ImageLockModeRead, PixelFormat24bppRGB, &data) == Gdiplus::Ok) {
      const int rowBytes = (w * 3 + 3) & ~3;
      BITMAPINFOHEADER ih = {sizeof(ih), w, -h, 1, 24};  // negative height: top row first
      BITMAPFILEHEADER fh = {};
      fh.bfType = 0x4D42;
      fh.bfOffBits = sizeof(fh) + sizeof(ih);
      fh.bfSize = fh.bfOffBits + static_cast<DWORD>(rowBytes) * h;
      std::ofstream out(outFile.c_str(), std::ios::binary);
      out.write(reinterpret_cast<const char*>(&fh), sizeof(fh));
      out.write(reinterpret_cast<const char*>(&ih), sizeof(ih));
      for (int y = 0; y < h; ++y) out.write(static_cast<const char*>(data.Scan0) + static_cast<ptrdiff_t>(y) * data.Stride, rowBytes);
      canvas.UnlockBits(&data);
      result = out ? 0 : 1;
    }
  }
  Gdiplus::GdiplusShutdown(token);
  return result;
}

} // namespace wrenclip
