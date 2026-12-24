// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "app/Temperatures.h"

#include <windows.h>
#include <winternl.h>
#include <d3dkmthk.h>
#include <dxgi1_6.h>
#include <winioctl.h>
#include <wrl/client.h>

#include <atomic>
#include <cstddef>
#include <string>
#include <thread>

#include "sensor/SensorShare.h"
#include "util/Log.h"

namespace wrenclip {

namespace {

bool Plausible(double celsius) { return celsius > 0 && celsius < 130; }

// Most powerful graphics card of the system. Stays valid for the runtime; after a driver change
// the query fails and the card is searched for again.
bool FindGpu(LUID& luid) {
  Microsoft::WRL::ComPtr<IDXGIFactory6> factory;
  if (FAILED(CreateDXGIFactory1(IID_PPV_ARGS(&factory)))) return false;
  Microsoft::WRL::ComPtr<IDXGIAdapter1> adapter;
  if (FAILED(factory->EnumAdapterByGpuPreference(0, DXGI_GPU_PREFERENCE_HIGH_PERFORMANCE, IID_PPV_ARGS(&adapter)))) return false;
  DXGI_ADAPTER_DESC1 desc{};
  if (FAILED(adapter->GetDesc1(&desc))) return false;
  luid = desc.AdapterLuid;
  return true;
}

void LogCpuUnavailable(const char* reason) {
  static std::atomic<bool> logged{false};
  if (!logged.exchange(true)) log::Warn("CPU temperature: not available ({})", reason);
}

// shared memory and heartbeat event of the running sensor service
class SensorLink {
 public:
  ~SensorLink() { Close(); }

  // sets the heartbeat and returns the reading in °C, -1 = none
  double Read() {
    if (!alive_) alive_ = OpenEventW(EVENT_MODIFY_STATE, FALSE, sensor::kAliveName);
    if (alive_) SetEvent(alive_);
    if (!share_ && !Open()) return -1;
    if (share_->magic != sensor::kMagic || share_->version != sensor::kVersion) {
      Close();
      return -1;
    }
    const int64_t reading = share_->reading;  // aligned 64 bits, read in one go on x64
    const uint32_t measured = static_cast<uint32_t>(static_cast<uint64_t>(reading) >> 32);
    // unsigned difference: also correct across the overflow of GetTickCount
    if (static_cast<uint32_t>(GetTickCount() - measured) > sensor::kStaleMs) {
      Close();  // for instance the memory of an earlier service run: reopen next time
      return -1;
    }
    const int32_t milli = static_cast<int32_t>(static_cast<uint32_t>(reading));
    const double celsius = milli / 1000.0;
    return Plausible(celsius) ? celsius : -1;
  }

  void Close() {
    if (share_) UnmapViewOfFile(share_);
    if (section_) CloseHandle(section_);
    if (alive_) CloseHandle(alive_);
    share_ = nullptr;
    section_ = nullptr;
    alive_ = nullptr;
  }

 private:
  bool Open() {
    section_ = OpenFileMappingW(FILE_MAP_READ, FALSE, sensor::kSectionName);
    if (!section_) return false;
    share_ = static_cast<const sensor::Share*>(MapViewOfFile(section_, FILE_MAP_READ, 0, 0, sizeof(sensor::Share)));
    if (share_) return true;
    CloseHandle(section_);
    section_ = nullptr;
    return false;
  }

