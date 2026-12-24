// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <string>
#include <vector>

namespace wrenclip::audio {

struct DeviceInfo {
  std::string id;            // WASAPI endpoint ID (UTF-8), e.g. "{0.0.0.00000000}.{guid}"
  std::string name;          // display name, e.g. "Speakers (Realtek Audio)"
  bool isDefault = false;    // current default device of Windows
};

// Active audio devices. capture = false: playback devices (for loopback = system sound),
// capture = true: recording devices (microphone, line-in …).
// COM must be initialized on the calling thread. On errors an empty list comes back.
std::vector<DeviceInfo> EnumerateDevices(bool capture);

// Display name for an endpoint ID. Empty ID = current default device.
// If the device is not there (anymore), a substitute text comes back – the result is never empty.
std::string DeviceName(const std::string& id, bool capture);

} // namespace wrenclip::audio
