// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <filesystem>
#include <memory>
#include <string>
#include <thread>
#include <vector>

#include "app/Toast.h"
#include "config/Config.h"

namespace wrenclip {

// an update notification not yet shown
struct UpdateNotice {
  ToastKind kind = ToastKind::Update;
  std::wstring title, text;
  std::vector<std::pair<std::string, std::string>> notified;  // entries for "notified" in the saved state
};

// Update and security check according to docs/UPDATES.md. A background thread checks and writes the state to the database; everything
// else runs on the UI thread and only reads this file – also when it comes from WrenClipEncoder.exe --check-updates.
class Updates {
 public:
  Updates() = default;
  ~Updates() { Stop(); }
  Updates(const Updates&) = delete;
  Updates& operator=(const Updates&) = delete;

  void Start(const UpdatesConfig& config);
  void UpdateConfig(const UpdatesConfig& config);
  void Stop();

  // applies the saved state if it or the settings have changed
  void Poll();
  bool CpuPaused() const { return paused_; }
  const std::vector<UpdateNotice>& Pending() const { return pending_; }
  void MarkNotified(const UpdateNotice& notice);

 private:
  struct Shared;
  std::shared_ptr<Shared> shared_;
  std::thread thread_;
  UpdatesConfig config_;
  std::string read_;
  bool stale_ = true;
  bool paused_ = false;
  std::vector<UpdateNotice> pending_;
};

// WrenClipEncoder.exe --check-updates [security]: checks immediately (optionally only security updates); 0 = checked, 1 = no connection
int RunCheckUpdates(bool securityOnly = false);
// WrenClipEncoder.exe --test-updates: what is reported with pause and security updates
int RunUpdatesSelfTest();
// every kind of notification with sample text, for the test image and the "Testing" page
std::vector<Toast::Card> SampleNotices();
// "Testing" page: a beta update instead of one of the ToastKinds
inline constexpr int kBetaSample = 100;
Toast::Card BetaSample();
// WrenClipEncoder.exe --toast-still: test image of all update notifications
int RunToastStill(const std::wstring& outFile, const std::wstring& picture, const std::wstring& season);

} // namespace wrenclip
