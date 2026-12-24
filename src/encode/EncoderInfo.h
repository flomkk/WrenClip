// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <string>
#include <vector>

#include "capture/GpuDevice.h"

namespace wrenclip {

enum class Codec { H264, HEVC, AV1 };
enum class Backend { NVENC, AMF, QSV, X264, SVTAV1 };

const char* CodecName(Codec c);       // "h264" …
const char* BackendName(Backend b);   // "nvenc" …
bool IsHardware(Backend b);
// FFmpeg encoder name, e.g. "hevc_nvenc"; nullptr if the combination doesn't exist.
const char* FFmpegEncoderName(Codec c, Backend b);

struct EncoderChoice {
  Codec codec;
  Backend backend;
  // true: the live codec is HEVC/H.264, the file is converted to AV1 afterwards when idle
  // (GPUs without an AV1 hardware encoder, e.g. RTX 20/30).
  bool transcodeToAv1 = false;
};

// Candidates in a sensible order for the desired setting:
// vendor of the capture GPU first, then other hardware encoders, x264 last.
std::vector<EncoderChoice> EncoderCandidates(const std::string& codecSetting,
                                             const std::string& encoderSetting,
                                             GpuVendor captureGpu);

} // namespace wrenclip
