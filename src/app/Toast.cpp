// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "app/Toast.h"

#include <algorithm>
#include <array>
#include <cmath>
using std::max;  // gdiplus.h uses min/max although NOMINMAX is set
using std::min;
#include <objidl.h>
#include <gdiplus.h>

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
constexpr ULONGLONG kSlideIn = 800, kSlideOut = 460;  // until everything stands still, until everything is gone
constexpr ULONGLONG kFestive = 1550;  // the snow grows on the card, or the sparks fly
constexpr ULONGLONG kChange = 500;    // transition from "saving" to "saved", with the check mark
constexpr UINT kFrame = 10;          // interval during the motion (Windows rounds to about 16 ms)
constexpr ULONGLONG kStay = 4000, kStayError = 7000, kStayUpdated = 3000;
// "saving" is replaced as soon as the clip is there. If that takes longer (gently in a game), it doesn't stay on the screen:
// the finished clip then gets a card of its own
constexpr ULONGLONG kStaySaving = 6000;
constexpr size_t kMaxItems = 3;
constexpr size_t kMaxPending = 24;  // this many wait at most; beyond that the oldest ordinary notification is dropped
constexpr ULONGLONG kPill = 320;    // sliding the "+ n more" pill in and out
constexpr float kTop = 88;  // distance to the top screen edge at 96 dpi

// the line on the left: what it is about
COLORREF ColorOf(ToastKind kind) {
  switch (kind) {
    case ToastKind::Recording:
    case ToastKind::ReplayOn:
    case ToastKind::SecurityUpdate:
    case ToastKind::Error: return theme::kLiveFill;
    case ToastKind::Saved:
    case ToastKind::ClipSaved:
    case ToastKind::ClipSaving: return theme::Accent();
    case ToastKind::Update: return theme::kUpdateFill;
    default: return theme::kMuted;
  }
}

bool HasCheck(ToastKind kind) { return kind == ToastKind::Saved || kind == ToastKind::ClipSaved; }

// dimensions at 96 dpi, the same for all notifications
constexpr COLORREF kField = RGB(0x10, 0x10, 0x10);
constexpr float kHeight = 54, kLine = 4, kRadius = 5;  // only the corners away from the screen edge are rounded
constexpr float kLogo = 34, kLogoX = 17;
constexpr float kTextX = 64, kPadRight = 22, kPadY = 9;
constexpr float kCheckGap = 14, kCheckRoom = 44;       // from the text to the check mark, from the text to the edge with it
constexpr float kTitle = 16.5f, kText = 13.5f, kMaxText = 400;
constexpr float kHead = 14;                            // room above a card for snow and confetti

int HeadOf(float s) { return static_cast<int>(std::ceil(kHead * s)); }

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

// section from..to of the motion as 0..1
double Part(double p, double from, double to) { return std::clamp((p - from) / (to - from), 0.0, 1.0); }
double EaseOut(double t) { return 1 - std::pow(1 - t, 4); }
double EaseBoth(double t) { return t < 0.5 ? 4 * t * t * t : 1 - std::pow(2 - 2 * t, 3) / 2; }

Gdiplus::Color ToColor(COLORREF c, double alpha) {
  return Gdiplus::Color(static_cast<BYTE>(std::clamp(alpha, 0.0, 1.0) * 255), GetRValue(c), GetGValue(c), GetBValue(c));
}

// field that hangs on the left edge: only the right corners are rounded
void FieldPath(Gdiplus::GraphicsPath& path, float y, float w, float h, float r) {
  r = min(r, min(w, h / 2));
  if (r < 0.5f) {
    path.AddRectangle(Gdiplus::RectF(0, y, w, h));
    return;
  }
  const float d = r * 2;
  path.AddLine(0.0f, y, w - r, y);
  path.AddArc(w - d, y, d, d, 270, 90);
  path.AddArc(w - d, y + h - d, d, d, 0, 90);
  path.AddLine(w - r, y + h, 0.0f, y + h);
  path.CloseFigure();
}

