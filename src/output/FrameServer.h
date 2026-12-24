// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <string>

namespace wrenclip {

// Delivers single frames very quickly while dragging on the timeline (runs until stdin ends).
//   stdin : lines "<id> <seconds>\n" (time from the start of the file); only the newest request counts.
//   stdout: per frame a 24-byte header { u32 'LCSF'; i32 id; i32 exact; i32 0; double pts } (little endian),
//           followed by width*height*4 bytes BGRA, rows top to bottom. Nothing else is written.
// For each request first the closest available frame right away (exact=0), then the exact one (exact=1),
// unless a newer request is already waiting. If stdin ends, the process exits immediately with 0.
// Path is UTF-8. Throws std::runtime_error if the video can't be read/decoded
// (AV1 only with a graphics card decoder).
void RunFrameServer(const std::string& inPath, int width, int height);

} // namespace wrenclip
