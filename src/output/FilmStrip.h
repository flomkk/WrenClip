// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <functional>
#include <string>

namespace wrenclip {

// Creates a thumbnail strip ("film strip") for the editor's timeline: `count` single frames
// at equal intervals from the video, each scaled to thumbWidth × thumbHeight and placed side by side
// in a BMP file (uncompressed, directly readable by WPF; no encoder dependency).
// thumbWidth 0 = matching the video's aspect ratio. Several threads share the work.
// From 2.5 s frame spacing on, the keyframe before the target time counts (fast), below that the exact frame.
// earlyBmpPath: a strip of keyframes is created there first (under 1 s), earlyReady reports it.
// Paths are UTF-8. Returns the number of successfully decoded frames. Throws std::runtime_error
// if the video can't be read/decoded (e.g. AV1 without a software decoder).
int WriteFilmStrip(const std::string& inPath, const std::string& outBmpPath, int count, int thumbWidth, int thumbHeight,
                   const std::string& earlyBmpPath = {}, const std::function<void()>& earlyReady = {});

} // namespace wrenclip
