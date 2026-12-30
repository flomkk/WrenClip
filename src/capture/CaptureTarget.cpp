// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "capture/CaptureTarget.h"

#include <dwmapi.h>
#include <dxgi1_6.h>
#include <tlhelp32.h>
#include <winrt/base.h>

#include <algorithm>
#include <cwctype>
#include <filesystem>
#include <tuple>

#include "app/Games.h"
#include "util/Lang.h"
#include "util/Strings.h"

namespace wrenclip {

HMONITOR CaptureTarget::HostMonitor() const {
  if (monitor) return monitor;
  if (window) return MonitorFromWindow(window, MONITOR_DEFAULTTONEAREST);
  return MonitorFromPoint({0, 0}, MONITOR_DEFAULTTOPRIMARY);
}

bool IsHdrMonitor(HMONITOR monitor) {
  // A new factory every time: an old one still reports the old color space after switching
  winrt::com_ptr<IDXGIFactory1> factory;
  if (FAILED(CreateDXGIFactory1(IID_PPV_ARGS(factory.put())))) return false;
  winrt::com_ptr<IDXGIAdapter1> adapter;
  for (UINT a = 0; factory->EnumAdapters1(a, adapter.put()) == S_OK; ++a, adapter = nullptr) {
    winrt::com_ptr<IDXGIOutput> output;
    for (UINT o = 0; adapter->EnumOutputs(o, output.put()) == S_OK; ++o, output = nullptr) {
      auto output6 = output.try_as<IDXGIOutput6>();
      DXGI_OUTPUT_DESC1 desc = {};
      if (output6 && SUCCEEDED(output6->GetDesc1(&desc)) && desc.Monitor == monitor)
        return desc.ColorSpace == DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020;
    }
  }
  return false;
}

float QuerySdrWhiteScale(HMONITOR monitor) {
  constexpr float kDefault = 2.5f;  // 200 nits if Windows reports nothing
  MONITORINFOEXW mi = {};
  mi.cbSize = sizeof(mi);
  if (!GetMonitorInfoW(monitor, &mi)) return kDefault;

  UINT32 pathCount = 0, modeCount = 0;
  if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, &pathCount, &modeCount) != ERROR_SUCCESS) return kDefault;
  std::vector<DISPLAYCONFIG_PATH_INFO> paths(pathCount);
  std::vector<DISPLAYCONFIG_MODE_INFO> modes(modeCount);
  if (QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, &pathCount, paths.data(), &modeCount, modes.data(), nullptr) != ERROR_SUCCESS)
    return kDefault;
  paths.resize(pathCount);
  for (const auto& p : paths) {
    DISPLAYCONFIG_SOURCE_DEVICE_NAME source = {};
    source.header = {DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME, sizeof(source), p.sourceInfo.adapterId, p.sourceInfo.id};
    if (DisplayConfigGetDeviceInfo(&source.header) != ERROR_SUCCESS || wcscmp(source.viewGdiDeviceName, mi.szDevice) != 0) continue;
    DISPLAYCONFIG_SDR_WHITE_LEVEL white = {};
    white.header = {DISPLAYCONFIG_DEVICE_INFO_GET_SDR_WHITE_LEVEL, sizeof(white), p.targetInfo.adapterId, p.targetInfo.id};
    if (DisplayConfigGetDeviceInfo(&white.header) == ERROR_SUCCESS && white.SDRWhiteLevel > 0)
      return static_cast<float>(white.SDRWhiteLevel) / 1000.0f;
  }
  return kDefault;
}

static std::wstring MonitorId(const wchar_t* deviceName) {
  std::wstring first;
  DISPLAY_DEVICEW dd = {};
  dd.cb = sizeof(dd);
  for (DWORD i = 0; EnumDisplayDevicesW(deviceName, i, &dd, EDD_GET_DEVICE_INTERFACE_NAME); ++i) {
    if (dd.StateFlags & DISPLAY_DEVICE_ACTIVE) return dd.DeviceID;
    if (first.empty()) first = dd.DeviceID;
  }
  return first;
}

std::vector<MonitorInfo> EnumerateMonitors() {
  std::vector<MonitorInfo> list;
  EnumDisplayMonitors(
      nullptr, nullptr,
      [](HMONITOR m, HDC, LPRECT, LPARAM lp) -> BOOL {
        MONITORINFOEXW mi = {};
        mi.cbSize = sizeof(mi);
        if (GetMonitorInfoW(m, &mi)) {
          reinterpret_cast<std::vector<MonitorInfo>*>(lp)->push_back(
              {m, mi.szDevice, mi.rcMonitor, (mi.dwFlags & MONITORINFOF_PRIMARY) != 0, MonitorId(mi.szDevice), IsHdrMonitor(m)});
        }
        return TRUE;
      },
      reinterpret_cast<LPARAM>(&list));
  std::stable_partition(list.begin(), list.end(), [](const MonitorInfo& m) { return m.primary; });
  return list;
}

