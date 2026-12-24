// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <optional>
#include <string>

namespace wrenclip::credentials {

// Secrets in the Windows Credential Manager, encrypted
// with the user account (DPAPI). Never in plain text on disk.
// Visible under: Control Panel → Credential Manager → Windows Credentials.
inline constexpr wchar_t kYouTubeRefreshToken[] = L"WrenClip/YouTube/RefreshToken";
inline constexpr wchar_t kYouTubeClientSecret[] = L"WrenClip/YouTube/ClientSecret";

bool Write(const wchar_t* target, const std::string& secret);
std::optional<std::string> Read(const wchar_t* target);
void Remove(const wchar_t* target);

} // namespace wrenclip::credentials