  HANDLE section_ = nullptr;
  HANDLE alive_ = nullptr;
  const sensor::Share* share_ = nullptr;
};

// true while the overlay shows the processor temperature; after that the service should not keep running
std::atomic<bool> g_cpuWanted{false};

// Stops the service and waits at most waitMs for it. Aborts as soon as the temperature is needed again.
void StopService(DWORD waitMs) {
  SC_HANDLE manager = OpenSCManagerW(nullptr, nullptr, SC_MANAGER_CONNECT);
  if (!manager) return;
  SC_HANDLE service = OpenServiceW(manager, sensor::kServiceName, SERVICE_STOP | SERVICE_QUERY_STATUS);
  CloseServiceHandle(manager);
  if (!service) return;
  const ULONGLONG end = GetTickCount64() + waitMs;
  SERVICE_STATUS status{};
  while (!g_cpuWanted && QueryServiceStatus(service, &status)) {
    if (status.dwCurrentState == SERVICE_STOPPED) {
      log::Info("CPU temperature: sensor service stopped");
      break;
    }
    // while starting, the service does not accept a stop yet, so repeat
    if (status.dwCurrentState == SERVICE_RUNNING) ControlService(service, SERVICE_CONTROL_STOP, &status);
    if (GetTickCount64() >= end) {
      log::Warn("CPU temperature: sensor service did not stop in time");  // then ends by itself
      break;
    }
    Sleep(30);
  }
  CloseServiceHandle(service);
}

// StartServiceW waits until the service process has reported in; that must not hold up the drawing thread.
// Takes over the handle.
void StartInBackground(SC_HANDLE service) {
  std::thread([service] {
    if (!g_cpuWanted) {
      // hidden in the meantime: do not even start
    } else if (StartServiceW(service, 0, nullptr)) {
      log::Info("CPU temperature: sensor service started");
      if (!g_cpuWanted) StopService(3000);  // hidden while starting
    } else if (GetLastError() != ERROR_SERVICE_ALREADY_RUNNING) {
      LogCpuUnavailable("sensor service could not be started");
    }
    CloseServiceHandle(service);
  }).detach();
}

} // namespace

double GpuTemperature() {
  static LUID luid{};
  static bool known = false;
  if (!known && !(known = FindGpu(luid))) return -1;

  D3DKMT_OPENADAPTERFROMLUID open{};
  open.AdapterLuid = luid;
  if (D3DKMTOpenAdapterFromLuid(&open) != 0) {
    known = false;
    return -1;
  }
  D3DKMT_ADAPTER_PERFDATA perf{};
  D3DKMT_QUERYADAPTERINFO query{};
  query.hAdapter = open.hAdapter;
  query.Type = KMTQAITYPE_ADAPTERPERFDATA;
  query.pPrivateDriverData = &perf;
  query.PrivateDriverDataSize = sizeof(perf);
  const bool ok = D3DKMTQueryAdapterInfo(&query) == 0;
  D3DKMT_CLOSEADAPTER close{};
  close.hAdapter = open.hAdapter;
  D3DKMTCloseAdapter(&close);
  const double celsius = ok ? perf.Temperature / 10.0 : -1;  // unit: tenths of a degree
  return Plausible(celsius) ? celsius : -1;
}

double DriveTemperature() {
  wchar_t windows[MAX_PATH] = {};
  if (GetWindowsDirectoryW(windows, MAX_PATH) == 0) return -1;
  const std::wstring volume = std::wstring(L"\\\\.\\") + windows[0] + L":";
  // access 0: device properties only, no admin rights are needed for that
  HANDLE device = CreateFileW(volume.c_str(), 0, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_EXISTING, 0, nullptr);
  if (device == INVALID_HANDLE_VALUE) return -1;
  STORAGE_PROPERTY_QUERY query{};
  query.PropertyId = StorageDeviceTemperatureProperty;
  query.QueryType = PropertyStandardQuery;
  alignas(8) std::byte buffer[1024] = {};
  DWORD bytes = 0;
  const bool ok = DeviceIoControl(device, IOCTL_STORAGE_QUERY_PROPERTY, &query, sizeof(query), buffer, sizeof(buffer), &bytes, nullptr) != 0;
  CloseHandle(device);
  if (!ok || bytes < sizeof(STORAGE_TEMPERATURE_DATA_DESCRIPTOR)) return -1;
  const auto* data = reinterpret_cast<const STORAGE_TEMPERATURE_DATA_DESCRIPTOR*>(buffer);
  if (data->InfoCount == 0) return -1;
  const double celsius = data->TemperatureInfo[0].Temperature;
  return Plausible(celsius) ? celsius : -1;
}

double CpuTemperature() {
  static SensorLink link;
  static ULONGLONG nextLookup = 0, nextStart = 0;
  const ULONGLONG now = GetTickCount64();
  if (!g_cpuWanted.exchange(true)) nextStart = 0;  // start again without delay after stopping
  if (now < nextLookup) return -1;

  SC_HANDLE service = nullptr;
  if (SC_HANDLE manager = OpenSCManagerW(nullptr, nullptr, SC_MANAGER_CONNECT)) {
    service = OpenServiceW(manager, sensor::kServiceName, SERVICE_START | SERVICE_QUERY_STATUS);
    CloseServiceHandle(manager);
  }
  if (!service) {  // not set up
    link.Close();
    nextLookup = now + 30'000;
    LogCpuUnavailable("sensor service not set up");
    return -1;
  }
  SERVICE_STATUS status{};
  const bool queried = QueryServiceStatus(service, &status) != 0;
  if (queried && status.dwCurrentState == SERVICE_RUNNING) {
    CloseServiceHandle(service);
    return link.Read();
  }
  // not running (anymore): let go of old handles before the service recreates the memory
  link.Close();
  if (queried && status.dwCurrentState == SERVICE_STOPPED && now >= nextStart) {
    nextStart = now + 10'000;
    StartInBackground(service);
  } else {
    CloseServiceHandle(service);
  }
  return -1;
}

void ReleaseCpuTemperature(bool wait) {
  if (!g_cpuWanted.exchange(false)) return;  // not in use
  if (wait) StopService(3000);
  else std::thread([] { StopService(3000); }).detach();
}

} // namespace wrenclip
