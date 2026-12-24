// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
// Self-test HDR → SDR (capture/HdrToneMapper.h): synthetic FP16 pixels through the shader and read back.

#include <windows.h>

#include <cmath>
#include <cstring>
#include <format>
#include <limits>
#include <string>
#include <vector>

#include "capture/GpuDevice.h"
#include "capture/HdrToneMapper.h"
#include "output/Screenshot.h"
#include "tools/SelfTest.h"
#include "util/Log.h"
#include "util/Strings.h"

namespace wrenclip {

namespace {

void Out(const std::string& s) {
  std::string line = s + "\n";
  DWORD written;
  HANDLE h = GetStdHandle(STD_OUTPUT_HANDLE);
  if (h && h != INVALID_HANDLE_VALUE)
    WriteFile(h, line.data(), static_cast<DWORD>(line.size()), &written, nullptr);
  log::Info("{}", s);
}

uint16_t Half(float v) {
  uint32_t bits;
  std::memcpy(&bits, &v, sizeof(bits));
  const auto sign = static_cast<uint16_t>((bits >> 16) & 0x8000u);
  if (std::isnan(v)) return 0x7E00;
  const int exponent = static_cast<int>((bits >> 23) & 0xFF) - 127 + 15;
  if (exponent >= 31) return static_cast<uint16_t>(sign | 0x7C00);
  if (exponent <= 0) return sign;
  return static_cast<uint16_t>(sign | (exponent << 10) | ((bits >> 13) & 0x3FF));
}

struct Rgb {
  float r, g, b;
};

// sends one row of pixels (scRGB) through the mapper; result as BGRA
std::vector<uint8_t> Map(const GpuDevice& gpu, HdrToneMapper& mapper, const std::vector<Rgb>& pixels, float white) {
  std::vector<uint16_t> data;
  for (const Rgb& p : pixels) data.insert(data.end(), {Half(p.r), Half(p.g), Half(p.b), Half(1.0f)});
  D3D11_TEXTURE2D_DESC td = {};
  td.Width = static_cast<UINT>(pixels.size());
  td.Height = 1;
  td.MipLevels = 1;
  td.ArraySize = 1;
  td.Format = DXGI_FORMAT_R16G16B16A16_FLOAT;
  td.SampleDesc.Count = 1;
  td.Usage = D3D11_USAGE_DEFAULT;
  td.BindFlags = D3D11_BIND_SHADER_RESOURCE;
  const D3D11_SUBRESOURCE_DATA init = {data.data(), td.Width * 8, 0};
  winrt::com_ptr<ID3D11Texture2D> source, staging;
  winrt::check_hresult(gpu.Device()->CreateTexture2D(&td, &init, source.put()));
  {
    GpuLock lock(gpu.Multithread());
    ID3D11Texture2D* out = mapper.Convert(gpu.Device(), gpu.Context(), source.get(), td.Width, 1, white);
    staging = CopyToStaging(gpu, out, td.Width, 1);
  }
  return ReadStaging(gpu, staging.get()).pixels;
}

} // namespace

int RunHdrTest() {
  int cases = 0, failures = 0;
  try {
    if (!HdrToneMapper::Prepare()) {
      Out("ERROR: the shader does not compile");
      return 1;
    }
    GpuDevice gpu;
    gpu.Create(GpuVendor::Unknown, nullptr);
    HdrToneMapper mapper;

    constexpr float kWhite = 2.5f;  // SDR white at 200 nits
    const float nan = std::numeric_limits<float>::quiet_NaN();
    const float inf = std::numeric_limits<float>::infinity();
    struct Case {
      const char* name;
      Rgb in;
      int lo[3], hi[3];  // R, G, B
    };
    const Case list[] = {
        {"Black", {0, 0, 0}, {0, 0, 0}, {0, 0, 0}},
        // 50 % sRGB gray (linear 0.214)
        {"Gray 50 %", {0.2140f * kWhite, 0.2140f * kWhite, 0.2140f * kWhite}, {126, 126, 126}, {129, 129, 129}},
        {"SDR white", {kWhite, kWhite, kWhite}, {251, 251, 251}, {253, 253, 253}},
        {"4× white", {4 * kWhite, 4 * kWhite, 4 * kWhite}, {254, 254, 254}, {255, 255, 255}},
        {"Pure red", {kWhite, 0, 0}, {251, 0, 0}, {253, 0, 0}},
        // the 4:1 ratio remains (hue)
        {"Bright orange", {4 * kWhite, kWhite, 0}, {254, 135, 0}, {255, 138, 0}},
        {"Negative values", {-1.0f, -0.5f, 0.2f * kWhite}, {0, 0, 122}, {0, 0, 125}},
        {"NaN", {nan, nan, nan}, {0, 0, 0}, {0, 0, 0}},
        {"NaN and infinity", {nan, inf, 0}, {0, 254, 0}, {0, 255, 0}},
    };
    for (const Case& c : list) {
      const std::vector<uint8_t> px = Map(gpu, mapper, {c.in}, kWhite);
      const int rgb[3] = {px[2], px[1], px[0]};
      bool ok = true;
      for (int i = 0; i < 3; ++i) ok = ok && rgb[i] >= c.lo[i] && rgb[i] <= c.hi[i];
      ++cases;
      if (!ok) ++failures;
      Out(std::format("{}: {} -> {} {} {}", ok ? "OK    " : "FAILED", c.name, rgb[0], rgb[1], rgb[2]));
    }

    // gradient 0 … 8× white: never getting darker and neutral
    std::vector<Rgb> ramp;
    for (int i = 0; i < 512; ++i) {
      const float v = 8 * kWhite * static_cast<float>(i) / 511.0f;
      ramp.push_back({v, v, v});
    }
    const std::vector<uint8_t> px = Map(gpu, mapper, ramp, kWhite);
    bool ok = px[0] == 0 && px[px.size() - 4] == 255;
    for (size_t i = 0; i < ramp.size(); ++i) {
      ok = ok && px[i * 4] == px[i * 4 + 1] && px[i * 4] == px[i * 4 + 2];
      if (i) ok = ok && px[i * 4] >= px[(i - 1) * 4];
    }
    ++cases;
    if (!ok) ++failures;
    Out(std::format("{}: ramp monotonic and neutral", ok ? "OK    " : "FAILED"));
  } catch (const winrt::hresult_error& e) {
    ++failures;
    Out("ERROR: " + HResultMessage(e.code()));
  } catch (const std::exception& e) {
    ++failures;
    Out(std::string("ERROR: ") + e.what());
  }
  Out(std::format("HDR test: {} cases, {} failed", cases, failures));
  return failures ? 1 : 0;
}

} // namespace wrenclip
