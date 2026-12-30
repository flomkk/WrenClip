// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once
#include <windows.h>

#include <chrono>
#include <cstdint>
#include <mutex>
#include <optional>
#include <string>
#include <thread>

namespace wrenclip {

// "Plays WrenClip" in the user's Discord profile (Rich Presence). Talks only to the Discord program on this PC, through its named
// pipe; WrenClip itself opens no internet connection for it. Without Discord it looks for the pipe every few seconds, otherwise the thread sleeps.
class DiscordPresence {
 public:
  // Public number of the application "WrenClip" at discord.com/developers, not a secret
  static constexpr char kApplicationId[] = "1587827268296904829";

  struct Activity {
    // UTF-8; everything except text may be empty
    std::string text;     // what WrenClip is doing
    std::string second;   // line below it
    std::string title;    // instead of "WrenClip"
    std::string game;     // shown over the picture
    std::string picture;  // address, Discord loads it, or name of a picture stored there. Empty: the logo of WrenClip
    std::string button;   // label, leads to the project page
    int64_t since = 0;    // Unix time, Discord counts up from there
    bool operator==(const Activity&) const = default;
  };

  static constexpr char kLogo[] = "https://cdn.discordapp.com/app-icons/1587827268296904829/8bbece3363638dee890adc787d6d263e.png";
  static constexpr char kPage[] = "https://github.com/flomkk/WrenClip";

  struct Timing {
    std::chrono::milliseconds retry{15'000};      // look for Discord again
    std::chrono::milliseconds gap{5'000};         // Discord accepts 5 changes in 20 s
    std::chrono::milliseconds rejected{600'000};  // Discord refused: do not keep asking
  };

  explicit DiscordPresence(std::string applicationId = kApplicationId, std::wstring pipe = L"\\\\.\\pipe\\discord-ipc-");
  DiscordPresence(std::string applicationId, std::wstring pipe, Timing timing);
  ~DiscordPresence();
  DiscordPresence(const DiscordPresence&) = delete;
  DiscordPresence& operator=(const DiscordPresence&) = delete;

  void Set(std::optional<Activity> activity);  // nullopt = show nothing; cheap if nothing changed
  void Stop();

 private:
  using Clock = std::chrono::steady_clock;

  void Run();
  bool Connect();
  void Disconnect();
  bool StartRead();
  bool OnRead();                       // false = connection is over
  bool OnFrame(uint32_t op, const std::string& body);
  bool Send(uint32_t op, const std::string& body);
  bool SendActivity(const Activity& activity);

  const std::string id_;
  const std::wstring pipeName_;
  const Timing timing_;
  HANDLE wake_ = nullptr;
  std::thread thread_;
  std::mutex mutex_;
  std::optional<Activity> wanted_;  // under mutex_
  bool stop_ = false;               // under mutex_

  // only the thread
  HANDLE pipe_ = INVALID_HANDLE_VALUE;
  HANDLE readEvent_ = nullptr, writeEvent_ = nullptr;
  OVERLAPPED read_{};
  char buffer_[4096]{};
  std::string received_;
  bool reading_ = false, ready_ = false, refused_ = false;
  std::optional<Activity> shown_;
  Clock::time_point nextTry_{}, nextSend_{};
  int nonce_ = 0;
};

// WrenClipEncoder.exe --test-discord
int RunDiscordSelfTest();

} // namespace wrenclip
