// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <d3d11.h>
#include <winrt/base.h>

#include <functional>
#include <string>
#include <vector>

#include "capture/GpuDevice.h"
#include "config/Config.h"
#include "encode/EncoderInfo.h"
#include "encode/FFmpeg.h"

namespace wrenclip {

struct VideoEncoderSettings {
  int width = 1920, height = 1080, fps = 60;
  std::string rateControl = "vbr";  // cbr | vbr | cqp
  int bitrateKbps = 20000;
  int quality = 23;
  int keyframeIntervalSec = 2;
};

// Upper limit of the bitrate in kbit/s, mainly for constant quality (where it isn't fixed), e.g. to size the
// ring file of the Replay buffer. width/height 0 = 1920×1080 assumed.
int EstimateKbps(const VideoConfig& video, int width, int height);

// Encodes NV12 textures. Hardware encoders read the texture directly from the GPU (zero-copy);
// only the software fallback (x264) copies the image to RAM.
class VideoEncoder {
 public:
  using PacketCallback = std::function<void(AVPacket*)>;

  VideoEncoder() = default;
  ~VideoEncoder() { Close(); }
  VideoEncoder(const VideoEncoder&) = delete;
  VideoEncoder& operator=(const VideoEncoder&) = delete;

  // Tries the candidates in order, the first one that works wins.
  // Throws std::runtime_error if none works. Failed attempts go to `log`.
  void Open(const GpuDevice& gpu, const std::vector<EncoderChoice>& candidates,
            const VideoEncoderSettings& settings);
  void Close();

  // Two stages, so that a waiting encoder doesn't hold up the frame clock:
  // 1) PrepareFrame (clock thread): copies nv12 on the GPU into an encoder frame (< 0.1 ms).
  //    pts in frame units (timebase 1/fps); forceKeyframe forces an IDR frame.
  //    The caller does NOT hold a GpuLock.
  AvFramePtr PrepareFrame(ID3D11Texture2D* nv12, int64_t pts, bool forceKeyframe);
  // 2) Submit (encoder thread): passes it to the encoder; may wait until the GPU has executed
  //    the copy (several milliseconds in GPU-limited games).
  // false = encoder queue full, the frame was dropped
  bool Submit(AVFrame* frame, const PacketCallback& onPacket);
  // Output the remaining packets (at the end of a recording).
  void Flush(const PacketCallback& onPacket);

  const AVCodecContext* Context() const { return ctx_.get(); }
  const EncoderChoice& Choice() const { return choice_; }
  AVRational TimeBase() const { return {1, settings_.fps}; }
  std::string Description() const;

 private:
  bool TryOpen(const EncoderChoice& c, std::string& error);
  void SetupHwFrames(Backend b);
  void ApplyOptions(const EncoderChoice& choice, AVDictionary** opts);
  void Drain(const PacketCallback& onPacket);

  const GpuDevice* gpu_ = nullptr;
  VideoEncoderSettings settings_;
  EncoderChoice choice_{};
  AvCodecCtxPtr ctx_;
  AvBufferPtr d3dDevice_, d3dFrames_;  // FFmpeg wrapper around our D3D11 device
  AvBufferPtr qsvDevice_, qsvFrames_;  // only for Quick Sync
  AvPacketPtr packet_;
  // x264 fallback
  winrt::com_ptr<ID3D11Texture2D> staging_;
};

} // namespace wrenclip
