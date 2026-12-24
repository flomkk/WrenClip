// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "audio/AudioDevices.h"

#include <windows.h>
#include <mmdeviceapi.h>
// initguid.h before the PKEY header: defines PKEY_Device_FriendlyName in this file
// (and only here – otherwise there would be duplicate definitions when linking).
#include <initguid.h>
#include <functiondiscoverykeys_devpkey.h>

#include <memory>

#include "util/Lang.h"
#include "util/Strings.h"

namespace wrenclip::audio {

namespace {

// Small owner for COM interfaces; Release() on leaving the scope.
template <class T>
struct ComRelease {
  void operator()(T* p) const {
    if (p) p->Release();
  }
};
template <class T>
using Com = std::unique_ptr<T, ComRelease<T>>;

Com<IMMDeviceEnumerator> CreateEnumerator() {
  IMMDeviceEnumerator* raw = nullptr;
  if (FAILED(CoCreateInstance(__uuidof(MMDeviceEnumerator), nullptr, CLSCTX_ALL,
                              IID_PPV_ARGS(&raw))))
    return nullptr;
  return Com<IMMDeviceEnumerator>(raw);
}

std::string IdOf(IMMDevice* dev) {
  LPWSTR id = nullptr;
  if (FAILED(dev->GetId(&id)) || !id) return {};
  std::string s = WideToUtf8(id);
  CoTaskMemFree(id);
  return s;
}

std::string FriendlyNameOf(IMMDevice* dev) {
  IPropertyStore* raw = nullptr;
  if (FAILED(dev->OpenPropertyStore(STGM_READ, &raw)) || !raw) return {};
  Com<IPropertyStore> props(raw);
  PROPVARIANT v;
  PropVariantInit(&v);
  std::string name;
  if (SUCCEEDED(props->GetValue(PKEY_Device_FriendlyName, &v)) && v.vt == VT_LPWSTR && v.pwszVal)
    name = WideToUtf8(v.pwszVal);
  PropVariantClear(&v);
  return name;
}

} // namespace

std::vector<DeviceInfo> EnumerateDevices(bool capture) {
  std::vector<DeviceInfo> list;
  auto enumerator = CreateEnumerator();
  if (!enumerator) return list;
  const EDataFlow flow = capture ? eCapture : eRender;

  std::string defaultId;
  {
    IMMDevice* raw = nullptr;
    if (SUCCEEDED(enumerator->GetDefaultAudioEndpoint(flow, eConsole, &raw)) && raw) {
      Com<IMMDevice> def(raw);
      defaultId = IdOf(def.get());
    }
  }

  IMMDeviceCollection* rawCollection = nullptr;
  if (FAILED(enumerator->EnumAudioEndpoints(flow, DEVICE_STATE_ACTIVE, &rawCollection)) ||
      !rawCollection)
    return list;
  Com<IMMDeviceCollection> collection(rawCollection);

  UINT count = 0;
  collection->GetCount(&count);
  for (UINT i = 0; i < count; ++i) {
    IMMDevice* rawDevice = nullptr;
    if (FAILED(collection->Item(i, &rawDevice)) || !rawDevice) continue;
    Com<IMMDevice> device(rawDevice);
    DeviceInfo info;
    info.id = IdOf(device.get());
    if (info.id.empty()) continue;
    info.name = FriendlyNameOf(device.get());
    if (info.name.empty()) info.name = info.id;
    info.isDefault = info.id == defaultId;
    list.push_back(std::move(info));
  }
  return list;
}

std::string DeviceName(const std::string& id, bool capture) {
  const std::string fallback = id.empty() ? Tr(capture ? "Standard-Mikrofon" : "Standard-Wiedergabegerät")
                                          : Tr("Unbekanntes Gerät");
  auto enumerator = CreateEnumerator();
  if (!enumerator) return fallback;

  IMMDevice* raw = nullptr;
  HRESULT hr = S_OK;
  if (id.empty()) {
    hr = enumerator->GetDefaultAudioEndpoint(capture ? eCapture : eRender, eConsole, &raw);
  } else {
    const std::wstring wideId = Utf8ToWide(id);
    hr = enumerator->GetDevice(wideId.c_str(), &raw);
  }
  if (FAILED(hr) || !raw) return fallback;
  Com<IMMDevice> device(raw);
  std::string name = FriendlyNameOf(device.get());
  return name.empty() ? fallback : name;
}

} // namespace wrenclip::audio
