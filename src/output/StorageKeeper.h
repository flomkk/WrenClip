// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <condition_variable>
#include <functional>
#include <mutex>
#include <string>
#include <thread>

#include "config/Config.h"
#include "output/StorageLimit.h"

namespace wrenclip {

// Applies "Limit storage space" in the running core: before and after every clip (on the clip thread) as well as after startup,
// after changed settings and after an AV1 conversion (own thread with background priority).
class StorageKeeper {
 public:
  using DeletedFn = std::function<void(int count)>;

  explicit StorageKeeper(std::filesystem::path database) : limit_(std::move(database)) {}
  ~StorageKeeper() { Stop(); }
  StorageKeeper(const StorageKeeper&) = delete;
  StorageKeeper& operator=(const StorageKeeper&) = delete;

  // busy: files in post-processing; onDeleted: only for deletions in the background. Both from any thread.
  void Start(StorageLimit::BusyFn busy, DeletedFn onDeleted);
  void Stop();
  void UpdateConfig(const Config& cfg);
  void Check();  // check in the background

  // make room for a clip before it is written
  StorageLimit::Result MakeRoom(uint64_t bytes);
  // register the finished clip and re-check with its real size
  StorageLimit::Result ClipSaved(const std::filesystem::path& file);

  StorageLimit& List() { return limit_; }

 private:
  void Run();
  StorageLimit::Result Enforce(uint64_t needed);

  StorageLimit limit_;
  StorageLimit::BusyFn busy_;
  DeletedFn onDeleted_;
  std::mutex mutex_;
  std::condition_variable cv_;
  uint64_t bytes_ = 0;  // maximum size, 0 = off
  std::filesystem::path folder_;
  bool check_ = false, stop_ = false;
  std::thread thread_;
};

} // namespace wrenclip
