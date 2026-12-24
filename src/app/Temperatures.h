// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

namespace wrenclip {

// Temperatures in °C for the overlay, -1 = not available. WrenClip itself needs neither admin rights nor
// a kernel driver for this. Only the optional processor temperature is read by a separate service with a driver.

// Graphics card: reading of the graphics driver, the same source as in Task Manager (Windows 10 1803 or newer).
double GpuTemperature();

// Drive Windows is on (NVMe/SATA, provided the drive reports the value).
double DriveTemperature();

// Processor: value of the sensor service (sensor/SensorShare.h). Starts the installed service if needed and keeps
// it alive with every query. Call from one thread only.
double CpuTemperature();

// The processor temperature is no longer shown: stops the service immediately if it was in use. wait = return only
// once it has stopped (when closing WrenClip). If WrenClip crashes, the service ends by itself after a minute.
void ReleaseCpuTemperature(bool wait);

} // namespace wrenclip
