// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "app/Toast.h"

#include <algorithm>
#include <cmath>
using std::max;  // gdiplus.h uses min/max although NOMINMAX is set
using std::min;
#include <objidl.h>
#include <gdiplus.h>

#include "app/IconFont.h"
#include "app/Theme.h"
#include "app/UiFont.h"
#include "util/Lang.h"
#include "util/Log.h"

namespace wrenclip {

namespace {

constexpr wchar_t kClass[] = L"WrenClipToastWindow";
constexpr wchar_t kClickClass[] = L"WrenClipToastClickWindow";
constexpr ULONGLONG kStayUpdateNotice = 10'000, kStaySecurity = 12'000;

bool IsUpdate(ToastKind kind) { return kind == ToastKind::Update || kind == ToastKind::SecurityUpdate; }
constexpr UINT_PTR kTimer = 1;
constexpr ULONGLONG kSlideIn = 560, kSlideOut = 400;
constexpr ULONGLONG kFestive = 1550;  // the snow grows on the card, or the sparks fly
constexpr ULONGLONG kChange = 420;   // transition from "saving" to "saved"
constexpr ULONGLONG kFadePicture = 200;  // the image arrives a moment after the card
constexpr ULONGLONG kCount = 100;        // this often the percentage changes at most
constexpr UINT kFrame = 10;          // interval during the motion (Windows rounds to about 16 ms)
constexpr UINT kFrameLine = 30;      // interval while only the progress is running
constexpr ULONGLONG kStay = 4000, kStayError = 7000, kStayUpdated = 3000;
// "saving" is replaced as soon as the clip is there. If that takes longer (gently in a game), it doesn't stay in the picture:
// the finished clip then gets a card of its own
constexpr ULONGLONG kStaySaving = 6000;
constexpr size_t kMaxItems = 3;
constexpr size_t kMaxPending = 24;  // this many wait at most; beyond that the oldest ordinary notification is dropped
constexpr ULONGLONG kPill = 320;    // sliding the "+ n more" pill in and out
constexpr float kTop = 88;  // distance to the top screen edge at 96 dpi

// colors of the app's design system (see app/Theme.h)
constexpr COLORREF kWhite = RGB(0xFF, 0xFF, 0xFF);

struct Look {
  wchar_t glyph;
  COLORREF field;   // tile behind the icon
  COLORREF symbol;
};

Look LookOf(ToastKind kind) {
  switch (kind) {
    case ToastKind::Recording: return {0xE7C8, theme::kLiveFill, kWhite};
    case ToastKind::ReplayOn: return {0xE81C, theme::kLiveFill, kWhite};
    case ToastKind::ReplayOff: return {0xE81C, theme::kRow, theme::kMuted};
    case ToastKind::Saved:
    case ToastKind::ClipSaved: return {0xE73E, theme::Accent(), theme::kOnAccent};
    case ToastKind::ClipSaving: return {0xE8B2, theme::kRow, theme::Accent()};
    case ToastKind::SecurityUpdate:
    case ToastKind::Error: return {0xE7BA, theme::kDangerFill, theme::kDanger};
    case ToastKind::Update: return {0xE896, theme::kUpdateFill, theme::kOnAccent};
    default: return {0xE946, theme::kRow, theme::Accent()};
  }
}

// dimensions at 96 dpi, the same for all notifications
constexpr float kMargin = 16;    // distance to the monitor edge
constexpr float kWidth = 400, kHeight = 72;
constexpr float kInset = 12;     // from the card edge to tile and image
constexpr float kField = 48;     // colored tile on the left with the icon
constexpr float kRadius = 12;    // like the cards in the window
constexpr float kFieldRadius = 8;  // like controls in the window
constexpr float kPad = 14;       // from the tile to the text and from the text to the edge
constexpr float kPadY = 10;
constexpr float kTitle = 16, kText = 14, kValue = 26, kGlyph = 22;
constexpr float kPictureWidth = 85, kPictureHeight = 48, kPictureRadius = 8, kPicturePad = kInset;  // as tall as the tile

// icon from the own font, centered on (cx, cy); size = edge length of the em square
void DrawIcon(Gdiplus::Graphics& g, wchar_t glyph, float cx, float cy, float size, const Gdiplus::Color& color) {
  const Gdiplus::Font font(&icons::Family(), size, Gdiplus::FontStyleRegular, Gdiplus::UnitPixel);
  const Gdiplus::SolidBrush ink(color);
  Gdiplus::StringFormat centered(Gdiplus::StringFormat::GenericTypographic());
  centered.SetFormatFlags(Gdiplus::StringFormatFlagsNoWrap | Gdiplus::StringFormatFlagsNoClip);
  centered.SetAlignment(Gdiplus::StringAlignmentCenter);
  centered.SetLineAlignment(Gdiplus::StringAlignmentCenter);
  const Gdiplus::TextRenderingHint hint = g.GetTextRenderingHint();
  g.SetTextRenderingHint(Gdiplus::TextRenderingHintAntiAlias);  // without grid fitting, otherwise the icon jumps while growing
  g.DrawString(&glyph, 1, &font, Gdiplus::PointF(cx, cy), &centered, &ink);
  g.SetTextRenderingHint(hint);
}

// The shadow like in the window (settings/SoftShadow.cs): a narrow part that grounds the edge and a wide, soft one below
struct ShadowLayer {
  float drop, sigma, alpha;
};
constexpr ShadowLayer kShadow[] = {{2, 2, 0.24f}, {8, 8, 0.42f}};

// margin around the card for the shadow: it has faded out completely there
int BleedOf(float s) { return static_cast<int>(std::ceil((8 * 2.8f + 8) * s)); }

// GetTickCount64 jumps in steps of about 16 ms, that would stutter while gliding
ULONGLONG NowMs() {
  static const LONGLONG frequency = [] {
    LARGE_INTEGER f;
    QueryPerformanceFrequency(&f);
    return f.QuadPart;
  }();
  LARGE_INTEGER t;
  QueryPerformanceCounter(&t);
  return static_cast<ULONGLONG>(t.QuadPart / frequency * 1000 + t.QuadPart % frequency * 1000 / frequency);
}

// state of the slide-in: 0 = fully outside, 1 = in place. Going out runs the same motion backwards,
// so a notification can reverse at any time without a jump.
double Progress(ULONGLONG now, ULONGLONG shown, ULONGLONG until) {
  if (now >= until) return max(0.0, 1 - static_cast<double>(now - until) / kSlideOut);
  return now <= shown ? 0.0 : min(1.0, static_cast<double>(now - shown) / kSlideIn);
}

// section from..to of the motion as 0..1
double Part(double p, double from, double to) { return std::clamp((p - from) / (to - from), 0.0, 1.0); }
double EaseOut(double t) { return 1 - std::pow(1 - t, 4); }
// overshoots the target slightly
double EaseBack(double t) { return 1 + 2.7 * std::pow(t - 1, 3) + 1.7 * std::pow(t - 1, 2); }

Gdiplus::Color ToColor(COLORREF c, double alpha) {
  return Gdiplus::Color(static_cast<BYTE>(std::clamp(alpha, 0.0, 1.0) * 255), GetRValue(c), GetGValue(c), GetBValue(c));
}

void CardPath(Gdiplus::GraphicsPath& path, float x, float y, float w, float h, float r) {
  const float d = r * 2;
  path.AddArc(x, y, d, d, 180, 90);
  path.AddArc(x + w - d, y, d, d, 270, 90);
  path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
  path.AddArc(x, y + h - d, d, d, 90, 90);
  path.CloseFigure();
}

// Text via GDI with ClearType: on transparent images GDI+ smooths only in gray, which looks blurry with small text.
// Only works on the opaque card surface, all text is there.
class CrispText {
public:
  CrispText(float size, int weight, bool display = false) : dc_(CreateCompatibleDC(nullptr)) {
    font_ = CreateFontW(-static_cast<int>(std::lround(size)), 0, 0, 0, weight, FALSE, FALSE, FALSE, DEFAULT_CHARSET, OUT_DEFAULT_PRECIS,
                        CLIP_DEFAULT_PRECIS, CLEARTYPE_QUALITY, DEFAULT_PITCH, UiFontName(display));
    oldFont_ = SelectObject(dc_, font_);
    TEXTMETRICW metric{};
    GetTextMetricsW(dc_, &metric);
    height_ = metric.tmHeight;
  }
  ~CrispText() {
    SelectObject(dc_, oldFont_);
    DeleteObject(font_);
    DeleteDC(dc_);
  }
  CrispText(const CrispText&) = delete;
  CrispText& operator=(const CrispText&) = delete;

