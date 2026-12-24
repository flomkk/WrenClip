// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <cstdint>
#include <memory>
#include <vector>

#include "encode/FFmpeg.h"

struct SwsContext;

namespace wrenclip {

// Palette and conversion for animated GIFs. Our FFmpeg has no libavfilter (palettegen/paletteuse), so done here by hand:
// first pass: Collect() for every frame, then Build(). Second pass: Convert() returns frames with a palette.
class GifImage {
 public:
  GifImage();
  ~GifImage();
  GifImage(const GifImage&) = delete;
  GifImage& operator=(const GifImage&) = delete;

  void Collect(const AVFrame& nv12);
  void Build();
  // Frame as PAL8. Pixels that hardly change keep their color: that keeps areas calm and the file small.
  AvFramePtr Convert(const AVFrame& nv12);

 private:
  void ToRgb(const AVFrame& nv12);
  uint8_t Nearest(int r, int g, int b);

  SwsContext* sws_ = nullptr;
  int width_ = 0, height_ = 0;
  std::vector<uint8_t> rgb_, shown_, index_;  // current picture; colors for which index_ was chosen
  std::vector<uint32_t> histogram_;           // 6 bits per color
  std::vector<uint32_t> palette_;             // 0xAARRGGBB, at most 255 (slot 255 stays transparent)
  std::vector<int16_t> nearest_;              // cache per histogram cell, -1 = not yet determined
  double spread_ = 0;                         // strength of the dithering
};

} // namespace wrenclip
