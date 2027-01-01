// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <cstdint>
#include <memory>
#include <string>
#include <vector>

#include "encode/FFmpeg.h"
#include "output/ClipEditor.h"

// Picture and audio processing of the edit view (color, motion, titles, noise reduction, dynamics).
// Everything works directly on NV12 pictures or float audio, without libavfilter (which isn't included in our FFmpeg).
namespace wrenclip {

// ---- Video (NV12, limited value range 16–235)

// Color correction structured like Lumetri: exposure, contrast, highlights/shadows/whites/blacks, temperature, tint,
// saturation, vibrance, fade, sharpening, vignette.
class ColorGrader {
 public:
  explicit ColorGrader(const EditColor& c);
  bool Active() const { return active_; }
  void Apply(AVFrame& nv12) const;

 private:
  EditColor c_;
  bool active_ = false;
  uint8_t lut_[256];
};

// Draws the motion (position, scale, rotation, opacity) from src to dst; black outside the picture.
void ApplyMotion(const AVFrame& src, AVFrame& dst, double posX, double posY, double scale, double rotationDeg, double opacity);

// Pulls the picture toward the value (black or white): level 1 = unchanged, 0 = all color
void FadeToward(const AVFrame& from, AVFrame& to, double level, bool white);

// Blends two pictures: result = b + (a - b) * weightA
void BlendFrames(const AVFrame& a, const AVFrame& b, AVFrame& out, double weightA);

// Text layers: text with GDI, pre-drawn once per title, then blended in per frame.
class TitleRenderer {
 public:
  TitleRenderer(const std::vector<EditTitle>& titles, int width, int height);
  ~TitleRenderer();
  bool Empty() const { return sprites_.empty(); }
  // Is there a title in the picture at this time?
  bool Active(double seqTime) const;
  // seqTime: time in the finished clip
  void Draw(AVFrame& nv12, double seqTime);

 struct Sprite;

 private:
  std::unique_ptr<Sprite> Counted(const Sprite& sprite, double part) const;

  std::vector<std::unique_ptr<Sprite>> sprites_;
  int width_ = 0, height_ = 0;
};

// Writes an NV12 picture as a 24-bit BMP (preview only). maxWidth > 0 scales down.
void WriteBmp(const AVFrame& nv12, const std::wstring& file, int maxWidth);

// ---- Audio (float, stereo, interleaved, 48 kHz)

// Noise reduction by spectral subtraction (minimum statistics); delays the audio by 32 ms (Latency; Begin/Push/Finish compensate).
class NoiseReducer {
 public:
  explicit NoiseReducer(double amount);  // 0 … 100
  ~NoiseReducer();
  // Latency of the method in frames (samples per channel, 32 ms): Process() delivers the audio that much late.
  static constexpr size_t Latency = 1536;
  void Process(float* interleaved, size_t frames);

  // Without delay for one piece of audio (e.g. a segment): Begin(), then Push() any number of times, Finish() at the end.
  // Overall exactly as many frames come out as went in, the audio is at the same place, and nothing from the
  // previous segment carries over into the next. The noise profile is kept across segments.
  void Begin();
  void Push(const float* interleaved, size_t frames, std::vector<float>& out);
  void Finish(std::vector<float>& out);

 private:
  struct Impl;
  std::unique_ptr<Impl> impl_;
  size_t skip_ = Latency;  // delay still to be skipped since Begin()
};

// compressor and/or limiter, both shared by both channels
class Dynamics {
 public:
  Dynamics(bool compressor, bool limiter) : comp_(compressor), lim_(limiter) {}
  void Process(float* interleaved, size_t frames);

 private:
  bool comp_, lim_;
  double compEnv_ = 0, limGain_ = 1;
};

} // namespace wrenclip
