// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "app/DiscordPresence.h"

#include <algorithm>
#include <cstring>
#include <format>
#include <utility>

#include <nlohmann/json.hpp>

#include "util/Log.h"

namespace wrenclip {

using nlohmann::json;

namespace {

// frame: operation and length as 32-bit numbers, then JSON
constexpr uint32_t kHandshake = 0, kFrame = 1, kClose = 2, kPing = 3, kPong = 4;
constexpr size_t kHeader = 8;
constexpr uint32_t kMaxFrame = 256 * 1024;
constexpr DWORD kWriteTimeoutMs = 2000;

std::string Dump(const json& j) { return j.dump(-1, ' ', false, json::error_handler_t::replace); }

} // namespace

DiscordPresence::DiscordPresence(std::string applicationId, std::wstring pipe) : DiscordPresence(std::move(applicationId), std::move(pipe), Timing{}) {}

DiscordPresence::DiscordPresence(std::string applicationId, std::wstring pipe, Timing timing)
    : id_(std::move(applicationId)), pipeName_(std::move(pipe)), timing_(timing), wake_(CreateEventW(nullptr, FALSE, FALSE, nullptr)) {}

DiscordPresence::~DiscordPresence() {
  Stop();
  if (wake_) CloseHandle(wake_);
}

void DiscordPresence::Set(std::optional<Activity> activity) {
  if (id_.empty() || !wake_) return;
  {
    std::lock_guard lock(mutex_);
    if (stop_ || activity == wanted_) return;
    wanted_ = std::move(activity);
  }
  if (!thread_.joinable()) thread_ = std::thread([this] { Run(); });
  SetEvent(wake_);
}

void DiscordPresence::Stop() {
  {
    std::lock_guard lock(mutex_);
    stop_ = true;
  }
  if (!thread_.joinable()) return;
  SetEvent(wake_);
  thread_.join();
}

void DiscordPresence::Run() {
  readEvent_ = CreateEventW(nullptr, TRUE, FALSE, nullptr);
  writeEvent_ = CreateEventW(nullptr, TRUE, FALSE, nullptr);
  while (readEvent_ && writeEvent_) {
    std::optional<Activity> wanted;
    {
      std::lock_guard lock(mutex_);
      if (stop_) break;
      wanted = wanted_;
    }
    const auto now = Clock::now();
    std::optional<Clock::time_point> until;
    if (!wanted) {
      if (shown_) log::Info("Discord: shows nothing any more");
      Disconnect();  // Discord then removes the entry by itself
      nextTry_ = {};
    } else if (pipe_ == INVALID_HANDLE_VALUE) {
      if (now >= nextTry_ && !Connect()) nextTry_ = now + timing_.retry;
      if (pipe_ == INVALID_HANDLE_VALUE) until = nextTry_;
    } else if (ready_ && wanted != shown_) {
      if (now < nextSend_) {
        until = nextSend_;
      } else {
        if (SendActivity(*wanted)) {
          shown_ = wanted;
          log::Info("Discord: shows {}", wanted->game.empty() ? "the status" : wanted->game);
          nextSend_ = now + timing_.gap;
        } else {
          Disconnect();
          nextTry_ = now + timing_.retry;
        }
        continue;
      }
    }

    DWORD wait = INFINITE;
    if (until) wait = static_cast<DWORD>(std::max<int64_t>(0, std::chrono::ceil<std::chrono::milliseconds>(*until - now).count()));
    const HANDLE events[] = {wake_, readEvent_};
    const DWORD count = pipe_ == INVALID_HANDLE_VALUE ? 1 : 2;
    if (WaitForMultipleObjects(count, events, FALSE, wait) == WAIT_OBJECT_0 + 1 && !OnRead()) {
      Disconnect();
      nextTry_ = Clock::now() + (refused_ ? timing_.rejected : timing_.retry);
    }
  }
  Disconnect();
  if (readEvent_) CloseHandle(readEvent_);
  if (writeEvent_) CloseHandle(writeEvent_);
}

bool DiscordPresence::Connect() {
  // a second Discord (Canary, PTB) gets the next number
  for (int i = 0; i < 10 && pipe_ == INVALID_HANDLE_VALUE; ++i) {
    // whoever owns the pipe must not act in the name of this process
    pipe_ = CreateFileW((pipeName_ + std::to_wstring(i)).c_str(), GENERIC_READ | GENERIC_WRITE, 0, nullptr, OPEN_EXISTING,
                        FILE_FLAG_OVERLAPPED | SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION, nullptr);
  }
  if (pipe_ == INVALID_HANDLE_VALUE) return false;
  received_.clear();
  shown_.reset();
  ready_ = refused_ = false;
  if (StartRead() && Send(kHandshake, Dump({{"v", 1}, {"client_id", id_}}))) return true;
  Disconnect();
  return false;
}

void DiscordPresence::Disconnect() {
  if (pipe_ == INVALID_HANDLE_VALUE) return;
  if (std::exchange(reading_, false)) {
    DWORD bytes = 0;
    CancelIoEx(pipe_, &read_);
    GetOverlappedResult(pipe_, &read_, &bytes, TRUE);  // buffer_ belongs to Windows until then
  }
  CloseHandle(pipe_);
  pipe_ = INVALID_HANDLE_VALUE;
  if (std::exchange(ready_, false)) log::Info("Discord: disconnected");
}

bool DiscordPresence::StartRead() {
  ResetEvent(readEvent_);
  read_ = {};
  read_.hEvent = readEvent_;
  // after an immediate failure nothing is pending: waiting for it would never end
  return reading_ = ReadFile(pipe_, buffer_, sizeof(buffer_), nullptr, &read_) || GetLastError() == ERROR_IO_PENDING;
}

bool DiscordPresence::OnRead() {
  DWORD bytes = 0;
  reading_ = false;
  if (!GetOverlappedResult(pipe_, &read_, &bytes, FALSE) || bytes == 0) return false;
  received_.append(buffer_, bytes);
  while (received_.size() >= kHeader) {
    uint32_t op = 0, length = 0;
    std::memcpy(&op, received_.data(), 4);
    std::memcpy(&length, received_.data() + 4, 4);
    if (length > kMaxFrame) {
      log::Warn("Discord: unreadable answer ({} bytes announced)", length);
      return false;
    }
    if (received_.size() < kHeader + length) break;
    const std::string body = received_.substr(kHeader, length);
    received_.erase(0, kHeader + length);
    if (!OnFrame(op, body)) return false;
  }
  return StartRead();
}

// The answers contain the user's Discord name, so they are never logged.
bool DiscordPresence::OnFrame(uint32_t op, const std::string& body) {
  if (op == kPing) return Send(kPong, body);
  const json j = json::parse(body, nullptr, /*allow_exceptions=*/false);
  const auto code = [](const json& from) { return from.is_object() && from.contains("code") && from["code"].is_number_integer() ? from["code"].get<int>() : 0; };
  if (op == kClose) {
    log::Warn("Discord: connection refused (code {})", code(j));
    refused_ = true;
    return false;
  }
  if (op != kFrame || !j.is_object() || !j.contains("evt") || !j["evt"].is_string()) return true;
  const std::string event = j["evt"].get<std::string>();
  if (event == "READY" && !ready_) {
    ready_ = true;
    log::Info("Discord: connected");
  } else if (event == "ERROR") {
    log::Warn("Discord: status not accepted (code {})", j.contains("data") ? code(j["data"]) : 0);
  }
  return true;
}

bool DiscordPresence::Send(uint32_t op, const std::string& body) {
  const uint32_t header[2] = {op, static_cast<uint32_t>(body.size())};
  std::string frame(reinterpret_cast<const char*>(header), kHeader);
  frame += body;
  OVERLAPPED write{};
  write.hEvent = writeEvent_;
  ResetEvent(writeEvent_);
  if (!WriteFile(pipe_, frame.data(), static_cast<DWORD>(frame.size()), nullptr, &write) && GetLastError() != ERROR_IO_PENDING) return false;
  if (WaitForSingleObject(writeEvent_, kWriteTimeoutMs) != WAIT_OBJECT_0) CancelIoEx(pipe_, &write);
  DWORD bytes = 0;
  return GetOverlappedResult(pipe_, &write, &bytes, TRUE) && bytes == frame.size();
}

bool DiscordPresence::SendActivity(const Activity& activity) {
  json shown = {{"details", activity.text}, {"timestamps", {{"start", activity.since}}}};
  if (!activity.second.empty()) shown["state"] = activity.second;
  if (!activity.title.empty()) shown["name"] = activity.title;
  if (!activity.picture.empty()) shown["assets"] = {{"large_image", activity.picture}, {"large_text", activity.game}, {"small_image", kLogo}, {"small_text", "WrenClip"}};
  if (!activity.button.empty()) shown["buttons"] = json::array({{{"label", activity.button}, {"url", kPage}}});
  const json message = {
      {"cmd", "SET_ACTIVITY"},
      {"args", {{"pid", GetCurrentProcessId()}, {"activity", shown}}},
      {"nonce", std::to_string(++nonce_)},
  };
  return Send(kFrame, Dump(message));
}

} // namespace wrenclip
