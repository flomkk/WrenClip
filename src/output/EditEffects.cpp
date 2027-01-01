// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "output/EditEffects.h"
#include "app/UiFont.h"
#include "output/ParallelRows.h"

#include <windows.h>

#include <algorithm>
#include <cmath>
#include <complex>
#include <cstring>
#include <deque>
#include <filesystem>
#include <fstream>
#include <numbers>
#include <thread>

#include "util/Strings.h"

extern "C" {
#include <libswscale/swscale.h>
}

namespace wrenclip {

namespace {

double Smooth(double a, double b, double x) {
  const double t = std::clamp((x - a) / (b - a), 0.0, 1.0);
  return t * t * (3 - 2 * t);
}

uint8_t Byte(double v) { return static_cast<uint8_t>(std::clamp(v + 0.5, 0.0, 255.0)); }
uint8_t ByteF(float v) { return static_cast<uint8_t>(std::clamp(v + 0.5f, 0.0f, 255.0f)); }

} // namespace

// ============================================================================================ Color

ColorGrader::ColorGrader(const EditColor& c) : c_(c), active_(c.Active()) {
  for (int y = 0; y < 256; ++y) {
    double v = std::clamp((y - 16) / 219.0, 0.0, 1.0);
    if (c.exposure != 0) v = std::pow(std::pow(v, 2.2) * std::pow(2.0, c.exposure), 1 / 2.2);  // in "linear" light
    v += 0.25 * c.shadows / 100 * (1 - Smooth(0, 0.6, v)) + 0.25 * c.highlights / 100 * Smooth(0.4, 1, v) +
         0.15 * c.blacks / 100 * (1 - Smooth(0, 0.25, v)) + 0.15 * c.whites / 100 * Smooth(0.75, 1, v);
    v = (v - 0.5) * (1 + c.contrast / 100) + 0.5;
    const double lift = c.fade / 100 * 0.18;
    v = lift + v * (1 - lift);
    lut_[y] = Byte(16 + std::clamp(v, 0.0, 1.0) * 219);
  }
}

void ColorGrader::Apply(AVFrame& f) const {
  if (!active_) return;
  const int w = f.width, h = f.height;
  uint8_t* luma = f.data[0];
  const int ls = f.linesize[0];

  if (c_.sharpen > 0) {  // unsharp mask on luma
    std::vector<uint8_t> copy(static_cast<size_t>(w) * h);
    ParallelRows(h, [&](int y0, int y1) {
      for (int y = y0; y < y1; ++y) std::memcpy(copy.data() + static_cast<size_t>(y) * w, luma + static_cast<ptrdiff_t>(y) * ls, static_cast<size_t>(w));
    });
    const int amount = static_cast<int>(c_.sharpen / 100 * 1.2 * 256);
    ParallelRows(h, [&](int y0, int y1) {
      for (int y = std::max(1, y0); y < std::min(h - 1, y1); ++y) {
        const uint8_t* r0 = copy.data() + static_cast<size_t>(y - 1) * w;
        const uint8_t* r1 = r0 + w;
        const uint8_t* r2 = r1 + w;
        uint8_t* out = luma + static_cast<ptrdiff_t>(y) * ls;
        for (int x = 1; x < w - 1; ++x) {
          const int blur = (r0[x - 1] + 2 * r0[x] + r0[x + 1] + 2 * r1[x - 1] + 4 * r1[x] + 2 * r1[x + 1] + r2[x - 1] + 2 * r2[x] + r2[x + 1]) >> 4;
          out[x] = static_cast<uint8_t>(std::clamp(r1[x] + ((r1[x] - blur) * amount >> 8), 0, 255));
        }
      }
    });
  }

  // Luma: tone curve, then vignette. The vignette falloff depends only on the distance to the center: table instead of per-pixel math
  const double a = c_.vignette / 100;
  std::vector<float> rx2(static_cast<size_t>(w)), ry2(static_cast<size_t>(h));
  float vigFactor[256] = {};
  if (a != 0) {
    for (int x = 0; x < w; ++x) {
      const double d = (x + 0.5) / w * 2 - 1;
      rx2[static_cast<size_t>(x)] = static_cast<float>(d * d);
    }
    for (int y = 0; y < h; ++y) {
      const double d = (y + 0.5) / h * 2 - 1;
      ry2[static_cast<size_t>(y)] = static_cast<float>(d * d);
    }
    for (int i = 0; i < 256; ++i) {
      const double s = static_cast<uint8_t>(Smooth(0.25, 1.5, i / 128.0) * 255) / 255.0;
      vigFactor[i] = static_cast<float>(a > 0 ? 1 - a * s * 0.9 : -a * s * 0.7);
    }
  }
  ParallelRows(h, [&](int y0, int y1) {
    for (int y = y0; y < y1; ++y) {
      uint8_t* row = luma + static_cast<ptrdiff_t>(y) * ls;
      if (a == 0) {
        for (int x = 0; x < w; ++x) row[x] = lut_[row[x]];
        continue;
      }
      const float ry = ry2[static_cast<size_t>(y)];
      for (int x = 0; x < w; ++x) {
        const int v = lut_[row[x]];
        const float fac = vigFactor[std::min(255, static_cast<int>((rx2[static_cast<size_t>(x)] + ry) * 128))];
        const int out = a > 0 ? static_cast<int>(16 + (v - 16) * fac) : static_cast<int>(v + (235 - v) * fac);
        row[x] = static_cast<uint8_t>(std::clamp(out, 0, 255));
      }
    }
  });

  // color: saturation, vibrance, temperature, tint
  const double k = c_.saturation / 100, du = -c_.temperature / 100 * 12 + c_.tint / 100 * 10, dv = c_.temperature / 100 * 9 + c_.tint / 100 * 10;
  if (k == 1 && c_.vibrance == 0 && du == 0 && dv == 0) return;
  const int cw = w / 2, ch = h / 2;
  if (c_.vibrance == 0) {  // without vibrance every color value depends only on itself: table per channel
    uint8_t lutU[256], lutV[256];
    for (int i = 0; i < 256; ++i) {
      lutU[i] = Byte(std::clamp(128 + (i - 128.0) * k + du, 16.0, 240.0));
      lutV[i] = Byte(std::clamp(128 + (i - 128.0) * k + dv, 16.0, 240.0));
    }
    ParallelRows(ch, [&](int y0, int y1) {
      for (int y = y0; y < y1; ++y) {
        uint8_t* row = f.data[1] + static_cast<ptrdiff_t>(y) * f.linesize[1];
        for (int x = 0; x < cw; ++x) {
          row[x * 2] = lutU[row[x * 2]];
          row[x * 2 + 1] = lutV[row[x * 2 + 1]];
        }
      }
    });
    return;
  }
  ParallelRows(ch, [&](int y0, int y1) {
    for (int y = y0; y < y1; ++y) {
      uint8_t* row = f.data[1] + static_cast<ptrdiff_t>(y) * f.linesize[1];
      for (int x = 0; x < cw; ++x) {
        double u = row[x * 2] - 128.0, v = row[x * 2 + 1] - 128.0, gain = k;
        gain *= 1 + c_.vibrance / 100 * (1 - std::min(1.0, std::sqrt(u * u + v * v) / 90));
        row[x * 2] = Byte(std::clamp(128 + u * gain + du, 16.0, 240.0));
        row[x * 2 + 1] = Byte(std::clamp(128 + v * gain + dv, 16.0, 240.0));
      }
    }
  });
}

// ============================================================================================ Motion, blending

void ApplyMotion(const AVFrame& src, AVFrame& dst, double posX, double posY, double scale, double rotationDeg, double opacity) {
  const int w = dst.width, h = dst.height;
  scale = std::max(scale, 0.01);
  const double th = rotationDeg * std::numbers::pi / 180, cs = std::cos(th), sn = std::sin(th);
  const double cx = w / 2.0, cy = h / 2.0, ox = posX * w, oy = posY * h;
  const float op = static_cast<float>(std::clamp(opacity, 0.0, 1.0));
  const bool straight = std::abs(sn) < 1e-12 && cs > 0;  // without rotation the source column depends only on the column, the source row only on the row

  // Sample a plane (bilinear). pw/ph: size of the plane, zoom: 1 for luma, 2 for chroma; channels: 1 or 2 (UV interleaved)
  const auto plane = [&](int index, int pw, int ph, int channels, int black) {
    const double zoom = static_cast<double>(w) / pw;
    const uint8_t* sbase = src.data[index];
    const ptrdiff_t sstride = src.linesize[index], dstride = dst.linesize[index];
    uint8_t* dbase = dst.data[index];
    const float blackF = static_cast<float>(black);
    const auto bilinear = [&](const uint8_t* r0, const uint8_t* r1, int a, int b, float tx, float ty, int c) {
      const float p00 = r0[a + c], p01 = r0[b + c], p10 = r1[a + c], p11 = r1[b + c];
      return (p00 * (1 - tx) + p01 * tx) * (1 - ty) + (p10 * (1 - tx) + p11 * tx) * ty;
    };
    const auto clampRow = [&](int y) { return sbase + static_cast<ptrdiff_t>(std::clamp(y, 0, ph - 1)) * sstride; };

    if (straight) {
      // precompute the columns once (position, weight, whether inside the picture), then only process rows
      std::vector<int> i0(static_cast<size_t>(pw)), i1(static_cast<size_t>(pw));
      std::vector<float> tx(static_cast<size_t>(pw));
      std::vector<uint8_t> inside(static_cast<size_t>(pw));
      for (int x = 0; x < pw; ++x) {
        const double sx = ((x + 0.5) * zoom - cx - ox) / scale + cx;
        inside[static_cast<size_t>(x)] = sx >= 0 && sx < w;
        const double fx = sx / zoom - 0.5, x0 = std::floor(fx);
        tx[static_cast<size_t>(x)] = static_cast<float>(fx - x0);
        i0[static_cast<size_t>(x)] = std::clamp(static_cast<int>(x0), 0, pw - 1) * channels;
        i1[static_cast<size_t>(x)] = std::clamp(static_cast<int>(x0) + 1, 0, pw - 1) * channels;
      }
      ParallelRows(ph, [&](int ya, int yb) {
        for (int y = ya; y < yb; ++y) {
          uint8_t* out = dbase + static_cast<ptrdiff_t>(y) * dstride;
          const double sy = ((y + 0.5) * zoom - cy - oy) / scale + cy;
          if (!(sy >= 0 && sy < h)) {
            std::memset(out, black, static_cast<size_t>(pw) * channels);
            continue;
          }
          const double fy = sy / zoom - 0.5, y0 = std::floor(fy);
          const float ty = static_cast<float>(fy - y0);
          const uint8_t* r0 = clampRow(static_cast<int>(y0));
          const uint8_t* r1 = clampRow(static_cast<int>(y0) + 1);
          for (int x = 0; x < pw; ++x) {
            const size_t xs = static_cast<size_t>(x);
            for (int c = 0; c < channels; ++c) {
              const float v = inside[xs] ? bilinear(r0, r1, i0[xs], i1[xs], tx[xs], ty, c) : blackF;
              out[x * channels + c] = ByteF(blackF + (v - blackF) * op);
            }
          }
        }
      });
      return;
    }

    ParallelRows(ph, [&](int ya, int yb) {
      for (int y = ya; y < yb; ++y) {
        uint8_t* out = dbase + static_cast<ptrdiff_t>(y) * dstride;
        // along the row, source column and row change evenly: start value plus step
        const double px0 = 0.5 * zoom - cx - ox, py = (y + 0.5) * zoom - cy - oy;
        const double sx0 = (cs * px0 + sn * py) / scale + cx, sy0 = (-sn * px0 + cs * py) / scale + cy;
        const double dsx = cs * zoom / scale, dsy = -sn * zoom / scale;
        for (int x = 0; x < pw; ++x) {
          const double sx = sx0 + x * dsx, sy = sy0 + x * dsy;
          if (!(sx >= 0 && sx < w && sy >= 0 && sy < h)) {
            for (int c = 0; c < channels; ++c) out[x * channels + c] = static_cast<uint8_t>(black);
            continue;
          }
          const double fx = sx / zoom - 0.5, fy = sy / zoom - 0.5, x0 = std::floor(fx), y0 = std::floor(fy);
          const float tx = static_cast<float>(fx - x0), ty = static_cast<float>(fy - y0);
          const int a = std::clamp(static_cast<int>(x0), 0, pw - 1) * channels, b = std::clamp(static_cast<int>(x0) + 1, 0, pw - 1) * channels;
          const uint8_t* r0 = clampRow(static_cast<int>(y0));
          const uint8_t* r1 = clampRow(static_cast<int>(y0) + 1);
          for (int c = 0; c < channels; ++c) out[x * channels + c] = ByteF(blackF + (bilinear(r0, r1, a, b, tx, ty, c) - blackF) * op);
        }
      }
    });
  };
  plane(0, w, h, 1, 16);
  plane(1, w / 2, h / 2, 2, 128);
}

void FadeToward(const AVFrame& from, AVFrame& to, double level, bool white) {
  const int w = to.width, h = to.height;
  const int lv = static_cast<int>(std::lround(std::clamp(level, 0.0, 1.0) * 256));
  for (int plane = 0; plane < 2; ++plane) {
    const int target = plane == 0 ? (white ? 235 : 16) : 128;
    uint8_t table[256];
    for (int v = 0; v < 256; ++v) table[v] = static_cast<uint8_t>(std::clamp(target + (v - target) * lv / 256, 0, 255));
    ParallelRows(plane == 0 ? h : h / 2, [&](int y0, int y1) {
      for (int y = y0; y < y1; ++y) {
        const uint8_t* s = from.data[plane] + static_cast<ptrdiff_t>(y) * from.linesize[plane];
        uint8_t* d = to.data[plane] + static_cast<ptrdiff_t>(y) * to.linesize[plane];
        for (int x = 0; x < w; ++x) d[x] = table[s[x]];
      }
    });
  }
}

void BlendFrames(const AVFrame& a, const AVFrame& b, AVFrame& out, double weightA) {
  const int w = out.width, h = out.height, wa = static_cast<int>(std::lround(std::clamp(weightA, 0.0, 1.0) * 256));
  for (int plane = 0; plane < 2; ++plane) {
    ParallelRows(plane == 0 ? h : h / 2, [&](int y0, int y1) {
      for (int y = y0; y < y1; ++y) {
        const uint8_t* pa = a.data[plane] + static_cast<ptrdiff_t>(y) * a.linesize[plane];
        const uint8_t* pb = b.data[plane] + static_cast<ptrdiff_t>(y) * b.linesize[plane];
        uint8_t* po = out.data[plane] + static_cast<ptrdiff_t>(y) * out.linesize[plane];
        for (int x = 0; x < w; ++x) po[x] = static_cast<uint8_t>(pb[x] + ((pa[x] - pb[x]) * wa >> 8));
      }
    });
  }
}

// ============================================================================================ Titles

struct TitleRenderer::Sprite {
  EditTitle title;
  int w = 0, h = 0, left = 0, top = 0;
  std::vector<uint8_t> fill, outline, shadow, box, glow;
  // for typing: how far each line of the text reaches to the right after every letter
  int margin = 0, lineHeight = 1;
  std::vector<std::vector<int>> reach;
};

namespace {

// Draws the text white on black and returns the opacity per pixel (gray of the antialiased rendering).
std::unique_ptr<TitleRenderer::Sprite> BuildSprite(const EditTitle& t, int W, int H);

void BoxBlur(std::vector<uint8_t>& m, int w, int h, int r) {
  if (r < 1) return;
  std::vector<uint8_t> tmp(m.size());
  for (int pass = 0; pass < 2; ++pass) {
    for (int y = 0; y < h; ++y) {
      for (int x = 0; x < w; ++x) {
        int sum = 0, n = 0;
        for (int d = -r; d <= r; ++d) {
          const int xx = pass == 0 ? x + d : x, yy = pass == 0 ? y : y + d;
          if (xx < 0 || yy < 0 || xx >= w || yy >= h) {
            ++n;
            continue;
          }
          sum += m[static_cast<size_t>(yy) * w + xx];
          ++n;
        }
        tmp[static_cast<size_t>(y) * w + x] = static_cast<uint8_t>(sum / n);
      }
    }
    m.swap(tmp);
  }
}

// RGB (0xRRGGBB) → Y, U, V per BT.709, limited range
void ToYuv(unsigned rgb, double& y, double& u, double& v) {
  const double r = (rgb >> 16 & 255), g = (rgb >> 8 & 255), b = (rgb & 255);
  const double yf = 0.2126 * r + 0.7152 * g + 0.0722 * b;
  y = 16 + yf * 219 / 255;
  u = 128 + (b - yf) / 1.8556 * 224 / 255;
  v = 128 + (r - yf) / 1.5748 * 224 / 255;
}

// lays an opacity mask with color over the picture; alpha: overall opacity 0 … 1
void Overlay(AVFrame& f, const std::vector<uint8_t>& mask, int mw, int mh, int left, int top, unsigned rgb, double alpha) {
  if (alpha <= 0.001) return;
  double cy, cu, cv;
  ToYuv(rgb, cy, cu, cv);
  const int fw = f.width, fh = f.height;
  const int x0 = std::max(0, left), x1 = std::min(fw, left + mw), y0 = std::max(0, top), y1 = std::min(fh, top + mh);
  if (x0 >= x1 || y0 >= y1) return;
  const auto cover = [&](int x, int y) -> double {
    const int mx = x - left, my = y - top;
    return mx < 0 || my < 0 || mx >= mw || my >= mh ? 0.0 : mask[static_cast<size_t>(my) * mw + mx] / 255.0;
  };
  for (int y = y0; y < y1; ++y) {
    uint8_t* row = f.data[0] + static_cast<ptrdiff_t>(y) * f.linesize[0];
    for (int x = x0; x < x1; ++x) {
      const double a = cover(x, y) * alpha;
      if (a > 0.002) row[x] = Byte(row[x] + (cy - row[x]) * a);
    }
  }
  for (int y = y0 & ~1; y < y1; y += 2) {
    uint8_t* row = f.data[1] + static_cast<ptrdiff_t>(y / 2) * f.linesize[1];
    for (int x = x0 & ~1; x < x1; x += 2) {
      const double a = (cover(x, y) + cover(x + 1, y) + cover(x, y + 1) + cover(x + 1, y + 1)) / 4 * alpha;
      if (a <= 0.002) continue;
      row[x] = Byte(row[x] + (cu - row[x]) * a);
      row[x + 1] = Byte(row[x + 1] + (cv - row[x + 1]) * a);
    }
  }
}

std::unique_ptr<TitleRenderer::Sprite> BuildSprite(const EditTitle& t, int W, int H) {
  int px = std::max(8, static_cast<int>(std::lround(std::clamp(t.size, 0.01, 0.5) * H)));
  const std::wstring text = Utf8ToWide(t.text), face = Utf8ToWide(t.font.empty() ? "Segoe UI" : t.font);
  HDC dc = CreateCompatibleDC(nullptr);
  HFONT font = nullptr;
  HGDIOBJ oldFont = nullptr;
  const auto openFont = [&](int size) {
    if (font) {
      SelectObject(dc, oldFont);
      DeleteObject(font);
    }
    if (t.font == "Onest") UiFontName();  // comes with the program: registers it for this process
    font = CreateFontW(-size, 0, 0, 0, t.bold ? FW_BOLD : FW_NORMAL, t.italic, FALSE, FALSE, DEFAULT_CHARSET, OUT_TT_PRECIS,
                       CLIP_DEFAULT_PRECIS, ANTIALIASED_QUALITY, DEFAULT_PITCH | FF_DONTCARE, face.c_str());
    HGDIOBJ previous = SelectObject(dc, font);
    if (!oldFont) oldFont = previous;
  };
  const auto marginFor = [&](int size) {
    const int r = static_cast<int>(std::lround(std::clamp(t.outline, 0.0, 0.25) * size));
    return r + (t.box >= 0 ? size * 2 / 5 : 0) + (t.glow >= 0 ? size / 2 : 0) + (t.shadow ? std::max(2, size / 18) : 0) + (t.shadow ? std::max(1, size / 25) : 0) + 4;
  };
  // Text at most 90 % of the picture width: wrap longer lines; a single word that is too long shrinks the font
  const auto limitFor = [&](int size) { return std::max(16, static_cast<int>(W * 0.9) - 2 * marginFor(size)); };
  openFont(px);
  for (int attempt = 0; attempt < 8 && px > 8; ++attempt) {
    int widest = 0;
    size_t from = 0;
    while (from <= text.size()) {  // measure words (separated by space, tab, line break) individually
      size_t to = text.find_first_of(L" \t\r\n", from);
      if (to == std::wstring::npos) to = text.size();
      SIZE extent{};
      if (to > from && GetTextExtentPoint32W(dc, text.c_str() + from, static_cast<int>(to - from), &extent)) widest = std::max(widest, static_cast<int>(extent.cx));
      from = to + 1;
    }
    const int limit = limitFor(px);
    if (widest <= limit) break;
    px = std::max(8, static_cast<int>(px * static_cast<double>(limit) / widest * 0.98));
    openFont(px);
  }
  // Own line breaks and line distances, so that the finished clip looks exactly like the preview
  TEXTMETRICW metric{};
  GetTextMetricsW(dc, &metric);
  const int pitch = std::max(1, t.pitch > 0 ? static_cast<int>(std::lround(t.pitch * px)) : static_cast<int>(metric.tmHeight));
  const int baseline = t.baseline > 0 ? static_cast<int>(std::lround(t.baseline * px)) : static_cast<int>(metric.tmAscent);
  const auto width = [&](const std::wstring& line, size_t n) {
    SIZE extent{};
    GetTextExtentPoint32W(dc, line.c_str(), static_cast<int>(n), &extent);
    return static_cast<int>(extent.cx);
  };
  std::vector<std::wstring> lines{L""};
  for (size_t from = 0; from < text.size();) {
    if (text[from] == L'\n' || text[from] == L'\r') {
      if (text[from] == L'\n') lines.emplace_back();
      ++from;
      continue;
    }
    size_t to = text.find_first_of(L" \r\n", from + 1);
    if (to == std::wstring::npos) to = text.size();
    std::wstring piece = text.substr(from, to - from);
    if (!lines.back().empty() && width(lines.back() + piece, lines.back().size() + piece.size()) > limitFor(px)) {
      lines.emplace_back();
      if (piece[0] == L' ') piece.erase(0, 1);
    }
    lines.back() += piece;
    from = to;
  }
  RECT rc{0, 0, 0, static_cast<LONG>(lines.size()) * pitch};
  for (const std::wstring& line : lines) rc.right = std::max(rc.right, static_cast<LONG>(width(line, line.size())));
  const int ring = static_cast<int>(std::lround(std::clamp(t.outline, 0.0, 0.25) * px));
  const int shadowOffset = t.shadow ? std::max(2, px / 18) : 0, shadowBlur = t.shadow ? std::max(1, px / 25) : 0;
  const int margin = marginFor(px);
  auto s = std::make_unique<TitleRenderer::Sprite>();
  s->title = t;
  s->w = std::min(static_cast<int>(rc.right) + 2 * margin, W * 2);
  s->h = std::min(static_cast<int>(rc.bottom) + 2 * margin, H * 2);

  BITMAPINFO bi{};
  bi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
  bi.bmiHeader.biWidth = s->w;
  bi.bmiHeader.biHeight = -s->h;
  bi.bmiHeader.biPlanes = 1;
  bi.bmiHeader.biBitCount = 32;
  bi.bmiHeader.biCompression = BI_RGB;
  void* bits = nullptr;
  HBITMAP bmp = CreateDIBSection(dc, &bi, DIB_RGB_COLORS, &bits, nullptr, 0);
  if (!bmp || !bits) {
    SelectObject(dc, oldFont);
    DeleteObject(font);
    DeleteDC(dc);
    throw std::runtime_error(Tr("Der Titeltext kann nicht gezeichnet werden."));
  }
  HGDIOBJ oldBmp = SelectObject(dc, bmp);
  std::memset(bits, 0, static_cast<size_t>(s->w) * s->h * 4);
  SetBkMode(dc, TRANSPARENT);
  SetTextColor(dc, RGB(255, 255, 255));
  SetTextAlign(dc, TA_LEFT | TA_BASELINE | TA_NOUPDATECP);
  for (size_t i = 0; i < lines.size(); ++i)
    TextOutW(dc, margin + (static_cast<int>(rc.right) - width(lines[i], lines[i].size())) / 2, margin + static_cast<int>(i) * pitch + baseline, lines[i].c_str(), static_cast<int>(lines[i].size()));
  GdiFlush();
  s->margin = margin;
  s->lineHeight = pitch;
  if (t.animation == "type")
    for (const std::wstring& line : lines) {
      const int left = margin + (static_cast<int>(rc.right) - width(line, line.size())) / 2;
      std::vector<int> right;
      for (size_t i = 1; i <= line.size(); ++i) right.push_back(left + width(line, i));
      s->reach.push_back(std::move(right));
    }
  s->fill.resize(static_cast<size_t>(s->w) * s->h);
  const uint8_t* p = static_cast<const uint8_t*>(bits);
  for (size_t i = 0; i < s->fill.size(); ++i) s->fill[i] = p[i * 4 + 1];
  SelectObject(dc, oldBmp);
  DeleteObject(bmp);
  SelectObject(dc, oldFont);
  DeleteObject(font);
  DeleteDC(dc);

  if (ring > 0) {  // outline: every point of the glyphs is widened into a disk
    s->outline = s->fill;
    std::vector<std::pair<int, int>> disc;
    for (int dy = -ring; dy <= ring; ++dy)
      for (int dx = -ring; dx <= ring; ++dx)
        if (dx * dx + dy * dy <= ring * ring) disc.emplace_back(dx, dy);
    for (int y = 0; y < s->h; ++y)
      for (int x = 0; x < s->w; ++x) {
        const uint8_t v = s->fill[static_cast<size_t>(y) * s->w + x];
        if (v < 8) continue;
        for (const auto& [dx, dy] : disc) {
          const int xx = x + dx, yy = y + dy;
          if (xx < 0 || yy < 0 || xx >= s->w || yy >= s->h) continue;
          uint8_t& o = s->outline[static_cast<size_t>(yy) * s->w + xx];
          o = std::max(o, v);
        }
      }
  }
  if (t.glow >= 0) {  // light: the letters, widely blurred and strengthened
    s->glow = ring > 0 ? s->outline : s->fill;
    BoxBlur(s->glow, s->w, s->h, std::max(1, px / 9));
    BoxBlur(s->glow, s->w, s->h, std::max(1, px / 9));
    for (uint8_t& v : s->glow) v = static_cast<uint8_t>(std::min(255, v * 2));
  }
  if (t.box >= 0) {  // box with slightly rounded corners around the text
    const int padX = px * 3 / 10, padY = px / 10, radius = std::max(1, px / 12);
    const int bx0 = margin - padX, by0 = margin - padY, bx1 = margin + static_cast<int>(rc.right) + padX, by1 = margin + static_cast<int>(rc.bottom) + padY;
    s->box.assign(s->fill.size(), 0);
    for (int y = std::max(0, by0); y < std::min(s->h, by1); ++y)
      for (int x = std::max(0, bx0); x < std::min(s->w, bx1); ++x) {
        const double dx = std::max({bx0 + radius - x - 0.5, x + 0.5 - (bx1 - radius), 0.0}), dy = std::max({by0 + radius - y - 0.5, y + 0.5 - (by1 - radius), 0.0});
        s->box[static_cast<size_t>(y) * s->w + x] = static_cast<uint8_t>(255 * std::clamp(radius - std::sqrt(dx * dx + dy * dy) + 0.5, 0.0, 1.0));
      }
  }
  if (t.shadow) {  // shadow: shape of the text (including outline), offset and blurred
    const std::vector<uint8_t>& base = !s->box.empty() ? s->box : ring > 0 ? s->outline : s->fill;
    s->shadow.assign(base.size(), 0);
    for (int y = 0; y < s->h; ++y)
      for (int x = 0; x < s->w; ++x) {
        const int sx = x - shadowOffset, sy = y - shadowOffset;
        if (sx >= 0 && sy >= 0 && sx < s->w && sy < s->h) s->shadow[static_cast<size_t>(y) * s->w + x] = static_cast<uint8_t>(base[static_cast<size_t>(sy) * s->w + sx] * 0.7);
      }
    BoxBlur(s->shadow, s->w, s->h, shadowBlur);
  }
  return s;
}

} // namespace

TitleRenderer::TitleRenderer(const std::vector<EditTitle>& titles, int width, int height) : width_(width), height_(height) {
  for (const EditTitle& t : titles) {
    if (t.text.empty() || !(t.end > t.start)) continue;
    auto s = BuildSprite(t, width, height);
    s->left = static_cast<int>(std::lround(t.x * width - s->w / 2.0));
    s->top = static_cast<int>(std::lround(t.y * height - s->h / 2.0));
    sprites_.push_back(std::move(s));
  }
}

TitleRenderer::~TitleRenderer() = default;

// The text with its first number counted up only so far; empty if there is no number in it
std::unique_ptr<TitleRenderer::Sprite> TitleRenderer::Counted(const Sprite& sprite, double part) const {
  const std::string& text = sprite.title.text;
  const size_t from = text.find_first_of("0123456789");
  if (from == std::string::npos) return nullptr;
  size_t to = from;
  while (to < text.size() && to - from < 9 && text[to] >= '0' && text[to] <= '9') ++to;
  EditTitle now = sprite.title;
  now.text.replace(from, to - from, std::to_string(std::lround(std::stod(text.substr(from, to - from)) * part)));
  return BuildSprite(now, width_, height_);
}

bool TitleRenderer::Active(double time) const {
  for (const auto& sp : sprites_)
    if (time >= sp->title.start && time < sp->title.end) return true;
  return false;
}

void TitleRenderer::Draw(AVFrame& f, double time) {
  for (const auto& sp : sprites_) {
    const EditTitle& t = sp->title;
    if (time < t.start || time >= t.end) continue;
    double alpha = 1;
    if (t.fadeIn > 0) alpha = std::min(alpha, (time - t.start) / t.fadeIn);
    if (t.fadeOut > 0) alpha = std::min(alpha, (t.end - time) / t.fadeOut);
    alpha = std::clamp(alpha, 0.0, 1.0);

    // animation at the start (the same times and ways as TitleOverlay in MainWindow.Titles.cs)
    const size_t letters = Utf8ToWide(t.text).size();
    const double length = std::min((t.end - t.start) * 0.7, t.animation == "type" ? static_cast<double>(letters) * 0.06 : t.animation == "count" ? 1.5 : 0.4);
    const double p = length > 0 ? std::clamp((time - t.start) / length, 0.0, 1.0) : 1, soft = 1 - std::pow(1 - p, 3);
    int left = sp->left, top = sp->top, w = sp->w, h = sp->h;
    double scale = 1;
    const TitleRenderer::Sprite* shown = sp.get();
    std::unique_ptr<TitleRenderer::Sprite> changed;
    if (t.animation == "rise") {
      top += static_cast<int>(std::lround((1 - soft) * height_ * 0.08));
      alpha *= p;
    } else if (t.animation == "slide") {
      left -= static_cast<int>(std::lround((1 - soft) * width_ * 0.12));
      alpha *= p;
    } else if (t.animation == "pop" && p < 1) {  // grows a little too large and settles
      const double back = 1 + 2.2 * std::pow(p - 1, 3) + 1.2 * std::pow(p - 1, 2);
      scale = std::max(0.05, 0.4 + 0.6 * back);
      alpha *= std::min(1.0, p * 3);
    } else if (t.animation == "count" && p < 1) {
      changed = Counted(*sp, soft);
      if (changed) {
        shown = changed.get();
        w = shown->w;
        h = shown->h;
        left = static_cast<int>(std::lround(t.x * width_ - w / 2.0));
        top = static_cast<int>(std::lround(t.y * height_ - h / 2.0));
      }
    }
    int typed = t.animation == "type" && p < 1 ? static_cast<int>(static_cast<double>(letters) * p) : -1;
    const auto lay = [&](const std::vector<uint8_t>& mask, unsigned color, bool letter) {
      if (mask.empty()) return;
      if (typed >= 0 && letter) {
        std::vector<uint8_t> part = mask;
        int rest = typed;
        for (size_t line = 0; line < sp->reach.size(); ++line) {
          const auto& reach = sp->reach[line];
          const int shownHere = std::clamp(rest, 0, static_cast<int>(reach.size()));
          rest -= static_cast<int>(reach.size()) + 1;
          if (shownHere == static_cast<int>(reach.size())) continue;
          const int from = shownHere == 0 ? 0 : reach[static_cast<size_t>(shownHere - 1)];
          const int y0 = line == 0 ? 0 : sp->margin + static_cast<int>(line) * sp->lineHeight, y1 = line + 1 == sp->reach.size() ? h : std::min(h, sp->margin + static_cast<int>(line + 1) * sp->lineHeight);
          for (int y = y0; y < y1; ++y) std::fill(part.begin() + static_cast<ptrdiff_t>(y) * w + std::min(from, w), part.begin() + static_cast<ptrdiff_t>(y + 1) * w, static_cast<uint8_t>(0));
        }
        Overlay(f, part, w, h, left, top, color, alpha);
      } else if (scale != 1) {
        const int sw = std::max(1, static_cast<int>(w * scale)), sh = std::max(1, static_cast<int>(h * scale));
        std::vector<uint8_t> sized(static_cast<size_t>(sw) * sh);
        for (int y = 0; y < sh; ++y)
          for (int x = 0; x < sw; ++x) {
            const double fx = std::clamp((x + 0.5) / scale - 0.5, 0.0, w - 1.0), fy = std::clamp((y + 0.5) / scale - 0.5, 0.0, h - 1.0);
            const int x0 = static_cast<int>(fx), y0 = static_cast<int>(fy), x1 = std::min(x0 + 1, w - 1), y1 = std::min(y0 + 1, h - 1);
            const auto at = [&](int px, int py) { return static_cast<double>(mask[static_cast<size_t>(py) * w + px]); };
            const double a = at(x0, y0) + (at(x1, y0) - at(x0, y0)) * (fx - x0), b = at(x0, y1) + (at(x1, y1) - at(x0, y1)) * (fx - x0);
            sized[static_cast<size_t>(y) * sw + x] = static_cast<uint8_t>(a + (b - a) * (fy - y0) + 0.5);
          }
        Overlay(f, sized, sw, sh, left + (w - sw) / 2, top + (h - sh) / 2, color, alpha);
      } else {
        Overlay(f, mask, w, h, left, top, color, alpha);
      }
    };
    lay(shown->shadow, 0x000000, shown->box.empty());
    lay(shown->box, static_cast<unsigned>(t.box), false);
    lay(shown->glow, static_cast<unsigned>(t.glow), true);
    lay(shown->outline, t.outlineColor, true);
    lay(shown->fill, t.color, true);
  }
}

// ============================================================================================ BMP

void WriteBmp(const AVFrame& f, const std::wstring& file, int maxWidth) {
  int ow = f.width, oh = f.height;
  if (maxWidth > 0 && ow > maxWidth) {
    oh = static_cast<int>(std::lround(static_cast<double>(oh) * maxWidth / ow));
    ow = maxWidth;
  }
  ow &= ~1;
  oh &= ~1;
  SwsContext* sws = sws_getContext(f.width, f.height, AV_PIX_FMT_NV12, ow, oh, AV_PIX_FMT_BGR24, SWS_BICUBIC, nullptr, nullptr, nullptr);
  if (!sws) throw std::runtime_error(Tr("Das Bildformat kann nicht umgewandelt werden."));
  const int* table = sws_getCoefficients(SWS_CS_ITU709);
  sws_setColorspaceDetails(sws, table, 0, table, 1, 0, 1 << 16, 1 << 16);
  const int stride = (ow * 3 + 3) & ~3;
  std::vector<uint8_t> rgb(static_cast<size_t>(stride) * oh);
  uint8_t* dst[] = {rgb.data()};
  const int dstStride[] = {stride};
  sws_scale(sws, f.data, f.linesize, 0, f.height, dst, dstStride);
  sws_freeContext(sws);

  std::ofstream out(std::filesystem::path(file), std::ios::binary);
  if (!out) throw std::runtime_error(Tr("Die Vorschaudatei kann nicht geschrieben werden."));
  const auto put32 = [&](uint32_t v) { out.write(reinterpret_cast<const char*>(&v), 4); };
  const auto put16 = [&](uint16_t v) { out.write(reinterpret_cast<const char*>(&v), 2); };
  out.write("BM", 2);
  put32(static_cast<uint32_t>(54 + rgb.size()));
  put32(0);
  put32(54);
  put32(40);
  put32(static_cast<uint32_t>(ow));
  put32(static_cast<uint32_t>(-oh));  // top to bottom
  put16(1);
  put16(24);
  put32(0);
  put32(static_cast<uint32_t>(rgb.size()));
  put32(2835);
  put32(2835);
  put32(0);
  put32(0);
  out.write(reinterpret_cast<const char*>(rgb.data()), static_cast<std::streamsize>(rgb.size()));
  if (!out) throw std::runtime_error(Tr("Die Vorschaudatei kann nicht geschrieben werden."));
}

// ============================================================================================ Noise reduction

namespace {

using Cx = std::complex<float>;

// radix-2 FFT in place; inverse: without scaling
void Fft(std::vector<Cx>& a, bool inverse) {
  const size_t n = a.size();
  for (size_t i = 1, j = 0; i < n; ++i) {
    size_t bit = n >> 1;
    for (; j & bit; bit >>= 1) j ^= bit;
    j ^= bit;
    if (i < j) std::swap(a[i], a[j]);
  }
  for (size_t len = 2; len <= n; len <<= 1) {
    const double angle = 2 * std::numbers::pi / static_cast<double>(len) * (inverse ? 1 : -1);
    const Cx step(static_cast<float>(std::cos(angle)), static_cast<float>(std::sin(angle)));
    for (size_t i = 0; i < n; i += len) {
      Cx w(1, 0);
      for (size_t k = 0; k < len / 2; ++k) {
        const Cx u = a[i + k], v = a[i + k + len / 2] * w;
        a[i + k] = u + v;
        a[i + k + len / 2] = u - v;
        w *= step;
      }
    }
  }
}

} // namespace

struct NoiseReducer::Impl {
  static constexpr int N = 1024, Hop = 256, Bins = N / 2 + 1;
  struct Channel {
    std::vector<float> history = std::vector<float>(N, 0.0f), acc = std::vector<float>(N, 0.0f), block;
    std::deque<float> out;
    std::vector<float> smooth = std::vector<float>(Bins, 0.0f), noise = std::vector<float>(Bins, -1.0f), gain = std::vector<float>(Bins, 1.0f);
    std::vector<Cx> spec = std::vector<Cx>(N);
  };
  Channel ch[2];
  std::vector<float> window = std::vector<float>(N);
  double alpha = 1, floorGain = 0.1;