// the wren (res/wrenclip.ico, settings/App.xaml), predrawn so that it can fade in as a whole
std::shared_ptr<Gdiplus::Bitmap> DrawLogo(int size) {
  auto image = std::make_shared<Gdiplus::Bitmap>(size, size, PixelFormat32bppPARGB);
  Gdiplus::Graphics g(image.get());
  g.SetSmoothingMode(Gdiplus::SmoothingModeAntiAlias);
  g.SetPixelOffsetMode(Gdiplus::PixelOffsetModeHalf);
  g.ScaleTransform(size / 64.0f, size / 64.0f);
  const auto fill = [&](const Gdiplus::GraphicsPath& path, COLORREF color) {
    const Gdiplus::SolidBrush brush(ToColor(color, 1));
    Gdiplus::Pen pen(ToColor(color, 1), 2);
    pen.SetLineJoin(Gdiplus::LineJoinRound);
    g.FillPath(&brush, &path);
    g.DrawPath(&pen, &path);
  };
  Gdiplus::GraphicsPath body, beak;
  const Gdiplus::PointF tail[] = {{5, 11}, {12.5f, 11}, {19.5f, 32}, {38, 32}, {38, 23}};
  body.AddLines(tail, 5);
  body.AddArc(38.0f, 12.5f, 21.0f, 21.0f, 180, 180);
  body.AddLine(59.0f, 23.0f, 59.0f, 33.0f);
  body.AddArc(13.0f, 10.0f, 46.0f, 46.0f, 0, 90);
  body.AddBezier(36.0f, 56.0f, 19.0f, 56.0f, 11.0f, 47.0f, 9.2f, 34.0f);
  body.CloseFigure();
  fill(body, RGB(0xF4, 0xF4, 0xF5));
  const Gdiplus::SolidBrush eye(ToColor(kField, 1));
  g.FillEllipse(&eye, 43.3f, 19.3f, 7.4f, 7.4f);
  const Gdiplus::PointF tip[] = {{35, 17.2f}, {26.3f, 23}, {35, 28.8f}};
  beak.AddPolygon(tip, 3);
  fill(beak, theme::Accent());
  return image;
}