static std::wstring NtPathOfWindow(HWND hwnd) {
  DWORD pid = 0;
  GetWindowThreadProcessId(hwnd, &pid);
  if (pid == 0) return {};
  // Deliberately without OpenProcess: WrenClip never opens a handle to a game (anti-cheat). Windows also gives the
  // program path from the process ID alone (SystemProcessIdInformation, since Windows Vista).
  struct ProcessIdInformation {
    void* processId;
    USHORT length, maximumLength;  // laid out like UNICODE_STRING, lengths in bytes
    wchar_t* buffer;
  };
  using QueryFn = LONG(NTAPI*)(int, void*, ULONG, ULONG*);
  static const auto query = reinterpret_cast<QueryFn>(
      reinterpret_cast<void*>(GetProcAddress(GetModuleHandleW(L"ntdll.dll"), "NtQuerySystemInformation")));
  if (!query) return {};
  constexpr int kSystemProcessIdInformation = 88;
  wchar_t buf[1024] = {};
  ProcessIdInformation info{reinterpret_cast<void*>(static_cast<ULONG_PTR>(pid)), 0, sizeof(buf), buf};
  if (query(kSystemProcessIdInformation, &info, sizeof(info), nullptr) < 0) return {};
  return std::wstring(buf, info.length / sizeof(wchar_t));
}

std::wstring ExeNameOfWindow(HWND hwnd) {
  return std::filesystem::path(NtPathOfWindow(hwnd)).filename().wstring();
}

bool IsProgramRunning(const std::wstring& path) {
  const std::wstring name = std::filesystem::path(path).filename().wstring();
  const HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
  if (snap == INVALID_HANDLE_VALUE) return true;  // unknown: nothing ends because of it
  PROCESSENTRY32W entry{};
  entry.dwSize = sizeof(entry);
  bool running = false;
  for (BOOL ok = Process32FirstW(snap, &entry); ok && !running; ok = Process32NextW(snap, &entry)) running = _wcsicmp(entry.szExeFile, name.c_str()) == 0;
  CloseHandle(snap);
  return running;
}

std::wstring ExePathOfWindow(HWND hwnd) {
  const std::wstring path = NtPathOfWindow(hwnd);  // \Device\HarddiskVolume3\Games\game.exe
  if (path.empty()) return {};
  wchar_t drives[512];
  const DWORD length = GetLogicalDriveStringsW(static_cast<DWORD>(std::size(drives)), drives);
  if (length == 0 || length >= std::size(drives)) return {};
  for (const wchar_t* drive = drives; *drive; drive += wcslen(drive) + 1) {
    const wchar_t name[] = {drive[0], L':', 0};
    wchar_t device[512];
    if (!QueryDosDeviceW(name, device, static_cast<DWORD>(std::size(device)))) continue;
    const std::wstring start = std::wstring(device) + L"\\";
    if (_wcsnicmp(path.c_str(), start.c_str(), start.size()) == 0) return std::wstring(name) + path.substr(start.size() - 1);
  }
  return {};
}

bool CoversMonitor(HWND hwnd) {
  if (!hwnd || !IsWindowVisible(hwnd) || IsIconic(hwnd)) return false;
  if ((GetWindowLongPtrW(hwnd, GWL_STYLE) & WS_CAPTION) == WS_CAPTION) return false;
  DWORD cloaked = 0;
  DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, &cloaked, sizeof(cloaked));
  MONITORINFO mi = {sizeof(mi)};
  RECT rect = {};
  return cloaked == 0 && GetMonitorInfoW(MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST), &mi) && GetWindowRect(hwnd, &rect) &&
         rect.left <= mi.rcMonitor.left && rect.top <= mi.rcMonitor.top && rect.right >= mi.rcMonitor.right && rect.bottom >= mi.rcMonitor.bottom;
}

std::wstring ProgramNameFromExe(const std::wstring& exe) {
  return std::filesystem::path(exe).stem().wstring();
}

static bool IsCapturableWindow(HWND hwnd) {
  if (!IsWindowVisible(hwnd) || GetAncestor(hwnd, GA_ROOT) != hwnd) return false;
  LONG_PTR ex = GetWindowLongPtrW(hwnd, GWL_EXSTYLE);
  if (ex & WS_EX_TOOLWINDOW) return false;
  if (GetWindowTextLengthW(hwnd) == 0) return false;
  // hide invisible UWP shells ("cloaked")
  DWORD cloaked = 0;
  DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, &cloaked, sizeof(cloaked));
  return cloaked == 0;
}

std::vector<WindowInfo> EnumerateWindows() {
  std::vector<WindowInfo> list;
  EnumWindows(
      [](HWND hwnd, LPARAM lp) -> BOOL {
        if (!IsCapturableWindow(hwnd)) return TRUE;
        wchar_t title[512];
        int n = GetWindowTextW(hwnd, title, static_cast<int>(std::size(title)));
        reinterpret_cast<std::vector<WindowInfo>*>(lp)->push_back(
            {hwnd, std::wstring(title, static_cast<size_t>(n)), ExeNameOfWindow(hwnd)});
        return TRUE;
      },
      reinterpret_cast<LPARAM>(&list));
  return list;
}

