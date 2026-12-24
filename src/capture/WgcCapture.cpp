// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "capture/WgcCapture.h"

#include <windows.graphics.capture.interop.h>
#include <windows.graphics.directx.direct3d11.interop.h>
#include <winrt/Windows.Foundation.Metadata.h>
#include <winrt/Windows.Graphics.DirectX.h>

#include "util/Lang.h"
#include "util/Log.h"
#include "util/Strings.h"

namespace wrenclip {

namespace wgc = winrt::Windows::Graphics::Capture;
namespace wgd = winrt::Windows::Graphics::DirectX;
using winrt::Windows::Foundation::Metadata::ApiInformation;

namespace {

wgc::GraphicsCaptureItem CreateItem(const CaptureTarget& t) {
  auto interop = winrt::get_activation_factory<wgc::GraphicsCaptureItem,
                                               IGraphicsCaptureItemInterop>();
  wgc::GraphicsCaptureItem item{nullptr};
  if (t.window) {
    winrt::check_hresult(interop->CreateForWindow(
        t.window, winrt::guid_of<wgc::GraphicsCaptureItem>(), winrt::put_abi(item)));
  } else {
    winrt::check_hresult(interop->CreateForMonitor(
        t.monitor, winrt::guid_of<wgc::GraphicsCaptureItem>(), winrt::put_abi(item)));
  }
  return item;
}

template <class T> winrt::com_ptr<T> SurfaceAs(const wgd::Direct3D11::IDirect3DSurface& s) {
  auto access = s.as<::Windows::Graphics::DirectX::Direct3D11::IDirect3DDxgiInterfaceAccess>();
  winrt::com_ptr<T> result;
  winrt::check_hresult(access->GetInterface(winrt::guid_of<T>(), result.put_void()));
  return result;
}

constexpr wchar_t kSessionClass[] = L"Windows.Graphics.Capture.GraphicsCaptureSession";

constexpr auto kSdrFormat = wgd::DirectXPixelFormat::B8G8R8A8UIntNormalized;
constexpr auto kHdrFormat = wgd::DirectXPixelFormat::R16G16B16A16Float;

} // namespace

HMONITOR WgcCapture::HostMonitor() const { return target_.HostMonitor(); }

void WgcCapture::RecreatePool(const wgc::Direct3D11CaptureFramePool& pool) {
  if (fp16_) {
    try {
      pool.Recreate(device_, kHdrFormat, 2, poolSize_);
      return;
    } catch (const winrt::hresult_error& e) {
      log::Warn("HDR capture not possible, using SDR: {}", EnglishHResultMessage(e.code()));
      hdrFailed_ = true;
      fp16_ = false;
    }
  }
  pool.Recreate(device_, kSdrFormat, 2, poolSize_);
}

bool WgcCapture::UpdateHdr(const wgc::Direct3D11CaptureFramePool& pool) {
  const uint64_t now = GetTickCount64();
  if (now < nextHdrCheck_) return false;
  nextHdrCheck_ = now + 500;
  const HMONITOR monitor = HostMonitor();  // a window can change monitors
  bool hdr = fp16_;
  if (monitor != monitor_ || !factory_ || !factory_->IsCurrent()) {
    monitor_ = monitor;
    factory_ = nullptr;
    if (FAILED(CreateDXGIFactory1(IID_PPV_ARGS(factory_.put())))) factory_ = nullptr;
    hdr = !hdrFailed_ && IsHdrMonitor(monitor) && HdrToneMapper::Prepare();
    nextWhiteCheck_ = 0;
  }
  if (hdr && now >= nextWhiteCheck_) {
    nextWhiteCheck_ = now + 3000;
    whiteScale_ = QuerySdrWhiteScale(monitor);
  }
  if (hdr == fp16_) return false;
  fp16_ = hdr;
  log::Info("HDR {} on the captured monitor", hdr ? "switched on" : "switched off");
  RecreatePool(pool);
  return true;
}

bool WgcCapture::IsSupported() {
  try {
    return wgc::GraphicsCaptureSession::IsSupported();
  } catch (...) {
    return false;
  }
}

void WgcCapture::Start(const GpuDevice& gpu, const CaptureTarget& target, bool captureCursor,
                       int maxFps, FrameCallback onFrame, ClosedCallback onClosed) {
  Stop();
  if (!IsSupported())
    throw winrt::hresult_error(E_NOTIMPL, Tr(L"Windows.Graphics.Capture wird von diesem System "
                                             L"nicht unterstützt (Windows 10 1903 oder neuer nötig)"));

  device_ = gpu.WinRtDevice();
  item_ = CreateItem(target);
  sourceSize_ = poolSize_ = item_.Size();
  d3d_.copy_from(gpu.Device());
  context_.copy_from(gpu.Context());
  multithread_.copy_from(gpu.Multithread());
  target_ = target;
  monitor_ = HostMonitor();
  factory_ = nullptr;
  if (FAILED(CreateDXGIFactory1(IID_PPV_ARGS(factory_.put())))) factory_ = nullptr;
  fp16_ = !hdrFailed_ && target.hdr && HdrToneMapper::Prepare();
  if (fp16_) whiteScale_ = QuerySdrWhiteScale(monitor_);
  nextHdrCheck_ = GetTickCount64() + 500;
  nextWhiteCheck_ = GetTickCount64() + 3000;
  {
    std::lock_guard lock(callbackMutex_);
    onFrame_ = std::move(onFrame);
    onClosed_ = std::move(onClosed);
  }
  // Some tolerance (75 %) so that not every 2nd frame gets dropped when the frame rate fluctuates slightly.
  minInterval100ns_ = maxFps > 0 ? (10'000'000LL / maxFps) * 3 / 4 : 0;
  lastAccepted100ns_ = 0;
  delivered_ = dropped_ = 0;

  // Free-threaded: frames arrive on a thread pool thread, no DispatcherQueue needed.
  // 2 buffers are enough since we copy onward on the GPU right away.
  if (fp16_) {
    try {
      pool_ = wgc::Direct3D11CaptureFramePool::CreateFreeThreaded(device_, kHdrFormat, 2, poolSize_);
      log::Info("HDR monitor: capturing in FP16, converting to SDR (white = {:.0f} nits)", whiteScale_ * 80.0f);
    } catch (const winrt::hresult_error& e) {
      log::Warn("HDR capture not possible, using SDR: {}", EnglishHResultMessage(e.code()));
      hdrFailed_ = true;
      fp16_ = false;
    }
  }
  if (!fp16_) pool_ = wgc::Direct3D11CaptureFramePool::CreateFreeThreaded(device_, kSdrFormat, 2, poolSize_);
  frameToken_ = pool_.FrameArrived([this](auto& pool, auto&) { OnFrameArrived(pool); });
  closedToken_ = item_.Closed([this](auto&, auto&) {
    log::Info("Capture target was closed");
    ClosedCallback cb;
    {
      std::lock_guard lock(callbackMutex_);
      cb = onClosed_;
    }
    if (cb) cb();
  });

  session_ = pool_.CreateCaptureSession(item_);

  if (ApiInformation::IsPropertyPresent(kSessionClass, L"IsCursorCaptureEnabled"))
    session_.IsCursorCaptureEnabled(captureCursor);

  // Turn off the yellow border (Windows 11). Requires a one-time "Borderless" permission.
  if (ApiInformation::IsPropertyPresent(kSessionClass, L"IsBorderRequired")) {
    try {
      wgc::GraphicsCaptureAccess::RequestAccessAsync(wgc::GraphicsCaptureAccessKind::Borderless)
          .get();
      session_.IsBorderRequired(false);
    } catch (const winrt::hresult_error& e) {
      log::Debug("Borderless capture not possible: {}", EnglishHResultMessage(e.code()));
    }
  }

  // Windows 11 24H2+: the system doesn't even deliver more frames than needed → saves GPU time.
  if (maxFps > 0 && ApiInformation::IsPropertyPresent(kSessionClass, L"MinUpdateInterval")) {
    session_.MinUpdateInterval(
        winrt::Windows::Foundation::TimeSpan{10'000'000LL / maxFps});
  }

  session_.StartCapture();
  log::Info("Capture started: {} ({}x{}, max. {} fps)", WideToUtf8(target.name),
            sourceSize_.Width, sourceSize_.Height, maxFps);
}

void WgcCapture::Stop() {
  {
    // From here on no more callbacks to the caller (a running one is waited for).
    std::lock_guard lock(callbackMutex_);
    onFrame_ = nullptr;
    onClosed_ = nullptr;
  }
  if (pool_) {
    pool_.FrameArrived(frameToken_);
  }
  if (item_) item_.Closed(closedToken_);
  if (session_) {
    session_.Close();
    session_ = nullptr;
  }
  if (pool_) {
    pool_.Close();
    pool_ = nullptr;
  }
  item_ = nullptr;
  {
    std::lock_guard lock(callbackMutex_);  // a still running callback is finished by then
    device_ = nullptr;
    if (multithread_) {
      GpuLock gpuLock(multithread_.get());
      toneMapper_.Reset();
    }
    multithread_ = nullptr;
    context_ = nullptr;
    d3d_ = nullptr;
    factory_ = nullptr;
    fp16_ = false;
  }
  if (delivered_ || dropped_)
    log::Info("Capture stopped ({} frames delivered, {} dropped)", delivered_.load(),
              dropped_.load());
}

void WgcCapture::OnFrameArrived(const wgc::Direct3D11CaptureFramePool& pool) {
  try {
    wgc::Direct3D11CaptureFrame frame = pool.TryGetNextFrame();
    if (!frame) return;

    const int64_t t = frame.SystemRelativeTime().count();
    const auto size = frame.ContentSize();

    std::lock_guard lock(callbackMutex_);
    if (!onFrame_ || UpdateHdr(pool)) {
      frame.Close();
      return;
    }

    // Size change (window resized, resolution switched) → adjust the pool.
    if (size.Width != poolSize_.Width || size.Height != poolSize_.Height) {
      if (size.Width > 0 && size.Height > 0) {
        poolSize_ = size;
        RecreatePool(pool);
      }
      frame.Close();
      return;
    }

    if (minInterval100ns_ && lastAccepted100ns_ && t - lastAccepted100ns_ < minInterval100ns_) {
      ++dropped_;
      frame.Close();
      return;
    }
    lastAccepted100ns_ = t;

    auto tex = SurfaceAs<ID3D11Texture2D>(frame.Surface());
    ID3D11Texture2D* image = tex.get();
    D3D11_TEXTURE2D_DESC desc;
    tex->GetDesc(&desc);
    if (desc.Format == DXGI_FORMAT_R16G16B16A16_FLOAT) {
      try {
        GpuLock gpuLock(multithread_.get());
        image = toneMapper_.Convert(d3d_.get(), context_.get(), tex.get(), static_cast<UINT>(size.Width),
                                    static_cast<UINT>(size.Height), whiteScale_);
      } catch (const winrt::hresult_error& e) {
        log::Warn("HDR conversion failed, using SDR: {}", EnglishHResultMessage(e.code()));
        hdrFailed_ = true;
        fp16_ = false;
        RecreatePool(pool);
        frame.Close();
        return;
      }
    }
    onFrame_(CapturedFrame{image, static_cast<UINT>(size.Width), static_cast<UINT>(size.Height), t});
    ++delivered_;
    frame.Close();  // return the buffer to the pool right away
  } catch (const winrt::hresult_error& e) {
    log::Warn("Frame processing failed: {}", EnglishHResultMessage(e.code()));
  } catch (const std::exception& e) {
    log::Warn("Frame processing failed: {}", e.what());
  }
}

} // namespace wrenclip
