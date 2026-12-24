// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <string>
#include <string_view>
#include <windows.h>

namespace wrenclip {

std::wstring Utf8ToWide(std::string_view s);
std::string WideToUtf8(std::wstring_view s);

// Readable error message for HRESULT / GetLastError (UTF-8).
std::string HResultMessage(HRESULT hr);
std::string LastErrorMessage(DWORD err = GetLastError());
// Replaces Windows system texts in WrenClip's language with their English version (for log lines)
std::string EnglishSystemTexts(std::string text);
// Remembers the English version of a system text (e.g. winrt::hresult_error::message()) for the log; returns the text unchanged
std::string NoteSystemText(std::string text, DWORD code);
// System text for an HRESULT, always English (for log lines, e.g. with winrt::hresult_error)
std::string EnglishHResultMessage(HRESULT hr);

std::string ToLower(std::string s);

} // namespace wrenclip