  int Height() const { return height_; }

  // space required; with wrapping at most width wide
  SIZE Measure(const std::wstring& text, UINT format, int width) const {
    RECT rc{0, 0, width, 0};
    DrawTextW(dc_, text.c_str(), static_cast<int>(text.size()), &rc, (format & ~DT_END_ELLIPSIS) | DT_CALCRECT);
    return {rc.right, rc.bottom};
  }

  void Draw(Gdiplus::Bitmap& image, const RECT& area, const std::wstring& text, UINT format, COLORREF color) const {
    const int w = min(static_cast<int>(area.right), static_cast<int>(image.GetWidth())) - area.left;
    const int h = min(static_cast<int>(area.bottom), static_cast<int>(image.GetHeight())) - area.top;
    if (w <= 0 || h <= 0) return;
    BITMAPINFO info{};
    info.bmiHeader = {sizeof(BITMAPINFOHEADER), w, -h, 1, 32, BI_RGB};
    void* bits = nullptr;
    HBITMAP canvas = CreateDIBSection(dc_, &info, DIB_RGB_COLORS, &bits, nullptr, 0);
    if (!canvas) return;
    const HGDIOBJ oldCanvas = SelectObject(dc_, canvas);
    RECT rc{0, 0, w, h};
    SetBkColor(dc_, theme::kCard);
    ExtTextOutW(dc_, 0, 0, ETO_OPAQUE, &rc, nullptr, 0, nullptr);
    SetBkMode(dc_, TRANSPARENT);
    SetTextColor(dc_, color);
    DrawTextW(dc_, text.c_str(), static_cast<int>(text.size()), &rc, format);
    GdiFlush();
    const Gdiplus::Rect target(area.left, area.top, w, h);
    Gdiplus::BitmapData data;
    if (image.LockBits(&target, Gdiplus::ImageLockModeWrite, PixelFormat32bppPARGB, &data) == Gdiplus::Ok) {
      for (int y = 0; y < h; ++y) {
        const auto* from = static_cast<const DWORD*>(bits) + static_cast<size_t>(y) * w;
        auto* to = reinterpret_cast<DWORD*>(static_cast<BYTE*>(data.Scan0) + static_cast<ptrdiff_t>(y) * data.Stride);
        for (int x = 0; x < w; ++x) to[x] = from[x] | 0xFF000000;  // GDI leaves the opacity empty
      }
      image.UnlockBits(&data);
    }
    SelectObject(dc_, oldCanvas);
    DeleteObject(canvas);
  }

private:
  HDC dc_;
  HFONT font_ = nullptr;
  HGDIOBJ oldFont_ = nullptr;
  int height_ = 0;
};

constexpr UINT kOneLine = DT_SINGLELINE | DT_NOPREFIX | DT_END_ELLIPSIS;
constexpr UINT kWrapped = DT_WORDBREAK | DT_EDITCONTROL | DT_NOPREFIX;  // also wraps long file names

// if the text does not fit into the area, it is shortened in the middle: with file names the end stays readable
std::wstring Fit(const CrispText& font, const std::wstring& text, int width, int lines) {
  const auto fits = [&](const std::wstring& t) { return font.Measure(t, kWrapped, width).cy <= lines * font.Height(); };
  if (fits(text)) return text;
  const auto cut = [&](size_t keep) {
    size_t head = keep * 3 / 5, tail = text.size() - (keep - head);
    if (head && IS_HIGH_SURROGATE(text[head - 1])) --head;
    if (tail < text.size() && IS_LOW_SURROGATE(text[tail])) ++tail;
    return text.substr(0, head) + L"…" + text.substr(tail);
  };
  size_t low = 0, high = text.size();
  while (high - low > 1) {
    const size_t middle = (low + high) / 2;
    (fits(cut(middle)) ? low : high) = middle;
  }
  return cut(low);
}

void Prepare(Gdiplus::Graphics& g) {
  g.SetSmoothingMode(Gdiplus::SmoothingModeAntiAlias);
  g.SetPixelOffsetMode(Gdiplus::PixelOffsetModeHalf);
  g.SetTextRenderingHint(Gdiplus::TextRenderingHintAntiAliasGridFit);
}

// three passes of an average come very close to a bell curve and cost the same for any width
void Soften(std::vector<float>& m, int w, int h, float sigma) {
  const float r = (std::sqrt(4 * sigma * sigma + 1) - 1) / 2;
  const int whole = static_cast<int>(r);
  const float part = r - whole, scale = 1 / (2 * r + 1);
  std::vector<float> line(static_cast<size_t>(max(w, h)));
  const auto pass = [&](float* from, int length, int step) {
    for (int i = 0; i < length; ++i) line[i] = from[static_cast<ptrdiff_t>(i) * step];
    const auto at = [&](int i) { return i < 0 || i >= length ? 0.0f : line[i]; };
    float sum = 0;
    for (int i = -whole; i <= whole; ++i) sum += at(i);
    for (int i = 0; i < length; ++i) {
      from[static_cast<ptrdiff_t>(i) * step] = max(0.0f, sum + part * (at(i - whole - 1) + at(i + whole + 1))) * scale;
      sum += at(i + whole + 1) - at(i - whole);
    }
  };
  for (int n = 0; n < 3; ++n) {
    for (int y = 0; y < h; ++y) pass(&m[static_cast<size_t>(y) * w], w, 1);
    for (int x = 0; x < w; ++x) pass(&m[x], h, w);
  }
}

// picture with only the shadow of a card at x, y with size w × h
std::shared_ptr<Gdiplus::Bitmap> ShadowOf(int width, int height, float x, float y, float w, float h, float s) {
  auto image = std::make_shared<Gdiplus::Bitmap>(width, height, PixelFormat32bppPARGB);
  const Gdiplus::Rect all(0, 0, width, height);
  // The card may reach the edge of the picture (left: monitor edge). Room on that side, otherwise the shadow would get lighter there
  const int room = BleedOf(s), wide = width + room;
  std::vector<float> light(static_cast<size_t>(width) * height, 1.0f);
  for (const ShadowLayer& layer : kShadow) {
    Gdiplus::Bitmap shape(wide, height, PixelFormat32bppPARGB);
    {
      Gdiplus::Graphics g(&shape);
      Prepare(g);
      Gdiplus::GraphicsPath path;
      CardPath(path, x + room, y + layer.drop * s, w, h, kRadius * s);
      const Gdiplus::SolidBrush full(Gdiplus::Color(255, 0, 0, 0));
      g.FillPath(&full, &path);
    }
    std::vector<float> mask(static_cast<size_t>(wide) * height);
    Gdiplus::BitmapData data;
    const Gdiplus::Rect area(0, 0, wide, height);
    if (shape.LockBits(&area, Gdiplus::ImageLockModeRead, PixelFormat32bppPARGB, &data) != Gdiplus::Ok) return image;
    for (int row = 0; row < height; ++row) {
      const auto* line = reinterpret_cast<const uint32_t*>(static_cast<const BYTE*>(data.Scan0) + static_cast<ptrdiff_t>(row) * data.Stride);
      for (int i = 0; i < wide; ++i) mask[static_cast<size_t>(row) * wide + i] = static_cast<float>(line[i] >> 24) / 255.0f;
    }
    shape.UnlockBits(&data);
    Soften(mask, wide, height, layer.sigma * s);
    for (int row = 0; row < height; ++row)
      for (int i = 0; i < width; ++i) light[static_cast<size_t>(row) * width + i] *= 1 - layer.alpha * mask[static_cast<size_t>(row) * wide + room + i];
  }
  Gdiplus::BitmapData data;
  if (image->LockBits(&all, Gdiplus::ImageLockModeWrite, PixelFormat32bppPARGB, &data) != Gdiplus::Ok) return image;
  for (int row = 0; row < height; ++row) {
    auto* line = reinterpret_cast<uint32_t*>(static_cast<BYTE*>(data.Scan0) + static_cast<ptrdiff_t>(row) * data.Stride);
    for (int i = 0; i < width; ++i) line[i] = static_cast<uint32_t>(std::lround((1 - light[static_cast<size_t>(row) * width + i]) * 255)) << 24;
  }
  image->UnlockBits(&data);
  return image;
}

void DrawLayer(Gdiplus::Graphics& g, Gdiplus::Bitmap& image, int x, int y, double alpha = 1) {
  const int w = static_cast<int>(image.GetWidth()), h = static_cast<int>(image.GetHeight());
  if (x + w <= 0 || alpha <= 0) return;
  Gdiplus::ImageAttributes attributes;
  if (alpha < 1) {
    Gdiplus::ColorMatrix matrix = {{{1, 0, 0, 0, 0}, {0, 1, 0, 0, 0}, {0, 0, 1, 0, 0}, {0, 0, 0, static_cast<float>(alpha), 0}, {0, 0, 0, 0, 1}}};
    attributes.SetColorMatrix(&matrix);
  }
  g.DrawImage(&image, Gdiplus::Rect(x, y, w, h), 0, 0, w, h, Gdiplus::UnitPixel, alpha < 1 ? &attributes : nullptr);
}

} // namespace

bool Toast::Create(HINSTANCE instance) {
  Gdiplus::GdiplusStartupInput input;
  if (Gdiplus::GdiplusStartup(&gdiToken_, &input, nullptr) != Gdiplus::Ok) return false;
  WNDCLASSEXW wc = {};
  wc.cbSize = sizeof(wc);
  wc.lpfnWndProc = &Toast::WndProc;
  wc.hInstance = instance;
  wc.lpszClassName = kClass;
  RegisterClassExW(&wc);
  hwnd_ = CreateWindowExW(WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOPMOST | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW, kClass,
                          L"WrenClip", WS_POPUP, 0, 0, 1, 1, nullptr, nullptr, instance, this);
  if (!hwnd_) log::Error("Notifications: window could not be created");

  WNDCLASSEXW click = {};
  click.cbSize = sizeof(click);
  click.lpfnWndProc = &Toast::ClickProc;
  click.hInstance = instance;
  click.lpszClassName = kClickClass;
  click.hCursor = LoadCursorW(nullptr, IDC_HAND);
  click.hbrBackground = static_cast<HBRUSH>(GetStockObject(BLACK_BRUSH));
  RegisterClassExW(&click);
  click_ = CreateWindowExW(WS_EX_LAYERED | WS_EX_TOPMOST | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW, kClickClass, L"WrenClip", WS_POPUP, 0, 0, 1,
                           1, nullptr, nullptr, instance, this);
  // opacity 1 of 255: not visible, but clickable
  if (click_) SetLayeredWindowAttributes(click_, 0, 1, LWA_ALPHA);
  return hwnd_ != nullptr;
}

void Toast::Destroy() {
  items_.clear();  // the images must be released before GdiplusShutdown
  pending_.clear();
  pill_.reset();
  ReleaseCanvas();
  if (click_) {
    DestroyWindow(click_);
    click_ = nullptr;
    clickCards_.clear();
  }
  if (hwnd_) {
    DestroyWindow(hwnd_);
    hwnd_ = nullptr;
    interval_ = 0;
  }
  if (gdiToken_) {
    Gdiplus::GdiplusShutdown(gdiToken_);
    gdiToken_ = 0;
  }
}

void Toast::HideFromCapture(bool hide) {
  if (hwnd_ && hide != hidden_ && SetWindowDisplayAffinity(hwnd_, hide ? WDA_EXCLUDEFROMCAPTURE : WDA_NONE)) hidden_ = hide;
}

bool Toast::Show(ToastKind kind, const std::wstring& title, const std::wstring& text, const std::wstring& value, const RECT& area, UINT dpi, int top, bool picture) {
  if (!hwnd_) return false;
  const ULONGLONG now = NowMs();
  area_ = area;
  top_ = top;
  if (const UINT wanted = dpi ? dpi : 96; wanted != dpi_) {
    dpi_ = wanted;
    for (Item& i : items_) i.face.reset(), i.oldFace.reset(), i.sheet.reset(), i.colored.reset();
  }
  full_ = true;
  const ULONGLONG stay = StayOf(kind);
  // the same notification again (e.g. hotkey pressed several times): only extend
  const auto same = std::find_if(items_.begin(), items_.end(), [&](const Item& i) {
    return i.kind == kind && i.title == title && i.text == text && i.value == value && now < i.until + kSlideOut;
  });
  if (same != items_.end()) {
    if (picture) same->withPicture = true, same->picture.reset(), same->colored.reset(), same->dimmed.reset(), same->face.reset();  // the new image follows
    Hold(*same, now, now + stay);
    Tick();
    return true;
  }
  if (std::any_of(pending_.begin(), pending_.end(), [&](const Item& i) { return i.kind == kind && i.title == title && i.text == text && i.value == value; })) return true;
  // update cards do not wait in the queue: they count as reported, so they have to be visible now
  if (IsUpdate(kind) && items_.size() >= kMaxItems) return false;
  Item item;
  item.kind = kind;
  item.withPicture = picture;
  if (kind == ToastKind::ClipSaving) item.progress = 0;
  item.title = title;
  item.text = text;
  item.value = value;
  item.season = festive::Now();
  item.lively = item.season != festive::Season::None && festive::Moves();
  if (items_.size() >= kMaxItems) {
    // No more than three stack up: the rest waits behind the "+ n more" pill and moves up.
    // A running "Saving clip" notification always stays.
    if (pending_.size() >= kMaxPending) {
      const auto drop = std::find_if(pending_.begin(), pending_.end(), [](const Item& i) { return i.kind != ToastKind::Error && i.kind != ToastKind::ClipSaving; });
      pending_.erase(drop == pending_.end() ? pending_.begin() : drop);
    }
    pending_.push_back(std::move(item));
    Tick();
    return true;
  }
  item.shown = now;
  item.until = now + stay;
  items_.push_back(std::move(item));
  Tick();
  // the first drawing loads fonts; the motion only starts after that
  const ULONGLONG ready = NowMs();
  items_.back().shown = ready;
  items_.back().until = ready + stay;
  return true;
}

ULONGLONG Toast::StayOf(ToastKind kind) {
  if (kind == ToastKind::Update) return kSlideIn + kStayUpdateNotice;
  if (kind == ToastKind::SecurityUpdate) return kSlideIn + kStaySecurity;
  return kSlideIn + (kind == ToastKind::Error ? kStayError : kind == ToastKind::ClipSaving ? kStaySaving : kStay);
}

// brings in waiting notifications while there is room at the top: errors first, otherwise in order of arrival
void Toast::Promote(ULONGLONG now) {
  while (items_.size() < kMaxItems && !pending_.empty()) {
    auto next = std::find_if(pending_.begin(), pending_.end(), [](const Item& i) { return i.kind == ToastKind::Error; });
    if (next == pending_.end()) next = pending_.begin();
    Item item = std::move(*next);
    pending_.erase(next);
    item.shown = now;
    item.until = now + StayOf(item.kind);
    items_.push_back(std::move(item));
    full_ = true;
  }
  SetPill(!pending_.empty(), now);
}

double Toast::PillValue(ULONGLONG now) const {
  const double t = std::min(1.0, static_cast<double>(now - min(now, pillStart_)) / kPill);
  return pillFrom_ + ((pillOn_ ? 1.0 : 0.0) - pillFrom_) * EaseOut(t);
}

void Toast::SetPill(bool on, ULONGLONG now) {
  if (on == pillOn_) return;
  pillFrom_ = PillValue(now);
  pillStart_ = now;
  pillOn_ = on;
  full_ = true;
}

bool Toast::Update(ToastKind kind, const std::wstring& title, const std::wstring& text) {
  if (!hwnd_) return false;
  const ULONGLONG now = NowMs();
  const auto item = std::find_if(items_.begin(), items_.end(), [&](const Item& i) {
    return i.kind == ToastKind::ClipSaving && now < i.until + kSlideOut;
  });
  if (item == items_.end()) {
    // a ClipSaving that is still waiting is swapped out silently
    const auto waiting = std::find_if(pending_.begin(), pending_.end(), [](const Item& i) { return i.kind == ToastKind::ClipSaving; });
    if (waiting == pending_.end()) return false;
    waiting->kind = kind;
    waiting->title = title;
    waiting->text = text;
    if (kind != ToastKind::Error) waiting->progress = 1;
    return true;
  }
  item->kind = kind;
  item->title = title;
  item->text = text;
  item->progressFrom = item->progress;
  item->changed = now;
  item->oldFace = std::move(item->face);
  Hold(*item, now, now + (kind == ToastKind::Error ? kStayError : kStayUpdated));
  Tick();
  return true;
}

void Toast::SetPicture(const std::shared_ptr<const Picture>& picture) {
  bool any = false;
  for (std::vector<Item>* list : {&items_, &pending_}) {
    for (Item& i : *list) {
      if (!i.withPicture || i.picture) continue;
      i.picture = picture;
      i.pictured = NowMs();
      i.settled = false;
      if (!picture) i.withPicture = false, i.face.reset();
      any = true;
    }
  }
  if (any && hwnd_ && !items_.empty()) Tick();
}

// update the progress of the running clip; it glides, even if the disk writes in bursts
void Toast::Advance(Item& item, ULONGLONG now) {
  if (item.kind != ToastKind::ClipSaving) {
    if (item.kind == ToastKind::ClipSaved && item.changed)
      item.progress = item.progressFrom + (1 - item.progressFrom) * EaseOut(min(1.0, static_cast<double>(now - item.changed) / kChange));
    return;
  }
  const double target = progressSource_ ? std::clamp(progressSource_(), 0.0, 1.0) : 0.0;
  if (target > item.progress) item.progress += (target - item.progress) * 0.25;
  const int percent = min(99, static_cast<int>(item.progress * 100));  // 100 means done, and only Update says that
  if (percent == item.percent || now < item.counted + kCount) return;
  item.percent = percent;
  item.counted = now;
  item.face.reset();
}

// Keeps the notification until until. If it is already gliding out, it reverses at exactly this point
void Toast::Hold(Item& item, ULONGLONG now, ULONGLONG until) {
  if (now >= item.until) item.shown = now - static_cast<ULONGLONG>(Progress(now, item.shown, item.until) * kSlideIn);
  item.until = until;
  item.settled = false;
}

LRESULT CALLBACK Toast::WndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp) {
  if (msg == WM_NCCREATE)
    SetWindowLongPtrW(hwnd, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(reinterpret_cast<CREATESTRUCTW*>(lp)->lpCreateParams));
  auto* self = reinterpret_cast<Toast*>(GetWindowLongPtrW(hwnd, GWLP_USERDATA));
  if (msg == WM_TIMER && self && wp == kTimer) {
    self->Tick();
    return 0;
  }
  if (msg == WM_NCHITTEST) return HTTRANSPARENT;
  if (msg == WM_MOUSEACTIVATE) return MA_NOACTIVATE;
  return DefWindowProcW(hwnd, msg, wp, lp);
}

