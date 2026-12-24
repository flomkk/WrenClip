// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include "app/Toast.h"

namespace wrenclip {

// Own sound of the notifications: short, soft bell tones, computed on first use instead of loaded from a
// file. Returns immediately; a tone still ringing is replaced.
void PlayToastSound(ToastKind kind);

} // namespace wrenclip