  explicit Impl(double amount) {
    for (int i = 0; i < N; ++i) window[static_cast<size_t>(i)] = static_cast<float>(std::sqrt(0.5 - 0.5 * std::cos(2 * std::numbers::pi * i / N)));
    amount = std::clamp(amount, 0.0, 100.0) / 100;
    alpha = 0.6 + amount * 1.4;
    floorGain = std::pow(10.0, -(6 + amount * 24) / 20);
    for (Channel& c : ch) {
      c.block.reserve(Hop);
      c.out.assign(N - Hop, 0.0f);
    }
  }

  void Hopped(Channel& c) {
    std::copy(c.history.begin() + Hop, c.history.end(), c.history.begin());
    std::copy(c.block.begin(), c.block.end(), c.history.end() - Hop);
    c.block.clear();
    for (int i = 0; i < N; ++i) c.spec[static_cast<size_t>(i)] = Cx(c.history[static_cast<size_t>(i)] * window[static_cast<size_t>(i)], 0);
    Fft(c.spec, false);
    for (int k = 0; k < Bins; ++k) {
      const float power = std::norm(c.spec[static_cast<size_t>(k)]) + 1e-9f;
      float& s = c.smooth[static_cast<size_t>(k)];
      s = 0.6f * s + 0.4f * power;
      float& n = c.noise[static_cast<size_t>(k)];
      if (n < 0 || s < n) n = s;
      else n *= 1.0007f;  // the estimate may slowly rise again when the noise changes
      const double target = std::clamp(1.0 - alpha * 1.6 * n / power, floorGain, 1.0);
      float& g = c.gain[static_cast<size_t>(k)];
      g = static_cast<float>(target > g ? 0.2 * g + 0.8 * target : 0.7 * g + 0.3 * target);
      c.spec[static_cast<size_t>(k)] *= g;
      if (k > 0 && k < N / 2) c.spec[static_cast<size_t>(N - k)] = std::conj(c.spec[static_cast<size_t>(k)]);
    }
    Fft(c.spec, true);
    for (int i = 0; i < N; ++i) c.acc[static_cast<size_t>(i)] += c.spec[static_cast<size_t>(i)].real() / N * window[static_cast<size_t>(i)] * 0.5f;
    for (int i = 0; i < Hop; ++i) c.out.push_back(c.acc[static_cast<size_t>(i)]);
    std::copy(c.acc.begin() + Hop, c.acc.end(), c.acc.begin());
    std::fill(c.acc.end() - Hop, c.acc.end(), 0.0f);
  }
};

NoiseReducer::NoiseReducer(double amount) : impl_(std::make_unique<Impl>(amount)) {}

void NoiseReducer::Begin() {
  for (Impl::Channel& c : impl_->ch) {  // clear the time history, keep the noise profile (smooth/noise/gain)
    std::fill(c.history.begin(), c.history.end(), 0.0f);
    std::fill(c.acc.begin(), c.acc.end(), 0.0f);
    c.block.clear();
    c.out.assign(Impl::N - Impl::Hop, 0.0f);
  }
  skip_ = Latency;
}

void NoiseReducer::Push(const float* in, size_t frames, std::vector<float>& out) {
  std::vector<float> work(in, in + frames * 2);
  Process(work.data(), frames);
  const size_t drop = std::min(skip_, frames);
  skip_ -= drop;
  out.insert(out.end(), work.begin() + static_cast<std::ptrdiff_t>(drop * 2), work.end());
}

void NoiseReducer::Finish(std::vector<float>& out) {
  std::vector<float> tail(Latency * 2, 0.0f);  // push silence until everything pending has come out
  Process(tail.data(), Latency);
  const size_t drop = std::min(skip_, Latency);
  skip_ -= drop;
  out.insert(out.end(), tail.begin() + static_cast<std::ptrdiff_t>(drop * 2), tail.end());
}
NoiseReducer::~NoiseReducer() = default;

void NoiseReducer::Process(float* data, size_t frames) {
  for (size_t i = 0; i < frames; ++i) {
    for (int c = 0; c < 2; ++c) {
      Impl::Channel& ch = impl_->ch[c];
      ch.block.push_back(data[i * 2 + static_cast<size_t>(c)]);
      if (static_cast<int>(ch.block.size()) == Impl::Hop) impl_->Hopped(ch);
      data[i * 2 + static_cast<size_t>(c)] = ch.out.front();
      ch.out.pop_front();
    }
  }
}

// ============================================================================================ Compressor, limiter

void Dynamics::Process(float* data, size_t frames) {
  static const double attack = std::exp(-1.0 / (0.005 * 48000)), release = std::exp(-1.0 / (0.12 * 48000)), limRelease = std::exp(-1.0 / (0.08 * 48000));
  constexpr double threshold = -20, ratio = 3, makeup = 6, ceiling = 0.891;  // makeup: at most as much compensation ...
  for (size_t i = 0; i < frames; ++i) {
    float& l = data[i * 2];
    float& r = data[i * 2 + 1];
    if (comp_) {
      const double level = std::max(std::abs(l), std::abs(r));
      compEnv_ = level > compEnv_ ? attack * compEnv_ + (1 - attack) * level : release * compEnv_ + (1 - release) * level;
      const double db = 20 * std::log10(std::max(compEnv_, 1e-6)), over = db - threshold;
      const double reduction = over > 0 ? -over * (1 - 1 / ratio) : 0;
      // ... as the compressor is currently reducing: quiet stays unchanged, loud never gets louder than the original
      const double g = std::pow(10.0, (reduction + std::min(makeup, -reduction)) / 20);
      l = static_cast<float>(l * g);
      r = static_cast<float>(r * g);
    }
    if (lim_) {
      const double peak = std::max(std::abs(l), std::abs(r)), need = peak > ceiling ? ceiling / peak : 1.0;
      if (need < limGain_) limGain_ = need;
      else limGain_ = limRelease * limGain_ + (1 - limRelease) * 1.0;
      l = static_cast<float>(l * limGain_);
      r = static_cast<float>(r * limGain_);
    }
  }
}

} // namespace wrenclip
