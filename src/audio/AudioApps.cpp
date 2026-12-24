// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "audio/AudioApps.h"

#include <tlhelp32.h>

#include <map>

#include "util/Strings.h"

namespace wrenclip::audio {

namespace {

struct Known {
  const char* exe;
  const char* name;
};
constexpr Known kKnown[] = {
    {"discord.exe", "Discord"}, {"discordptb.exe", "Discord PTB"}, {"discordcanary.exe", "Discord Canary"},
    {"ts3client_win64.exe", "TeamSpeak 3"}, {"ts3client_win32.exe", "TeamSpeak 3"}, {"teamspeak.exe", "TeamSpeak"},
    {"mumble.exe", "Mumble"}, {"element.exe", "Element"}, {"zoom.exe", "Zoom"}, {"ms-teams.exe", "Microsoft Teams"},
    {"teams.exe", "Microsoft Teams"}, {"ciscocollabhost.exe", "Webex"}, {"slack.exe", "Slack"}, {"skype.exe", "Skype"},
    {"whatsapp.exe", "WhatsApp"}, {"whatsapp.root.exe", "WhatsApp"}, {"telegram.exe", "Telegram"}, {"signal.exe", "Signal"},
    {"spotify.exe", "Spotify"}, {"tidal.exe", "Tidal"}, {"deezer.exe", "Deezer"}, {"applemusic.exe", "Apple Music"},
    {"itunes.exe", "iTunes"}, {"foobar2000.exe", "foobar2000"}, {"winamp.exe", "Winamp"}, {"musicbee.exe", "MusicBee"},
    {"aimp.exe", "AIMP"}, {"vlc.exe", "VLC"}, {"mpv.exe", "mpv"}, {"mpc-hc.exe", "MPC-HC"}, {"mpc-hc64.exe", "MPC-HC"},
    {"mpc-be.exe", "MPC-BE"}, {"mpc-be64.exe", "MPC-BE"}, {"potplayermini64.exe", "PotPlayer"},
    {"chrome.exe", "Google Chrome"}, {"firefox.exe", "Firefox"}, {"msedge.exe", "Microsoft Edge"}, {"opera.exe", "Opera"},
    {"brave.exe", "Brave"}, {"vivaldi.exe", "Vivaldi"}, {"obs64.exe", "OBS Studio"}, {"obs32.exe", "OBS Studio"},
};

struct Process {
  std::string exe;
  DWORD parent;
};

std::map<DWORD, Process> Snapshot() {
  std::map<DWORD, Process> list;
  const HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
  if (snap == INVALID_HANDLE_VALUE) return list;
  PROCESSENTRY32W e{};
  e.dwSize = sizeof(e);
  for (BOOL ok = Process32FirstW(snap, &e); ok; ok = Process32NextW(snap, &e))
    list[e.th32ProcessID] = {ToLower(WideToUtf8(e.szExeFile)), e.th32ParentProcessID};
  CloseHandle(snap);
  return list;
}

} // namespace

std::string AppName(std::string_view exe) {
  for (const Known& k : kKnown)
    if (exe == k.exe) return k.name;
  return {};
}

std::vector<AppInfo> RunningApps() {
  const auto processes = Snapshot();
  std::vector<AppInfo> list;
  for (const Known& k : kKnown)
    for (const auto& [pid, p] : processes)
      if (p.exe == k.exe) {
        list.push_back({k.exe, k.name});
        break;
      }
  return list;
}

DWORD FindAppProcess(std::string_view exe, DWORD prefer) {
  if (AppName(exe).empty()) return 0;
  const auto processes = Snapshot();
  const auto isRoot = [&](const Process& p) {
    const auto parent = processes.find(p.parent);
    return parent == processes.end() || parent->second.exe != exe;
  };
  if (const auto it = processes.find(prefer); it != processes.end() && it->second.exe == exe && isRoot(it->second))
    return prefer;
  // several roots (instances started separately): the one with the most children
  DWORD best = 0;
  size_t bestChildren = 0;
  for (const auto& [pid, p] : processes) {
    if (p.exe != exe || !isRoot(p)) continue;
    size_t children = 0;
    for (const auto& [other, c] : processes)
      if (c.parent == pid && c.exe == exe) ++children;
    if (!best || children > bestChildren) best = pid, bestChildren = children;
  }
  return best;
}

} // namespace wrenclip::audio