static std::wstring Lower(std::wstring s) {
  std::transform(s.begin(), s.end(), s.begin(), [](wchar_t c) { return std::towlower(c); });
  return s;
}

int64_t WindowArea(HWND hwnd) {
  RECT r = {};
  if (IsIconic(hwnd)) {
    WINDOWPLACEMENT wp = {};
    wp.length = sizeof(wp);
    if (GetWindowPlacement(hwnd, &wp)) r = wp.rcNormalPosition;
  } else if (FAILED(DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, &r, sizeof(r)))) {
    GetWindowRect(hwnd, &r);
  }
  return static_cast<int64_t>(std::max<LONG>(0, r.right - r.left)) * std::max<LONG>(0, r.bottom - r.top);
}

std::optional<CaptureTarget> ResolveTarget(const CaptureConfig& cfg, std::string& error) {
  if (cfg.source == "game") {
    // Several games open: the one in front counts, otherwise the largest window. Reads only window and file name.
    const std::vector<WindowInfo> windows = EnumerateWindows();
    const HWND front = GetForegroundWindow();
    const WindowInfo* best = nullptr;
    std::tuple<bool, bool, int64_t> bestRank;
    for (const auto& w : windows) {
      if (!IsGameProgram(ExePathOfWindow(w.handle))) continue;
      const std::tuple<bool, bool, int64_t> rank{!IsIconic(w.handle), w.handle == front, WindowArea(w.handle)};
      if (!best || rank > bestRank) {
        best = &w;
        bestRank = rank;
      }
    }
    if (!best) {
      error = Tr("Es läuft kein Spiel");
      return std::nullopt;
    }
    if (IsIconic(best->handle)) {
      error = Tr("Das Fenster ist minimiert");
      return std::nullopt;
    }
    CaptureTarget t{nullptr, best->handle, best->title, ProgramNameFromExe(best->exeName)};
    t.hdr = IsHdrMonitor(t.HostMonitor());
    return t;
  }
  if (cfg.source == "window") {
    std::wstring wantTitle = Lower(Utf8ToWide(cfg.windowTitle));
    std::wstring wantExe = Lower(Utf8ToWide(cfg.windowExe));
    if (wantTitle.empty() && wantExe.empty()) {
      error = Tr("Fenster-Aufnahme gewählt, aber weder Fenstertitel noch Programm angegeben");
      return std::nullopt;
    }
    // A given program is enough. Among its windows the order is: not minimized, then matching title, then the
    // largest area (a small launcher doesn't win), on a tie the topmost. Without a program only the title
    // decides (topmost matching window).
    const std::vector<WindowInfo> windows = EnumerateWindows();  // in Z order
    const WindowInfo* best = nullptr;
    std::tuple<bool, bool, int64_t> bestRank;
    for (const auto& w : windows) {
      const bool titleOk = !wantTitle.empty() && Lower(w.title).find(wantTitle) != std::wstring::npos;
      if (wantExe.empty()) {
        if (!titleOk) continue;
        best = &w;
        break;
      }
      if (Lower(w.exeName) != wantExe) continue;
      const std::tuple<bool, bool, int64_t> rank{!IsIconic(w.handle), titleOk, WindowArea(w.handle)};
      if (!best || rank > bestRank) {
        best = &w;
        bestRank = rank;
      }
    }
    if (best && IsIconic(best->handle)) {  // Windows then only returns the tiny title bar
      error = Tr("Das Fenster ist minimiert");
      return std::nullopt;
    }
    if (best) {
      CaptureTarget t{nullptr, best->handle, best->title, ProgramNameFromExe(best->exeName)};
      t.hdr = IsHdrMonitor(t.HostMonitor());
      return t;
    }
    error = TrFormat("Kein passendes Fenster gefunden (Titel \"{}\", Programm \"{}\")", cfg.windowTitle, cfg.windowExe);
    return std::nullopt;
  }

  auto monitors = EnumerateMonitors();  // primary first
  if (monitors.empty()) {
    error = Tr("Kein Monitor gefunden");
    return std::nullopt;
  }
  size_t idx = 0;
  bool fallback = false;
  if (!cfg.monitorId.empty()) {
    const std::wstring want = Lower(Utf8ToWide(cfg.monitorId));
    const auto it = std::find_if(monitors.begin(), monitors.end(), [&](const MonitorInfo& m) { return Lower(m.id) == want; });
    if (it != monitors.end()) idx = static_cast<size_t>(it - monitors.begin());
    else fallback = true;
  } else if (cfg.monitorIndex >= 0 && static_cast<size_t>(cfg.monitorIndex) < monitors.size()) {
    idx = static_cast<size_t>(cfg.monitorIndex);
  } else {
    fallback = true;
  }
  CaptureTarget t{monitors[idx].handle, nullptr, L"Monitor" + std::to_wstring(idx + 1), {}};
  t.fallback = fallback;
  t.hdr = monitors[idx].hdr;
  return t;
}

} // namespace wrenclip
