// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <d3d11.h>
#include <winrt/base.h>

#include <unordered_map>

namespace wrenclip {

// HDR (scRGB, R16G16B16A16_FLOAT) → SDR (BGRA8, sRGB) via shader on the GPU. SDR white stays almost white, highlights
// above it roll off softly, the hue is preserved.
class HdrToneMapper {
 public:
  // compiles the shaders (once per program run, thread-safe); false = HDR path not usable
  static bool Prepare() noexcept;

  // The caller must hold the GPU lock (GpuLock). whiteScale = SDR white in scRGB units.
  // The texture (w × h) belongs to the mapper and is valid until the next call. Throws winrt::hresult_error.
  ID3D11Texture2D* Convert(ID3D11Device* device, ID3D11DeviceContext* context, ID3D11Texture2D* src, UINT w, UINT h,
                           float whiteScale);
  void Reset();

 private:
  winrt::com_ptr<ID3D11VertexShader> vs_;
  winrt::com_ptr<ID3D11PixelShader> ps_;
  winrt::com_ptr<ID3D11Buffer> constants_;
  winrt::com_ptr<ID3D11Texture2D> out_;
  winrt::com_ptr<ID3D11RenderTargetView> target_;
  UINT w_ = 0, h_ = 0;
  // capture reuses its pool textures → cache the views
  struct Entry {
    winrt::com_ptr<ID3D11Texture2D> tex;
    winrt::com_ptr<ID3D11ShaderResourceView> view;
  };
  std::unordered_map<ID3D11Texture2D*, Entry> views_;
};

} // namespace wrenclip
