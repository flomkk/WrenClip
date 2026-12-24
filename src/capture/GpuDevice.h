// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <d3d11_4.h>
#include <dxgi1_6.h>
#include <winrt/base.h>
#include <winrt/Windows.Graphics.DirectX.Direct3D11.h>

#include <string>

namespace wrenclip {

enum class GpuVendor { Unknown, Nvidia, Amd, Intel };

GpuVendor VendorFromId(UINT vendorId);
// Raises the GPU scheduling priority of the process (once; errors are ignored).
void RaiseGpuSchedulingPriority();
const char* VendorName(GpuVendor v);

// D3D11 device shared by capture, color conversion and hardware encoder.
// Shared device = no copy between GPUs and no detour through RAM.
class GpuDevice {
 public:
  // preferred = Unknown → adapter the target monitor is connected to (or the most powerful one).
  // Throws winrt::hresult_error on errors.
  void Create(GpuVendor preferred, HMONITOR targetMonitor);

  ID3D11Device* Device() const { return device_.get(); }
  ID3D11DeviceContext* Context() const { return context_.get(); }
  ID3D11Multithread* Multithread() const { return multithread_.get(); }
  const winrt::Windows::Graphics::DirectX::Direct3D11::IDirect3DDevice& WinRtDevice() const {
    return winrtDevice_;
  }
  GpuVendor Vendor() const { return vendor_; }
  const std::wstring& AdapterName() const { return adapterName_; }
  LUID AdapterLuid() const { return luid_; }

  // true if the device was lost (driver reset, GPU removed)
  bool IsLost() const;

 private:
  winrt::com_ptr<IDXGIAdapter1> PickAdapter(GpuVendor preferred, HMONITOR targetMonitor);

  winrt::com_ptr<ID3D11Device> device_;
  winrt::com_ptr<ID3D11DeviceContext> context_;
  winrt::com_ptr<ID3D11Multithread> multithread_;
  winrt::Windows::Graphics::DirectX::Direct3D11::IDirect3DDevice winrtDevice_{nullptr};
  GpuVendor vendor_ = GpuVendor::Unknown;
  std::wstring adapterName_;
  LUID luid_{};
};

// RAII lock for the immediate context, which is used by several threads (capture callback,
// encoder, FFmpeg).
class GpuLock {
 public:
  explicit GpuLock(ID3D11Multithread* mt) : mt_(mt) { mt_->Enter(); }
  ~GpuLock() { mt_->Leave(); }
  GpuLock(const GpuLock&) = delete;
  GpuLock& operator=(const GpuLock&) = delete;

 private:
  ID3D11Multithread* mt_;
};

} // namespace wrenclip
