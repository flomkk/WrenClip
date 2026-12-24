// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <cstdint>
#include <functional>
#include <mutex>
#include <string>
#include <vector>

#include "encode/FFmpeg.h"

namespace wrenclip {

// An audio track in the output file: mixes one or more sources (sample-accurate on the
// common time axis) and encodes them as AAC (48 kHz, stereo).
// Packets: timebase 1/48000, sample 0 = session start.
class AudioTrack {
 public:
  using PacketCallback = std::function<void(AVPacket*)>;

  AudioTrack() = default;
  ~AudioTrack();
  AudioTrack(const AudioTrack&) = delete;
  AudioTrack& operator=(const AudioTrack&) = delete;

  using PcmCallback = std::function<void(const float* interleavedStereo, size_t frames)>;

  // mix = track with all sources: only here is there ducking
  void Open(int bitrateKbps, int inputs, std::string title, PacketCallback onPacket, bool mix = false);
  // without an encoder: the mixed signal as PCM (--audio-test, tests)
  void OpenPcm(int inputs, PcmCallback onPcm, bool mix = false);
  // Thread-safe. data == nullptr → silence. Every source delivers a gapless stream.
  // speech: per sample 1 if this source is speaking; duckShare: share that then gets quieter in the mix.
  void Write(int input, const float* interleavedStereo, size_t frames, const uint8_t* speech = nullptr, float duckShare = 0.0f);
  void Flush();  // encode the rest (at the end of the session)

  const AVCodecContext* Context() const { return ctx_.get(); }
  AVRational TimeBase() const { return {1, 48000}; }
  const std::string& Title() const { return title_; }

 private:
  void EncodeAvailable(bool flush);
  void Reset(int inputs, bool mix);
  void Render(int frames);  // the next samples mixed into out_

  std::mutex mutex_;
  AvCodecCtxPtr ctx_;
  AvFramePtr frame_;
  AvPacketPtr packet_;
  PacketCallback onPacket_;
  PcmCallback onPcm_;
  std::string title_;
  bool duckMix_ = false;
  std::vector<float> ducked_;    // like mix_: what gets ducked
  std::vector<uint8_t> speech_;  // per sample: someone is speaking
  float duckGain_ = 1.0f;
  std::vector<float> out_;
  std::vector<float> mix_;      // interleaved, from sample base_
  int64_t base_ = 0;            // sample index of mix_[0]
  std::vector<int64_t> pos_;    // per source: next sample
  std::vector<int64_t> fed_;    // per source: delivered so far; smaller than pos_ if the source was advanced
};

} // namespace wrenclip
