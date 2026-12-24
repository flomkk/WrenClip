// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <d3d11_1.h>
#include <winrt/base.h>

#include <unordered_map>

#include "capture/GpuDevice.h"

namespace wrenclip {

// BGRA → NV12 (BT.709, studio range) including scaling with aspect ratio (letterbox),
// entirely on the GPU via the D3D11 Video Processor (fixed-function unit, hardly any shader load).
class ColorConverter {
 public:
  // Throws winrt::hresult_error if the GPU offers no video processor.
  void Init(const GpuDevice& gpu, UINT outWidth, UINT outHeight, int fps, bool fromNv12 = false);
  void Reset();

  // The caller must hold the GPU lock (GpuLock).
  // dst: NV12 texture (BIND_RENDER_TARGET), possibly a texture array with index dstSlice.
  void Convert(ID3D11Texture2D* src, UINT srcWidth, UINT srcHeight, ID3D11Texture2D* dst,
               UINT dstSlice = 0);

  UINT OutWidth() const { return outW_; }
  UINT OutHeight() const { return outH_; }

 private:
  void CreateProcessor(UINT inW, UINT inH);
  ID3D11VideoProcessorInputView* InputView(ID3D11Texture2D* tex);
  ID3D11VideoProcessorOutputView* OutputView(ID3D11Texture2D* tex, UINT slice);

  winrt::com_ptr<ID3D11Device> device_;
  winrt::com_ptr<ID3D11VideoDevice> videoDevice_;
  winrt::com_ptr<ID3D11VideoContext> videoContext_;
  winrt::com_ptr<ID3D11VideoProcessorEnumerator> enumerator_;
  winrt::com_ptr<ID3D11VideoProcessor> processor_;
  UINT inW_ = 0, inH_ = 0, outW_ = 0, outH_ = 0;
  int fps_ = 60;
  bool fromNv12_ = false;  // source is already video (BT.709, studio range), e.g. for the small still image

  // WGC reuses its pool textures → cache the views.
  struct InEntry {
    winrt::com_ptr<ID3D11Texture2D> tex;
    winrt::com_ptr<ID3D11VideoProcessorInputView> view;
  };
  struct OutEntry {
    winrt::com_ptr<ID3D11Texture2D> tex;
    winrt::com_ptr<ID3D11VideoProcessorOutputView> view;
  };
  std::unordered_map<ID3D11Texture2D*, InEntry> inViews_;
  std::unordered_map<uint64_t, OutEntry> outViews_;
};

} // namespace wrenclip