// Text via GDI with ClearType: on transparent images GDI+ smooths only in gray, which looks blurry with small text.
// Only works on the opaque card surface, all text is there.
class CrispText {
public:
  CrispText(float size, int weight) : dc_(CreateCompatibleDC(nullptr)) {
    font_ = CreateFontW(-static_cast<int>(std::lround(size)), 0, 0, 0, weight, FALSE, FALSE, FALSE, DEFAULT_CHARSET, OUT_DEFAULT_PRECIS,
                        CLIP_DEFAULT_PRECIS, CLEARTYPE_QUALITY, DEFAULT_PITCH, UiFontName());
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
    SetBkColor(dc_, kField);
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
  logo_.reset();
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

bool Toast::Show(ToastKind kind, const std::wstring& title, const std::wstring& text, const RECT& area, UINT dpi, int top) {
  if (!hwnd_) return false;
  const ULONGLONG now = NowMs();
  area_ = area;
  top_ = top;
  if (const UINT wanted = dpi ? dpi : 96; wanted != dpi_) {
    dpi_ = wanted;
    logo_.reset();
    for (Item& i : items_) i.words.reset(), i.oldWords.reset();
  }
  full_ = true;
  const ULONGLONG stay = StayOf(kind);
  // the same notification again (e.g. hotkey pressed several times): only extend
  const auto same = std::find_if(items_.begin(), items_.end(), [&](const Item& i) {
    return i.kind == kind && i.title == title && i.text == text && now < i.until + kSlideOut;
  });
  if (same != items_.end()) {
    Hold(*same, now, now + stay);
    Tick();
    return true;
  }
  if (std::any_of(pending_.begin(), pending_.end(), [&](const Item& i) { return i.kind == kind && i.title == title && i.text == text; })) return true;
  // update cards do not wait in the queue: they count as reported, so they have to be visible now
  if (IsUpdate(kind) && items_.size() >= kMaxItems) return false;
  Item item;
  item.kind = kind;
  item.title = title;
  item.text = text;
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
    return true;
  }
  item->kind = kind;
  item->title = title;
  item->text = text;
  item->changed = now;
  item->oldWords = std::move(item->words);
  item->oldWidth = item->width;
  Hold(*item, now, now + (kind == ToastKind::Error ? kStayError : kStayUpdated));
  Tick();
  return true;
}

// Keeps the notification until until. If it is already going back, it turns around at exactly this width
void Toast::Hold(Item& item, ULONGLONG now, ULONGLONG until) {
  if (now >= item.until) {
    const double open = MotionOf(item, now).open;
    item.shown = now - static_cast<ULONGLONG>(100 + 500 * (1 - std::pow(1 - min(open, 0.9999), 0.25)));
  }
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
    const RECT card{0, i.y, i.width, i.y + i.height};
    cards.push_back(card);
    UnionRect(&bounds, &bounds, &card);
  }
  if (cards.empty()) {
    if (!clickCards_.empty()) ShowWindow(click_, SW_HIDE);
    clickCards_.clear();
    return;
  }
  for (RECT& card : cards) OffsetRect(&card, -bounds.left, -bounds.top);
  OffsetRect(&bounds, area_.left, area_.top + static_cast<int>(kTop * s) + top_ - HeadOf(s));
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
  y += clickBounds_.top - (area_.top + static_cast<int>(kTop * static_cast<float>(dpi_) / 96.0f) + top_ - HeadOf(static_cast<float>(dpi_) / 96.0f));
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
    if (now < i.until) wait = min(wait, i.until - now);
  }
  if (frame && interval_ == frame) return;  // the timer is already running; set anew it would fire irregularly
  interval_ = frame;
  SetTimer(hwnd_, kTimer, frame ? frame : static_cast<UINT>(max(wait, 10ull)), nullptr);
}

// predraws the text of a notification once; while it grows only the field around it changes
void Toast::Build(Item& item) {
  const float s = static_cast<float>(dpi_) / 96.0f;
  const auto px = [s](float v) { return static_cast<int>(std::round(v * s)); };
  const CrispText titleFont(kTitle * s, FW_SEMIBOLD), textFont(kText * s, FW_NORMAL);
  const int most = px(kMaxText), gap = px(1);
  int wide = min(most, static_cast<int>(titleFont.Measure(item.title, kOneLine, 0).cx)), textHeight = 0;
  std::wstring text;
  if (!item.text.empty()) {
    // error texts must be fully readable
    text = Fit(textFont, item.text, most, item.kind == ToastKind::Error ? 12 : 3);
    const SIZE size = textFont.Measure(text, kWrapped, most);
    wide = max(wide, static_cast<int>(size.cx));
    textHeight = gap + static_cast<int>(size.cy);
  }
  // "saving" already keeps the room for the check mark that follows
  const bool check = HasCheck(item.kind) || item.kind == ToastKind::ClipSaving;
  const int content = titleFont.Height() + textHeight;
  item.width = px(kTextX) + wide + px(check ? kCheckRoom : kPadRight);
  item.height = max(px(kHeight), content + 2 * px(kPadY));

  item.words = std::make_shared<Gdiplus::Bitmap>(wide, item.height, PixelFormat32bppPARGB);
  Gdiplus::Graphics(item.words.get()).Clear(ToColor(kField, 1));
  const int top = (item.height - content) / 2;
  titleFont.Draw(*item.words, {0, top, wide, top + titleFont.Height()}, item.title, kOneLine, RGB(0xFF, 0xFF, 0xFF));
  if (!text.empty()) textFont.Draw(*item.words, {0, top + titleFont.Height() + gap, wide, top + content}, text, kWrapped, RGB(0xB4, 0xB4, 0xB4));
}

