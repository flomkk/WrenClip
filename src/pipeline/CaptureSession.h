// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <windows.h>

#include <atomic>
#include <condition_variable>
#include <deque>
#include <functional>
#include <memory>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

#include "audio/AudioPipeline.h"
#include "capture/CaptureTarget.h"
#include "capture/ColorConverter.h"
#include "capture/GpuDevice.h"
#include "capture/WgcCapture.h"
#include "config/Config.h"
#include "encode/VideoEncoder.h"
#include "output/Screenshot.h"
#include "util/Picture.h"

namespace wrenclip {

struct StreamInfo {
  const AVCodecParameters* params;  // valid as long as the session runs
  AVRational timeBase;
  std::string title;                // track name in the file: "Video" or the device names of the audio track
};

// A running capture→encoder pipeline. Recording (recorder) and Replay buffer attach
// as "sinks" to the same packet stream – so encoding happens only ONCE, no matter
// how many outputs are active.
class CaptureSession {
 public:
  // Packets: stream_index = index in Streams(), timestamps in their timeBase.
  using PacketSink = std::function<void(const AVPacket*)>;
  struct Callbacks {
    std::function<void(const std::string&)> onError;  // from any thread
    std::function<void()> onSourceClosed;             // window closed or similar
  };

  CaptureSession() = default;
  ~CaptureSession() { Stop(); }
  CaptureSession(const CaptureSession&) = delete;
  CaptureSession& operator=(const CaptureSession&) = delete;

  // Throws std::runtime_error / winrt::hresult_error with an understandable message.
  void Start(const Config& cfg, Callbacks cb);
  void Stop();
  bool Running() const { return running_; }

  // needKeyframe: the sink only receives packets from the next keyframe on; the encoder is
  // told to produce one right away. Returns an ID for RemoveSink.
  int AddSink(PacketSink sink, bool needKeyframe);
  void RemoveSink(int id);
  // Forces a keyframe right away. Returns the timestamp (video timebase) of this moment; the
  // keyframe follows as the next frame, its packet about 100 ms later depending on the encoder.
  int64_t RequestKeyframe();

  const std::vector<StreamInfo>& Streams() const { return streams_; }
  // Apply live values of the audio sources without a restart (UI thread). true = something changed; the track names
  // in Streams() are then new as well.
  bool UpdateAudio(const AudioConfig& cfg);
  // this is how far the audio can lag behind the video (negative offset), 0 = normal
  int AudioLagMs() const { return audio_.LagMs(); }
  const VideoEncoder& Video() const { return encoder_; }
  const std::wstring& SourceName() const { return target_.name; }
  // program name for window capture (without ".exe"); empty for monitor capture
  const std::wstring& Program() const { return target_.program; }
  const CaptureTarget& Target() const { return target_; }  // fallback/hdr at start
  bool CapturesWindow() const { return target_.window != nullptr; }
  HWND Window() const { return target_.window; }
  std::string Description() const;

  // Small still image (at most 320 × 180) for the notifications, from the last frame of the running capture.
  // Both only on the UI thread and without waiting: Request starts the downscaling on the GPU (if there is no frame yet,
  // Take catches up on that), Take returns true as soon as it is there. Keep calling until then.
  // Never throw: the picture is decoration and must not disturb any recording or clip.
  void RequestPicture() noexcept;
  bool TakePicture(Picture& out) noexcept;
  bool PicturePending() const { return running_ && pictureState_ != PictureState::None; }

  // Screenshot in full source resolution (HDR already mapped to SDR) from the next frame; if none comes
  // (still picture), the target is captured once separately. Returns immediately, the encoder never waits.
  // done runs exactly once on a worker thread (without a running session immediately in the caller), error empty = success.
  // done must not wait for the UI thread (no SendMessage) and must not end the session: Stop() waits for done.
  void RequestScreenshot(ScreenshotDone done);

  // running counters for the statistics overlay (thread-safe, accumulated since session start)
  uint64_t FramesCaptured() const { return capture_.FramesDelivered(); }
  // for the performance recording (kMsgPerformance)
  struct Counters {
    uint64_t late, queueDrops, writeDrops, submitted, submitUs;
  };
  Counters Totals() const { return {totalLate_, totalQueueDrops_, totalWriteDrops_, totalSubmitted_, totalSubmitUs_}; }
  uint64_t FramesLost() const { return totalLate_ + totalQueueDrops_ + totalWriteDrops_; }

