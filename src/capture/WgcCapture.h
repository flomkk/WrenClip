// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <d3d11.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Graphics.Capture.h>

#include <atomic>
#include <cstdint>
#include <functional>
#include <mutex>

#include "capture/CaptureTarget.h"
#include "capture/GpuDevice.h"
#include "capture/HdrToneMapper.h"

namespace wrenclip {

struct CapturedFrame {
  ID3D11Texture2D* texture;  // BGRA, valid only during the callback
  UINT width, height;        // actual image content (texture can be larger)
  int64_t time100ns;         // SystemRelativeTime (QPC-based, 100 ns units)
};

// Screen/window capture via Windows.Graphics.Capture.
// The frames stay on the GPU as textures; nothing is copied to RAM.
class WgcCapture {
 public:
  using FrameCallback = std::function<void(const CapturedFrame&)>;
  using ClosedCallback = std::function<void()>;

  WgcCapture() = default;
  ~WgcCapture() { Stop(); }
  WgcCapture(const WgcCapture&) = delete;
  WgcCapture& operator=(const WgcCapture&) = delete;

  static bool IsSupported();

  // onFrame should only issue GPU commands briefly. maxFps = 0: it runs on a thread pool thread for every frame.
  // maxFps > 0: it runs only inside Deliver(), which the caller's clock calls at that rate, always with the newest frame.
  void Start(const GpuDevice& gpu, const CaptureTarget& target, bool captureCursor, int maxFps,
             FrameCallback onFrame, ClosedCallback onClosed);
  void Stop();
  // Hands the newest frame that arrived since the last call to onFrame; false = the picture has not changed.
  bool Deliver();

  // If the target is on an HDR monitor, capture is in FP16 and mapped to SDR here; the caller always gets
  // BGRA. If that fails, the old BGRA8 path keeps running.
  bool HdrFailed() const { return hdrFailed_; }
  void DisableHdr() { hdrFailed_ = true; }  // only before Start

  bool Running() const { return session_ != nullptr; }
  // size of the source at start (for the encoder resolution)
  winrt::Windows::Graphics::SizeInt32 SourceSize() const { return sourceSize_; }
  uint64_t FramesDelivered() const { return delivered_; }
  uint64_t FramesDropped() const { return dropped_; }

 private:
  using Frame = winrt::Windows::Graphics::Capture::Direct3D11CaptureFrame;
  void OnFrameArrived(const winrt::Windows::Graphics::Capture::Direct3D11CaptureFramePool& pool);
  // the caller holds callbackMutex_
  void TakeNewest(const winrt::Windows::Graphics::Capture::Direct3D11CaptureFramePool& pool);
  bool HandOver(const winrt::Windows::Graphics::Capture::Direct3D11CaptureFramePool& pool, const Frame& frame);
  void DropPending();
  HMONITOR HostMonitor() const;
  // checks at intervals whether HDR was toggled; true = pool was recreated, discard the frame
  bool UpdateHdr(const winrt::Windows::Graphics::Capture::Direct3D11CaptureFramePool& pool);
  void RecreatePool(const winrt::Windows::Graphics::Capture::Direct3D11CaptureFramePool& pool);

  winrt::Windows::Graphics::DirectX::Direct3D11::IDirect3DDevice device_{nullptr};
  winrt::Windows::Graphics::Capture::GraphicsCaptureItem item_{nullptr};
  winrt::Windows::Graphics::Capture::Direct3D11CaptureFramePool pool_{nullptr};
  winrt::Windows::Graphics::Capture::GraphicsCaptureSession session_{nullptr};
  winrt::event_token frameToken_{}, closedToken_{};

  std::mutex callbackMutex_;  // protects onFrame_ and the HDR state against Stop() during a callback

  winrt::com_ptr<ID3D11Device> d3d_;
  winrt::com_ptr<ID3D11DeviceContext> context_;
  winrt::com_ptr<ID3D11Multithread> multithread_;
  winrt::com_ptr<IDXGIFactory1> factory_;  // IsCurrent() reports changes to the displays
  CaptureTarget target_;
  HMONITOR monitor_ = nullptr;
  HdrToneMapper toneMapper_;
  bool fp16_ = false;  // format of the pool
  float whiteScale_ = 1.0f;
  uint64_t nextHdrCheck_ = 0, nextWhiteCheck_ = 0;
  std::atomic<bool> hdrFailed_{false};
  FrameCallback onFrame_;
  ClosedCallback onClosed_;
  winrt::Windows::Graphics::SizeInt32 sourceSize_{};
  winrt::Windows::Graphics::SizeInt32 poolSize_{};
  bool paced_ = false;          // frames wait in pending_ for Deliver()
  Frame pending_{nullptr};      // newest frame, not handed over yet
  std::atomic<uint64_t> delivered_{0}, dropped_{0};
};

} // namespace wrenclip
