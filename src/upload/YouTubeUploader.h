// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <windows.h>

#include <atomic>
#include <cstdint>
#include <filesystem>
#include <functional>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

#include "config/Config.h"
#include "output/FileNamer.h"

namespace wrenclip {

struct UploadJob {
  std::string id;           // internal ID
  std::string file;         // UTF-8 path
  std::string title, description, privacy;
  std::vector<std::string> tags;
  int categoryId = 20;
  bool deleteAfter = false;
  std::string sessionUri;   // YouTube upload session (valid about 1 week) → resume
  std::string state = "pending";  // pending | uploading | done | failed
  uint64_t bytesSent = 0, total = 0;
  std::string videoId, error;
  int attempts = 0;
  int64_t nextTry = 0;      // Unix time
};

// Background uploader with a persistent queue (in the database).
// - Resumable upload (Google protocol): if the connection drops, it continues at the last confirmed
//   byte, even after a restart of WrenClip or Windows.
// - Retry with exponential backoff; quota errors → again later
// - Thread in background mode (low CPU/I/O priority) + optional bandwidth limit
class YouTubeUploader {
 public:
  struct Notice {
    std::wstring title, text;
    bool isError;
  };
  using NoticeFn = std::function<void(const Notice&)>;

  YouTubeUploader() = default;
  ~YouTubeUploader() { Stop(); }
  YouTubeUploader(const YouTubeUploader&) = delete;
  YouTubeUploader& operator=(const YouTubeUploader&) = delete;

  void Start(NoticeFn onNotice);
  void Stop();
  void UpdateConfig(const YouTubeConfig& cfg);  // thread-safe

  // Add a file to the queue (title etc. from the config).
  void Enqueue(const std::filesystem::path& file, const NameContext& name, bool deleteAfter);

  // Short status for the tooltip, e.g. "Upload 42% (1 more)"; empty when nothing is pending.
  std::wstring StatusText() const;

 private:
  void Run();
  void Process(UploadJob& job);
  void Load();
  void SaveLocked() const;
  void Keep(const UploadJob& job);  // take over the state of a running job and save it

  mutable std::mutex mutex_;
  std::vector<UploadJob> jobs_;
  YouTubeConfig cfg_;
  NoticeFn onNotice_;
  HANDLE wake_ = nullptr;
  HANDLE stop_ = nullptr;
  std::thread thread_;
  std::atomic<int> activePercent_{-1};
};

} // namespace wrenclip
