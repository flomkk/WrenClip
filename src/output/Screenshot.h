// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <d3d11.h>
#include <winrt/base.h>

#include <atomic>
#include <cstdint>
#include <filesystem>
#include <functional>
#include <string>
#include <vector>

#include "capture/CaptureTarget.h"
#include "capture/GpuDevice.h"
#include "config/Config.h"

namespace wrenclip {

// bgra: w × h × 4 bytes without row padding; error empty = success
using ScreenshotDone = std::function<void(std::vector<uint8_t> bgra, UINT w, UINT h, std::string error)>;

// PNG via WIC; writes a side file first and then renames it. Creates the folder. Throws std::runtime_error.
void SavePng(const std::filesystem::path& file, const std::vector<uint8_t>& bgra, UINT w, UINT h);

// Single picture without a running session (own D3D device, 3 s time limit). Returns immediately, done runs exactly once
// on a worker thread and must not wait for the UI thread.
void CaptureOnce(const CaptureConfig& cfg, ScreenshotDone done);

struct BgraImage {
  std::vector<uint8_t> pixels;
  UINT width = 0, height = 0;
};

// Copies the w × h cut-out of a BGRA8 texture into a readable texture. The caller holds the GpuLock.
winrt::com_ptr<ID3D11Texture2D> CopyToStaging(const GpuDevice& gpu, ID3D11Texture2D* src, UINT w, UINT h);
// Reads it into RAM. Call without GpuLock: it only locks briefly, waits and copies without the lock.
BgraImage ReadStaging(const GpuDevice& gpu, ID3D11Texture2D* staging);
// Captures the target once, blocking while doing so (at most about 3 s). The thread needs an MTA apartment.
BgraImage GrabOnce(const CaptureTarget& target, bool captureCursor, const std::atomic<bool>* abort);

} // namespace wrenclip
