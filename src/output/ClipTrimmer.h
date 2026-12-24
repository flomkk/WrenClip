// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <string>
#include <utility>
#include <vector>

namespace wrenclip {

struct TrimResult {
  double startSec = 0;     // actual start in the original (snaps to a keyframe)
  double durationSec = 0;  // length of the new clip
};

// Cuts [startSec, endSec] out of a video WITHOUT re-encoding (stream copy): takes only
// seconds and loses no quality. Since a video stream can only begin at keyframes,
// the start snaps to the preceding keyframe (up to a few seconds earlier, depending on
// the keyframe interval); the end is frame-accurate. All video and audio tracks are
// taken over, the output format follows from the extension of outPath (mp4/mkv).
// Paths are UTF-8. Throws std::runtime_error with a readable message; an incomplete
// output file must then be deleted by the caller.
TrimResult TrimClip(const std::string& inPath, const std::string& outPath, double startSec, double endSec);

// Like TrimClip, but concatenates several ranges [start, end]; each one snaps individually.
// dropTrack[i] = true leaves out the i-th audio track.
TrimResult TrimClip(const std::string& inPath, const std::string& outPath,
                    const std::vector<std::pair<double, double>>& ranges, const std::vector<bool>& dropTrack = {});

} // namespace wrenclip
