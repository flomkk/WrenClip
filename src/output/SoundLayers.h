// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <cstdint>
#include <memory>
#include <vector>

#include "output/ClipEditor.h"

namespace wrenclip {

// Music track: songs, noises and spoken comments that are added to the sound of the finished clip (48 kHz, stereo).
class SoundLayers {
 public:
  explicit SoundLayers(const EditSpec& spec);
  ~SoundLayers();
  // Adds everything that can be heard from sample "at" of the finished clip on. Call in order, without going back.
  void Mix(float* stereo, int64_t at, size_t frames);

 private:
  struct Layer;
  std::vector<std::unique_ptr<Layer>> layers_;
  std::vector<EditLevel> duck_;
  double DuckAt(double t) const;
};

} // namespace wrenclip
