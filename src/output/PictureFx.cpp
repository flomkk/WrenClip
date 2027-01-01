// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "output/PictureFx.h"

#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <numbers>
#include <vector>

#include "output/EditEffects.h"
#include "output/ParallelRows.h"

namespace wrenclip {
namespace {

constexpr double kPi = std::numbers::pi;

double Ease(double p) {
  p = std::clamp(p, 0.0, 1.0);
  return p * p * (3 - 2 * p);
}

// 0 … 1, the same for the same numbers (the preview and a second pass must look alike)
double Hash(int a, int b) {
  uint32_t h = static_cast<uint32_t>(a) * 374761393u + static_cast<uint32_t>(b) * 668265263u;
  h = (h ^ (h >> 13)) * 1274126177u;
  return ((h ^ (h >> 16)) & 0xFFFF) / 65535.0;
}

AvFramePtr NewLike(const AVFrame& f) {
  AvFramePtr out = MakeFrame();
  out->format = AV_PIX_FMT_NV12;
  out->width = f.width;
  out->height = f.height;
  AvCheck(av_frame_get_buffer(out.get(), 0), "Bild anlegen");
  return out;
}

void Copy(const AVFrame& from, AVFrame& to) {
  for (int plane = 0; plane < 2; ++plane)
    for (int y = 0; y < (plane == 0 ? to.height : to.height / 2); ++y)
      std::memcpy(to.data[plane] + static_cast<ptrdiff_t>(y) * to.linesize[plane], from.data[plane] + static_cast<ptrdiff_t>(y) * from.linesize[plane],
                  static_cast<size_t>(to.width));
}

// A value between four pixels. step 1 = luma, 2 = chroma (U and V alternate); positions in pixels of the plane
inline float Sample(const uint8_t* data, int line, int w, int h, int step, int channel, float x, float y) {
  x = std::clamp(x, 0.0f, static_cast<float>(w - 1));
  y = std::clamp(y, 0.0f, static_cast<float>(h - 1));
  const int x0 = static_cast<int>(x), y0 = static_cast<int>(y), x1 = std::min(x0 + 1, w - 1), y1 = std::min(y0 + 1, h - 1);
  const float fx = x - static_cast<float>(x0), fy = y - static_cast<float>(y0);
  const uint8_t* a = data + static_cast<ptrdiff_t>(y0) * line + channel;
  const uint8_t* b = data + static_cast<ptrdiff_t>(y1) * line + channel;
  const float top = a[x0 * step] + (a[x1 * step] - a[x0 * step]) * fx, bottom = b[x0 * step] + (b[x1 * step] - b[x0 * step]) * fx;
  return top + (bottom - top) * fy;
}

// Where a pixel comes from, as fractions of the picture: from picture A, from picture B and how much of B
struct Spot {
  float ax, ay, bx, by, b;
};

// f(x, y, chroma) → Spot, with x and y as fractions of the picture (center of the pixel)
template <class F>
void Remap(const AVFrame& a, const AVFrame& b, AVFrame& out, F f) {
  for (int plane = 0; plane < 2; ++plane) {
    const int step = plane == 0 ? 1 : 2, w = out.width / step, h = out.height / step;
    const float fw = static_cast<float>(w), fh = static_cast<float>(h);
    ParallelRows(h, [&](int y0, int y1) {
      for (int y = y0; y < y1; ++y) {
        uint8_t* d = out.data[plane] + static_cast<ptrdiff_t>(y) * out.linesize[plane];
        for (int x = 0; x < w; ++x) {
          const Spot s = f((static_cast<float>(x) + 0.5f) / fw, (static_cast<float>(y) + 0.5f) / fh, plane == 1);
          for (int c = 0; c < step; ++c) {
            float value = 0;
            if (s.b < 1) value += (1 - s.b) * Sample(a.data[plane], a.linesize[plane], w, h, step, c, s.ax * fw - 0.5f, s.ay * fh - 0.5f);
            if (s.b > 0) value += s.b * Sample(b.data[plane], b.linesize[plane], w, h, step, c, s.bx * fw - 0.5f, s.by * fh - 0.5f);
            d[x * step + c] = static_cast<uint8_t>(value + 0.5f);
          }
        }
      }
    });
  }
}

// One picture only: f(x, y) moves the position
template <class F>
void Move(const AVFrame& src, AVFrame& out, F f) {
  Remap(src, src, out, [&](float x, float y, bool) {
    f(x, y);
    return Spot{x, y, 0, 0, 0};
  });
}

// Box blur with running sums: costs the same for any radius. Two passes look like a soft lens.
void BlurOnce(const AVFrame& src, AVFrame& out, int radiusX, int radiusY) {
  for (int plane = 0; plane < 2; ++plane) {
    const int step = plane == 0 ? 1 : 2, w = out.width / step, h = out.height / step;
    const int rx = std::clamp(radiusX / step, 0, w - 1), ry = std::clamp(radiusY / step, 0, h - 1);
    std::vector<uint8_t> rows(static_cast<size_t>(w * step) * static_cast<size_t>(h));
    const int line = w * step;
    ParallelRows(h, [&](int y0, int y1) {
      for (int y = y0; y < y1; ++y) {
        const uint8_t* s = src.data[plane] + static_cast<ptrdiff_t>(y) * src.linesize[plane];
        uint8_t* d = rows.data() + static_cast<ptrdiff_t>(y) * line;
        for (int c = 0; c < step; ++c) {
          int sum = s[c] * (rx + 1);
          for (int i = 1; i <= rx; ++i) sum += s[std::min(i, w - 1) * step + c];
          for (int x = 0; x < w; ++x) {
            d[x * step + c] = static_cast<uint8_t>(sum / (2 * rx + 1));
            sum += s[std::min(x + rx + 1, w - 1) * step + c] - s[std::max(x - rx, 0) * step + c];
          }
        }
      }
    });
    ParallelRows(h, [&](int y0, int y1) {
      std::vector<int> sum(static_cast<size_t>(line), 0);
      const auto row = [&](int y) { return rows.data() + static_cast<ptrdiff_t>(std::clamp(y, 0, h - 1)) * line; };
      for (int i = y0 - ry; i <= y0 + ry; ++i) {
        const uint8_t* r = row(i);
        for (int x = 0; x < line; ++x) sum[static_cast<size_t>(x)] += r[x];
      }
      for (int y = y0; y < y1; ++y) {
        uint8_t* d = out.data[plane] + static_cast<ptrdiff_t>(y) * out.linesize[plane];
        const uint8_t *in = row(y + ry + 1), *gone = row(y - ry);
        for (int x = 0; x < line; ++x) {
          d[x] = static_cast<uint8_t>(sum[static_cast<size_t>(x)] / (2 * ry + 1));
          sum[static_cast<size_t>(x)] += in[x] - gone[x];
        }
      }
    });
  }
}

void Blur(const AVFrame& src, AVFrame& out, int radiusX, int radiusY) {
  if (radiusX < 1 && radiusY < 1) {
    Copy(src, out);
    return;
  }
  const AvFramePtr once = NewLike(src);
  BlurOnce(src, *once, radiusX, radiusY);
  BlurOnce(*once, out, radiusX, radiusY);
}

// Darkens: f(x, y) → what remains of the brightness, 0 … 1
template <class F>
void Darken(AVFrame& f, F keep) {
  for (int plane = 0; plane < 2; ++plane) {
    const int step = plane == 0 ? 1 : 2, w = f.width / step, h = f.height / step, zero = plane == 0 ? 16 : 128;
    ParallelRows(h, [&](int y0, int y1) {
      for (int y = y0; y < y1; ++y) {
        uint8_t* d = f.data[plane] + static_cast<ptrdiff_t>(y) * f.linesize[plane];
        for (int x = 0; x < w; ++x) {
          const double k = std::clamp(keep((x + 0.5) / w, (y + 0.5) / h), 0.0, 1.0);
          for (int c = 0; c < step; ++c) d[x * step + c] = static_cast<uint8_t>(zero + (d[x * step + c] - zero) * k + 0.5);
        }
      }
    });
  }
}

// Noise on the brightness, new for every picture
void Grain(AVFrame& f, double amount, double u, int size) {
  const int seed = static_cast<int>(std::floor(u * 24));
  const double strength = amount * 46;
  ParallelRows(f.height, [&](int y0, int y1) {
    for (int y = y0; y < y1; ++y) {
      uint8_t* d = f.data[0] + static_cast<ptrdiff_t>(y) * f.linesize[0];
      for (int x = 0; x < f.width; ++x)
        d[x] = static_cast<uint8_t>(std::clamp(d[x] + (Hash(x / size + seed * 7919, y / size + seed * 104729) - 0.5) * strength, 16.0, 235.0));
    }
  });
}

} // namespace

bool IsPictureTransition(const std::string& kind) {
  return !kind.empty() && kind != "none" && kind != "dipBlack" && kind != "dipWhite";
}

void ApplyTransition(const std::string& kind, const AVFrame& from, const AVFrame& to, AVFrame& out, double p) {
  p = std::clamp(p, 0.0, 1.0);
  const float e = static_cast<float>(Ease(p));
  const float aspect = static_cast<float>(out.width) / static_cast<float>(std::max(1, out.height));
  if (kind == "push") {
    Remap(from, to, out, [=](float x, float y, bool) { return x + e < 1 ? Spot{x + e, y, 0, 0, 0} : Spot{0, 0, x + e - 1, y, 1}; });
  } else if (kind == "wipe") {  // slanted, soft edge from left to right
    Remap(from, to, out, [=](float x, float y, bool) {
      const float edge = e * 1.24f - 0.02f - (y - 0.5f) * 0.2f - 0.1f;
      return Spot{x, y, x, y, std::clamp((edge - x) / 0.02f + 0.5f, 0.0f, 1.0f)};
    });
  } else if (kind == "zoom") {  // the new picture grows out of the middle
    const float size = std::max(e, 0.001f);
    Remap(from, to, out, [=](float x, float y, bool) {
      const float bx = (x - 0.5f) / size + 0.5f, by = (y - 0.5f) / size + 0.5f;
      const float ax = (x - 0.5f) / (1 + 0.25f * e) + 0.5f, ay = (y - 0.5f) / (1 + 0.25f * e) + 0.5f;
      return Spot{ax, ay, bx, by, bx >= 0 && bx <= 1 && by >= 0 && by <= 1 ? 1.0f : 0.0f};
    });
  } else if (kind == "spin") {  // like zoom, but it turns in
    const float size = std::max(e, 0.001f), angle = (1 - e) * static_cast<float>(-kPi / 2), co = std::cos(angle), si = std::sin(angle);
    Remap(from, to, out, [=](float x, float y, bool) {
      const float dx = (x - 0.5f) * aspect / size, dy = (y - 0.5f) / size;
      const float bx = (dx * co + dy * si) / aspect + 0.5f, by = (-dx * si + dy * co) + 0.5f;
      return Spot{x, y, bx, by, bx >= 0 && bx <= 1 && by >= 0 && by <= 1 ? 1.0f : 0.0f};
    });
  } else if (kind == "whip") {  // fast pan with motion blur
    const int radius = static_cast<int>(std::sin(kPi * p) * out.width * 0.07);
    const AvFramePtr a = NewLike(out), b = NewLike(out);
    Blur(from, *a, radius, 0);
    Blur(to, *b, radius, 0);
    Remap(*a, *b, out, [=](float x, float y, bool) { return x + e < 1 ? Spot{x + e, y, 0, 0, 0} : Spot{0, 0, x + e - 1, y, 1}; });
  } else if (kind == "glitch") {
    const int beat = static_cast<int>(p * 10);
    const double power = std::sin(kPi * p);
    Remap(from, to, out, [=](float x, float y, bool chroma) {
      const int band = static_cast<int>(y * 18);
      const float shift = static_cast<float>((Hash(band, beat) - 0.5) * 0.24 * power + (chroma ? 0.012 * power : 0));
      return Spot{x + shift, y, x + shift, y, Hash(band + 50, beat) < p ? 1.0f : 0.0f};
    });
  } else if (kind == "circle") {
    const float reach = std::sqrt(aspect * aspect + 1) / 2 + 0.02f, radius = e * (reach + 0.02f) - 0.01f;
    Remap(from, to, out, [=](float x, float y, bool) {
      const float dx = (x - 0.5f) * aspect, dy = y - 0.5f;
      return Spot{x, y, x, y, std::clamp((radius - std::sqrt(dx * dx + dy * dy)) / 0.008f + 0.5f, 0.0f, 1.0f)};
    });
  } else if (kind == "flash") {  // the cut hides in the brightest moment
    const double white = p < 0.3 ? p / 0.3 : 1 - (p - 0.3) / 0.7;
    FadeToward(p < 0.3 ? from : to, out, 1 - white * white, true);
  } else if (kind == "blur") {
    const int radius = static_cast<int>(std::sin(kPi * p) * out.height / 14.0);
    const AvFramePtr a = NewLike(out), b = NewLike(out);
    Blur(from, *a, radius, radius);
    Blur(to, *b, radius, radius);
    BlendFrames(*a, *b, out, 1 - e);
  } else if (kind == "stripes") {  // eight stripes push in, alternately from above and below
    Remap(from, to, out, [=](float x, float y, bool) {
      const bool down = (static_cast<int>(x * 8) & 1) == 0;
      const float by = down ? y + 1 - e : y - 1 + e;
      return by >= 0 && by <= 1 ? Spot{0, 0, x, by, 1} : Spot{x, y, 0, 0, 0};
    });
  } else {
    BlendFrames(from, to, out, 1 - p);
  }
}

bool IsEffect(const std::string& kind) {
  static const char* const all[] = {"zoomIn", "pan",  "shake", "pulse", "flash",  "glitch",    "shift", "pixelate",
                                    "blur",   "depth", "vhs",  "grain", "mirror", "vignette", "spot",  "bars"};
  return std::any_of(std::begin(all), std::end(all), [&](const char* k) { return kind == k; });
}

void ApplyEffect(const EditEffect& fx, const AVFrame& src, AVFrame& out, double u) {
  const double length = std::max(0.01, fx.end - fx.start), power = std::clamp(fx.strength, 0.0, 1.0);
  const auto hold = [&](double ramp) {  // comes in, stays, goes again
    ramp = std::min(ramp, length / 2);
    return Ease(std::min(u, length - u) / ramp);
  };
  const float cx = static_cast<float>(fx.x), cy = static_cast<float>(fx.y);
  const double aspect = static_cast<double>(out.width) / std::max(1, out.height);
  const auto zoom = [&](double scale, double x, double y) {  // the point x, y stays where it is
    const float s = static_cast<float>(1 / scale), fx0 = static_cast<float>(x), fy0 = static_cast<float>(y);
    Move(src, out, [=](float& px, float& py) {
      px = fx0 + (px - fx0) * s;
      py = fy0 + (py - fy0) * s;
    });
  };

  if (fx.kind == "zoomIn") {
    zoom(1 + hold(0.45) * power * 1.6, cx, cy);
  } else if (fx.kind == "pan") {  // slowly from left to right
    const double scale = 1 + power * 0.5;
    zoom(scale, std::clamp(u / length, 0.0, 1.0), cy);
  } else if (fx.kind == "shake") {
    const double k = power * 0.05 * hold(0.15), scale = 1 + 2 * k;
    const float s = static_cast<float>(1 / scale), dx = static_cast<float>(k * (std::sin(u * 41) * 0.6 + std::sin(u * 67 + 1) * 0.4) / scale),
                dy = static_cast<float>(k * (std::sin(u * 53 + 2) * 0.6 + std::sin(u * 31 + 4) * 0.4) / scale);
    Move(src, out, [=](float& px, float& py) {
      px = 0.5f + (px - 0.5f) * s + dx;
      py = 0.5f + (py - 0.5f) * s + dy;
    });
  } else if (fx.kind == "pulse") {  // twice per second
    zoom(1 + power * 0.25 * std::exp(-7 * std::fmod(u, 0.5)), cx, cy);
  } else if (fx.kind == "flash") {
    const double white = 1 - std::clamp(u / length, 0.0, 1.0);
    FadeToward(src, out, 1 - power * white * white, true);
  } else if (fx.kind == "glitch") {
    const int beat = static_cast<int>(u * 12);
    const double burst = Hash(beat, 3) < 0.55 ? 1 : 0.15;
    Remap(src, src, out, [=](float x, float y, bool chroma) {
      const int band = static_cast<int>(y * 22);
      const float shift = static_cast<float>((Hash(band, beat) < 0.35 ? (Hash(band + 9, beat) - 0.5) * 0.3 : 0) * power * burst + (chroma ? 0.014 * power * burst : 0));
      return Spot{x + shift, y, 0, 0, 0};
    });
  } else if (fx.kind == "shift") {  // the colors slip apart sideways
    Copy(src, out);
    const float d = static_cast<float>(power * 0.02);
    const int w = out.width / 2, h = out.height / 2;
    ParallelRows(h, [&](int y0, int y1) {
      for (int y = y0; y < y1; ++y) {
        uint8_t* to = out.data[1] + static_cast<ptrdiff_t>(y) * out.linesize[1];
        for (int x = 0; x < w; ++x) {
          to[x * 2] = static_cast<uint8_t>(Sample(src.data[1], src.linesize[1], w, h, 2, 0, static_cast<float>(x) - d * static_cast<float>(w), static_cast<float>(y)) + 0.5f);
          to[x * 2 + 1] = static_cast<uint8_t>(Sample(src.data[1], src.linesize[1], w, h, 2, 1, static_cast<float>(x) + d * static_cast<float>(w), static_cast<float>(y)) + 0.5f);
        }
      }
    });
  } else if (fx.kind == "pixelate" || fx.kind == "blur") {
    // hides something: at full strength from the first to the last picture, never faded in
    Copy(src, out);
    int x0 = static_cast<int>((fx.x - fx.w / 2) * out.width) & ~1, y0 = static_cast<int>((fx.y - fx.h / 2) * out.height) & ~1;
    int x1 = (static_cast<int>(std::ceil((fx.x + fx.w / 2) * out.width)) + 1) & ~1, y1 = (static_cast<int>(std::ceil((fx.y + fx.h / 2) * out.height)) + 1) & ~1;
    x0 = std::clamp(x0, 0, out.width & ~1);
    x1 = std::clamp(x1, x0, out.width & ~1);
    y0 = std::clamp(y0, 0, out.height & ~1);
    y1 = std::clamp(y1, y0, out.height & ~1);
    if (x1 <= x0 || y1 <= y0) return;
    if (fx.kind == "blur") {
      const AvFramePtr soft = NewLike(src);
      const int radius = std::max(4, static_cast<int>(out.height * (0.01 + 0.06 * power)));
      Blur(src, *soft, radius, radius);
      for (int plane = 0; plane < 2; ++plane)
        for (int y = y0 >> plane; y < y1 >> plane; ++y)
          std::memcpy(out.data[plane] + static_cast<ptrdiff_t>(y) * out.linesize[plane] + x0, soft->data[plane] + static_cast<ptrdiff_t>(y) * soft->linesize[plane] + x0,
                      static_cast<size_t>(x1 - x0));
      return;
    }
    const int block = std::max(8, static_cast<int>(out.height * (0.015 + 0.06 * power))) & ~1;
    for (int plane = 0; plane < 2; ++plane) {
      const int step = plane == 0 ? 1 : 2, size = block / step;
      const int left = x0 / step, right = x1 / step, top = y0 / step, bottom = y1 / step;
      for (int by = top; by < bottom; by += size)
        for (int bx = left; bx < right; bx += size)
          for (int c = 0; c < step; ++c) {
            const int ex = std::min(bx + size, right), ey = std::min(by + size, bottom);
            int64_t sum = 0;
            for (int y = by; y < ey; ++y) {
              const uint8_t* s = src.data[plane] + static_cast<ptrdiff_t>(y) * src.linesize[plane];
              for (int x = bx; x < ex; ++x) sum += s[x * step + c];
            }
            const auto mean = static_cast<uint8_t>(sum / (static_cast<int64_t>(ex - bx) * (ey - by)));
            for (int y = by; y < ey; ++y) {
              uint8_t* d = out.data[plane] + static_cast<ptrdiff_t>(y) * out.linesize[plane];
              for (int x = bx; x < ex; ++x) d[x * step + c] = mean;
            }
          }
    }
  } else if (fx.kind == "depth") {  // sharp around the point, soft outside
    const AvFramePtr soft = NewLike(src);
    const int radius = static_cast<int>(out.height * 0.03 * power * hold(0.3));
    Blur(src, *soft, radius, radius);
    const double inner = fx.h / 2;
    Remap(src, *soft, out, [=](float x, float y, bool) {
      const double dx = (x - fx.x) * aspect, dy = y - fx.y;
      return Spot{x, y, x, y, static_cast<float>(Ease((std::sqrt(dx * dx + dy * dy) - inner) / 0.25))};
    });
  } else if (fx.kind == "vhs") {
    const int beat = static_cast<int>(u * 24);
    const double band = std::fmod(u * 0.35, 1.3);  // disturbance that wanders down
    const AvFramePtr soft = NewLike(src);
    Blur(src, *soft, static_cast<int>(out.width * 0.004 * power) + 1, 0);
    Remap(*soft, *soft, out, [=](float x, float y, bool chroma) {
      const double close = std::max(0.0, 1 - std::abs(y - band) / 0.05);
      const double row = (Hash(static_cast<int>(y * 240), beat) - 0.5) * (0.003 + 0.05 * close) * power;
      return Spot{static_cast<float>(x + row + (chroma ? 0.008 * power : 0)), y, 0, 0, 0};
    });
    const double lines = out.height / 3.0;
    Darken(out, [=](double, double y) { return 1 - 0.16 * power * (static_cast<int>(y * lines) % 2); });
    Grain(out, power * 0.6, u, std::max(1, out.height / 540));
  } else if (fx.kind == "grain") {
    Copy(src, out);
    Grain(out, power * 1.2, u, std::max(1, out.height / 720));
  } else if (fx.kind == "mirror") {
    Move(src, out, [](float& x, float&) { x = x > 0.5f ? 1 - x : x; });
  } else if (fx.kind == "vignette") {
    Copy(src, out);
    const double k = power * hold(0.3);
    Darken(out, [=](double x, double y) {
      const double dx = (x - 0.5) * 2, dy = (y - 0.5) * 2;
      return 1 - k * Ease((std::sqrt((dx * dx + dy * dy) / 2) - 0.35) / 0.65);
    });
  } else if (fx.kind == "spot") {
    Copy(src, out);
    const double k = power * hold(0.3), inner = fx.h / 2;
    Darken(out, [=](double x, double y) {
      const double dx = (x - fx.x) * aspect, dy = y - fx.y;
      return 1 - k * Ease((std::sqrt(dx * dx + dy * dy) - inner) / 0.06);
    });
  } else if (fx.kind == "bars") {  // cinema bars slide in
    Copy(src, out);
    const double bar = power * 0.25 * hold(0.45);
    Darken(out, [=](double, double y) { return y < bar || y > 1 - bar ? 0.0 : 1.0; });
  } else {
    Copy(src, out);
  }
}

} // namespace wrenclip