void Toast::DismissUpdates() {
  const ULONGLONG now = NowMs();
  bool any = std::erase_if(pending_, [](const Item& i) { return IsUpdate(i.kind); }) > 0;
  for (Item& i : items_) {
    if (!IsUpdate(i.kind) || now >= i.until) continue;
    i.until = now;
    i.settled = false;
    any = true;
  }
  if (any && hwnd_) Tick();
}

// place the click area exactly over the resting update cards; if there are none, it is gone
void Toast::PlaceClickArea(ULONGLONG now) {
  if (!click_) return;
  const float s = static_cast<float>(dpi_) / 96.0f;
  std::vector<RECT> cards;
  RECT bounds{};
  for (const Item& i : items_) {
    if (!IsUpdate(i.kind) || now < i.shown + kSlideIn || now >= i.until) continue;
    const RECT card{static_cast<int>(kMargin * s), i.y, i.width - BleedOf(s), i.y + i.height};
    cards.push_back(card);
    UnionRect(&bounds, &bounds, &card);
  }
  if (cards.empty()) {
    if (!clickCards_.empty()) ShowWindow(click_, SW_HIDE);
    clickCards_.clear();
    return;
  }
  for (RECT& card : cards) OffsetRect(&card, -bounds.left, -bounds.top);
  OffsetRect(&bounds, area_.left, area_.top + static_cast<int>(kTop * s) + top_ - BleedOf(s));
  const auto same = [](const RECT& a, const RECT& b) { return EqualRect(&a, &b) != FALSE; };
  const bool changed = !same(bounds, clickBounds_) || !std::equal(cards.begin(), cards.end(), clickCards_.begin(), clickCards_.end(), same);
  if (changed) {
    HRGN region = CreateRectRgn(0, 0, 0, 0);
    for (const RECT& card : cards) {
      HRGN part = CreateRectRgnIndirect(&card);
      CombineRgn(region, region, part, RGN_OR);
      DeleteObject(part);
    }
    SetWindowRgn(click_, region, FALSE);  // belongs to the window after that
  }
  clickBounds_ = bounds;
  clickCards_ = std::move(cards);
  SetWindowPos(click_, HWND_TOPMOST, bounds.left, bounds.top, bounds.right - bounds.left, bounds.bottom - bounds.top,
               SWP_NOACTIVATE | SWP_SHOWWINDOW);
}

