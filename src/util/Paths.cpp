// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "util/Paths.h"

#include <windows.h>
#include <shlobj.h>

namespace wrenclip::paths {

namespace fs = std::filesystem;

static fs::path KnownFolder(REFKNOWNFOLDERID id) {
  PWSTR p = nullptr;
  fs::path result;
  if (SUCCEEDED(SHGetKnownFolderPath(id, KF_FLAG_CREATE, nullptr, &p))) result = p;
  CoTaskMemFree(p);
  return result;
}

static fs::path EnsureDir(fs::path p) {
  std::error_code ec;
  fs::create_directories(p, ec);
  return p;
}

fs::path AppDataDir() { return EnsureDir(KnownFolder(FOLDERID_RoamingAppData) / L"WrenClip"); }
fs::path LocalDataDir() { return EnsureDir(KnownFolder(FOLDERID_LocalAppData) / L"WrenClip"); }
// Creates nothing
fs::path DatabaseFile() { return KnownFolder(FOLDERID_RoamingAppData) / L"WrenClip" / L"wrenclip.db"; }
fs::path OldConfigFile() { return KnownFolder(FOLDERID_RoamingAppData) / L"WrenClip" / L"config.json"; }
fs::path LogDir() { return EnsureDir(LocalDataDir() / L"logs"); }
fs::path DefaultVideoDir() { return KnownFolder(FOLDERID_Videos) / L"WrenClip"; }

fs::path ScreenshotDir() { return KnownFolder(FOLDERID_Pictures) / L"WrenClip"; }

fs::path OwnExe() {
  std::wstring path(32768, L'\0');
  path.resize(GetModuleFileNameW(nullptr, path.data(), static_cast<DWORD>(path.size())));
  return path;
}

fs::path ExeDir() { return OwnExe().parent_path(); }

fs::path AppDir() {
  const fs::path dir = ExeDir();
  return _wcsicmp(dir.filename().c_str(), L"recorder") == 0 ? dir.parent_path() : dir;
}

fs::path MainExe() { return AppDir() / L"wrenclip.exe"; }

std::wstring ExpandEnv(const std::wstring& s) {
  DWORD n = ExpandEnvironmentStringsW(s.c_str(), nullptr, 0);
  if (n == 0) return s;
  std::wstring out(n, L'\0');
  ExpandEnvironmentStringsW(s.c_str(), out.data(), n);
  out.resize(n - 1);
  return out;
}

} // namespace wrenclip::paths
