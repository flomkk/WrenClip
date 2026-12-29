// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <windows.h>

#include <condition_variable>
#include <deque>
#include <filesystem>
#include <functional>
#include <mutex>
#include <optional>
#include <string>
#include <thread>
#include <vector>

#include "config/Config.h"
#include "output/FileNamer.h"
#include "output/StorageKeeper.h"
#include "upload/YouTubeUploader.h"

namespace wrenclip {

// Post-processing of finished files (recordings and clips), one after another in the background:
//  1. optional AV1 conversion (child process with idle priority; pauses during fullscreen games)
//  2. optional handover to the YouTube uploader
class PostProcessor {
 public:
  using NoticeFn = YouTubeUploader::NoticeFn;

  PostProcessor() = default;
  ~PostProcessor() { Stop(); }
  PostProcessor(const PostProcessor&) = delete;
  PostProcessor& operator=(const PostProcessor&) = delete;

  void Start(YouTubeUploader& uploader, StorageKeeper& storage, NoticeFn onNotice);
  void Stop();
  void UpdateConfig(const Config& cfg);

  void Submit(const std::filesystem::path& file, const NameContext& name, bool transcodeToAv1);
  std::vector<std::filesystem::path> BusyFiles() const;  // waiting files and the one being processed
  std::wstring StatusText() const;  // e.g. "Converting to AV1"

 private:
  struct Job {
    std::filesystem::path file;
    NameContext name;
    bool av1;
    int tries = 0;  // started this many times without finishing (crash)
  };
  void Run();
  bool TranscodeAv1(const std::filesystem::path& file);  // false = aborted/failed
  bool StopRequested() const;
  void LoadPending();  // take over jobs left open at the last exit
  void SavePendingLocked();  // after every change, so that even a crash loses no job

  YouTubeUploader* uploader_ = nullptr;
  StorageKeeper* storage_ = nullptr;
  NoticeFn onNotice_;
  mutable std::mutex mutex_;
  std::condition_variable cv_;
  std::deque<Job> jobs_;
  std::optional<Job> current_;  // being processed, no longer in jobs_
  Config cfg_;
  bool stop_ = false;
  bool transcoding_ = false;
  std::thread thread_;
};

// true if a fullscreen program (game, presentation) is currently running
bool FullscreenAppRunning();

} // namespace wrenclip
