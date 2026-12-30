// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
// Self-test for the Discord status (app/DiscordPresence.h) against a pipe of its own that answers like Discord. The real Discord is not contacted.
#include <windows.h>

#include <cstring>
#include <format>
#include <functional>
#include <stdexcept>
#include <string>

#include <nlohmann/json.hpp>

#include "app/DiscordPresence.h"

namespace wrenclip {

namespace {

using namespace std::chrono_literals;
using nlohmann::json;

void Print(const std::string& s) {
  const std::string line = s + "\n";
  DWORD written = 0;
  const HANDLE h = GetStdHandle(STD_OUTPUT_HANDLE);
  if (h && h != INVALID_HANDLE_VALUE) WriteFile(h, line.data(), static_cast<DWORD>(line.size()), &written, nullptr);
}

void Check(bool ok, const std::string& what) {
  if (!ok) throw std::runtime_error(what);
}

struct Frame {
  uint32_t op = 0;
  json body;
};

// The other end. Every wait has a limit, so a mistake shows as a failure and not as a hang.
class FakeDiscord {
 public:
  explicit FakeDiscord(const std::wstring& name) {
    pipe_ = CreateNamedPipeW(name.c_str(), PIPE_ACCESS_DUPLEX | FILE_FLAG_OVERLAPPED, PIPE_TYPE_BYTE, 1, 65536, 65536, 0, nullptr);
    Check(pipe_ != INVALID_HANDLE_VALUE, "pipe not created");
    event_ = CreateEventW(nullptr, TRUE, FALSE, nullptr);
  }
  ~FakeDiscord() {
    CloseHandle(pipe_);
    CloseHandle(event_);
  }

  bool Accept(DWORD ms = 3000) {
    OVERLAPPED o{};
    Begin(o);
    if (ConnectNamedPipe(pipe_, &o) || GetLastError() == ERROR_PIPE_CONNECTED) return true;
    DWORD bytes = 0;
    return GetLastError() == ERROR_IO_PENDING && Finish(o, bytes, ms);
  }
  // false = nothing came in time or the other side is gone
  bool Read(Frame& frame, DWORD ms = 3000) {
    uint32_t header[2]{};
    if (!ReadAll(header, sizeof(header), ms)) return false;
    std::string body(header[1], '\0');
    if (!ReadAll(body.data(), body.size(), ms)) return false;
    frame = {header[0], json::parse(body, nullptr, false)};
    return true;
  }
  bool Gone(DWORD ms = 3000) {
    char c = 0;
    return !ReadAll(&c, 1, ms) && GetLastError() == ERROR_BROKEN_PIPE;
  }
  void Write(uint32_t op, const std::string& body, uint32_t length = UINT32_MAX) {
    const uint32_t header[2] = {op, length == UINT32_MAX ? static_cast<uint32_t>(body.size()) : length};
    std::string data(reinterpret_cast<const char*>(header), sizeof(header));
    Raw(data + body);
  }
  void Raw(const std::string& data) {
    OVERLAPPED o{};
    Begin(o);
    DWORD bytes = 0;
    Check(WriteFile(pipe_, data.data(), static_cast<DWORD>(data.size()), nullptr, &o) || (GetLastError() == ERROR_IO_PENDING && Finish(o, bytes, 3000)), "write");
  }
  void Greet() {
    Frame f;
    Check(Accept(), "no connection");
    Check(Read(f) && f.op == 0 && f.body["v"] == 1 && f.body["client_id"] == "42", "handshake");
    Write(1, R"({"cmd":"DISPATCH","evt":"READY","data":{"v":1,"user":{"username":"somebody"}}})");
  }
  json last;
  std::string Activity(DWORD ms = 3000) {
    Frame f;
    if (!Read(f, ms)) return {};
    Check(f.op == 1 && f.body["cmd"] == "SET_ACTIVITY" && f.body["args"]["pid"] == GetCurrentProcessId() && f.body["nonce"].is_string(), "activity: " + f.body.dump());
    Check(f.body["args"]["activity"]["timestamps"]["start"] == 1000, "start time");
    const json& a = f.body["args"]["activity"];
    last = a;
    return a["details"].get<std::string>();
  }