void Toast::Click(int y) {
  const ULONGLONG now = NowMs();
  y += clickBounds_.top - (area_.top + static_cast<int>(kTop * static_cast<float>(dpi_) / 96.0f) + top_ - BleedOf(static_cast<float>(dpi_) / 96.0f));
  for (Item& i : items_) {
    if (!IsUpdate(i.kind) || y < i.y || y >= i.y + i.height || now >= i.until) continue;
    i.until = now;
    i.settled = false;
    Tick();
    if (onClick_) onClick_();
    return;
  }
}

LRESULT CALLBACK Toast::ClickProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp) {
  if (msg == WM_NCCREATE)
    SetWindowLongPtrW(hwnd, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(reinterpret_cast<CREATESTRUCTW*>(lp)->lpCreateParams));
  auto* self = reinterpret_cast<Toast*>(GetWindowLongPtrW(hwnd, GWLP_USERDATA));
  if (msg == WM_MOUSEACTIVATE) return MA_NOACTIVATE;
  if (msg == WM_LBUTTONUP && self) {
    self->Click(static_cast<short>(HIWORD(lp)));
    return 0;
  }
  return DefWindowProcW(hwnd, msg, wp, lp);
}

void Toast::Tick() {
  const ULONGLONG now = NowMs();
  if (std::erase_if(items_, [now](const Item& i) { return now >= i.until + kSlideOut; })) full_ = true;
  Promote(now);
  if (items_.empty()) {
    KillTimer(hwnd_, kTimer);
    interval_ = 0;
    if (frames_) log::Debug("Notification: {} frames in motion, longest gap {} ms", frames_, longestGap_);
    lastFrame_ = longestGap_ = 0;
    frames_ = 0;
    ShowWindow(hwnd_, SW_HIDE);
    ReleaseCanvas();
    PlaceClickArea(now);
    return;
  }
  Render(now);
  if (interval_ == kFrame && lastFrame_) longestGap_ = max(longestGap_, now - lastFrame_), ++frames_;
  lastFrame_ = now;
  UINT frame = 0;
  ULONGLONG wait = ~0ull;
  if (now < pillStart_ + kPill) frame = kFrame;
  for (const Item& i : items_) {
    if (!i.settled) frame = kFrame;
    else if (i.kind == ToastKind::ClipSaving && !frame) frame = kFrameLine;
    if (now < i.until) wait = min(wait, i.until - now);
  }
  if (frame && interval_ == frame) return;  // the timer is already running; set anew it would fire irregularly
  interval_ = frame;
  SetTimer(hwnd_, kTimer, frame ? frame : static_cast<UINT>(max(wait, 10ull)), nullptr);
}

