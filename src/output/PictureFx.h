// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <string>

#include "encode/FFmpeg.h"
#include "output/ClipEditor.h"

// Transitions between two segments and the effects of the effect row. Everything works on NV12 pictures of the same size.
// The window draws the same effects while playing (settings/PictureFx.hlsl); if a formula changes here, it changes there too.
namespace wrenclip {

// Transitions that show both pictures at once (everything except through black and through white).
bool IsPictureTransition(const std::string& kind);

// from: last picture of the previous segment, to: current picture, p: 0 … 1. Unknown kinds dissolve.
void ApplyTransition(const std::string& kind, const AVFrame& from, const AVFrame& to, AVFrame& out, double p);

bool IsEffect(const std::string& kind);

// Applies an effect at time u (seconds since its start). src and out must be different pictures.
void ApplyEffect(const EditEffect& effect, const AVFrame& src, AVFrame& out, double u);

} // namespace wrenclip
