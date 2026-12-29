// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <filesystem>

namespace wrenclip {

// Converts the video of a file to AV1 (SVT-AV1); audio tracks are copied unchanged.
// Runs in the child process "WrenClipEncoder.exe --transcode-av1 <in> <out>" with idle priority.
// Returns 0 on success.
int RunTranscodeAv1(const std::filesystem::path& input, const std::filesystem::path& output);

} // namespace wrenclip