// predraws the static parts of a notification once; while gliding they are only moved
void Toast::Build(Item& item) {
  const float s = static_cast<float>(dpi_) / 96.0f;
  const auto px = [s](float v) { return static_cast<int>(std::round(v * s)); };
  const int bleed = BleedOf(s), margin = px(kMargin), w = px(kWidth);

  const CrispText titleFont(kTitle * s, FW_SEMIBOLD), textFont(kText * s, FW_NORMAL), valueFont(kValue * s, FW_SEMIBOLD, /*display=*/true);
  const int left = px(kInset + kField + kPad), gap = px(2);
  const int right = w - (item.withPicture ? px(kPictureWidth + kPicturePad) : 0) - px(kPad);
  const int valueWidth = item.value.empty() ? 0 : static_cast<int>(valueFont.Measure(item.value, kOneLine, 0).cx);
  const int textRight = right - (valueWidth ? valueWidth + px(kPad) : 0);
  std::wstring text;
  int textHeight = 0;
  if (!item.text.empty()) {
    const std::wstring full = item.kind == ToastKind::ClipSaving ? TrFormat(L"{}, {} %", item.text, item.percent) : item.text;
    // error texts must be fully readable
    text = Fit(textFont, full, textRight - left, item.kind == ToastKind::Error ? 12 : 3);
    textHeight = gap + static_cast<int>(textFont.Measure(text, kWrapped, textRight - left).cy);
  }
  const int content = titleFont.Height() + textHeight;
  const int h = max(px(kHeight), content + 2 * px(kPadY));
  item.width = margin + w + bleed;
  item.height = h;

  if (!item.sheet || static_cast<int>(item.sheet->GetHeight()) != h + 2 * bleed) {
    item.sheet = ShadowOf(item.width, h + 2 * bleed, static_cast<float>(margin), static_cast<float>(bleed), static_cast<float>(w), static_cast<float>(h), s);
  }

  item.face = std::make_shared<Gdiplus::Bitmap>(w, h, PixelFormat32bppPARGB);
  {
    Gdiplus::Graphics g(item.face.get());
    Prepare(g);
    const float edge = max(1.0f, s);
    Gdiplus::GraphicsPath card, rim;
    CardPath(card, 0, 0, static_cast<float>(w), static_cast<float>(h), kRadius * s);
    const Gdiplus::SolidBrush ground(ToColor(theme::kCard, 1)), field(ToColor(LookOf(item.kind).field, 1));
    g.FillPath(&ground, &card);
    CardPath(rim, edge / 2, edge / 2, w - edge, h - edge, kRadius * s - edge / 2);
    const Gdiplus::Pen pen(ToColor(theme::kEdge, 1), edge);
    g.DrawPath(&pen, &rim);
    // tile level with the first lines, even if an error text makes the card taller
    Gdiplus::GraphicsPath tile;
    const int side = px(kField);
    CardPath(tile, static_cast<float>(px(kInset)), static_cast<float>((min(h, px(kHeight)) - side) / 2), static_cast<float>(side), static_cast<float>(side), kFieldRadius * s);
    g.FillPath(&field, &tile);
  }
  const int top = (h - content) / 2;
  titleFont.Draw(*item.face, {left, top, textRight, top + titleFont.Height()}, item.title, kOneLine, theme::kText);
  if (!text.empty())
    textFont.Draw(*item.face, {left, top + titleFont.Height() + gap, textRight, top + titleFont.Height() + textHeight}, text, kWrapped, theme::kMuted);
  if (valueWidth) {
    const int y = (h - valueFont.Height()) / 2;
    valueFont.Draw(*item.face, {right - valueWidth, y, right, y + valueFont.Height()}, item.value, kOneLine, theme::kText);
  }

  if (item.oldFace && (item.oldFace->GetWidth() != item.face->GetWidth() || item.oldFace->GetHeight() != item.face->GetHeight()))
    item.oldFace.reset();
}

// area of the image in the drawing surface when the card is in place
Gdiplus::Rect Toast::PictureOf(const Item& item) const {
  const float s = static_cast<float>(dpi_) / 96.0f;
  const auto px = [s](float v) { return static_cast<int>(std::round(v * s)); };
  return {px(kMargin) + px(kWidth) - px(kPicturePad) - px(kPictureWidth), item.y + (min(item.height, px(kHeight)) - px(kPictureHeight)) / 2,
          px(kPictureWidth), px(kPictureHeight)};
}

