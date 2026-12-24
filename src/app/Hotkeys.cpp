// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "app/Hotkeys.h"

#include <cctype>
#include <cstdlib>
#include <sstream>
#include <unordered_map>

#include "util/Lang.h"
#include "util/Log.h"
#include "util/Strings.h"

namespace wrenclip {

static std::optional<UINT> KeyFromName(const std::string& k) {
  if (k.size() == 1) {
    char c = static_cast<char>(std::toupper(static_cast<unsigned char>(k[0])));
    if ((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9')) return static_cast<UINT>(c);
  }
  if (k.size() >= 2 && k[0] == 'f') {
    int n = std::atoi(k.c_str() + 1);
    if (n >= 1 && n <= 24) return static_cast<UINT>(VK_F1 + n - 1);
  }
  if (k.rfind("num", 0) == 0 && k.size() == 4 && k[3] >= '0' && k[3] <= '9')
    return static_cast<UINT>(VK_NUMPAD0 + (k[3] - '0'));

  static const std::unordered_map<std::string, UINT> named = {
      {"printscreen", VK_SNAPSHOT}, {"print", VK_SNAPSHOT},  {"pause", VK_PAUSE},
      {"capslock", VK_CAPITAL},     {"scrolllock", VK_SCROLL},    {"insert", VK_INSERT},   {"ins", VK_INSERT},
      {"delete", VK_DELETE},        {"del", VK_DELETE},      {"home", VK_HOME},
      {"end", VK_END},              {"pageup", VK_PRIOR},    {"pagedown", VK_NEXT},
      {"space", VK_SPACE},          {"enter", VK_RETURN},    {"tab", VK_TAB},
      {"up", VK_UP},                {"down", VK_DOWN},       {"left", VK_LEFT},
      {"right", VK_RIGHT},          {"nummultiply", VK_MULTIPLY}, {"numadd", VK_ADD},
      {"numsubtract", VK_SUBTRACT}, {"numdivide", VK_DIVIDE},     {"numdecimal", VK_DECIMAL},
  };
  if (auto it = named.find(k); it != named.end()) return it->second;
  return std::nullopt;
}

std::optional<Hotkey> ParseHotkey(const std::string& text) {
  Hotkey hk;
  std::stringstream ss(ToLower(text));
  std::string part;
  bool haveKey = false;
  while (std::getline(ss, part, '+')) {
    // remove spaces
    std::erase_if(part, [](char c) { return c == ' ' || c == '\t'; });
    if (part.empty()) return std::nullopt;
    if (part == "ctrl" || part == "control" || part == "strg") hk.modifiers |= MOD_CONTROL;
    else if (part == "alt") hk.modifiers |= MOD_ALT;
    else if (part == "shift" || part == "umschalt") hk.modifiers |= MOD_SHIFT;
    else if (part == "win") hk.modifiers |= MOD_WIN;
    else {
      if (haveKey) return std::nullopt;  // two main keys
      auto vk = KeyFromName(part);
      if (!vk) return std::nullopt;
      hk.vk = *vk;
      haveKey = true;
    }
  }
  if (!haveKey) return std::nullopt;
  return hk;
}

std::vector<std::wstring> HotkeyDisplayKeys(const std::string& text) {
  struct KeyLabel { const wchar_t* german; const wchar_t* english; };
  static const std::unordered_map<std::string, KeyLabel> labels = {
      {"ctrl", {L"Strg", L"Ctrl"}},           {"control", {L"Strg", L"Ctrl"}},
      {"strg", {L"Strg", L"Ctrl"}},           {"shift", {L"Umschalt", L"Shift"}},
      {"umschalt", {L"Umschalt", L"Shift"}},  {"printscreen", {L"Druck", L"Print Screen"}},
      {"print", {L"Druck", L"Print Screen"}},        {"scrolllock", {L"Rollen", L"Scroll Lock"}},
      {"capslock", {L"Feststelltaste", L"Caps Lock"}},
      {"insert", {L"Einfg", L"Ins"}},         {"ins", {L"Einfg", L"Ins"}},
      {"delete", {L"Entf", L"Del"}},          {"del", {L"Entf", L"Del"}},
      {"home", {L"Pos1", L"Home"}},           {"end", {L"Ende", L"End"}},
      {"pageup", {L"Bild↑", L"Page Up"}},     {"pagedown", {L"Bild↓", L"Page Down"}},
      {"space", {L"Leertaste", L"Space"}},    {"enter", {L"Eingabe", L"Enter"}},
      {"up", {L"↑", L"↑"}},         {"down", {L"↓", L"↓"}},
      {"left", {L"←", L"←"}},    {"right", {L"→", L"→"}},
      {"nummultiply", {L"Num *", L"Num *"}},  {"numadd", {L"Num +", L"Num +"}},
      {"numsubtract", {L"Num −", L"Num −"}},  {"numdivide", {L"Num /", L"Num /"}},
      {"numdecimal", {L"Num ,", L"Num ."}},
  };
  const bool german = lang::Current() == Language::German;
  std::vector<std::wstring> out;
  std::stringstream ss(text);
  std::string part;
  while (std::getline(ss, part, '+')) {
    std::erase_if(part, [](char c) { return c == ' ' || c == '\t'; });
    const std::string name = ToLower(part);
    const auto it = labels.find(name);
    if (it != labels.end()) out.emplace_back(german ? it->second.german : it->second.english);
    else if (name.size() == 4 && name.starts_with("num")) out.push_back(L"Num " + Utf8ToWide(part.substr(3)));  // numeric keypad
    else out.push_back(Utf8ToWide(part));  // letters, F keys, Alt, Win …
  }
  return out;
}

std::wstring HotkeyDisplayText(const std::string& text) {
  std::wstring out;
  for (const std::wstring& key : HotkeyDisplayKeys(text)) out += (out.empty() ? L"" : L"+") + key;
  return out;
}

std::optional<std::string> Hotkeys::Register(HotkeyAction action, const std::string& text) {
  if (text.empty()) return std::nullopt;  // empty = disabled
  auto hk = ParseHotkey(text);
  const std::string shown = WideToUtf8(HotkeyDisplayText(text));
  if (!hk) {
    log::Warn("Hotkey \"{}\" is not a valid combination", text);
    return TrFormat("Ungültige Tastenkombination: \"{}\"", text);
  }
  int id = static_cast<int>(action);
  // MOD_NOREPEAT: holding the key down does not fire repeatedly.
  if (!RegisterHotKey(hwnd_, id, hk->modifiers | MOD_NOREPEAT, hk->vk)) {
    DWORD err = GetLastError();
    log::Warn("Hotkey \"{}\" could not be registered (error {}{})", text, err, err == ERROR_HOTKEY_ALREADY_REGISTERED ? ", used by another program" : "");
    if (err == ERROR_HOTKEY_ALREADY_REGISTERED)
      return TrFormat("\"{}\" wird bereits von einem anderen Programm verwendet", shown);
    return TrFormat("Hotkey \"{}\" konnte nicht registriert werden: {}", shown, LastErrorMessage(err));
  }
  registered_.push_back(id);
  return std::nullopt;
}

void Hotkeys::UnregisterAll() {
  for (int id : registered_) UnregisterHotKey(hwnd_, id);
  registered_.clear();
}

} // namespace wrenclip
