// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "audio/AudioProcessor.h"

#include <algorithm>
#include <cmath>

namespace wrenclip {

namespace {
constexpr int kRate = 48000;
constexpr int64_t kHistory = kRate;        // 1 s: enough for -300 … +300 ms including a block
constexpr size_t kBlock = kRate / 100;     // 10 ms
constexpr int kHold = kRate / 5;           // 200 ms
constexpr int kFade = kRate / 100;         // 10 ms
constexpr float kGateAttack = 1.0f / (kRate * 0.005f);
constexpr float kGateRelease = 1.0f / (kRate * 0.150f);
constexpr float kRamp = 1.0f / (kRate * 0.020f);
constexpr float kSpeechLevel = 0.0056234f;     // -45 dBFS: without the gate this counts as speaking, with loud background noise only more does
constexpr float kSpeechLevelMax = 0.1f;        // -20 dBFS: the threshold rises at most this far
constexpr float kAboveNoise = 3.1622777f;      // speech is at least 10 dB louder than the noise
constexpr int kNoiseSlotBlocks = 50;           // 0.5 s per bin
const float kEnvRelease = std::exp(-1.0f / (kRate * 0.5f));

float Approach(float value, float target, float step) {
  return value < target ? std::min(target, value + step) : std::max(target, value - step);
}
} // namespace

AudioProcessor::AudioProcessor(const AudioSourceConfig& cfg) : input_(cfg.kind == "input") {
  history_.assign(static_cast<size_t>(kHistory) * 2, 0.0f);
  voice_.assign(static_cast<size_t>(kHistory), 0);
  pending_ = Read(cfg);
  // at the start at the target values without a ramp
  offset_ = oldOffset_ = pending_.offset;
  gain_ = gainTarget_ = pending_.muted ? 0.0f : pending_.gain;
  mono_ = pending_.mono ? 1.0f : 0.0f;
  duck_ = pending_.duck ? 1.0f : 0.0f;
  gate_ = pending_.gateLevel > 0 ? 0.0f : 1.0f;
}

AudioProcessor::Params AudioProcessor::Read(const AudioSourceConfig& cfg) const {
  Params p;
  p.gain = static_cast<float>(std::pow(10.0, std::clamp(cfg.gainDb, -30, 12) / 20.0));
  p.gateLevel = input_ && cfg.gateDb > -60 ? static_cast<float>(std::pow(10.0, std::min(cfg.gateDb, -20) / 20.0)) : 0.0f;
  p.muted = cfg.muted;
  p.mono = input_ && cfg.mono;
  p.duck = !input_ && cfg.duck;
  p.offset = static_cast<int64_t>(std::clamp(cfg.offsetMs, -300, 300)) * (kRate / 1000);
  return p;
}

void AudioProcessor::SetParams(const AudioSourceConfig& cfg) {
  const Params p = Read(cfg);
  std::lock_guard lock(mutex_);
  pending_ = p;
}

// gate on the raw device level (before volume), then into the ring
void AudioProcessor::Store(float l, float r) {
  Params& p = pending_;  // the caller works with the state of the block
  const float level = std::max(std::fabs(l), std::fabs(r));
  bool speech = false;
  if (input_) {
    if (p.gateLevel > 0 && level >= p.gateLevel) gateHold_ = kHold;
    const bool open = p.gateLevel <= 0 || gateHold_ > 0;
    gate_ = Approach(gate_, open ? 1.0f : 0.0f, open ? kGateAttack : kGateRelease);
    if (p.gateLevel > 0 ? level >= p.gateLevel : noiseKnown_ && level >= speechLevel_) speechHold_ = kHold;
    speech = speechHold_ > 0;
    if (gateHold_ > 0) --gateHold_;
    if (speechHold_ > 0) --speechHold_;
    blockPeak_ = std::max(blockPeak_, level);
    if (++blockFrames_ == static_cast<int>(kBlock)) {
      TrackNoise(blockPeak_);
      blockPeak_ = 0;
      blockFrames_ = 0;
    }
  }
  const size_t at = static_cast<size_t>(in_ % kHistory);
  history_[at * 2] = l * gate_;
  history_[at * 2 + 1] = r * gate_;
  voice_[at] = speech ? 1 : 0;
  ++in_;
}

// Background noise = the quietest 10 ms block of the last 5 s: speech always has pauses in it, noise has none
void AudioProcessor::TrackNoise(float peak) {
  if (!noiseKnown_) {
    if (peak <= 0) return;  // before the first real sound Windows delivers silence, which says nothing about the microphone
    noiseKnown_ = true;
    noise_.fill(1.0f);
  }
  noise_[noiseSlot_] = std::min(noise_[noiseSlot_], peak);
  speechLevel_ = std::clamp(*std::min_element(noise_.begin(), noise_.end()) * kAboveNoise, kSpeechLevel, kSpeechLevelMax);
  if (++noiseBlocks_ < kNoiseSlotBlocks) return;
  noiseBlocks_ = 0;
  noiseSlot_ = (noiseSlot_ + 1) % noise_.size();
  noise_[noiseSlot_] = 1.0f;
}

float AudioProcessor::Stored(int64_t index, int channel) const {
  if (index < 0 || index >= in_ || index < in_ - kHistory) return 0.0f;
  return history_[static_cast<size_t>(index % kHistory) * 2 + channel];
}

void AudioProcessor::Process(const float* data, size_t frames, const Emit& emit) {
  for (size_t done = 0; done < frames;) {
    const size_t n = std::min(kBlock, frames - done);
    std::unique_lock lock(mutex_);  // only while the block is being computed, not while passing it on
    const Params p = pending_;
    for (size_t i = done; i < done + n; ++i) Store(data ? data[i * 2] : 0.0f, data ? data[i * 2 + 1] : 0.0f);
    done += n;

    if (p.offset != offset_) {
      oldOffset_ = offset_;
      offset_ = p.offset;
      fade_ = kFade;
    }
    const float target = p.muted ? 0.0f : p.gain;
    if (target != gainTarget_) {
      gainTarget_ = target;
      gainStep_ = std::fabs(target - gain_) * kRamp;
    }

    outSamples_.clear();
    outSpeech_.clear();
    const int64_t until = in_ + std::min<int64_t>(offset_, 0);
    for (; out_ < until; ++out_) {
      const int64_t index = out_ - offset_;
      float l = Stored(index, 0), r = Stored(index, 1);
      if (fade_ > 0) {
        const float old = static_cast<float>(fade_) / kFade;
        l += (Stored(out_ - oldOffset_, 0) - l) * old;
        r += (Stored(out_ - oldOffset_, 1) - r) * old;
        --fade_;
      }
      mono_ = Approach(mono_, p.mono ? 1.0f : 0.0f, kRamp);
      if (input_) {
        envL_ = std::max(std::fabs(l), envL_ * kEnvRelease);
        envR_ = std::max(std::fabs(r), envR_ * kEnvRelease);
      }
      if (mono_ > 0) {
        // (L+R), correspondingly quieter if the microphone is on both sides (otherwise +6 dB): factor 0.5 … 1
        const float sum = envL_ + envR_;
        const float m = (l + r) * (sum > 0 ? std::max(envL_, envR_) / sum : 0.5f);
        l += (m - l) * mono_;
        r += (m - r) * mono_;
      }
      gain_ = Approach(gain_, gainTarget_, gainStep_);
      outSamples_.push_back(l * gain_);
      outSamples_.push_back(r * gain_);
      const bool voiced = !p.muted && index >= 0 && index < in_ && index >= in_ - kHistory &&
                          voice_[static_cast<size_t>(index % kHistory)];
      outSpeech_.push_back(voiced ? 1 : 0);
    }
    duck_ = Approach(duck_, p.duck ? 1.0f : 0.0f, kRamp * static_cast<float>(n));
    lock.unlock();
    if (!outSpeech_.empty()) emit({outSamples_.data(), outSpeech_.data(), outSpeech_.size(), duck_});
  }
}

} // namespace wrenclip
