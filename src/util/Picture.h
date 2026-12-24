// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <cstdint>
#include <vector>

namespace wrenclip {

// small still image in RAM, line by line from the top, 0xFFRRGGBB
struct Picture {
  int width = 0, height = 0;
  std::vector<uint32_t> pixels;
};

} // namespace wrenclip
