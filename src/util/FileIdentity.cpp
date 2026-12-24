// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "util/FileIdentity.h"

#include <objbase.h>

#include <format>
#include <stdexcept>

namespace wrenclip {

namespace fs = std::filesystem;

int64_t Ticks(const FILETIME& t) { return static_cast<int64_t>((static_cast<uint64_t>(t.dwHighDateTime) << 32) | t.dwLowDateTime); }

int64_t NowTicks() {
  FILETIME t;
  GetSystemTimeAsFileTime(&t);
  return Ticks(t);
}

std::wstring LowerText(std::wstring s) {
  if (!s.empty()) CharLowerBuffW(s.data(), static_cast<DWORD>(s.size()));
  return s;
}

std::wstring PathKey(const fs::path& p) {
  std::error_code ec;
  const fs::path full = fs::absolute(p, ec);
  return LowerText((ec ? p : full).lexically_normal().make_preferred().wstring());
}

std::string NewGuid() {
  GUID g{};
  if (FAILED(CoCreateGuid(&g))) throw std::runtime_error("no GUID available");
  return std::format("{:08x}-{:04x}-{:04x}-{:02x}{:02x}-{:02x}{:02x}{:02x}{:02x}{:02x}{:02x}", g.Data1, g.Data2, g.Data3, g.Data4[0], g.Data4[1],
                     g.Data4[2], g.Data4[3], g.Data4[4], g.Data4[5], g.Data4[6], g.Data4[7]);
}

std::optional<FileIdentity> IdentityOf(HANDLE h) {
  BY_HANDLE_FILE_INFORMATION info;
  if (!GetFileInformationByHandle(h, &info) || (info.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY)) return {};
  FileIdentity out;
  out.size = (static_cast<uint64_t>(info.nFileSizeHigh) << 32) | info.nFileSizeLow;
  out.modified = Ticks(info.ftLastWriteTime);
  out.created = Ticks(info.ftCreationTime);
  out.attributes = info.dwFileAttributes;
  // only NTFS and ReFS assign file IDs that don't go to another file right after deletion
  wchar_t system[16] = {};
  if (!GetVolumeInformationByHandleW(h, nullptr, 0, nullptr, nullptr, nullptr, system, 16) || (wcscmp(system, L"NTFS") && wcscmp(system, L"ReFS")))
    return out;
  FILE_ID_INFO id;
  if (GetFileInformationByHandleEx(h, FileIdInfo, &id, sizeof(id))) {
    std::string hex;
    bool any = false;
    for (BYTE b : id.FileId.Identifier) {
      hex += std::format("{:02x}", b);
      any |= b != 0 && b != 0xFF;
    }
    if (any) out.id = std::format("{:016x}-{}", id.VolumeSerialNumber, hex);
  }
  return out;
}

std::optional<FileIdentity> IdentityOf(const fs::path& file) {
  const HANDLE h = CreateFileW(file.c_str(), FILE_READ_ATTRIBUTES, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING, 0, nullptr);
  if (h == INVALID_HANDLE_VALUE) return {};
  const auto id = IdentityOf(h);
  CloseHandle(h);
  return id;
}

} // namespace wrenclip
