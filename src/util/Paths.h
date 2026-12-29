// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <filesystem>
#include <string>

namespace wrenclip::paths {

// %APPDATA%\WrenClip  (database)
std::filesystem::path AppDataDir();
// %LOCALAPPDATA%\WrenClip  (logs, Replay ring file, cache)
std::filesystem::path LocalDataDir();

// %APPDATA%\WrenClip\wrenclip.db: settings and everything about the clips (util/DataStore.h)
std::filesystem::path DatabaseFile();
// up to 0.5.5 the settings were here
std::filesystem::path OldConfigFile();
std::filesystem::path LogDir();
// default target folder: Videos\WrenClip
std::filesystem::path DefaultVideoDir();
// screenshots: Pictures\WrenClip
std::filesystem::path ScreenshotDir();
// directory of the running .exe
std::filesystem::path ExeDir();
// program folder; the recorder is in its "recorder" subfolder
std::filesystem::path AppDir();
// this program itself, for helper processes
std::filesystem::path OwnExe();
// main process (wrenclip.exe in the program folder), autostart starts it too
std::filesystem::path MainExe();

// Replaces %VARIABLES% (e.g. %USERPROFILE%).
std::wstring ExpandEnv(const std::wstring& s);

} // namespace wrenclip::paths
