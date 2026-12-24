// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <string>
#include <vector>

namespace wrenclip::version {

// numeric parts of a version ("v2.2.0", "release_0_2_12" → {0,2,12}); at most four parts
std::vector<int> Parts(const std::string& text);
// -1, 0 or 1; missing parts count as 0
int Compare(const std::string& a, const std::string& b);
// only the numeric parts, joined with dots ("" if there are none)
std::string Clean(const std::string& text);

// file version of the PawnIO driver according to the "PawnIO" service ("2.2.0"), "" if not installed
std::string PawnIoDriver();

// first line of every log: WrenClip version, build date, Windows build and PawnIO version
const std::string& HeaderLine();

} // namespace wrenclip::version
