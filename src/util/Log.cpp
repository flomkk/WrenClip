// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "util/Log.h"

#include <windows.h>

#include <atomic>
#include <cstdio>
#include <mutex>

#include "util/Lang.h"
#include "util/Strings.h"
#include "util/Version.h"

namespace wrenclip::log {

namespace {
std::mutex g_mutex;
FILE* g_file = nullptr;
std::atomic<Level> g_minLevel = Level::Info;
constexpr long long kMaxSize = 5 * 1024 * 1024;
std::filesystem::path g_path;
long long g_rotateAt = kMaxSize;  // from this size on it is rotated during operation

const char* LevelName(Level l) {
  switch (l) {
    case Level::Debug: return "DEBUG";
    case Level::Info: return "INFO ";
    case Level::Warn: return "WARN ";
    case Level::Error: return "ERROR";
  }
  return "?";
}

wchar_t g_crashPath[600] = {};  // for the crash line: nothing is created anymore during a crash

std::string Line(Level level, std::string_view msg) {
  SYSTEMTIME t;
  GetLocalTime(&t);
  return std::format("{:04}-{:02}-{:02} {:02}:{:02}:{:02}.{:03} [{}] [{}] {}\n", t.wYear, t.wMonth, t.wDay, t.wHour, t.wMinute,
                     t.wSecond, t.wMilliseconds, LevelName(level), GetCurrentThreadId(), msg);
}

// Header line of every new or rotated file and of every start, regardless of the log level. The caller holds g_mutex.
void HeaderLocked() {
  if (!g_file) return;
  const std::string line = Line(Level::Info, version::HeaderLine());
  fwrite(line.data(), 1, line.size(), g_file);
  fflush(g_file);
}

// One line about the crash, without CRT locks and without allocating memory; after that everything goes its way (WER dump)
LONG WINAPI CrashFilter(EXCEPTION_POINTERS* info) {
  if (!info || !info->ExceptionRecord || !g_crashPath[0]) return EXCEPTION_CONTINUE_SEARCH;
  const void* address = info->ExceptionRecord->ExceptionAddress;
  HMODULE module = nullptr;
  char name[MAX_PATH] = "unknown";
  unsigned long long offset = reinterpret_cast<ULONG_PTR>(address);
  if (GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                         static_cast<LPCWSTR>(address), &module)) {
    char full[MAX_PATH] = {};
    if (GetModuleFileNameA(module, full, MAX_PATH)) {
      const char* slash = strrchr(full, '\\');
      strcpy_s(name, slash ? slash + 1 : full);
    }
    offset -= reinterpret_cast<ULONG_PTR>(module);
  }
  SYSTEMTIME t;
  GetLocalTime(&t);
  char line[600];
  const int length = _snprintf_s(line, _TRUNCATE,
                                 "%04u-%02u-%02u %02u:%02u:%02u.%03u [ERROR] [%lu] Crash: WrenClip %s, exception 0x%08lX in %s+0x%llX\n",
                                 t.wYear, t.wMonth, t.wDay, t.wHour, t.wMinute, t.wSecond, t.wMilliseconds, GetCurrentThreadId(),
                                 WRENCLIP_VERSION, info->ExceptionRecord->ExceptionCode, name, offset);
  const HANDLE file = CreateFileW(g_crashPath, FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr,
                                  OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
  if (file != INVALID_HANDLE_VALUE) {
    DWORD written = 0;
    if (length > 0) WriteFile(file, line, static_cast<DWORD>(length), &written, nullptr);
    CloseHandle(file);
  }
  return EXCEPTION_CONTINUE_SEARCH;
}

// Rotates a file that is too large to ".1" and (re)opens it. The caller holds g_mutex.
void OpenLocked(const std::filesystem::path& file) {
  std::error_code ec;
  g_path = file;
  g_rotateAt = kMaxSize;
  if (std::filesystem::exists(file, ec)) {
    const auto size = static_cast<long long>(std::filesystem::file_size(file, ec));
    if (!ec && size > kMaxSize) {
      auto old = file;
      old += L".1";
      std::filesystem::rename(file, old, ec);
      if (ec) g_rotateAt = size + kMaxSize / 5;  // opened elsewhere: don't try again on every line
    }
  }
  // No lock: several WrenClip processes (tray, GUI helper commands, AV1 conversion) and
  // editors may open the file at the same time.
  g_file = _wfsopen(file.c_str(), L"ab", _SH_DENYNO);
  if (!g_file) {
    // fallback: own file per process, so that nothing is ever silently not logged
    auto alt = file;
    alt.replace_filename(file.stem().wstring() + L"-" + std::to_wstring(GetCurrentProcessId()) +
                         file.extension().wstring());
    g_file = _wfsopen(alt.c_str(), L"ab", _SH_DENYNO);
  }
}
} // namespace

void Init(const std::filesystem::path& file, Level minLevel) {
  std::lock_guard lock(g_mutex);
  g_minLevel = minLevel;
  OpenLocked(file);
  wcsncpy_s(g_crashPath, file.c_str(), _TRUNCATE);
  SetUnhandledExceptionFilter(&CrashFilter);
  HeaderLocked();
}

void SetLevel(Level minLevel) {
  std::lock_guard lock(g_mutex);
  g_minLevel = minLevel;
}

void Write(Level level, std::string_view msg) {
  if (level < g_minLevel) return;
  const std::string line = Line(level, lang::ToEnglish(EnglishSystemTexts(std::string(msg))));
  std::lock_guard lock(g_mutex);
#ifndef NDEBUG
  OutputDebugStringW(Utf8ToWide(line).c_str());
#endif
  if (g_file) {
    fwrite(line.data(), 1, line.size(), g_file);
    // Write immediately: it's only a few lines per minute, and after a crash or
    // during runtime the log must be completely readable.
    fflush(g_file);
    if (_ftelli64(g_file) > g_rotateAt) {
      fclose(g_file);
      OpenLocked(g_path);
      HeaderLocked();
    }
  }
}

void Shutdown() {
  std::lock_guard lock(g_mutex);
  if (g_file) {
    fclose(g_file);
    g_file = nullptr;
  }
}

} // namespace wrenclip::log