 private:
  void Begin(OVERLAPPED& o) {
    ResetEvent(event_);
    o.hEvent = event_;
  }
  bool Finish(OVERLAPPED& o, DWORD& bytes, DWORD ms) {
    if (WaitForSingleObject(event_, ms) != WAIT_OBJECT_0) {
      CancelIoEx(pipe_, &o);
      GetOverlappedResult(pipe_, &o, &bytes, TRUE);
      return false;
    }
    return GetOverlappedResult(pipe_, &o, &bytes, TRUE);
  }
  bool ReadAll(void* to, size_t size, DWORD ms) {
    for (size_t at = 0; at < size;) {
      OVERLAPPED o{};
      Begin(o);
      DWORD bytes = 0;
      if (!ReadFile(pipe_, static_cast<char*>(to) + at, static_cast<DWORD>(size - at), nullptr, &o) && GetLastError() != ERROR_IO_PENDING) return false;
      if (!Finish(o, bytes, ms) || bytes == 0) return false;
      at += bytes;
    }
    return true;
  }
  HANDLE pipe_ = INVALID_HANDLE_VALUE, event_ = nullptr;
};

} // namespace

int RunDiscordSelfTest() {
  int failed = 0, number = 0;
  std::wstring base;
  const DiscordPresence::Timing quick{100ms, 300ms, 1500ms};
  const auto run = [&](const char* name, const std::function<void()>& test) {
    base = std::format(L"\\\\.\\pipe\\wrenclip-test-{}-{}-", GetCurrentProcessId(), ++number);
    try {
      test();
      Print(std::format("ok      {}", name));
    } catch (const std::exception& e) {
      ++failed;
      Print(std::format("FAILED  {}: {}", name, e.what()));
    }
  };
  const auto show = [](const char* text) { return DiscordPresence::Activity{.text = text, .since = 1000}; };

  run("application ID is set", [&] { Check(std::strlen(DiscordPresence::kApplicationId) >= 17, "kApplicationId in app/DiscordPresence.h is empty"); });
  run("connects and shows the status", [&] {
    FakeDiscord discord(base + L"0");
    DiscordPresence p("42", base, quick);
    p.Set(show("status with \xC3\xA9"));
    discord.Greet();
    Check(discord.Activity() == "status with \xC3\xA9", "text");
    p.Set(show("status with \xC3\xA9"));
    Check(discord.Activity(500).empty(), "sent again without a change");
  });
  run("with a game: title, second line, pictures and button", [&] {
    FakeDiscord discord(base + L"0");
    DiscordPresence p("42", base, quick);
    p.Set(DiscordPresence::Activity{"Clipping Game", "with WrenClip", "Game with WrenClip", "Game", "https://example.com/a.png", "Get it", 1000});
    discord.Greet();
    Check(discord.Activity() == "Clipping Game", "text");
    const json with = discord.last;
    Check(with["state"] == "with WrenClip" && with["name"] == "Game with WrenClip", "lines: " + with.dump());
    Check(with["assets"]["large_image"] == "https://example.com/a.png" && with["assets"]["large_text"] == "Game" && with["assets"]["small_image"] == DiscordPresence::kLogo, "pictures: " + with.dump());
    Check(with["buttons"].size() == 1 && with["buttons"][0]["label"] == "Get it" && with["buttons"][0]["url"] == DiscordPresence::kPage, "button: " + with.dump());
    p.Set(show("Ready"));
    Check(discord.Activity() == "Ready", "without a game again");
    Check(!discord.last.contains("name") && !discord.last.contains("state") && !discord.last.contains("assets") && !discord.last.contains("buttons"), "leftovers: " + discord.last.dump());
  });
  run("quick changes: only the last one is sent", [&] {
    FakeDiscord discord(base + L"0");
    DiscordPresence p("42", base, quick);
    p.Set(show("one"));
    discord.Greet();
    Check(discord.Activity() == "one", "first");
    p.Set(show("two"));
    p.Set(show("three"));
    Check(discord.Activity() == "three", "last");
    Check(discord.Activity(500).empty(), "one too many");
  });
  run("a second Discord with the next number", [&] {
    FakeDiscord discord(base + L"3");
    DiscordPresence p("42", base, quick);
    p.Set(show("one"));
    discord.Greet();
    Check(discord.Activity() == "one", "text");
  });
  run("Discord starts later", [&] {
    DiscordPresence p("42", base, quick);
    p.Set(show("one"));
    Sleep(300);
    FakeDiscord discord(base + L"0");
    discord.Greet();
    Check(discord.Activity() == "one", "text");
  });
  run("Discord restarts", [&] {
    DiscordPresence p("42", base, quick);
    p.Set(show("one"));
    {
      FakeDiscord discord(base + L"0");
      discord.Greet();
      Check(discord.Activity() == "one", "before");
    }
    FakeDiscord discord(base + L"0");
    discord.Greet();
    Check(discord.Activity() == "one", "after");
  });
  run("answers a ping, frame in two pieces", [&] {
    FakeDiscord discord(base + L"0");
    DiscordPresence p("42", base, quick);
    p.Set(show("one"));
    discord.Greet();
    discord.Activity();
    const uint32_t header[2] = {3, 7};
    discord.Raw(std::string(reinterpret_cast<const char*>(header), 6));
    Sleep(100);
    discord.Raw(std::string(reinterpret_cast<const char*>(header) + 6, 2) + R"({"a":1})");
    Frame f;
    Check(discord.Read(f) && f.op == 4 && f.body["a"] == 1, "pong");
  });
  run("switched off: disconnects, on again: connects", [&] {
    DiscordPresence p("42", base, quick);
    {
      FakeDiscord discord(base + L"0");
      p.Set(show("one"));
      discord.Greet();
      discord.Activity();
      p.Set(std::nullopt);
      Check(discord.Gone(), "still connected");
    }
    FakeDiscord discord(base + L"0");
    Check(!discord.Accept(500), "connects although switched off");
    p.Set(show("two"));
    discord.Greet();
    Check(discord.Activity() == "two", "on again");
  });
  run("refused: does not keep asking", [&] {
    DiscordPresence p("42", base, quick);
    p.Set(show("one"));
    {
      FakeDiscord discord(base + L"0");
      Frame f;
      Check(discord.Accept() && discord.Read(f), "handshake");
      discord.Write(2, R"({"code":4000,"message":"Invalid Client ID"})");
      Check(discord.Gone(), "still connected");
    }
    FakeDiscord discord(base + L"0");
    Check(!discord.Accept(700), "asked again too soon");
    Check(discord.Accept(), "never again");
  });
  run("nonsense from the pipe", [&] {
    DiscordPresence p("42", base, quick);
    p.Set(show("one"));
    {
      FakeDiscord discord(base + L"0");
      discord.Greet();
      discord.Activity();
      discord.Write(1, "no json");
      discord.Write(1, R"([1,2])");
      discord.Write(1, R"({"evt":5})");
      discord.Write(1, R"({"evt":"ERROR","data":[]})");
      discord.Write(1, "", 0xFFFFFFF0u);
      Check(discord.Gone(), "accepts any length");
    }
    FakeDiscord discord(base + L"0");
    discord.Greet();
  });
  run("ends at once, with and without Discord", [&] {
    const auto start = GetTickCount64();
    {
      DiscordPresence p("42", base);
      p.Set(show("one"));
      Sleep(50);
    }
    {
      FakeDiscord discord(base + L"0");
      DiscordPresence p("42", base);
      p.Set(show("one"));
      Check(discord.Accept(), "no connection");  // never answers
    }
    { DiscordPresence unused("42", base); }
    Check(GetTickCount64() - start < 1000, "took too long");
  });

  Print(failed ? std::format("Discord test: {} of {} FAILED", failed, number) : std::format("Discord test: all {} cases ok", number));
  return failed ? 1 : 0;
}

} // namespace wrenclip