// The line comes first, the field grows out of it, logo and text follow a moment later; back the field goes first.
// Both directions are multiplied, so a card that has to leave while it is still growing does not jump
Toast::Motion Toast::MotionOf(const Item& item, ULONGLONG now) {
  const double in = now > item.shown ? static_cast<double>(now - item.shown) : 0, back = now > item.until ? static_cast<double>(now - item.until) : 0;
  return {EaseOut(Part(in, 0, 220)) * (1 - Part(back, 300, 460)), EaseOut(Part(in, 100, 600)) * (1 - EaseBoth(Part(back, 0, 340))),
          EaseOut(Part(in, 200, 650))};
}

// when the sparks of New Year's Eve start: once a clip or a recording is saved
ULONGLONG Toast::SparkOf(const Item& item) {
  if (item.kind != ToastKind::Saved && item.kind != ToastKind::ClipSaved) return ~0ull - kFestive;  // never
  return item.changed ? item.changed : item.shown + 400;
}

// Christmas: a cap of snow on the card. New Year's Eve: confetti on its edge, and when something was saved a short circle of sparks
// around the logo, built from the ticks of the Replay ruler. Same shapes as in the window (settings/Festive.cs), never further than the card has grown
void Toast::DrawFestive(Gdiplus::Graphics& g, const Item& item, int width, ULONGLONG now) const {
  const float s = static_cast<float>(dpi_) / 96.0f, w = static_cast<float>(item.width) / s;
  const auto corner = [](float d) { return d >= kRadius ? 0.0f : kRadius - std::sqrt(max(0.0f, kRadius * kRadius - (kRadius - d) * (kRadius - d))); };
  const Gdiplus::GraphicsState state = g.Save();
  const int head = HeadOf(s);
  g.SetClip(Gdiplus::Rect(0, item.y - head, width, item.height + head), Gdiplus::CombineModeIntersect);
  g.TranslateTransform(0, static_cast<float>(item.y));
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
      const float t = static_cast<float>(now - start) / kFestive, out = 1 - std::pow(1 - t, 3.0f), cx = kLogoX + kLogo / 2, cy = kHeight / 2;
      for (int i = 0; i < 36; ++i) {
        const bool tall = i % 6 == 0;
        const float a = i * 0.174533f, outer = 20 + out * (tall ? 30 : 23), inner = outer - (tall ? 15 : 9) * (1 - t), x = std::cos(a), y = std::sin(a);
        strip(tall ? cream : accent, 1 - t, 2.4f, cx + x * inner, cy + y * inner, cx + x * outer, cy + y * outer);
      }
    }
  }
  g.Restore(state);
}

