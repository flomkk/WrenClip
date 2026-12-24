// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "capture/HdrToneMapper.h"

#include <d3dcompiler.h>

#include <cstring>

#include "util/Log.h"

namespace wrenclip {

namespace {

// Unchanged up to the knee (linear light, 1 = SDR white), above it a soft roll-off toward 1 (slope continuous at the knee).
// SDR white thus lands at about 252 of 255; the largest channel is mapped and all are scaled equally.
constexpr char kShader[] = R"(
cbuffer Params : register(b0) { float invWhite; float3 unused; };
Texture2D<float4> src : register(t0);

float4 VS(uint id : SV_VertexID) : SV_Position {
  float2 p = float2((id << 1) & 2, id & 2);
  return float4(p * float2(2, -2) + float2(-1, 1), 0, 1);
}

float4 PS(float4 pos : SV_Position) : SV_Target {
  float3 c = src.Load(int3(pos.xy, 0)).rgb;
  c = c > 0.0f ? c : 0.0f;  // auch NaN
  c = min(c, 10000.0f) * invWhite;
  const float knee = 0.95f;
  float m = max(c.r, max(c.g, c.b));
  if (m > knee) {
    float x = m - knee;
    c *= (knee + (1.0f - knee) * x / (x + (1.0f - knee))) / m;
  }
  c = saturate(c);
  float3 s = c <= 0.0031308f ? c * 12.92f : 1.055f * pow(abs(c), 1.0f / 2.4f) - 0.055f;
  return float4(s, 1);
}
)";

struct Blobs {
  winrt::com_ptr<ID3DBlob> vs, ps;
  bool ok = false;

  Blobs() noexcept {
    ok = Compile("VS", "vs_5_0", vs) && Compile("PS", "ps_5_0", ps);
  }

  static bool Compile(const char* entry, const char* profile, winrt::com_ptr<ID3DBlob>& out) noexcept {
    winrt::com_ptr<ID3DBlob> errors;
    const HRESULT hr = D3DCompile(kShader, std::strlen(kShader), nullptr, nullptr, nullptr, entry, profile,
                                  D3DCOMPILE_IEEE_STRICTNESS | D3DCOMPILE_OPTIMIZATION_LEVEL3, 0, out.put(), errors.put());
    if (SUCCEEDED(hr)) return true;
    try {
      log::Error("HDR shader {} failed: 0x{:08X} {}", entry, static_cast<uint32_t>(hr),
                 errors ? static_cast<const char*>(errors->GetBufferPointer()) : "");
    } catch (...) {
    }
    return false;
  }
};

const Blobs& Shaders() noexcept {
  static const Blobs blobs;
  return blobs;
}

} // namespace

bool HdrToneMapper::Prepare() noexcept { return Shaders().ok; }

void HdrToneMapper::Reset() {
  views_.clear();
  target_ = nullptr;
  out_ = nullptr;
  constants_ = nullptr;
  ps_ = nullptr;
  vs_ = nullptr;
  w_ = h_ = 0;
}

ID3D11Texture2D* HdrToneMapper::Convert(ID3D11Device* device, ID3D11DeviceContext* context, ID3D11Texture2D* src, UINT w,
                                        UINT h, float whiteScale) {
  if (!Shaders().ok) winrt::throw_hresult(E_FAIL);
  if (!vs_ || !ps_ || !constants_) {
    const Blobs& b = Shaders();
    vs_ = nullptr;
    ps_ = nullptr;
    winrt::check_hresult(device->CreateVertexShader(b.vs->GetBufferPointer(), b.vs->GetBufferSize(), nullptr, vs_.put()));
    winrt::check_hresult(device->CreatePixelShader(b.ps->GetBufferPointer(), b.ps->GetBufferSize(), nullptr, ps_.put()));
    D3D11_BUFFER_DESC bd = {};
    bd.ByteWidth = 16;
    bd.Usage = D3D11_USAGE_DEFAULT;
    bd.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
    winrt::check_hresult(device->CreateBuffer(&bd, nullptr, constants_.put()));
  }
  if (!target_ || w != w_ || h != h_) {
    target_ = nullptr;
    out_ = nullptr;
    D3D11_TEXTURE2D_DESC td = {};
    td.Width = w;
    td.Height = h;
    td.MipLevels = 1;
    td.ArraySize = 1;
    td.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
    td.SampleDesc.Count = 1;
    td.Usage = D3D11_USAGE_DEFAULT;
    td.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
    winrt::check_hresult(device->CreateTexture2D(&td, nullptr, out_.put()));
    winrt::check_hresult(device->CreateRenderTargetView(out_.get(), nullptr, target_.put()));
    w_ = w;
    h_ = h;
  }

  auto it = views_.find(src);
  if (it == views_.end()) {
    if (views_.size() > 8) views_.clear();  // pool was recreated
    Entry e;
    e.tex.copy_from(src);
    winrt::check_hresult(device->CreateShaderResourceView(src, nullptr, e.view.put()));
    it = views_.emplace(src, std::move(e)).first;
  }

  const float params[4] = {whiteScale > 0 ? 1.0f / whiteScale : 1.0f, 0, 0, 0};
  context->UpdateSubresource(constants_.get(), 0, nullptr, params, 0, 0);

  const D3D11_VIEWPORT viewport = {0, 0, static_cast<float>(w), static_cast<float>(h), 0, 1};
  ID3D11RenderTargetView* rtv = target_.get();
  ID3D11ShaderResourceView* srv = it->second.view.get();
  ID3D11Buffer* cb = constants_.get();
  context->IASetInputLayout(nullptr);
  context->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
  context->VSSetShader(vs_.get(), nullptr, 0);
  context->HSSetShader(nullptr, nullptr, 0);
  context->DSSetShader(nullptr, nullptr, 0);
  context->GSSetShader(nullptr, nullptr, 0);
  context->PSSetShader(ps_.get(), nullptr, 0);
  context->PSSetConstantBuffers(0, 1, &cb);
  context->RSSetState(nullptr);
  context->RSSetViewports(1, &viewport);
  context->OMSetBlendState(nullptr, nullptr, 0xFFFFFFFF);
  context->OMSetDepthStencilState(nullptr, 0);
  context->OMSetRenderTargets(1, &rtv, nullptr);
  context->PSSetShaderResources(0, 1, &srv);
  context->Draw(3, 0);
  // unbind again so source and target can be used elsewhere right away
  ID3D11ShaderResourceView* noSrv = nullptr;
  context->PSSetShaderResources(0, 1, &noSrv);
  context->OMSetRenderTargets(0, nullptr, nullptr);
  return out_.get();
}

} // namespace wrenclip
