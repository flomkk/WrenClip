// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "util/Version.h"

#include <windows.h>

#include <algorithm>
#include <cctype>
#include <format>

#include "BuildDate.h"  // generated during the build (CMakeLists.txt)

namespace wrenclip::version {

std::vector<int> Parts(const std::string& text) {
  std::vector<int> parts;
  for (size_t i = 0; i < text.size() && parts.size() < 4;) {
    if (!std::isdigit(static_cast<unsigned char>(text[i]))) {
      // "0.2.0-beta2": suffixes are no longer part of the number
      if (!parts.empty() && text[i] != '.' && text[i] != '_') break;
      ++i;
      continue;
    }
    int value = 0;
    for (; i < text.size() && std::isdigit(static_cast<unsigned char>(text[i])); ++i)
      value = (std::min)(value * 10 + (text[i] - '0'), 999'999);
    parts.push_back(value);
  }
  return parts;
}

int Compare(const std::string& a, const std::string& b) {
  std::vector<int> x = Parts(a), y = Parts(b);
  x.resize(4);
  y.resize(4);
  return x < y ? -1 : x > y ? 1 : 0;
}

std::string Clean(const std::string& text) {
  std::string out;
  for (int part : Parts(text)) out += (out.empty() ? "" : ".") + std::to_string(part);
  return out;
}

std::string PawnIoDriver() {
  wchar_t raw[1024] = {};
  DWORD size = sizeof(raw) - sizeof(wchar_t);
  if (RegGetValueW(HKEY_LOCAL_MACHINE, L"SYSTEM\\CurrentControlSet\\Services\\PawnIO", L"ImagePath",
                   RRF_RT_REG_SZ | RRF_RT_REG_EXPAND_SZ | RRF_NOEXPAND, nullptr, raw, &size) != ERROR_SUCCESS)
    return {};
  std::wstring path = raw;
  if (path.starts_with(L"\\??\\")) path.erase(0, 4);
  else if (_wcsnicmp(path.c_str(), L"\\SystemRoot\\", 12) == 0) path = L"%SystemRoot%" + path.substr(11);
  else if (_wcsnicmp(path.c_str(), L"System32\\", 9) == 0) path = L"%SystemRoot%\\" + path;
  wchar_t file[1024] = {};
  const DWORD length = ExpandEnvironmentStringsW(path.c_str(), file, static_cast<DWORD>(std::size(file)));
  if (!length || length > std::size(file)) return {};

  DWORD ignored = 0;
  const DWORD bytes = GetFileVersionInfoSizeW(file, &ignored);
  if (!bytes) return {};
  std::vector<BYTE> data(bytes);
  VS_FIXEDFILEINFO* info = nullptr;
  UINT found = 0;
  if (!GetFileVersionInfoW(file, 0, bytes, data.data()) ||
      !VerQueryValueW(data.data(), L"\\", reinterpret_cast<void**>(&info), &found) || found < sizeof(*info))
    return {};
  std::string text = std::format("{}.{}.{}", HIWORD(info->dwFileVersionMS), LOWORD(info->dwFileVersionMS), HIWORD(info->dwFileVersionLS));
  if (LOWORD(info->dwFileVersionLS)) text += std::format(".{}", LOWORD(info->dwFileVersionLS));
  return text;
}

const std::string& HeaderLine() {
  static const std::string line = [] {
    // GetVersionEx lies depending on the manifest; RtlGetVersion states the real version
    OSVERSIONINFOW os{sizeof(os)};
    using GetVersionFn = LONG(WINAPI*)(OSVERSIONINFOW*);
    if (const HMODULE ntdll = GetModuleHandleW(L"ntdll.dll"))
      if (const auto get = reinterpret_cast<GetVersionFn>(reinterpret_cast<void*>(GetProcAddress(ntdll, "RtlGetVersion")))) get(&os);
    const std::string pawn = PawnIoDriver();
    return std::format("WrenClip {} (build {}), Windows {}.{}.{}, PawnIO {}", WRENCLIP_VERSION, WRENCLIP_BUILD_DATE, os.dwMajorVersion,
                       os.dwMinorVersion, os.dwBuildNumber, pawn.empty() ? "not installed" : pawn);
  }();
  return line;
}

} // namespace wrenclip::version
