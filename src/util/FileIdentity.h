// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <windows.h>

#include <cstdint>
#include <filesystem>
#include <optional>
#include <string>

namespace wrenclip {

struct FileIdentity {
  std::string id;  // volume and file ID; empty if the file system has no fixed one (FAT, exFAT, some network drives)
  uint64_t size = 0;
  int64_t modified = 0, created = 0;  // FILETIME, UTC
  DWORD attributes = 0;
};

constexpr int64_t kFileTimeToNetTicks = 504911232000000000;  // .NET counts from year 1, FILETIME from 1601

std::optional<FileIdentity> IdentityOf(HANDLE file);
std::optional<FileIdentity> IdentityOf(const std::filesystem::path& file);

int64_t Ticks(const FILETIME& t);
int64_t NowTicks();                       // FILETIME, UTC
std::wstring LowerText(std::wstring s);   // the way Windows compares file names
std::wstring PathKey(const std::filesystem::path& p);
std::string NewGuid();                    // 1352c0d6-2589-46ff-a0b4-8de58c25aaaa

} // namespace wrenclip
