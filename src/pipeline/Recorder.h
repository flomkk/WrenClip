// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <array>
#include <atomic>
#include <mutex>
#include <filesystem>
#include <string>
#include <vector>

#include "output/Muxer.h"
#include "pipeline/CaptureSession.h"

namespace wrenclip {

// Manual recording: attaches to a running CaptureSession and writes its
// packets (from the next keyframe on) into a file.
class Recorder {
 public:
  Recorder() = default;
  ~Recorder() { Stop(); }
  Recorder(const Recorder&) = delete;
  Recorder& operator=(const Recorder&) = delete;

  void Start(CaptureSession& session, const std::filesystem::path& file);
  // Finalizes the file; throws on write errors. Returns the path.
  std::filesystem::path Stop();

  bool Active() const { return session_ != nullptr; }
  // write error on the encoder thread (e.g. disk full) → App polls periodically.
  bool Failed() const { return failed_; }
  std::string FailureReason() const;
  int64_t BytesWritten() const { return muxer_.BytesWritten(); }
  double DurationSec() const;

 private:
  void OnPacket(const AVPacket* pkt);

  CaptureSession* session_ = nullptr;
  int sinkId_ = 0;
  Muxer muxer_;
  std::vector<AVRational> tb_;
  std::atomic<int64_t> startPts_{AV_NOPTS_VALUE};  // video timebase, shared zero point
  std::atomic<int64_t> lastVideoPts_{0};
  // when stopping with lagging audio: cut off the video here, still take the audio up to there
  std::atomic<int64_t> stopPts_{AV_NOPTS_VALUE};  // video timebase
  std::array<std::atomic<int64_t>, kMaxAudioTracks + 2> streamEnd_{};  // video, mix, tracks
  void AwaitLaggingAudio();
  std::atomic<bool> failed_{false};
  mutable std::mutex errMutex_;
  std::string error_;
};

} // namespace wrenclip