 private:
  void StartImpl(const Config& cfg, Callbacks cb);
  void SetupAudio(const AudioConfig& cfg);
  void Cleanup();
  void EncodeLoop();
  void SubmitLoop();
  void WriterLoop();
  void DeliverToSinks(const AVPacket* pkt);
  void LogStats(bool final);
  void ReportError(const std::string& msg);
  void Dispatch(const AVPacket* pkt);
  void OnCapturedFrame(const CapturedFrame& f);
  void ScreenshotLoop();
  void TakeScreenshot(const ScreenshotDone& done);
  void StopScreenshots();

  std::mutex shotMutex_;  // order: after the GPU lock, never the other way around
  std::condition_variable shotCv_;
  std::deque<ScreenshotDone> shotQueue_;
  std::thread shotThread_;
  winrt::com_ptr<ID3D11Texture2D> shotStaging_;
  std::atomic<bool> shotWanted_{false}, shotStop_{false};
  bool shotOpen_ = false;  // requests are accepted
  bool captureCursor_ = true;

  Callbacks cb_;
  CaptureTarget target_;
  GpuDevice gpu_;
  WgcCapture capture_;
  ColorConverter converter_;
  VideoEncoder encoder_;
  winrt::com_ptr<ID3D11Texture2D> latest_;  // last frame as NV12 (in output size)
  std::atomic<bool> haveFrame_{false};

  void BlitPicture();
  bool ReadPicture(Picture& out);
  ColorConverter pictureConverter_;
  winrt::com_ptr<ID3D11Texture2D> pictureNv12_, pictureStaging_;  // only created at the first still image
  enum class PictureState { None, Wanted, Copying } pictureState_ = PictureState::None;

  AVCodecParameters* videoParams_ = nullptr;
  std::vector<AVCodecParameters*> audioParams_;
  AudioPipeline audio_;
  // shared time zero (QPC) for video frame 0 and audio sample 0 → A/V sync
  int64_t originQpc_ = 0;
  std::vector<StreamInfo> streams_;

  struct Sink {
    int id;
    PacketSink fn;
    bool waitingForKey;
  };
  std::mutex sinkMutex_;
  std::vector<Sink> sinks_;
  int nextSinkId_ = 1;
  std::atomic<bool> forceKeyframe_{false};

  // Queue clock thread → encoder thread. 8 frames ≈ 130 ms at 60 fps; the frames
  // are in VRAM (about 3 MB each at 1080p), not in RAM.
  static constexpr size_t kMaxQueuedFrames = 8;
  std::mutex queueMutex_;
  std::condition_variable queueCv_;
  std::deque<AvFramePtr> queue_;
  bool queueClosed_ = false;
  std::atomic<bool> errorReported_{false};

  // Queue encoder/audio → writer thread. File I/O (recording, Replay ring file) must never
  // hold up the encoder – a briefly stuck disk (virus scanner, cloud sync, HDD)
  // would otherwise cost frames.
  std::mutex writeMutex_;
  std::condition_variable writeCv_;
  std::deque<AvPacketPtr> writeQueue_;
  size_t writeQueueBytes_ = 0;
  bool writeClosed_ = false;
  std::thread writerThread_;

  // statistics (to the log every 10 s, written by the writer thread)
  std::atomic<bool> statsDue_{false};
  uint64_t statDelivered_ = 0;
  std::atomic<uint64_t> statPrepared_{0}, statLate_{0}, statQueueDrops_{0}, statWriteDrops_{0};
  std::atomic<uint64_t> totalLate_{0}, totalQueueDrops_{0}, totalWriteDrops_{0};  // like stat*, but never reset
  std::atomic<uint64_t> totalSubmitted_{0}, totalSubmitUs_{0};
  std::atomic<uint64_t> statSubmitMaxUs_{0}, statWriteMaxUs_{0}, statWriteQueueMax_{0};

  int fps_ = 60;
  std::thread thread_, submitThread_;
  HANDLE stopEvent_ = nullptr;
  std::atomic<bool> running_{false};
};

} // namespace wrenclip