void Toast::DrawItem(Gdiplus::Graphics& g, const Item& item, ULONGLONG now) const {
  const float s = static_cast<float>(dpi_) / 96.0f;
  const auto px = [s](float v) { return static_cast<int>(std::round(v * s)); };
  const Motion m = MotionOf(item, now);
  const double since = item.changed ? static_cast<double>(now - min(now, item.changed)) : 1e9, change = Part(since, 0, 350);

  const float line = kLine * s, full = item.changed ? item.oldWidth + (item.width - item.oldWidth) * static_cast<float>(EaseBoth(change)) : static_cast<float>(item.width);
  const float w = line + (full - line) * static_cast<float>(m.open), h = item.height * static_cast<float>(m.line);
  const float y = item.y + (item.height - h) / 2;
  if (h < 0.5f) return;
  {
    Gdiplus::GraphicsPath field;
    FieldPath(field, y, w, h, kRadius * s);
    const Gdiplus::SolidBrush ground(ToColor(kField, 1)), color(ToColor(ColorOf(item.kind), 1));
    g.FillPath(&ground, &field);
    g.FillRectangle(&color, 0.0f, y, line, h);
  }

  // logo and text only as far as the field has grown; before the rounded corner, which would otherwise get a hard edge
  const Gdiplus::GraphicsState state = g.Save();
  g.SetClip(Gdiplus::RectF(line, y, max(0.0f, w - line - kRadius * s), h), Gdiplus::CombineModeIntersect);
  const int shift = static_cast<int>(std::round((m.words - 1) * 16 * s)), x = px(kTextX) + shift;
  const int middle = item.y + min(item.height, px(kHeight)) / 2;
  DrawLayer(g, *logo_, px(kLogoX) + shift, middle - static_cast<int>(logo_->GetHeight()) / 2, m.words);
  if (item.oldWords && change < 0.5) DrawLayer(g, *item.oldWords, x, item.y, m.words * (1 - 2 * change));
  else if (item.words) DrawLayer(g, *item.words, x, item.y, m.words * (item.oldWords ? 2 * change - 1 : 1));

  if (HasCheck(item.kind)) {
    const double drawn = EaseOut(item.changed ? Part(since, 120, 470) : Part(static_cast<double>(now - min(now, item.shown)), 450, 800));
    if (drawn > 0) {
      // the mark is written: first the short stroke, then the long one
      const float left = full - (kCheckRoom - kCheckGap) * s, mid = static_cast<float>(middle);
      const std::array<Gdiplus::PointF, 3> mark{{{left, mid + 0.5f * s}, {left + 5 * s, mid + 5.5f * s}, {left + 14 * s, mid - 5.5f * s}}};
      constexpr double kShort = 0.33;
      const auto between = [](const Gdiplus::PointF& a, const Gdiplus::PointF& b, double t) {
        return Gdiplus::PointF(a.X + (b.X - a.X) * static_cast<float>(t), a.Y + (b.Y - a.Y) * static_cast<float>(t));
      };
      std::array<Gdiplus::PointF, 3> points{mark[0], between(mark[0], mark[1], Part(drawn, 0, kShort)), {}};
      points[2] = between(mark[1], mark[2], Part(drawn, kShort, 1));
      Gdiplus::Pen pen(ToColor(theme::Accent(), 1), 2.8f * s);
      pen.SetStartCap(Gdiplus::LineCapRound);
      pen.SetEndCap(Gdiplus::LineCapRound);
      pen.SetLineJoin(Gdiplus::LineJoinRound);
      g.DrawLines(&pen, points.data(), drawn > kShort ? 3 : 2);
    }
  }
  g.Restore(state);
  if (item.season != festive::Season::None) DrawFestive(g, item, static_cast<int>(w * m.line), now);
}

