// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <cstdint>

// Agreement between the sensor service (wrenclip-sensor.exe) and WrenClip. Deliberately without further dependencies:
// the service is a standalone program and exchanges only these values with WrenClip.
namespace wrenclip::sensor {

inline constexpr wchar_t kServiceName[] = L"WrenClipSensor";

// shared memory, created by the service, read-only for signed-in users
inline constexpr wchar_t kSectionName[] = L"Global\\WrenClipSensor";
// WrenClip sets this event on every query. If it stays away for kIdleStopMs, the service ends itself.
inline constexpr wchar_t kAliveName[] = L"Global\\WrenClipSensorAlive";
inline constexpr uint32_t kIdleStopMs = 60'000;
inline constexpr uint32_t kIntervalMs = 1'000;
inline constexpr uint32_t kStaleMs = 5'000;  // don't show older values anymore

inline constexpr uint32_t kMagic = 0x5343544C;  // "LTCS"
inline constexpr uint32_t kVersion = 1;

struct Share {
  uint32_t magic;
  uint32_t version;
  // Temperature in thousandths of a degree (upper 32 bits = GetTickCount of the measurement, lower = value, -1 = none).
  // A single 64-bit value so that readers never see half a measurement.
  volatile int64_t reading;
};

} // namespace wrenclip::sensor
