// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <cstdint>
#include <filesystem>
#include <optional>
#include <string>

#include "config/Config.h"

namespace wrenclip {

// Values for the placeholders in file names and YouTube titles.
struct NameContext {
  std::wstring source;   // {source}: "Monitor1" or the window title
  std::wstring program;  // {programm}: captured program without ".exe" (empty → "Desktop")
  std::wstring type;     // {type}: "Aufnahme" / "Clip", in English "Recording" / "Clip"
};

// Creates a unique output path from output.fileNamePattern.
// Placeholders: {date} = 2026-10-20, {time} = 14-05-33, {programm} = e.g. Cyberpunk2077,
//              {source} = Monitor1/window title, {type} = Aufnahme/Clip or Recording/Clip.
//              ({program} is also recognized as an alias, case doesn't matter.)
// Invalid characters are replaced. If the file already exists, " (2)", " (3)" … is appended.
std::filesystem::path MakeOutputPath(const Config& cfg, const NameContext& name);
// The same for any folder and an extension like L".png". Never returns an existing file.
std::filesystem::path MakeFilePath(const std::filesystem::path& dir, const std::string& pattern, const NameContext& name,
                                   const std::wstring& ext);

// Free space on the drive of the path; nullopt = folder or drive not reachable (not "full").
std::optional<uint64_t> FreeDiskBytes(const std::filesystem::path& dir);

// Replaces placeholders in texts such as the YouTube title.
std::string ExpandTemplate(const std::string& tmpl, const NameContext& name);

} // namespace wrenclip
