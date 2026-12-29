// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once
#include <string>

namespace wrenclip {

// Delivers all audio tracks of a clip to the editor, which mixes them while playing (settings/EditAudio.cs).
// stdin:  "<first sample>\n", at 48 kHz from the start of the clip
// stdout: per request int32 magic 0x4143434C, int32 tracks, int64 first sample, then per track kAudioBlock stereo frames, 16 bit
// Ends with the end of stdin. Throws if the file can't be opened.
inline constexpr int kAudioBlock = 4800;
void RunAudioServer(const std::string& inPath);

} // namespace wrenclip
