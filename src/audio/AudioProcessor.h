// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <array>
#include <cstddef>
#include <cstdint>
#include <functional>
#include <mutex>
#include <vector>

#include "config/Config.h"

namespace wrenclip {

// Processing of an audio source between capture and track: noise gate, offset, "On both ears",
// volume/mute. Testable without devices. Input and output are gapless 48 kHz stereo streams from sample 0:
// output[p] = received[p - offset]. With a negative offset the output lags behind by that amount.
class AudioProcessor {
 public:
  struct Block {
    const float* samples;   // interleaved stereo
    const uint8_t* speech;  // per sample: a non-muted input source is speaking
    size_t frames;
    float duckShare;        // 0 … 1: share that gets quieter in the mix while someone speaks
  };
  using Emit = std::function<void(const Block&)>;

  explicit AudioProcessor(const AudioSourceConfig& cfg);
  // Thread-safe; takes effect from the next block. kind decides what applies (gate/mono input only, duck never input).
  void SetParams(const AudioSourceConfig& cfg);
  // data == nullptr → silence. From one thread only.
  void Process(const float* data, size_t frames, const Emit& emit);

 private:
  struct Params {
    float gain;
    float gateLevel;  // 0 = off
    bool muted, mono, duck;
    int64_t offset;   // samples
  };
  Params Read(const AudioSourceConfig& cfg) const;
  void Store(float l, float r);
  void TrackNoise(float peak);
  float Stored(int64_t index, int channel) const;

  const bool input_;
  std::mutex mutex_;
  Params pending_;

  std::vector<float> history_;    // ring: signal after the gate, before volume
  std::vector<uint8_t> voice_;    // ring: spoken
  int64_t in_ = 0, out_ = 0;      // received / output samples
  int64_t offset_ = 0, oldOffset_ = 0;
  int fade_ = 0;                  // crossfade after an offset change
  float gate_ = 1.0f;
  int gateHold_ = 0, speechHold_ = 0;
  std::array<float, 10> noise_{};  // quietest block per half second
  size_t noiseSlot_ = 0;
  int noiseBlocks_ = 0, blockFrames_ = 0;
  float blockPeak_ = 0.0f, speechLevel_ = 0.0f;
  bool noiseKnown_ = false;
  float gain_ = 1.0f, gainStep_ = 0.0f, gainTarget_ = 1.0f;
  float mono_ = 0.0f, duck_ = 0.0f;
  float envL_ = 0.0f, envR_ = 0.0f;
  std::vector<float> outSamples_;
  std::vector<uint8_t> outSpeech_;
};

} // namespace wrenclip
