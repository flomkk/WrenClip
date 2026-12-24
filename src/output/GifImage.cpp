// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "output/GifImage.h"

#include <algorithm>
#include <array>
#include <cmath>
#include <cstdlib>
#include <cstring>

#include "util/Lang.h"

extern "C" {
#include <libswscale/swscale.h>
}

namespace wrenclip {

namespace {

constexpr int kColors = 255;     // slot 255 is the transparent color (unchanged pixels)
constexpr int kHold = 5;         // a pixel may change this much per color without being redrawn
constexpr int kBins = 64 * 64 * 64;

constexpr int Bin(int r, int g, int b) { return (r >> 2) << 12 | (g >> 2) << 6 | (b >> 2); }

struct Cell {
  std::array<double, 3> c;  // center of the cell
  double n;
};

struct Box {
  size_t from = 0, to = 0;
  double error = 0;  // deviation along the widest axis times pixel count
  int axis = 0;
  double mean = 0;
};

Box Measure(const std::vector<Cell>& cells, size_t from, size_t to) {
  Box box{from, to};
  std::array<double, 3> sum{}, square{};
  double n = 0;
  for (size_t i = from; i < to; ++i) {
    n += cells[i].n;
    for (size_t k = 0; k < 3; ++k) {
      sum[k] += cells[i].c[k] * cells[i].n;
      square[k] += cells[i].c[k] * cells[i].c[k] * cells[i].n;
    }
  }
  for (size_t k = 0; k < 3; ++k) {
    const double error = n > 0 ? square[k] - sum[k] * sum[k] / n : 0;
    if (error <= box.error) continue;
    box.error = error;
    box.axis = static_cast<int>(k);
    box.mean = sum[k] / n;
  }
  return box;
}

double Distance(const std::array<double, 3>& a, const std::array<double, 3>& b) {
  const double r = a[0] - b[0], g = a[1] - b[1], bl = a[2] - b[2];
  return r * r * 0.9 + g * g * 1.3 + bl * bl * 0.6;  // roughly by the sensitivity of the eye
}

constexpr int kBayer[8][8] = {{0, 32, 8, 40, 2, 34, 10, 42},  {48, 16, 56, 24, 50, 18, 58, 26}, {12, 44, 4, 36, 14, 46, 6, 38},
                              {60, 28, 52, 20, 62, 30, 54, 22}, {3, 35, 11, 43, 1, 33, 9, 41},    {51, 19, 59, 27, 49, 17, 57, 25},
                              {15, 47, 7, 39, 13, 45, 5, 37},   {63, 31, 55, 23, 61, 29, 53, 21}};

} // namespace

GifImage::GifImage() : histogram_(kBins, 0), nearest_(kBins, -1) {}
GifImage::~GifImage() { sws_freeContext(sws_); }

void GifImage::ToRgb(const AVFrame& f) {
  if (!sws_ || width_ != f.width || height_ != f.height) {
    sws_freeContext(sws_);
    width_ = f.width;
    height_ = f.height;
    sws_ = sws_getContext(width_, height_, AV_PIX_FMT_NV12, width_, height_, AV_PIX_FMT_RGB24, SWS_BICUBIC | SWS_ACCURATE_RND | SWS_FULL_CHR_H_INT, nullptr, nullptr, nullptr);
    if (!sws_) throw std::runtime_error(Tr("Das Bildformat kann nicht umgewandelt werden."));
    const int* table = sws_getCoefficients(SWS_CS_ITU709);
    sws_setColorspaceDetails(sws_, table, 0, table, 1, 0, 1 << 16, 1 << 16);
    rgb_.assign(static_cast<size_t>(width_) * height_ * 3, 0);
    shown_.clear();
    index_.clear();
  }
  uint8_t* dst[] = {rgb_.data()};
  const int stride[] = {width_ * 3};
  sws_scale(sws_, f.data, f.linesize, 0, height_, dst, stride);
}

void GifImage::Collect(const AVFrame& f) {
  ToRgb(f);
  for (size_t i = 0; i + 2 < rgb_.size(); i += 3) {
    uint32_t& n = histogram_[static_cast<size_t>(Bin(rgb_[i], rgb_[i + 1], rgb_[i + 2]))];
    if (n < UINT32_MAX) ++n;
  }
}

void GifImage::Build() {
  std::vector<Cell> cells;
  for (int i = 0; i < kBins; ++i)
    if (const uint32_t n = histogram_[static_cast<size_t>(i)])
      // square root: large single-color areas should not take all colors away from the small colored spots
      cells.push_back({{(i >> 12) * 255 / 63.0, (i >> 6 & 63) * 255 / 63.0, (i & 63) * 255 / 63.0}, std::pow(static_cast<double>(n), 0.7)});
  if (cells.empty()) cells.push_back({{0, 0, 0}, 1});

  // always split the box with the largest deviation at its mean
  std::vector<Box> boxes{Measure(cells, 0, cells.size())};
  while (boxes.size() < kColors) {
    const auto worst = std::max_element(boxes.begin(), boxes.end(), [](const Box& a, const Box& b) { return a.error < b.error; });
    if (worst->error < 1e-6) break;
    const Box box = *worst;
    const auto axis = static_cast<size_t>(box.axis);
    const auto middle = std::partition(cells.begin() + static_cast<ptrdiff_t>(box.from), cells.begin() + static_cast<ptrdiff_t>(box.to),
                                       [&](const Cell& c) { return c.c[axis] <= box.mean; });
    const auto split = static_cast<size_t>(middle - cells.begin());
    if (split == box.from || split == box.to) {
      worst->error = 0;
      continue;
    }
    *worst = Measure(cells, box.from, split);
    boxes.push_back(Measure(cells, split, box.to));
  }
  std::vector<std::array<double, 3>> colors(boxes.size());
  std::vector<std::array<double, 3>> sum(boxes.size());
  std::vector<double> count(boxes.size());
  double error = 0, total = 0;
  for (int round = 0; round < 5; ++round) {  // then move them closer (k-means)
    std::fill(sum.begin(), sum.end(), std::array<double, 3>{});
    std::fill(count.begin(), count.end(), 0.0);
    error = total = 0;
    for (size_t b = 0; b < boxes.size(); ++b)
      for (size_t i = boxes[b].from; i < boxes[b].to; ++i) {
        size_t best = b;
        if (round > 0) {
          double least = 1e18;
          for (size_t k = 0; k < colors.size(); ++k)
            if (const double d = Distance(cells[i].c, colors[k]); d < least) {
              least = d;
              best = k;
            }
          error += least * cells[i].n;
          total += cells[i].n;
        }
        for (size_t k = 0; k < 3; ++k) sum[best][k] += cells[i].c[k] * cells[i].n;
        count[best] += cells[i].n;
      }
    for (size_t k = 0; k < colors.size(); ++k)
      if (count[k] > 0)
        for (size_t c = 0; c < 3; ++c) colors[k][c] = sum[k][c] / count[k];
  }
  palette_.clear();
  for (const auto& c : colors) {
    const auto v = [&](size_t k) { return static_cast<uint32_t>(std::clamp(std::lround(c[k]), 0L, 255L)); };
    palette_.push_back(0xFF000000u | v(0) << 16 | v(1) << 8 | v(2));
  }
  // The coarser the palette matches, the more the dithering has to fake intermediate tones
  spread_ = std::clamp(total > 0 ? std::sqrt(error / total) * 1.3 : 0.0, 0.0, 20.0);
  std::fill(nearest_.begin(), nearest_.end(), static_cast<int16_t>(-1));
}

uint8_t GifImage::Nearest(int r, int g, int b) {
  int16_t& cached = nearest_[static_cast<size_t>(Bin(r, g, b))];
  if (cached >= 0) return static_cast<uint8_t>(cached);
  const std::array<double, 3> at{(r >> 2) * 255 / 63.0, (g >> 2) * 255 / 63.0, (b >> 2) * 255 / 63.0};
  double least = 1e18;
  for (size_t k = 0; k < palette_.size(); ++k) {
    const uint32_t c = palette_[k];
    const double d = Distance(at, {static_cast<double>(c >> 16 & 255), static_cast<double>(c >> 8 & 255), static_cast<double>(c & 255)});
    if (d >= least) continue;
    least = d;
    cached = static_cast<int16_t>(k);
  }
  return static_cast<uint8_t>(cached);
}

AvFramePtr GifImage::Convert(const AVFrame& f) {
  ToRgb(f);
  const bool first = shown_.empty();
  if (first) {
    shown_ = rgb_;
    index_.assign(static_cast<size_t>(width_) * height_, 0);
  }
  for (int y = 0; y < height_; ++y) {
    for (int x = 0; x < width_; ++x) {
      const size_t at = static_cast<size_t>(y) * width_ + x, i = at * 3;
      const int r = rgb_[i], g = rgb_[i + 1], b = rgb_[i + 2];
      if (!first && std::abs(r - shown_[i]) <= kHold && std::abs(g - shown_[i + 1]) <= kHold && std::abs(b - shown_[i + 2]) <= kHold) continue;
      const int d = static_cast<int>(std::lround((kBayer[y & 7][x & 7] / 63.0 - 0.5) * 2 * spread_));
      index_[at] = Nearest(std::clamp(r + d, 0, 255), std::clamp(g + d, 0, 255), std::clamp(b + d, 0, 255));
      std::memcpy(&shown_[i], &rgb_[i], 3);
    }
  }
  AvFramePtr out = MakeFrame();
  out->format = AV_PIX_FMT_PAL8;
  out->width = width_;
  out->height = height_;
  AvCheck(av_frame_get_buffer(out.get(), 0), "Bildpuffer");
  for (int y = 0; y < height_; ++y)
    std::memcpy(out->data[0] + static_cast<ptrdiff_t>(y) * out->linesize[0], &index_[static_cast<size_t>(y) * width_], static_cast<size_t>(width_));
  auto* colors = reinterpret_cast<uint32_t*>(out->data[1]);
  std::fill(colors, colors + 256, palette_.empty() ? 0xFF000000u : palette_.back());
  std::copy(palette_.begin(), palette_.end(), colors);
  colors[kColors] = 0;  // transparent
  return out;
}

} // namespace wrenclip