// the image once in target size, in color and dark gray; fills the area, what sticks out is cut off
void Toast::BuildPicture(Item& item) {
  const Gdiplus::Rect place = PictureOf(item);
  const Picture& p = *item.picture;
  Gdiplus::Bitmap source(p.width, p.height, p.width * 4, PixelFormat32bppRGB, reinterpret_cast<BYTE*>(const_cast<uint32_t*>(p.pixels.data())));
  const float scale = max(static_cast<float>(place.Width) / p.width, static_cast<float>(place.Height) / p.height);
  const float w = place.Width / scale, h = place.Height / scale;
  Gdiplus::ColorMatrix grey = {};
  for (int from = 0; from < 3; ++from)
    for (int to = 0; to < 3; ++to) grey.m[from][to] = (from == 0 ? 0.2126f : from == 1 ? 0.7152f : 0.0722f) * 0.42f;
  grey.m[3][3] = grey.m[4][4] = 1;
  std::shared_ptr<Gdiplus::Bitmap> done[2];
  for (const bool dim : {false, true}) {
    Gdiplus::Bitmap flat(place.Width, place.Height, PixelFormat32bppPARGB);
    {
      Gdiplus::Graphics g(&flat);
      g.SetInterpolationMode(Gdiplus::InterpolationModeHighQualityBicubic);
      g.SetPixelOffsetMode(Gdiplus::PixelOffsetModeHalf);
      Gdiplus::ImageAttributes attributes;
      attributes.SetWrapMode(Gdiplus::WrapModeTileFlipXY);  // otherwise the edge becomes transparent
      if (dim) attributes.SetColorMatrix(&grey);
      g.DrawImage(&source, Gdiplus::RectF(0, 0, static_cast<float>(place.Width), static_cast<float>(place.Height)), (p.width - w) / 2,
                  (p.height - h) / 2, w, h, Gdiplus::UnitPixel, &attributes);
    }
    auto image = std::make_shared<Gdiplus::Bitmap>(place.Width, place.Height, PixelFormat32bppPARGB);
    Gdiplus::Graphics g(image.get());
    Prepare(g);
    Gdiplus::GraphicsPath path;
    CardPath(path, 0, 0, static_cast<float>(place.Width), static_cast<float>(place.Height), kPictureRadius * static_cast<float>(dpi_) / 96.0f);
    const Gdiplus::TextureBrush brush(&flat);
    g.FillPath(&brush, &path);
    // fine border, otherwise a dark image gets lost in the card
    const float s = static_cast<float>(dpi_) / 96.0f, edge = max(1.0f, s);
    Gdiplus::GraphicsPath rim;
    CardPath(rim, edge / 2, edge / 2, place.Width - edge, place.Height - edge, kPictureRadius * s - edge / 2);
    const Gdiplus::Pen pen(ToColor(theme::kEdge, 1), edge);
    g.DrawPath(&pen, &rim);
    done[dim] = std::move(image);
  }
  item.colored = std::move(done[0]);  // always both together
  item.dimmed = std::move(done[1]);
}

// one motion for the whole card. Whole pixels, so that edges and text do not flicker
int Toast::ShiftOf(const Item& item, ULONGLONG now) {
  return static_cast<int>(std::round((EaseOut(Progress(now, item.shown, item.until)) - 1) * item.width));
}

// when the sparks of New Year's Eve start: once a clip or a recording is saved
ULONGLONG Toast::SparkOf(const Item& item) {
  if (item.kind != ToastKind::Saved && item.kind != ToastKind::ClipSaved) return ~0ull - kFestive;  // never
  return item.changed ? item.changed : item.shown + kSlideIn / 2;
}

// Christmas: a cap of snow on the card. New Year's Eve: confetti on its edge, and when something was saved a short circle of sparks
// around the tile, built from the ticks of the Replay ruler. Same shapes as in the window (settings/Festive.cs), never outside the card's own area
void Toast::DrawFestive(Gdiplus::Graphics& g, const Item& item, int left, ULONGLONG now) const {
  const float s = static_cast<float>(dpi_) / 96.0f, w = kWidth;
  const auto corner = [](float d) { return d >= kRadius ? 0.0f : kRadius - std::sqrt(max(0.0f, kRadius * kRadius - (kRadius - d) * (kRadius - d))); };
  const Gdiplus::GraphicsState state = g.Save();
  g.TranslateTransform(static_cast<float>(left), static_cast<float>(item.y));
  g.ScaleTransform(s, s);
  if (item.season == festive::Season::Christmas) {
    const double grown = item.lively ? 1 - std::pow(1 - Part(static_cast<double>(now - min(now, item.shown)), kSlideIn / 2.0, kSlideIn / 2.0 + kFestive), 3) : 1;
    if (grown > 0.02) {
      const float high = 11 * static_cast<float>(grown), low = static_cast<float>(grown);
      const auto noise = [](float x, float seed) {
        return 0.5f + 0.5f * (std::sin(x * 1.7f + seed * 3.1f) * 0.5f + std::sin(x * 3.9f + seed * 7.7f) * 0.3f + std::sin(x * 7.3f + seed * 1.3f) * 0.2f);
      };
      constexpr int n = 40;
      for (const bool shade : {true, false}) {
        std::vector<Gdiplus::PointF> edge;
        for (int i = 0; i <= n; ++i) {
          const float x = 3 + (w - 6) * i / n, d = min(x, w - x), thin = min(1.0f, std::pow(d / 46, 0.55f));
          edge.emplace_back(x, corner(d) - high * thin * (0.5f + 0.5f * noise(x / 62, 5)));
        }
        for (int i = n; i >= 0; --i) {
          const float x = 3 + (w - 6) * i / n, d = min(x, w - x), thin = min(1.0f, std::pow(d / 46, 0.55f));
          const float drip = max(0.0f, noise(x / 19, 9) - 0.42f) * 1.75f;
          edge.emplace_back(x, corner(d) + thin * (2 * low + high * 0.62f * drip) - (shade ? 0 : high * 0.17f));
        }
        const Gdiplus::SolidBrush snow(shade ? Gdiplus::Color(255, 0xB9, 0xCB, 0xE4) : Gdiplus::Color(255, 0xF6, 0xF9, 0xFE));
        g.FillClosedCurve(&snow, edge.data(), static_cast<INT>(edge.size()), Gdiplus::FillModeWinding, 0.4f);
      }
    }
  } else if (item.season == festive::Season::NewYear) {
    const auto strip = [&](COLORREF color, double alpha, float width, float x0, float y0, float x1, float y1) {
      Gdiplus::Pen pen(ToColor(color, alpha), width);
      pen.SetStartCap(Gdiplus::LineCapRound);
      pen.SetEndCap(Gdiplus::LineCapRound);
      g.DrawLine(&pen, x0, y0, x1, y1);
    };
    const COLORREF accent = theme::Accent(), cream = RGB(0xFF, 0xF1, 0xCF);
    const COLORREF paper[] = {accent, accent, cream, RGB(0xE5, 0x38, 0x3B), RGB(0xA7, 0x8B, 0xFA), RGB(0x3F, 0xB5, 0x6C)};
    unsigned seed = 3917;  // the same confetti every time, so that it does not flicker
    const auto next = [&seed] {
      seed = seed * 1103515245u + 12345u;
      return static_cast<float>(seed >> 16 & 0x7FFF) / 32768.0f;
    };
    for (int i = 0; i < 17; ++i) {
      const float u = next(), x = 8 + (w - 16) * (next() < 0.5f ? u * u * 0.5f : 1 - u * u * 0.5f), d = min(x, w - x);
      const float y = corner(d) - 1 - next() * std::clamp(1 - d / 170, 0.0f, 1.0f) * 7;
      const float turn = next() < 0.75f ? (next() - 0.5f) * 0.7f : next() * 3, half = 2.2f + next() * 3.0f, dx = std::cos(turn) * half, dy = std::sin(turn) * half;
      strip(paper[static_cast<int>(next() * 6) % 6], 1, 3.2f, x - dx, y - dy, x + dx, y + dy);
    }
    const ULONGLONG start = SparkOf(item);
    if (item.lively && now >= start && now < start + kFestive) {
      const float t = static_cast<float>(now - start) / kFestive, out = 1 - std::pow(1 - t, 3.0f), cx = kInset + kField / 2, cy = kHeight / 2;
      for (int i = 0; i < 36; ++i) {
        const bool tall = i % 6 == 0;
        const float a = i * 0.174533f, outer = 27 + out * (tall ? 36 : 28), inner = outer - (tall ? 15 : 9) * (1 - t), x = std::cos(a), y = std::sin(a);
        strip(tall ? cream : accent, 1 - t, 2.4f, cx + x * inner, cy + y * inner, cx + x * outer, cy + y * outer);
      }
    }
  }
  g.Restore(state);
}