// "+ n more" below the last card: the same field in small
void Toast::BuildPill(int count) {
  const float s = static_cast<float>(dpi_) / 96.0f;
  const std::wstring text = TrFormat(L"+ {} weitere", count);
  const CrispText font(13 * s, FW_SEMIBOLD);
  const int textWidth = static_cast<int>(font.Measure(text, kOneLine, 0).cx);
  const int left = static_cast<int>(std::round(kLogoX * s)), w = left + textWidth + static_cast<int>(std::round(14 * s));
  const int h = static_cast<int>(std::round(28 * s));
  auto image = std::make_shared<Gdiplus::Bitmap>(w, h, PixelFormat32bppPARGB);
  {
    Gdiplus::Graphics g(image.get());
    Prepare(g);
    Gdiplus::GraphicsPath path;
    FieldPath(path, 0, static_cast<float>(w), static_cast<float>(h), kRadius * s);
    const Gdiplus::SolidBrush body(ToColor(kField, 1));
    g.FillPath(&body, &path);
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
  const int gap = static_cast<int>(std::round(10 * s)), head = HeadOf(s);

  // new accent color: redraw the logo
  if (const COLORREF accent = theme::Accent(); accent != accent_) {
    accent_ = accent;
    logo_.reset();
    for (Item& i : items_) i.settled = false;
    full_ = true;
  }

  if (!logo_) logo_ = DrawLogo(static_cast<int>(std::round(kLogo * s)));
  SIZE size = {0, head};
  for (Item& i : items_) {
    if (!i.words) {
      const int height = i.height;
      Build(i);
      if (i.height != height) full_ = true;
      i.settled = false;
    }
    i.y = size.cy;
    size.cx = max(size.cx, static_cast<LONG>(max(i.width, i.oldWidth)));
    size.cy += i.height + gap;
  }
  size.cy -= gap;
  const int pillGap = static_cast<int>(std::round(7 * s));
  const bool pillShown = pillOn_ || now < pillStart_ + kPill;
  if (pillShown) {
    if (!pill_ || pillDpi_ != dpi_ || (!pending_.empty() && pillCount_ != static_cast<int>(pending_.size()))) BuildPill(static_cast<int>(pending_.size()));
    if (pill_) {
      pillY_ = size.cy + pillGap;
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
  // only what moves is redrawn: one notification or several
  Gdiplus::Rect dirty(0, 0, full_ ? size.cx : 0, full_ ? size.cy : 0);
  const auto add = [&](const Gdiplus::Rect& r) {
    if (dirty.IsEmptyArea()) dirty = r;
    else Gdiplus::Rect::Union(dirty, dirty, r);
  };
  for (Item& i : items_) {
    const bool moving = now < i.shown + kSlideIn || now >= i.until || (i.changed && now < i.changed + kChange) ||
                        (i.lively && (now < i.shown + 400 + kFestive || (i.changed && now < i.changed + kFestive)));
    if (moving || !i.settled) add({0, i.y - head, max(i.width, i.oldWidth), i.height + head});
    i.settled = !moving;  // this way the last frame of a motion still gets drawn
    if (i.changed && now >= i.changed + kChange) i.oldWords.reset();
  }
  dirty.Intersect(Gdiplus::Rect(0, 0, size.cx, size.cy));
  if (!dirty.IsEmptyArea()) {
    GdiFlush();
    {
      Gdiplus::Bitmap target(size.cx, size.cy, size.cx * 4, PixelFormat32bppPARGB, static_cast<BYTE*>(bits_));
      Gdiplus::Graphics g(&target);
      g.SetClip(dirty);
      g.Clear(Gdiplus::Color(0, 0, 0, 0));
      for (const Item& i : items_) {
        if (!dirty.IntersectsWith(Gdiplus::Rect(0, i.y - head, max(i.width, i.oldWidth), i.height + head))) continue;
        Prepare(g);
        DrawItem(g, i, now);
      }
      if (pillShown && pill_) DrawPill(g, now);
    }
    // the window starts at the monitor edge: the notification is cut off there, nothing reaches onto the neighboring monitor
    POINT pos = {area_.left, area_.top + static_cast<int>(kTop * s) + top_ - head}, src = {0, 0};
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

int Toast::Still(const std::wstring& outFile, const std::vector<Card>& cards, festive::Season season, int ms) {
  Toast toast;  // without a window: only the images
  Gdiplus::GdiplusStartupInput input;
  if (cards.empty() || Gdiplus::GdiplusStartup(&toast.gdiToken_, &input, nullptr) != Gdiplus::Ok) return 1;
  const int gap = 14;
  toast.logo_ = DrawLogo(static_cast<int>(kLogo));
  int width = 0, height = 24;
  for (const Card& card : cards) {
    Item item;
    item.kind = card.kind;
    item.title = card.title;
    item.text = card.text;
    item.season = season;
    item.lively = season == festive::Season::NewYear && HasCheck(card.kind);
    item.until = ~0ull;
    toast.Build(item);
    item.y = height;
    width = max(width, item.width);
    height += item.height + gap;
    toast.items_.push_back(std::move(item));
  }
  height += 24 - gap;
  width += 24;
  std::vector<DWORD> pixels(static_cast<size_t>(width) * height);
  {
    Gdiplus::Bitmap canvas(width, height, width * 4, PixelFormat32bppRGB, reinterpret_cast<BYTE*>(pixels.data()));
    Gdiplus::Graphics g(&canvas);
    g.Clear(Gdiplus::Color(0x60, 0x66, 0x70));
    for (const Item& i : toast.items_) {
      Prepare(g);
      toast.DrawItem(g, i, static_cast<ULONGLONG>(max(0, ms)));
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
