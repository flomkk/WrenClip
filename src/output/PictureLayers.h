// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <memory>
#include <vector>

#include "encode/FFmpeg.h"
#include "output/ClipEditor.h"

namespace wrenclip {

// Second picture track: pictures, shapes and small videos on top of the finished picture, below the texts.
class PictureLayers {
 public:
  PictureLayers(const std::vector<EditPicture>& pictures, int width, int height);
  ~PictureLayers();
  // Is there a picture at this time (seconds in the finished clip)?
  bool Active(double seqTime) const;
  void Draw(AVFrame& nv12, double seqTime);

  struct Layer;

 private:
  std::vector<std::unique_ptr<Layer>> layers_;
  int width_, height_;
};

} // namespace wrenclip