// All shadows before the first card: they reach further than the gap and would otherwise darken the card above
void Toast::DrawShadow(Gdiplus::Graphics& g, const Item& item, ULONGLONG now) {
  DrawLayer(g, *item.sheet, ShiftOf(item, now), item.y - BleedOf(static_cast<float>(dpi_) / 96.0f));
}

void Toast::DrawItem(Gdiplus::Graphics& g, Item& item, ULONGLONG now) {
  const float s = static_cast<float>(dpi_) / 96.0f;
  const Look look = LookOf(item.kind);
  const double change = item.changed ? min(1.0, static_cast<double>(now - item.changed) / kChange) : 1.0;

  const int shift = ShiftOf(item, now);
  const int x = shift + static_cast<int>(std::round(kMargin * s));
  DrawLayer(g, *item.face, x, item.y);
  if (item.oldFace) DrawLayer(g, *item.oldFace, x, item.y, 1 - Part(change, 0, 0.6));

  // icon in the middle of the tile
  const float cx = static_cast<float>(x) + (kInset + kField / 2) * s;
  const float cy = static_cast<float>(item.y) + min(static_cast<float>(item.height) / 2, kHeight * s / 2);
  const float size = kGlyph * s * static_cast<float>(item.changed ? EaseBack(Part(change, 0.2, 1)) : 1.0);
  if (size > s) DrawIcon(g, look.glyph, cx, cy, size, ToColor(look.symbol, 1));
  if (item.season != festive::Season::None) DrawFestive(g, item, x, now);

  if (!item.withPicture) return;
  Gdiplus::Rect place = PictureOf(item);
  place.X += shift;
  const double fade = item.picture ? min(1.0, static_cast<double>(now - min(now, item.pictured)) / kFadePicture) : 0;
  if (fade < 1) {
    // while the image is on its way, an empty area keeps the space free
    Gdiplus::GraphicsPath path;
    CardPath(path, static_cast<float>(place.X), static_cast<float>(place.Y), static_cast<float>(place.Width), static_cast<float>(place.Height), kPictureRadius * s);
    const Gdiplus::SolidBrush empty(ToColor(theme::kRow, 1));
    g.FillPath(&empty, &path);
  }
  if (!item.colored) return;
  const int filled = static_cast<int>(std::round(item.progress * place.Width));
  if (filled < place.Width) DrawLayer(g, *item.dimmed, place.X, place.Y, fade);
  if (filled >= place.Width) {
    DrawLayer(g, *item.colored, place.X, place.Y, fade);
  } else if (filled > 0) {
    // the written part in color, a line at its edge; if the clip fails, it stays there in red
    const Gdiplus::GraphicsState state = g.Save();
    g.SetClip(Gdiplus::Rect(place.X, place.Y, filled, place.Height), Gdiplus::CombineModeIntersect);
    DrawLayer(g, *item.colored, place.X, place.Y, fade);
    g.Restore(state);
    const int thick = max(2, static_cast<int>(std::round(2 * s)));
    const Gdiplus::SolidBrush line(ToColor(item.kind == ToastKind::Error ? theme::kDanger : theme::Accent(), fade));
    g.FillRectangle(&line, place.X + std::clamp(filled - thick / 2, 0, place.Width - thick), place.Y, thick, place.Height);
  }
}

// "+ n more" below the last card: the same surface in small, flush with the cards
void Toast::BuildPill(int count) {
  const float s = static_cast<float>(dpi_) / 96.0f;
  const std::wstring text = TrFormat(L"+ {} weitere", count);
  const CrispText font(13 * s, FW_SEMIBOLD);
  const int textWidth = static_cast<int>(font.Measure(text, kOneLine, 0).cx);
  const int margin = static_cast<int>(std::round(kMargin * s)), pad = static_cast<int>(std::round(12 * s));
  const int h = static_cast<int>(std::round(30 * s)), left = margin + pad, w = left + textWidth + pad;
  auto image = std::make_shared<Gdiplus::Bitmap>(w, h, PixelFormat32bppPARGB);
  {
    Gdiplus::Graphics g(image.get());
    Prepare(g);
    const float edge = max(1.0f, s);
    Gdiplus::GraphicsPath path;
    CardPath(path, margin + edge / 2, edge / 2, w - margin - edge, h - edge, kRadius * s - edge / 2);
    const Gdiplus::SolidBrush body(ToColor(theme::kCard, 1));
    g.FillPath(&body, &path);
    const Gdiplus::Pen rim(ToColor(theme::kEdge, 1), edge);
    g.DrawPath(&rim, &path);
  }
  font.Draw(*image, {left, (h - font.Height()) / 2, left + textWidth, (h - font.Height()) / 2 + font.Height()}, text, kOneLine, theme::kMuted);
  pill_ = std::move(image);
  pillCount_ = count;
  pillDpi_ = dpi_;
  full_ = true;
}

void Toast::DrawPill(Gdiplus::Graphics& g, ULONGLONG now) {
  const double v = PillValue(now);
  if (v <= 0.001) return;
  const int w = static_cast<int>(pill_->GetWidth());
  DrawLayer(g, *pill_, static_cast<int>(std::round((EaseOut(v) - 1) * w)), pillY_, std::min(1.0, v * 1.6));
}

