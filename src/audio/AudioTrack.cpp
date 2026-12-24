// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "audio/AudioTrack.h"

#include <algorithm>

#include "util/Lang.h"
#include "util/Log.h"

namespace wrenclip {

namespace {
constexpr int kChannels = 2;
// Protection in case a source hangs: more than 2 s of lead are discarded.
constexpr int64_t kMaxBufferedSamples = 48000 * 2;
constexpr int kPcmFrames = 480;
// lowering by 12 dB: 80 ms down, 500 ms back
constexpr float kDucked = 0.251189f;
constexpr float kDuckAttack = (1.0f - kDucked) / (48000 * 0.08f);
constexpr float kDuckRelease = (1.0f - kDucked) / (48000 * 0.5f);
} // namespace

AudioTrack::~AudioTrack() = default;

void AudioTrack::Reset(int inputs, bool mix) {
  pos_.assign(static_cast<size_t>(inputs), 0);
  fed_.assign(static_cast<size_t>(inputs), 0);
  base_ = 0;
  mix_.clear();
  ducked_.clear();
  speech_.clear();
  duckMix_ = mix;
  duckGain_ = 1.0f;
}

void AudioTrack::OpenPcm(int inputs, PcmCallback onPcm, bool mix) {
  std::lock_guard lock(mutex_);
  onPcm_ = std::move(onPcm);
  Reset(inputs, mix);
}

void AudioTrack::Open(int bitrateKbps, int inputs, std::string title, PacketCallback onPacket, bool mix) {
  std::lock_guard lock(mutex_);
  title_ = std::move(title);
  onPacket_ = std::move(onPacket);
  Reset(inputs, mix);

  // FFmpeg's own AAC encoder: LGPL, good quality from ~128 kbit/s, low CPU load.
  const AVCodec* codec = avcodec_find_encoder(AV_CODEC_ID_AAC);
  if (!codec) throw std::runtime_error(Tr("AAC-Encoder fehlt in FFmpeg"));
  ctx_.reset(avcodec_alloc_context3(codec));
  AVCodecContext* c = ctx_.get();
  c->sample_rate = 48000;
  c->sample_fmt = AV_SAMPLE_FMT_FLTP;
  c->bit_rate = static_cast<int64_t>(bitrateKbps) * 1000;
  c->time_base = {1, 48000};
  av_channel_layout_default(&c->ch_layout, kChannels);
  c->flags |= AV_CODEC_FLAG_GLOBAL_HEADER;
  AvCheck(avcodec_open2(c, codec, nullptr), "AAC-Encoder öffnen");

  frame_ = MakeFrame();
  frame_->format = AV_SAMPLE_FMT_FLTP;
  frame_->nb_samples = c->frame_size;  // 1024
  frame_->sample_rate = 48000;
  av_channel_layout_copy(&frame_->ch_layout, &c->ch_layout);
  AvCheck(av_frame_get_buffer(frame_.get(), 0), "Audio-Frame anlegen");
  packet_ = MakePacket();
}

void AudioTrack::Write(int input, const float* data, size_t frames, const uint8_t* speech, float duckShare) {
  std::lock_guard lock(mutex_);
  if ((!ctx_ && !onPcm_) || input < 0 || static_cast<size_t>(input) >= pos_.size()) return;
  int64_t& pos = pos_[static_cast<size_t>(input)];
  int64_t& fed = fed_[static_cast<size_t>(input)];
  int64_t start = fed;
  const int64_t end = start + static_cast<int64_t>(frames);
  fed = end;
  if (end <= pos) return;  // source was advanced: this section already counts as silence

  // if this source is too far ahead of the others (one hangs), discard the oldest part
  for (auto& p : pos_) p = std::max(p, end - kMaxBufferedSamples);
  if (start < pos) {
    if (data) data += static_cast<size_t>(pos - start) * kChannels;
    if (speech) speech += pos - start;
    start = pos;
  }

  const size_t needed = static_cast<size_t>(end - base_) * kChannels;
  if (mix_.size() < needed) mix_.resize(needed, 0.0f);
  if (duckMix_) {
    if (ducked_.size() < needed) ducked_.resize(needed, 0.0f);
    if (speech_.size() < needed / kChannels) speech_.resize(needed / kChannels, 0);
  }
  if (data && start >= base_) {
    const size_t at = static_cast<size_t>(start - base_) * kChannels;
    const size_t n = static_cast<size_t>(end - start) * kChannels;
    const float share = duckMix_ ? duckShare : 0.0f;
    for (size_t i = 0; i < n; ++i) mix_[at + i] += data[i] * (1.0f - share);  // mix (sum)
    if (share > 0)
      for (size_t i = 0; i < n; ++i) ducked_[at + i] += data[i] * share;
    if (duckMix_ && speech)
      for (size_t i = 0; i < n / kChannels; ++i) speech_[at / kChannels + i] |= speech[i];
  }
  pos = end;
  EncodeAvailable(false);
}

void AudioTrack::Render(int n) {
  const size_t count = static_cast<size_t>(n) * kChannels;
  out_.resize(count);
  for (size_t i = 0; i < count; ++i) out_[i] = mix_[i];
  if (duckMix_) {
    ducked_.resize(std::max(ducked_.size(), count), 0.0f);
    speech_.resize(std::max(speech_.size(), static_cast<size_t>(n)), 0);
    for (int i = 0; i < n; ++i) {
      duckGain_ = speech_[i] ? std::max(kDucked, duckGain_ - kDuckAttack) : std::min(1.0f, duckGain_ + kDuckRelease);
      out_[i * 2] += ducked_[i * 2] * duckGain_;
      out_[i * 2 + 1] += ducked_[i * 2 + 1] * duckGain_;
    }
    ducked_.erase(ducked_.begin(), ducked_.begin() + static_cast<ptrdiff_t>(count));
    speech_.erase(speech_.begin(), speech_.begin() + n);
  }
  // limit clipping when mixing
  for (float& v : out_) v = std::clamp(v, -1.0f, 1.0f);
  mix_.erase(mix_.begin(), mix_.begin() + static_cast<ptrdiff_t>(count));
  base_ += n;
}

void AudioTrack::EncodeAvailable(bool flush) {
  const int frameSize = ctx_ ? ctx_->frame_size : kPcmFrames;
  // everything ALL sources have already delivered can be encoded
  int64_t ready = *std::min_element(pos_.begin(), pos_.end());
  if (base_ > ready) base_ = ready;
  // if Write() advanced a hanging source, samples are missing there → fill with silence
  const size_t needed = static_cast<size_t>(ready - base_) * kChannels;
  if (mix_.size() < needed) mix_.resize(needed, 0.0f);

  auto drain = [this] {
    while (avcodec_receive_packet(ctx_.get(), packet_.get()) == 0) {
      onPacket_(packet_.get());
      av_packet_unref(packet_.get());
    }
  };

  while (ready - base_ >= frameSize || (flush && ready > base_)) {
    const int n = static_cast<int>(std::min<int64_t>(frameSize, ready - base_));
    const int64_t pts = base_;
    if (!ctx_) {
      Render(n);
      onPcm_(out_.data(), static_cast<size_t>(n));
      continue;
    }
    AvCheck(av_frame_make_writable(frame_.get()), "av_frame_make_writable");
    Render(n);
    auto* l = reinterpret_cast<float*>(frame_->data[0]);
    auto* r = reinterpret_cast<float*>(frame_->data[1]);
    for (int i = 0; i < frameSize; ++i) {  // interleaved → planar
      l[i] = i < n ? out_[i * 2] : 0.0f;
      r[i] = i < n ? out_[i * 2 + 1] : 0.0f;
    }
    frame_->pts = pts;
    AvCheck(avcodec_send_frame(ctx_.get(), frame_.get()), "AAC kodieren");
    drain();
  }
  if (flush && ctx_) {
    avcodec_send_frame(ctx_.get(), nullptr);
    drain();
  }
}

void AudioTrack::Flush() {
  std::lock_guard lock(mutex_);
  if (!ctx_ && !onPcm_) return;
  try {
    EncodeAvailable(true);
  } catch (const std::exception& e) {
    log::Warn("Audio flush ({}): {}", title_, e.what());
  }
}

} // namespace wrenclip
