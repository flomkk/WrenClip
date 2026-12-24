// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "util/Strings.h"

#include <algorithm>
#include <cctype>
#include <format>
#include <mutex>
#include <utility>
#include <vector>

#include "util/Lang.h"

namespace wrenclip {

std::wstring Utf8ToWide(std::string_view s) {
  if (s.empty()) return {};
  int len = MultiByteToWideChar(CP_UTF8, 0, s.data(), static_cast<int>(s.size()), nullptr, 0);
  std::wstring out(static_cast<size_t>(len), L'\0');
  MultiByteToWideChar(CP_UTF8, 0, s.data(), static_cast<int>(s.size()), out.data(), len);
  return out;
}

std::string WideToUtf8(std::wstring_view s) {
  if (s.empty()) return {};
  int len = WideCharToMultiByte(CP_UTF8, 0, s.data(), static_cast<int>(s.size()), nullptr, 0,
                                nullptr, nullptr);
  std::string out(static_cast<size_t>(len), '\0');
  WideCharToMultiByte(CP_UTF8, 0, s.data(), static_cast<int>(s.size()), out.data(), len, nullptr,
                      nullptr);
  return out;
}

namespace {
std::mutex g_sysMutex;
std::vector<std::pair<std::string, std::string>> g_sysTexts;  // text in WrenClip's language → English text (for the log)

std::string FormatSystem(DWORD code, DWORD language) {
  wchar_t* buf = nullptr;
  const DWORD n = FormatMessageW(FORMAT_MESSAGE_ALLOCATE_BUFFER | FORMAT_MESSAGE_FROM_SYSTEM | FORMAT_MESSAGE_IGNORE_INSERTS,
                                 nullptr, code, language, reinterpret_cast<wchar_t*>(&buf), 0, nullptr);
  std::string msg;
  if (n && buf) {
    msg = WideToUtf8(std::wstring_view(buf, n));
    while (!msg.empty() && (msg.back() == '\n' || msg.back() == '\r' || msg.back() == ' ')) msg.pop_back();
  }
  if (buf) LocalFree(buf);
  return msg;
}
} // namespace

std::string NoteSystemText(std::string text, DWORD code) {
  if (text.empty()) return text;
  // Log lines are always English: remember the English text; if there is none, write only the code (never the foreign-language text)
  std::string en = FormatSystem(code, MAKELANGID(LANG_ENGLISH, SUBLANG_ENGLISH_US));
  if (en.empty() || en != text) {
    if (en.empty()) en = std::format("system error 0x{:08X}", code);
    std::lock_guard lock(g_sysMutex);
    if (g_sysTexts.size() >= 128) g_sysTexts.erase(g_sysTexts.begin());
    g_sysTexts.emplace_back(text, en);
  }
  return text;
}

static std::string SystemMessage(DWORD code) {
  const DWORD english = MAKELANGID(LANG_ENGLISH, SUBLANG_ENGLISH_US);
  // first in WrenClip's language; if the language pack is missing, in that of Windows
  std::string msg = FormatSystem(code, lang::Current() == Language::German ? MAKELANGID(LANG_GERMAN, SUBLANG_GERMAN) : english);
  if (msg.empty()) msg = FormatSystem(code, 0);
  return NoteSystemText(msg, code);
}

std::string EnglishHResultMessage(HRESULT hr) {
  const std::string en = FormatSystem(static_cast<DWORD>(hr), MAKELANGID(LANG_ENGLISH, SUBLANG_ENGLISH_US));
  return std::format("0x{:08X}{}{}", static_cast<unsigned>(hr), en.empty() ? "" : " - ", en);
}

std::string EnglishSystemTexts(std::string text) {
  std::lock_guard lock(g_sysMutex);
  for (const auto& [local, en] : g_sysTexts) {
    size_t at = 0;
    while ((at = text.find(local, at)) != std::string::npos) {
      text.replace(at, local.size(), en);
      at += en.size();
    }
  }
  return text;
}

std::string HResultMessage(HRESULT hr) {
  std::string msg = SystemMessage(static_cast<DWORD>(hr));
  return std::format("0x{:08X}{}{}", static_cast<unsigned>(hr), msg.empty() ? "" : " – ", msg);
}

std::string LastErrorMessage(DWORD err) {
  std::string msg = SystemMessage(err);
  return TrFormat("Fehler {}", err) + (msg.empty() ? "" : " – " + msg);
}

std::string ToLower(std::string s) {
  std::transform(s.begin(), s.end(), s.begin(),
                 [](unsigned char c) { return static_cast<char>(std::tolower(c)); });
  return s;
}

} // namespace wrenclip
