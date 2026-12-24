// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <format>
#include <locale>
#include <string>
#include <string_view>

namespace wrenclip {

// Language of all texts the user sees. Principle as with gettext: the German text is in the source code and is
// also the key, the English version is in the table in Lang.cpp. Log lines (log::…) are always English.
enum class Language { English, German };

namespace lang {

// Setting general.language: "de" → German, everything else → English. Takes effect immediately and in all threads.
void Set(std::string_view code);
Language Current();
// Only for numbers with the format suffix L: "{:.1Lf}" → "1.5" or "1,5" (without thousands separator)
const std::locale& NumberLocale();

// German Tr() texts in a log line back into English (only needed if the language is German)
std::string ToEnglish(std::string_view text);

// translation or, if it is missing, the German text itself
std::string_view Lookup(std::string_view german);
std::wstring_view Lookup(std::wstring_view german);

} // namespace lang

// Translates a fixed text. The result is valid until the program ends (literal).
inline const char* Tr(const char* german) { return lang::Lookup(std::string_view(german)).data(); }
inline const wchar_t* Tr(const wchar_t* german) { return lang::Lookup(std::wstring_view(german)).data(); }

// std::format with a translated format string. The German text is checked at compile time as usual; that the
// English version has the same placeholders is also checked at compile time by Lang.cpp. So nothing can throw.
template <class... Args>
std::string TrFormat(std::format_string<Args...> german, Args&&... args) {
  return std::vformat(lang::NumberLocale(), lang::Lookup(german.get()), std::make_format_args(args...));
}
template <class... Args>
std::wstring TrFormat(std::wformat_string<Args...> german, Args&&... args) {
  return std::vformat(lang::NumberLocale(), lang::Lookup(german.get()), std::make_wformat_args(args...));
}

} // namespace wrenclip
