// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <atomic>
#include <functional>
#include <memory>
#include <mutex>
#include <string>
#include <vector>

#include "audio/AudioProcessor.h"
#include "audio/AudioTrack.h"
#include "audio/WasapiSource.h"
#include "config/Config.h"

namespace wrenclip {

// All audio sources including processing and tracks; used by the capture session and by --audio-test.
// Every configured device gets its own WASAPI source. Sources with the same track number are mixed into one
// track, different numbers give separate tracks in ascending order. Unused numbers
// are dropped. With mixTrack a track with all sources is added in front; then one source feeds several tracks.
class AudioPipeline {
 public:
  // Opens the track (AAC or PCM). false = this track is not needed.
  using OpenTrack = std::function<bool(AudioTrack& track, int inputs, const std::string& title, bool mix)>;
  using ErrorFn = std::function<void(const std::string&)>;  // from audio threads

  AudioPipeline() = default;
  ~AudioPipeline() { Stop(); }
  AudioPipeline(const AudioPipeline&) = delete;
  AudioPipeline& operator=(const AudioPipeline&) = delete;

  void Start(const AudioConfig& cfg, int64_t originQpc, const OpenTrack& open, ErrorFn onError);
  void Stop();  // stop sources, encode the rest
  // Apply live values of the running sources (matched by kind, device, program, track, not by
  // position). Returns the number of changed sources.
  int Update(const AudioConfig& cfg);
  // track names in the order of the opened tracks, according to the latest names
  std::vector<std::string> Titles() const;
  // largest lag of a track due to negative offset (thread-safe)
  int LagMs() const { return lagMs_; }

 private:
  struct Source {
    AudioSourceConfig cfg;
    std::string deviceName;  // device/program name if no own one is given
    std::unique_ptr<AudioProcessor> processor;
    std::unique_ptr<WasapiSource> wasapi;
  };
  std::string TitleOf(const std::vector<size_t>& members, bool mix) const;
  void UpdateLag();

  std::vector<std::unique_ptr<Source>> sources_;
  std::vector<std::unique_ptr<AudioTrack>> tracks_;
  struct TrackInfo {
    std::vector<size_t> members;
    bool mix;
  };
  std::vector<TrackInfo> layout_;
  std::atomic<int> lagMs_{0};
};

} // namespace wrenclip
