// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "output/Screenshot.h"

#include <wincodec.h>

#include <chrono>
#include <condition_variable>
#include <cstring>
#include <mutex>
#include <stdexcept>
#include <thread>

#include "capture/WgcCapture.h"
#include "util/Lang.h"
#include "util/Log.h"
#include "util/Strings.h"

namespace wrenclip {

winrt::com_ptr<ID3D11Texture2D> CopyToStaging(const GpuDevice& gpu, ID3D11Texture2D* src, UINT w, UINT h) {
  D3D11_TEXTURE2D_DESC td = {};
  td.Width = w;
  td.Height = h;
  td.MipLevels = 1;
  td.ArraySize = 1;
  td.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
  td.SampleDesc.Count = 1;
  td.Usage = D3D11_USAGE_STAGING;
  td.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
  winrt::com_ptr<ID3D11Texture2D> staging;
  winrt::check_hresult(gpu.Device()->CreateTexture2D(&td, nullptr, staging.put()));
  const D3D11_BOX box = {0, 0, 0, w, h, 1};  // the source texture can be larger than the content
  gpu.Context()->CopySubresourceRegion(staging.get(), 0, 0, 0, 0, src, 0, &box);
  gpu.Context()->Flush();
  return staging;
}

BgraImage ReadStaging(const GpuDevice& gpu, ID3D11Texture2D* staging) {
  D3D11_TEXTURE2D_DESC td;
  staging->GetDesc(&td);
  BgraImage image;
  image.width = td.Width;
  image.height = td.Height;
  const size_t row = static_cast<size_t>(td.Width) * 4;
  image.pixels.resize(row * td.Height);  // before Map: after that nothing may throw

  D3D11_MAPPED_SUBRESOURCE map = {};
  const uint64_t until = GetTickCount64() + 2000;
  for (;;) {
    HRESULT hr;
    {
      GpuLock lock(gpu.Multithread());
      hr = gpu.Context()->Map(staging, 0, D3D11_MAP_READ, D3D11_MAP_FLAG_DO_NOT_WAIT, &map);
    }
    if (SUCCEEDED(hr)) break;
    if (hr != DXGI_ERROR_WAS_STILL_DRAWING || GetTickCount64() > until) winrt::throw_hresult(hr);
    std::this_thread::sleep_for(std::chrono::milliseconds(2));
  }
  // copy without the lock: a 4K picture under the lock would hold up the frame clock
  const auto* src = static_cast<const uint8_t*>(map.pData);
  for (UINT y = 0; y < td.Height; ++y) std::memcpy(image.pixels.data() + y * row, src + static_cast<size_t>(y) * map.RowPitch, row);
  {
    GpuLock lock(gpu.Multithread());
    gpu.Context()->Unmap(staging, 0);
  }
  for (size_t i = 3; i < image.pixels.size(); i += 4) image.pixels[i] = 255;  // window corners are transparent
  return image;
}

BgraImage GrabOnce(const CaptureTarget& target, bool captureCursor, const std::atomic<bool>* abort) {
  if (target.window && IsIconic(target.window)) throw std::runtime_error(Tr("Das Fenster ist minimiert"));
  GpuDevice gpu;
  gpu.Create(GpuVendor::Unknown, target.HostMonitor());

  bool retryAsSdr = false;
  for (;;) {
    std::mutex mutex;
    std::condition_variable cv;
    winrt::com_ptr<ID3D11Texture2D> staging;
    std::atomic<bool> closed{false};
    WgcCapture capture;
    if (retryAsSdr) capture.DisableHdr();
    capture.Start(
        gpu, target, captureCursor, 0,
        [&](const CapturedFrame& f) {
          GpuLock gpuLock(gpu.Multithread());
          std::lock_guard lock(mutex);
          if (staging) return;
          staging = CopyToStaging(gpu, f.texture, f.width, f.height);
          cv.notify_all();
        },
        [&] { closed = true; });

    const uint64_t until = GetTickCount64() + 3000;
    {
      std::unique_lock lock(mutex);
      while (!staging && !closed && GetTickCount64() < until && !(abort && *abort) && !(capture.HdrFailed() && !retryAsSdr))
        cv.wait_for(lock, std::chrono::milliseconds(20));
    }
    const bool hdrFailed = capture.HdrFailed();
    capture.Stop();  // no callback after that
    if (staging) return ReadStaging(gpu, staging.get());
    if (abort && *abort) throw std::runtime_error(Tr("Die Aufnahme wurde beendet"));
    if (!hdrFailed || retryAsSdr) throw std::runtime_error(Tr("Kein Bild vom Bildschirm erhalten"));
    retryAsSdr = true;
  }
}

void CaptureOnce(const CaptureConfig& cfg, ScreenshotDone done) {
  if (!done) return;
  static std::mutex mutex;
  static std::jthread worker;  // is waited for at program exit
  auto run = [cfg, done] {
    BgraImage image;
    std::string error;
    try {
      winrt::init_apartment(winrt::apartment_type::multi_threaded);
      std::string why;
      const auto target = ResolveTarget(cfg, why);
      if (!target) throw std::runtime_error(why);
      image = GrabOnce(*target, cfg.captureCursor, nullptr);
    } catch (const winrt::hresult_error& e) {
      error = NoteSystemText(WideToUtf8(e.message()), static_cast<DWORD>(e.code()));
    } catch (const std::exception& e) {
      error = e.what();
    }
    if (!error.empty()) log::Warn("Screenshot failed: {}", lang::ToEnglish(error));
    try {
      done(std::move(image.pixels), image.width, image.height, error);
    } catch (...) {
      log::Warn("Screenshot callback failed");
    }
  };
  try {
    std::lock_guard lock(mutex);
    worker = std::jthread(run);  // waits for the previous picture if needed (a few seconds at most)
  } catch (const std::exception& e) {
    done({}, 0, 0, e.what());
  }
}

void SavePng(const std::filesystem::path& file, const std::vector<uint8_t>& bgra, UINT w, UINT h) {
  if (!w || !h || bgra.size() < static_cast<size_t>(w) * h * 4) throw std::runtime_error("SavePng: invalid image");

  // save without alpha (24 bit): smaller, and nothing appears transparent
  const UINT stride = (w * 3 + 3) & ~3u;
  std::vector<uint8_t> bgr(static_cast<size_t>(stride) * h);
  for (UINT y = 0; y < h; ++y) {
    const uint8_t* src = bgra.data() + static_cast<size_t>(y) * w * 4;
    uint8_t* dst = bgr.data() + static_cast<size_t>(y) * stride;
    for (UINT x = 0; x < w; ++x, src += 4, dst += 3) std::memcpy(dst, src, 3);
  }

  const HRESULT com = CoInitializeEx(nullptr, COINIT_MULTITHREADED);  // RPC_E_CHANGED_MODE: COM is already there
  std::filesystem::path temp = file;
  temp += L".tmp";
  std::error_code ec;
  std::filesystem::create_directories(file.parent_path(), ec);

  HRESULT hr = S_OK;
  try {
    // All COM objects end with this block: the file is closed before renaming
    winrt::com_ptr<IWICImagingFactory> factory;
    winrt::check_hresult(CoCreateInstance(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(factory.put())));
    winrt::com_ptr<IWICStream> stream;
    winrt::check_hresult(factory->CreateStream(stream.put()));
    winrt::check_hresult(stream->InitializeFromFilename(temp.c_str(), GENERIC_WRITE));
    winrt::com_ptr<IWICBitmapEncoder> encoder;
    winrt::check_hresult(factory->CreateEncoder(GUID_ContainerFormatPng, nullptr, encoder.put()));
    winrt::check_hresult(encoder->Initialize(stream.get(), WICBitmapEncoderNoCache));
    winrt::com_ptr<IWICBitmapFrameEncode> frame;
    winrt::check_hresult(encoder->CreateNewFrame(frame.put(), nullptr));
    winrt::check_hresult(frame->Initialize(nullptr));
    winrt::check_hresult(frame->SetSize(w, h));
    WICPixelFormatGUID format = GUID_WICPixelFormat24bppBGR;
    winrt::check_hresult(frame->SetPixelFormat(&format));
    if (format != GUID_WICPixelFormat24bppBGR) winrt::throw_hresult(WINCODEC_ERR_UNSUPPORTEDPIXELFORMAT);
    winrt::check_hresult(frame->WritePixels(h, stride, static_cast<UINT>(bgr.size()), bgr.data()));
    winrt::check_hresult(frame->Commit());
    winrt::check_hresult(encoder->Commit());
  } catch (const winrt::hresult_error& e) {
    hr = e.code();
  }
  if (SUCCEEDED(com)) CoUninitialize();
  if (SUCCEEDED(hr) && !MoveFileExW(temp.c_str(), file.c_str(), MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH))
    hr = HRESULT_FROM_WIN32(GetLastError());
  if (FAILED(hr)) {
    std::filesystem::remove(temp, ec);
    throw std::runtime_error(TrFormat("Screenshot konnte nicht gespeichert werden ({})", HResultMessage(hr)));
  }
}

} // namespace wrenclip