void Toast::Render(ULONGLONG now) {
  const float s = static_cast<float>(dpi_) / 96.0f;
  const int gap = static_cast<int>(std::round(10 * s)), bleed = BleedOf(s);

  // new accent color: rebuild the predrawn images
  if (const COLORREF accent = theme::Accent(); accent != accent_) {
    accent_ = accent;
    for (Item& i : items_) i.face.reset(), i.oldFace.reset();  // shadow and image do not depend on the color
    if (pill_) BuildPill(pillCount_);
    full_ = true;
  }

  SIZE size = {0, bleed};
  for (Item& i : items_) {
    Advance(i, now);
    if (!i.face) {
      // new percentage: the card keeps its size, so redrawing just the card is enough
      const int height = i.height;
      Build(i);
      if (i.height != height) full_ = true;
      i.settled = false;
    }
    if (i.withPicture && i.picture && !i.colored) BuildPicture(i);
    i.y = size.cy;
    size.cx = max(size.cx, static_cast<LONG>(i.width));
    size.cy += i.height + gap;
  }
  size.cy += bleed - gap;
  const int pillGap = static_cast<int>(std::round(7 * s));
  const bool pillShown = pillOn_ || now < pillStart_ + kPill;
  if (pillShown) {
    if (!pill_ || pillDpi_ != dpi_ || (!pending_.empty() && pillCount_ != static_cast<int>(pending_.size()))) BuildPill(static_cast<int>(pending_.size()));
    if (pill_) {
      pillY_ = size.cy - bleed + pillGap;
      size.cx = max(size.cx, static_cast<LONG>(pill_->GetWidth()));
      size.cy += pillGap + static_cast<LONG>(pill_->GetHeight());
    }
  }

  HDC screen = GetDC(nullptr);
  if (size.cx != size_.cx || size.cy != size_.cy || !canvas_) {
    ReleaseCanvas();
    BITMAPINFO info = {};
    info.bmiHeader = {sizeof(BITMAPINFOHEADER), size.cx, -size.cy, 1, 32, BI_RGB, 0, 0, 0, 0, 0};
    canvas_ = CreateCompatibleDC(screen);
    dib_ = CreateDIBSection(screen, &info, DIB_RGB_COLORS, &bits_, nullptr, 0);
    if (!canvas_ || !dib_) {
      ReleaseCanvas();
      ReleaseDC(nullptr, screen);
      return;
    }
    oldBitmap_ = SelectObject(canvas_, dib_);
    size_ = size;
    full_ = true;
  }

  if (pillShown && pill_ && now < pillStart_ + kPill) full_ = true;  // gliding pill: redraw entirely
  // only what moves is redrawn: the whole notification or just its image
  Gdiplus::Rect dirty(0, 0, full_ ? size.cx : 0, full_ ? size.cy : 0);
  const auto add = [&](const Gdiplus::Rect& r) {
    if (dirty.IsEmptyArea()) dirty = r;
    else Gdiplus::Rect::Union(dirty, dirty, r);
  };
  for (Item& i : items_) {
    const bool moving = now < i.shown + kSlideIn || now >= i.until || (i.changed && now < i.changed + kChange) ||
                        (i.picture && now < i.pictured + kFadePicture) ||
                        (i.lively && (now < i.shown + kSlideIn / 2 + kFestive || (i.changed && now < i.changed + kFestive)));
    if (moving || !i.settled) {
      add({0, i.y - bleed, i.width, i.height + 2 * bleed});
    } else if (i.kind == ToastKind::ClipSaving) {
      if (i.colored) add(PictureOf(i));
    }
    i.settled = !moving;  // this way the last frame of a motion still gets drawn
    if (i.changed && now >= i.changed + kChange) i.oldFace.reset();
  }
  dirty.Intersect(Gdiplus::Rect(0, 0, size.cx, size.cy));
  if (!dirty.IsEmptyArea()) {
    GdiFlush();
    {
      Gdiplus::Bitmap target(size.cx, size.cy, size.cx * 4, PixelFormat32bppPARGB, static_cast<BYTE*>(bits_));
      Gdiplus::Graphics g(&target);
      g.SetClip(dirty);
      g.Clear(Gdiplus::Color(0, 0, 0, 0));
      const auto touched = [&](const Item& i) { return dirty.IntersectsWith(Gdiplus::Rect(0, i.y - bleed, i.width, i.height + 2 * bleed)); };
      Prepare(g);
      for (const Item& i : items_)
        if (touched(i)) DrawShadow(g, i, now);
      for (Item& i : items_) {
        if (!touched(i)) continue;
        Prepare(g);
        DrawItem(g, i, now);
      }
      if (pillShown && pill_) DrawPill(g, now);
    }
    // the window starts at the monitor edge: the notification is cut off there, nothing reaches onto the neighboring monitor
    POINT pos = {area_.left, area_.top + static_cast<int>(kTop * s) + top_ - bleed}, src = {0, 0};
    BLENDFUNCTION blend = {AC_SRC_OVER, 0, 255, AC_SRC_ALPHA};
    const RECT changed = {dirty.GetLeft(), dirty.GetTop(), dirty.GetRight(), dirty.GetBottom()};
    UPDATELAYEREDWINDOWINFO update = {sizeof(update), screen, &pos, &size, canvas_, &src, 0, &blend, ULW_ALPHA, full_ ? nullptr : &changed};
    UpdateLayeredWindowIndirect(hwnd_, &update);
  }
  ReleaseDC(nullptr, screen);
  if (full_) SetWindowPos(hwnd_, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
  full_ = false;
  PlaceClickArea(now);  // after raising: the click area lies above it
}

int Toast::Still(const std::wstring& outFile, const std::vector<Card>& cards, const std::wstring& pictureFile, festive::Season season) {
  Toast toast;  // without a window: only the images
  Gdiplus::GdiplusStartupInput input;
  if (cards.empty() || Gdiplus::GdiplusStartup(&toast.gdiToken_, &input, nullptr) != Gdiplus::Ok) return 1;
  const int gap = 10, bleed = BleedOf(1);
  std::shared_ptr<Picture> picture;
  if (Gdiplus::Bitmap source(pictureFile.c_str()); !pictureFile.empty() && source.GetLastStatus() == Gdiplus::Ok) {
    picture = std::make_shared<Picture>();
    picture->width = 320;
    picture->height = 180;
    picture->pixels.resize(320 * 180);
    Gdiplus::Bitmap reduced(320, 180, 320 * 4, PixelFormat32bppRGB, reinterpret_cast<BYTE*>(picture->pixels.data()));
    Gdiplus::Graphics g(&reduced);
    g.SetInterpolationMode(Gdiplus::InterpolationModeHighQualityBicubic);
    g.DrawImage(&source, Gdiplus::Rect(0, 0, 320, 180));
  }
  int width = 0, height = bleed;
  for (const Card& card : cards) {
    Item item;
    item.kind = card.kind;
    item.withPicture = card.progress >= 0;
    if (item.withPicture) item.picture = picture, item.progress = card.progress;
    item.percent = static_cast<int>(item.progress * 100);
    item.title = card.title;
    item.text = card.text;
    item.value = card.value;
    item.season = season;
    item.lively = season == festive::Season::NewYear && (card.kind == ToastKind::Saved || card.kind == ToastKind::ClipSaved);
    toast.Build(item);
    if (item.picture) toast.BuildPicture(item);
    item.y = height;
    width = max(width, item.width);
    height += item.height + gap;
    toast.items_.push_back(std::move(item));
  }
  height += bleed - gap;
  width += 16;
  std::vector<DWORD> pixels(static_cast<size_t>(width) * height);
  {
    Gdiplus::Bitmap canvas(width, height, width * 4, PixelFormat32bppRGB, reinterpret_cast<BYTE*>(pixels.data()));
    Gdiplus::Graphics g(&canvas);
    g.Clear(Gdiplus::Color(0x60, 0x66, 0x70));
    for (Item& i : toast.items_) {
      i.shown = 0;
      i.until = ~0ull;
      Prepare(g);
      toast.DrawShadow(g, i, kSlideIn * 2 - 200);
    }
    for (Item& i : toast.items_) {
      Prepare(g);
      toast.DrawItem(g, i, kSlideIn * 2 - 200);
    }
  }
  BITMAPINFOHEADER ih = {sizeof(ih), width, -height, 1, 32};  // negative height: top row first
  BITMAPFILEHEADER fh = {};
  fh.bfType = 0x4D42;
  fh.bfOffBits = sizeof(fh) + sizeof(ih);
  fh.bfSize = fh.bfOffBits + static_cast<DWORD>(pixels.size() * 4);
  HANDLE file = CreateFileW(outFile.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
  if (file == INVALID_HANDLE_VALUE) return 1;
  DWORD written = 0;
  const bool ok = WriteFile(file, &fh, sizeof(fh), &written, nullptr) && WriteFile(file, &ih, sizeof(ih), &written, nullptr) &&
                  WriteFile(file, pixels.data(), static_cast<DWORD>(pixels.size() * 4), &written, nullptr);
  CloseHandle(file);
  return ok ? 0 : 1;
}

void Toast::ReleaseCanvas() {
  if (canvas_ && oldBitmap_) SelectObject(canvas_, oldBitmap_);
  if (dib_) DeleteObject(dib_);
  if (canvas_) DeleteDC(canvas_);
  canvas_ = nullptr;
  dib_ = nullptr;
  oldBitmap_ = nullptr;
  bits_ = nullptr;
  size_ = {};
}

} // namespace wrenclip
