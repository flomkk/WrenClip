// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "output/FileNamer.h"

#include <windows.h>

#include <algorithm>
#include <cwctype>
#include <format>

#include "util/Lang.h"
#include "util/Strings.h"

namespace wrenclip {

namespace fs = std::filesystem;

// Replaces {placeholders} in one pass. A single run (instead of replacing one after another)
// prevents an inserted value – such as a window title containing "{type}" – from being
// evaluated again. Unknown placeholders are left unchanged.
static std::wstring Expand(const std::wstring& tmpl, const NameContext& name, bool forFileName) {
  SYSTEMTIME t;
  GetLocalTime(&t);
  const std::wstring dateText = std::format(L"{:04}-{:02}-{:02}", t.wYear, t.wMonth, t.wDay);
  // colons are forbidden in file names
  const std::wstring timeText = forFileName
                                ? std::format(L"{:02}-{:02}-{:02}", t.wHour, t.wMinute, t.wSecond)
                                : std::format(L"{:02}:{:02}:{:02}", t.wHour, t.wMinute, t.wSecond);
  const std::wstring programText = name.program.empty() ? L"Desktop" : name.program;

  auto lookup = [&](std::wstring key) -> const std::wstring* {
    std::transform(key.begin(), key.end(), key.begin(),
                   [](wchar_t c) { return static_cast<wchar_t>(std::towlower(c)); });
    if (key == L"date") return &dateText;
    if (key == L"time") return &timeText;
    if (key == L"source") return &name.source;
    if (key == L"programm" || key == L"program") return &programText;
    if (key == L"type") return &name.type;
    return nullptr;
  };

  std::wstring out;
  for (size_t i = 0; i < tmpl.size();) {
    if (tmpl[i] == L'{') {
      const size_t close = tmpl.find(L'}', i);
      if (close != std::wstring::npos) {
        if (const std::wstring* value = lookup(tmpl.substr(i + 1, close - i - 1))) {
          out += *value;
          i = close + 1;
          continue;
        }
      }
    }
    out += tmpl[i++];
  }
  return out;
}

static std::wstring SanitizeFileName(std::wstring s) {
  for (wchar_t& c : s)
    if (c < 32 || wcschr(L"<>:\"/\\|?*", c)) c = L'_';
  while (!s.empty() && (s.back() == L' ' || s.back() == L'.')) s.pop_back();
  if (s.size() > 150) s.resize(150);
  return s.empty() ? L"WrenClip" : s;
}

fs::path MakeFilePath(const fs::path& dir, const std::string& pattern, const NameContext& name, const std::wstring& ext) {
  std::error_code ec;
  fs::create_directories(dir, ec);
  if (ec) throw std::runtime_error(TrFormat("Zielordner kann nicht angelegt werden: {}", WideToUtf8(dir.wstring())));

  const std::wstring base = SanitizeFileName(Expand(Utf8ToWide(pattern), name, true));
  fs::path p = dir / (base + ext);
  for (int i = 2; fs::exists(p, ec); ++i) {
    // after 999 namesakes continue with a timestamp in milliseconds; an existing file is never overwritten
    if (i < 1000) p = dir / std::format(L"{} ({}){}", base, i, ext);
    else if (i < 2000) p = dir / std::format(L"{} ({}-{}){}", base, GetTickCount64(), i, ext);
    else throw std::runtime_error(Tr("Kein freier Dateiname im Zielordner"));
  }
  return p;
}

fs::path MakeOutputPath(const Config& cfg, const NameContext& name) {
  return MakeFilePath(cfg.OutputFolder(), cfg.output.fileNamePattern, name, L"." + Utf8ToWide(cfg.output.container));
}

std::optional<uint64_t> FreeDiskBytes(const fs::path& dir) {
  ULARGE_INTEGER free{};
  fs::path probe = dir;
  std::error_code ec;
  // folder may not exist yet → check the next existing parent folder
  while (!probe.empty() && !fs::exists(probe, ec) && probe != probe.root_path())
    probe = probe.parent_path();
  if (probe.empty() || !GetDiskFreeSpaceExW(probe.c_str(), &free, nullptr, nullptr)) return std::nullopt;
  return free.QuadPart;
}

std::string ExpandTemplate(const std::string& tmpl, const NameContext& name) {
  return WideToUtf8(Expand(Utf8ToWide(tmpl), name, false));
}

} // namespace wrenclip
