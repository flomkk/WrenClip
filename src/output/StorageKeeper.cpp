// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "output/StorageKeeper.h"

#include <windows.h>

#include <algorithm>

namespace wrenclip {

void StorageKeeper::Start(StorageLimit::BusyFn busy, DeletedFn onDeleted) {
  Stop();
  busy_ = std::move(busy);
  onDeleted_ = std::move(onDeleted);
  stop_ = false;
  thread_ = std::thread([this] { Run(); });
}

void StorageKeeper::Stop() {
  {
    std::lock_guard lock(mutex_);
    stop_ = true;
  }
  cv_.notify_all();
  if (thread_.joinable()) thread_.join();
}

void StorageKeeper::UpdateConfig(const Config& cfg) {
  {
    std::lock_guard lock(mutex_);
    const uint64_t bytes = cfg.output.limitStorage ? static_cast<uint64_t>(cfg.output.maxStorageGB) << 30 : 0;
    const auto folder = cfg.OutputFolder();
    if (bytes == bytes_ && folder == folder_) return;
    bytes_ = bytes;
    folder_ = folder;
    check_ = bytes != 0;
  }
  cv_.notify_all();
}

void StorageKeeper::Check() {
  {
    std::lock_guard lock(mutex_);
    check_ = bytes_ != 0;
  }
  cv_.notify_all();
}

StorageLimit::Result StorageKeeper::Enforce(uint64_t needed) {
  uint64_t bytes;
  std::filesystem::path folder;
  {
    std::lock_guard lock(mutex_);
    bytes = bytes_;
    folder = folder_;
  }
  if (!bytes) return {};
  return limit_.Enforce(folder, bytes, needed, busy_ ? busy_() : std::vector<std::filesystem::path>{});
}

StorageLimit::Result StorageKeeper::MakeRoom(uint64_t bytes) { return Enforce(std::max<uint64_t>(bytes, 1)); }

StorageLimit::Result StorageKeeper::ClipSaved(const std::filesystem::path& file) {
  limit_.Register(file);
  return Enforce(0);
}

void StorageKeeper::Run() {
  SetThreadPriority(GetCurrentThread(), THREAD_MODE_BACKGROUND_BEGIN);
  std::unique_lock lock(mutex_);
  for (;;) {
    cv_.wait(lock, [this] { return stop_ || check_; });
    if (stop_) return;
    check_ = false;
    lock.unlock();
    const auto result = Enforce(0);
    if (result.deleted > 0 && onDeleted_) onDeleted_(result.deleted);
    lock.lock();
  }
}

} // namespace wrenclip
