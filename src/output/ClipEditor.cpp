// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "output/ClipEditor.h"

#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <format>
#include <deque>
#include <functional>
#include <memory>
#include <numbers>

#include "encode/FFmpeg.h"
#include "output/EditEffects.h"
#include "output/PictureFx.h"
#include "output/PictureLayers.h"
#include "output/SoundLayers.h"
#include "output/GifImage.h"
#include "output/Muxer.h"
#include "util/Lang.h"
#include "util/Log.h"

extern "C" {
#include <libswscale/swscale.h>
}

namespace wrenclip {

namespace {

constexpr int kRate = 48000;

struct FormatCloser { void operator()(AVFormatContext* c) const { avformat_close_input(&c); } };
struct SwrCloser { void operator()(SwrContext* c) const { swr_free(&c); } };
struct SwsCloser { void operator()(SwsContext* c) const { sws_freeContext(c); } };
using FormatPtr = std::unique_ptr<AVFormatContext, FormatCloser>;
using SwrPtr = std::unique_ptr<SwrContext, SwrCloser>;
using SwsPtr = std::unique_ptr<SwsContext, SwsCloser>;

FormatPtr OpenInput(const std::string& path) {
  AVFormatContext* raw = nullptr;
  AvCheck(avformat_open_input(&raw, path.c_str(), nullptr, nullptr), "Datei kann nicht geöffnet werden");
  FormatPtr in(raw);
  AvCheck(avformat_find_stream_info(raw, nullptr), "Datei kann nicht gelesen werden");
  return in;
}

double StartOf(const AVFormatContext* in) {
  return in->start_time != AV_NOPTS_VALUE ? static_cast<double>(in->start_time) / AV_TIME_BASE : 0;
}

std::string TitleOf(const AVStream* s) {
  const AVDictionaryEntry* t = av_dict_get(s->metadata, "title", nullptr, 0);
  if (!t) t = av_dict_get(s->metadata, "handler_name", nullptr, 0);
  return t ? t->value : "";
}

AVRational FrameRateOf(AVFormatContext* in, AVStream* s) {
  const AVRational rate = av_guess_frame_rate(in, s, nullptr);
  const double fps = rate.den > 0 ? av_q2d(rate) : 0;
  if (fps < 1 || fps > 480) return {60, 1};
  const double rounded = std::round(fps);
  return std::abs(fps - rounded) < 0.05 ? AVRational{static_cast<int>(rounded), 1} : rate;
}

AvCodecCtxPtr OpenAudioDecoder(const AVStream* s) {
  const AVCodec* codec = avcodec_find_decoder(s->codecpar->codec_id);
  if (!codec) return nullptr;
  AvCodecCtxPtr dec(avcodec_alloc_context3(codec));
  if (avcodec_parameters_to_context(dec.get(), s->codecpar) < 0) return nullptr;
  dec->pkt_timebase = s->time_base;
  return avcodec_open2(dec.get(), codec, nullptr) < 0 ? nullptr : std::move(dec);
}

// Converts decoded audio to float, stereo, 48 kHz (interleaved).
class StereoResampler {
 public:
  void Reset() { swr_.reset(); }
  const std::vector<float>& Convert(const AVFrame* f) {
    if (!swr_) {
      AVChannelLayout stereo = AV_CHANNEL_LAYOUT_STEREO;
      SwrContext* raw = nullptr;
      AvCheck(swr_alloc_set_opts2(&raw, &stereo, AV_SAMPLE_FMT_FLT, kRate, &f->ch_layout,
                                  static_cast<AVSampleFormat>(f->format), f->sample_rate, 0, nullptr), "Tonumwandlung");
      swr_.reset(raw);
      AvCheck(swr_init(raw), "Tonumwandlung");
    }
    const int capacity = swr_get_out_samples(swr_.get(), f->nb_samples);
    out_.resize(static_cast<size_t>(std::max(capacity, 0)) * 2);
    uint8_t* dst[] = {reinterpret_cast<uint8_t*>(out_.data())};
    const int n = swr_convert(swr_.get(), dst, capacity, const_cast<const uint8_t**>(f->extended_data), f->nb_samples);
    out_.resize(static_cast<size_t>(std::max(n, 0)) * 2);
    return out_;
  }

 private:
  SwrPtr swr_;
  std::vector<float> out_;
};

// Ratio of original time to clip time within a segment, optionally with a soft transition at the ends.
struct TimeMap {
  double length = 0, speed = 1, ramp = 0;
  double lead = 0, whole = 0;  // The ramp applies for `whole` seconds, the segment starts `lead` seconds into it

  struct Knot {
    double u, speed, out;  // second in the original, speed there, second in the finished clip
  };
  std::vector<Knot> curve;

  explicit TimeMap(const EditSegment& s) : length(s.end - s.start), speed(s.gap ? 1 : s.speed) {
    if (!s.curve.empty() && !s.gap) {
      const auto at = [&](double t) {
        const auto& c = s.curve;
        if (t <= c.front().t) return c.front().speed;
        for (size_t i = 1; i < c.size(); ++i)
          if (t < c[i].t) return c[i - 1].speed + (c[i].speed - c[i - 1].speed) * (t - c[i - 1].t) / (c[i].t - c[i - 1].t);
        return c.back().speed;
      };
      curve.push_back({0, at(s.start), 0});
      const auto add = [&](double u, double v) { curve.push_back({u, v, curve.back().out + Stretch(u - curve.back().u, curve.back().speed, v)}); };
      for (const EditSegment::Pace& p : s.curve)
        if (p.t > s.start + 1e-6 && p.t < s.end - 1e-6) add(p.t - s.start, p.speed);
      add(length, at(s.end));
      return;
    }
    if (s.ramp && !s.gap && std::abs(speed - 1) > 0.01) {
      const double from = s.rampStart >= 0 ? std::min(s.rampStart, s.start) : s.start, to = std::max(s.rampEnd, s.end);
      lead = s.start - from;
      whole = to - from;
      ramp = std::min(0.5, whole / 4);
    }
  }
  // how long it takes to pass u seconds while the speed goes evenly from a to b
  static double Stretch(double u, double a, double b) { return std::abs(b - a) < 1e-6 ? u / a : u * std::log(b / a) / (b - a); }
  size_t KnotBefore(double u) const {
    size_t i = 0;
    while (i + 2 < curve.size() && u >= curve[i + 1].u) ++i;
    return i;
  }
  bool Steady() const { return curve.empty() && ramp <= 0; }
  double SpeedAt(double u) const {
    if (!curve.empty()) {
      const Knot &a = curve[KnotBefore(u)], &b = curve[KnotBefore(u) + 1];
      return b.u > a.u ? a.speed + (b.speed - a.speed) * std::clamp((u - a.u) / (b.u - a.u), 0.0, 1.0) : a.speed;
    }
    if (ramp <= 0) return speed;
    const double edge = std::clamp(std::min(lead + u, whole - lead - u) / ramp, 0.0, 1.0);
    return 1 + (speed - 1) * edge;
  }
  double ToOutput(double u) const {
    u = std::clamp(u, 0.0, length);
    if (!curve.empty()) {
      const Knot& a = curve[KnotBefore(u)];
      return a.out + Stretch(u - a.u, a.speed, SpeedAt(u));
    }
    if (ramp <= 0) return u / speed;
    return Whole(lead + u) - Whole(lead);
  }
  // time from the start of the ramp
  double Whole(double u) const {
    const auto part = [this](double v) { return ramp / (speed - 1) * std::log(1 + (speed - 1) * v / ramp); };
    const double edge = part(ramp);
    if (u < ramp) return part(u);
    if (u <= whole - ramp) return edge + (u - ramp) / speed;
    return 2 * edge + (whole - 2 * ramp) / speed - part(whole - u);
  }
  double OutputLength() const { return ToOutput(length); }
  // Inverse of ToOutput: seconds in the original's segment for a time in the finished clip
  double ToSource(double out) const {
    out = std::clamp(out, 0.0, OutputLength());
    if (Steady()) return std::clamp(out * speed, 0.0, length);
    double low = 0, high = length;
    for (int i = 0; i < 30; ++i) {
      const double middle = (low + high) / 2;
      (ToOutput(middle) < out ? low : high) = middle;
    }
    return high;
  }
};

// Changes the speed without changing the pitch (WSOLA: overlapping pieces, placed at a similar spot).
class TempoChanger {
 public:
  explicit TempoChanger(const TimeMap& map) : map_(map), tail_(kHop * 2) {
    for (int i = 0; i < kWindow; ++i)
      window_[i] = static_cast<float>(0.5 - 0.5 * std::cos(2 * std::numbers::pi * i / kWindow));
  }

  void Push(const float* samples, size_t frames, std::vector<float>& out) {
    if (Unchanged()) {
      out.insert(out.end(), samples, samples + frames * 2);
      return;
    }
    in_.insert(in_.end(), samples, samples + frames * 2);
    Process(out);
  }
  void Finish(std::vector<float>& out) {
    if (Unchanged()) return;
    in_.resize(in_.size() + (kWindow + 2 * kSearch) * 2, 0.0f);
    Process(out);
  }

 private:
  static constexpr int kHop = 768, kWindow = 2 * kHop, kSearch = 384;

  bool Unchanged() const { return map_.Steady() && std::abs(map_.speed - 1) < 0.001; }
  const float* At(int64_t frame) const { return in_.data() + (frame - inStart_) * 2; }

  void Process(std::vector<float>& out) {
    for (;;) {
      const int64_t end = inStart_ + static_cast<int64_t>(in_.size() / 2);
      int64_t at = static_cast<int64_t>(std::llround(position_));
      if (at + kSearch + kWindow > end || natural_ + kHop > end) break;
      if (!first_) at = BestMatch(at);
      const float* x = At(at);
      for (int i = 0; i < kHop; ++i)
        for (int c = 0; c < 2; ++c)
          out.push_back(first_ ? x[i * 2 + c] : tail_[i * 2 + c] + x[i * 2 + c] * window_[i]);
      for (int i = 0; i < kHop; ++i)
        for (int c = 0; c < 2; ++c) tail_[i * 2 + c] = x[(i + kHop) * 2 + c] * window_[i + kHop];
      first_ = false;
      natural_ = at + kHop;
      position_ += kHop * map_.SpeedAt(position_ / kRate);

      const int64_t keep = std::max<int64_t>(inStart_, std::min<int64_t>(natural_, static_cast<int64_t>(position_) - kSearch - 1));
      if (keep - inStart_ > kRate) {  // free the consumed beginning now and then
        in_.erase(in_.begin(), in_.begin() + (keep - inStart_) * 2);
        inStart_ = keep;
      }
    }
  }

  // spot near `at` that best continues the last piece output
  int64_t BestMatch(int64_t at) const {
    const float* wanted = At(natural_);
    int64_t best = at;
    double bestScore = -1e30;
    for (int d = -kSearch; d <= kSearch; d += 2) {
      if (at + d < inStart_) continue;
      const float* x = At(at + d);
      double dot = 0, energy = 1e-6;
      for (int i = 0; i < kHop; i += 3) {
        const double a = x[i * 2] + x[i * 2 + 1], b = wanted[i * 2] + wanted[i * 2 + 1];
        dot += a * b;
        energy += a * a;
      }
      const double score = dot / std::sqrt(energy);
      if (score > bestScore) bestScore = score, best = at + d;
    }
    return best;
  }

  TimeMap map_;
  std::vector<float> in_, tail_;
  float window_[kWindow] = {};
  int64_t inStart_ = 0, natural_ = 0;
  double position_ = 0;
  bool first_ = true;
};

double FadeAt(const EditSegment& s, double outTime, double outLength) {
  double level = 1;
  if (s.partLength > 0) {
    outTime += s.partFrom;
    outLength = s.partLength;
  }
  if (s.fadeIn > 0) level = std::min(level, outTime / s.fadeIn);
  if (s.fadeOut > 0) level = std::min(level, (outLength - outTime) / s.fadeOut);
  level = std::clamp(level, 0.0, 1.0);
  return level * level * (3 - 2 * level);  // soft at both ends, as the timeline draws it (EditSegment.FadeAt)
}

// values from keyframes (or the segment's fixed values) at a time of the original
struct MotionValues {
  double x = 0, y = 0, scale = 1, rotation = 0, opacity = 1, volumeDb = 0;
};

MotionValues ValuesAt(const EditSegment& s, double t) {
  const auto from = [](const EditSegment::Key& k) { return MotionValues{k.posX, k.posY, k.scale, k.rotation, k.opacity, k.volumeDb}; };
  if (s.keys.empty()) return {s.posX, s.posY, s.scale, s.rotation, s.opacity, 0};
  if (t <= s.keys.front().t) return from(s.keys.front());
  if (t >= s.keys.back().t) return from(s.keys.back());
  for (size_t i = 0; i + 1 < s.keys.size(); ++i) {
    const EditSegment::Key &a = s.keys[i], &b = s.keys[i + 1];
    if (t >= b.t) continue;
    double f = b.t > a.t ? (t - a.t) / (b.t - a.t) : 1;
    if (s.smooth) f = f * f * (3 - 2 * f);
    const MotionValues x = from(a), y = from(b);
    const auto mix = [f](double p, double q) { return p + (q - p) * f; };
    return {mix(x.x, y.x), mix(x.y, y.y), mix(x.scale, y.scale), mix(x.rotation, y.rotation), mix(x.opacity, y.opacity), mix(x.volumeDb, y.volumeDb)};
  }
  return from(s.keys.back());
}

// "left" → 1, "right" → 2, "mix" → 3, otherwise 0 (stereo like the source)
int ChannelMode(const std::string& c) { return c == "left" ? 1 : c == "right" ? 2 : c == "mix" ? 3 : 0; }

void ApplyChannels(float* pcm, size_t frames, int mode) {
  if (mode == 0) return;
  for (size_t i = 0; i < frames; ++i) {
    float& l = pcm[i * 2];
    float& r = pcm[i * 2 + 1];
    const float v = mode == 1 ? l : mode == 2 ? r : (l + r) * 0.5f;
    l = r = v;
  }
}

// One audio track (stream = nullptr: silence, for a clip that only has music): decode → place on segment time → speed, volume, fades, noise reduction, dynamics → AAC
class AudioLane {
 public:
  // streams: this track in each of the clips, nullptr where one has no such track
  AudioLane(std::vector<const AVStream*> streams, const EditTrack& track, const EditAudio& fx, int kbps)
      : streams_(std::move(streams)), gainDb_(track.gainDb), mode_(ChannelMode(track.channels)) {
    for (const AVStream* s : streams_) {
      decoders_.push_back(s ? OpenAudioDecoder(s) : nullptr);
      if (s && !decoders_.back()) throw std::runtime_error(Tr("Eine Tonspur kann nicht dekodiert werden."));
      if (s && title_.empty()) title_ = TitleOf(s);
    }
    if (std::none_of(streams_.begin(), streams_.end(), [](const AVStream* s) { return s != nullptr; })) title_ = "Audio";
    const AVCodec* codec = avcodec_find_encoder(AV_CODEC_ID_AAC);
    if (!codec) throw std::runtime_error(Tr("Der AAC-Encoder fehlt."));
    enc_.reset(avcodec_alloc_context3(codec));
    enc_->sample_fmt = AV_SAMPLE_FMT_FLTP;
    enc_->sample_rate = kRate;
    enc_->time_base = {1, kRate};
    enc_->bit_rate = static_cast<int64_t>(std::clamp(kbps, 64, 512)) * 1000;
    const AVChannelLayout stereo = AV_CHANNEL_LAYOUT_STEREO;
    av_channel_layout_copy(&enc_->ch_layout, &stereo);
    enc_->flags |= AV_CODEC_FLAG_GLOBAL_HEADER;
    AvCheck(avcodec_open2(enc_.get(), codec, nullptr), "AAC-Encoder öffnen");
    if (fx.noise > 0) noise_ = std::make_unique<NoiseReducer>(fx.noise);
    if (fx.compressor || fx.limiter) dynamics_ = std::make_unique<Dynamics>(fx.compressor, fx.limiter);
  }

  int Mode() const { return mode_; }
  double GainDb() const { return gainDb_; }
  // Boost or cut in dB so that the peak level hits the target ("Normalize")
  void SetNormalize(double db) { normDb_ = db; }

  void AddTo(Muxer& mux) {
    AVCodecParameters* par = avcodec_parameters_alloc();
    avcodec_parameters_from_context(par, enc_.get());
    outIndex_ = mux.AddStream(par, enc_->time_base, title_);
    avcodec_parameters_free(&par);
    mux_ = &mux;
  }

  // Mixing: the result goes into a queue instead of the encoder; the first track encodes the sum (PushMixed)
  void SetMixSink() { sink_ = true; }
  std::vector<float>& Queue() { return queue_; }
  void PushMixed(const float* pcm, size_t frames) {
    fifo_.insert(fifo_.end(), pcm, pcm + frames * 2);
    EncodeFifo();
  }

  // capture: the end of a segment that lies under the next one; its sound is kept and added when that one runs
  void Begin(const EditSegment& s, double absStart, double outLength, int64_t outSamples, bool capture = false) {
    const size_t source = static_cast<size_t>(s.source);
    stream_ = source < streams_.size() ? streams_[source] : nullptr;
    dec_ = stream_ ? decoders_[source].get() : nullptr;
    if (dec_) avcodec_flush_buffers(dec_);
    capture_ = capture;
    if (capture) under_.clear();
    resampler_.Reset();
    segment_ = &s;
    absStart_ = absStart;
    outLength_ = outLength;
    outTotal_ = outSamples;
    outDone_ = inDone_ = 0;
    inTotal_ = std::llround((s.end - s.start) * kRate);
    gain_ = std::pow(10.0, (gainDb_ + normDb_ + s.volumeDb) / 20);
    map_ = std::make_unique<TimeMap>(s);
    tempo_ = std::make_unique<TempoChanger>(*map_);
    finished_ = s.gap || s.freeze || !dec_;
    reverse_ = s.reverse && !finished_;
    rev_.clear();
    keyGain_ = 1;
    if (noise_) noise_->Begin();
  }

  bool Finished() const { return finished_; }

  void Decode(const AVPacket* pkt) {
    if (finished_ || avcodec_send_packet(dec_, pkt) < 0) return;  // skip single broken packets
    while (avcodec_receive_frame(dec_, frame_.get()) == 0) {
      Place();
      av_frame_unref(frame_.get());
    }
  }

  void End() {
    if (!segment_->gap) {
      Silence(inTotal_ - inDone_);
      if (reverse_) FlushReversed();
      if (noise_) {  // the rest of the noise reduction still goes through the speed change before the end of the segment
        denoised_.clear();
        noise_->Finish(denoised_);
        scratch_.clear();
        tempo_->Push(denoised_.data(), denoised_.size() / 2, scratch_);
        Emit(scratch_);
      }
      scratch_.clear();
      tempo_->Finish(scratch_);
      Emit(scratch_);
    }
    scratch_.assign(static_cast<size_t>(std::max<int64_t>(outTotal_ - outDone_, 0)) * 2, 0.0f);
    Emit(scratch_);
    if (!capture_) under_.clear();
  }

  void Flush() {
    if (!fifo_.empty()) {
      fifo_.resize(static_cast<size_t>(enc_->frame_size) * 2, 0.0f);
      EncodeFifo();
    }
    avcodec_send_frame(enc_.get(), nullptr);
    Drain();
  }

 private:
  void Place() {
    const std::vector<float>* source = &resampler_.Convert(frame_.get());
    if (mode_ != 0) {
      chan_ = *source;
      ApplyChannels(chan_.data(), chan_.size() / 2, mode_);
      source = &chan_;
    }
    const std::vector<float>& pcm = *source;
    int64_t count = static_cast<int64_t>(pcm.size() / 2), skip = 0;
    if (frame_->best_effort_timestamp != AV_NOPTS_VALUE) {
      const double at = static_cast<double>(frame_->best_effort_timestamp) * av_q2d(stream_->time_base) - absStart_;
      const int64_t gap = std::llround(at * kRate) - inDone_;
      // small deviations are timestamp rounding, larger ones real dropouts
      if (inDone_ == 0 || std::abs(gap) > kRate / 50) {
        if (gap > 0) Silence(std::min(gap, inTotal_ - inDone_));
        else skip = std::min(-gap, count);
      }
    }
    count = std::min(count - skip, inTotal_ - inDone_);
    if (count > 0) Feed(pcm.data() + skip * 2, count);
    if (inDone_ >= inTotal_) finished_ = true;
  }

  void Silence(int64_t count) {
    static const std::vector<float> zeros(4096 * 2, 0.0f);
    while (count > 0) {
      const int64_t n = std::min<int64_t>(count, 4096);
      Feed(zeros.data(), n);
      count -= n;
    }
  }

  void Feed(const float* samples, int64_t count) {
    inDone_ += count;
    if (reverse_) {  // reverse: collect everything first, flip at the end
      rev_.insert(rev_.end(), samples, samples + count * 2);
      return;
    }
    const float* data = samples;
    size_t n = static_cast<size_t>(count);
    if (noise_) {  // noise reduction on the original audio, without delay per segment (Begin/Push/Finish)
      denoised_.clear();
      noise_->Push(samples, n, denoised_);
      data = denoised_.data();
      n = denoised_.size() / 2;
    }
    scratch_.clear();
    tempo_->Push(data, n, scratch_);
    Emit(scratch_);
  }

  void FlushReversed() {
    reverse_ = false;
    const int64_t done = inDone_;
    std::vector<float> data = std::move(rev_);
    const size_t frames = data.size() / 2;
    for (size_t i = 0; i < frames / 2; ++i) {
      std::swap(data[i * 2], data[(frames - 1 - i) * 2]);
      std::swap(data[i * 2 + 1], data[(frames - 1 - i) * 2 + 1]);
    }
    for (size_t at = 0; at < frames; at += 4096) Feed(data.data() + at * 2, static_cast<int64_t>(std::min<size_t>(4096, frames - at)));
    inDone_ = done;
  }

  double LevelAt(double u) const {
    double level = FadeAt(*segment_, u, outLength_);
    constexpr double kHalfPi = std::numbers::pi / 2;
    if (segment_->fxIn > 0) level = std::min(level, std::sin(kHalfPi * std::clamp(u / segment_->fxIn, 0.0, 1.0)));
    if (segment_->fxOut > 0) level = std::min(level, std::sin(kHalfPi * std::clamp((outLength_ - u) / segment_->fxOut, 0.0, 1.0)));
    return level;
  }

  void Emit(const std::vector<float>& pcm) {
    const int64_t count = std::min<int64_t>(static_cast<int64_t>(pcm.size() / 2), outTotal_ - outDone_);
    if (count > 0) {
      work_.assign(pcm.begin(), pcm.begin() + count * 2);
      const bool keyed = !segment_->keys.empty();
      for (int64_t i = 0; i < count; ++i) {
        const double u = static_cast<double>(outDone_ + i) / kRate;
        if (keyed) {  // volume keyframes: recompute every 256 values and follow smoothly in between
          if ((outDone_ + i) % 256 == 0) {
            const double offset = map_->ToSource(u);
            keyTarget_ = std::pow(10.0, ValuesAt(*segment_, segment_->start + (segment_->reverse ? map_->length - offset : offset)).volumeDb / 20);
          }
          keyGain_ += (keyTarget_ - keyGain_) * 0.02;
        }
        const double level = gain_ * LevelAt(u) * (keyed ? keyGain_ : 1.0);
        for (int c = 0; c < 2; ++c) work_[static_cast<size_t>(i * 2 + c)] = static_cast<float>(work_[static_cast<size_t>(i * 2 + c)] * level);
      }
      if (capture_) {
        under_.insert(under_.end(), work_.begin(), work_.end());
        outDone_ += count;
        return;
      }
      for (size_t i = 0, at = static_cast<size_t>(outDone_) * 2; i < work_.size() && at + i < under_.size(); ++i) work_[i] += under_[at + i];
      if (dynamics_) dynamics_->Process(work_.data(), static_cast<size_t>(count));
      if (sink_) queue_.insert(queue_.end(), work_.begin(), work_.end());
      else for (float v : work_) fifo_.push_back(std::clamp(v, -1.0f, 1.0f));
    }
    outDone_ += std::max<int64_t>(count, 0);
    if (!sink_) EncodeFifo();
  }

  void EncodeFifo() {
    const size_t size = static_cast<size_t>(enc_->frame_size);
    size_t used = 0;
    while (fifo_.size() / 2 - used >= size) {
      AvFramePtr f = MakeFrame();
      f->format = enc_->sample_fmt;
      f->sample_rate = kRate;
      f->nb_samples = enc_->frame_size;
      av_channel_layout_copy(&f->ch_layout, &enc_->ch_layout);
      AvCheck(av_frame_get_buffer(f.get(), 0), "Tonpuffer");
      for (size_t i = 0; i < size; ++i)
        for (int c = 0; c < 2; ++c) reinterpret_cast<float*>(f->data[c])[i] = fifo_[(used + i) * 2 + c];
      f->pts = encoded_;
      encoded_ += enc_->frame_size;
      used += size;
      AvCheck(avcodec_send_frame(enc_.get(), f.get()), "Ton kodieren");
      Drain();
    }
    fifo_.erase(fifo_.begin(), fifo_.begin() + static_cast<std::ptrdiff_t>(used * 2));
  }

  void Drain() {
    while (avcodec_receive_packet(enc_.get(), packet_.get()) == 0) {
      packet_->stream_index = outIndex_;
      mux_->Write(packet_.get());
      av_packet_unref(packet_.get());
    }
  }

  std::vector<const AVStream*> streams_;
  std::vector<AvCodecCtxPtr> decoders_;
  std::string title_;
  const AVStream* stream_ = nullptr;
  AVCodecContext* dec_ = nullptr;
  double gainDb_ = 0, gain_ = 1, normDb_ = 0, keyGain_ = 1, keyTarget_ = 1;
  int mode_ = 0;
  AvCodecCtxPtr enc_;
  StereoResampler resampler_;
  std::unique_ptr<TimeMap> map_;
  std::unique_ptr<TempoChanger> tempo_;
  std::unique_ptr<NoiseReducer> noise_;
  std::unique_ptr<Dynamics> dynamics_;
  const EditSegment* segment_ = nullptr;
  double absStart_ = 0, outLength_ = 0;
  int64_t inTotal_ = 0, inDone_ = 0, outTotal_ = 0, outDone_ = 0, encoded_ = 0;
  std::vector<float> scratch_, fifo_, chan_, work_, rev_, queue_, denoised_, under_;
  bool finished_ = false, reverse_ = false, sink_ = false, capture_ = false;
  AvFramePtr frame_ = MakeFrame();
  AvPacketPtr packet_ = MakePacket();
  Muxer* mux_ = nullptr;
  int outIndex_ = -1;
};

AVPixelFormat PickD3d11(AVCodecContext*, const AVPixelFormat* formats) {
  for (const AVPixelFormat* f = formats; *f != AV_PIX_FMT_NONE; ++f)
    if (*f == AV_PIX_FMT_D3D11) return *f;
  for (const AVPixelFormat* f = formats; *f != AV_PIX_FMT_NONE; ++f) {
    const AVPixFmtDescriptor* d = av_pix_fmt_desc_get(*f);
    if (d && !(d->flags & AV_PIX_FMT_FLAG_HWACCEL)) return *f;
  }
  return AV_PIX_FMT_NONE;
}

// One of the clips a video is made of
struct Source {
  FormatPtr file;
  double start = 0, length = 0;
  int video = -1;
  std::vector<int> lanes;  // stream index → audio track, -1 = none
  std::vector<const AVStream*> tracks;
  AVStream* Video() const { return video >= 0 ? file->streams[video] : nullptr; }
};

Source OpenSource(const std::string& path) {
  Source s;
  s.file = OpenInput(path);
  s.start = StartOf(s.file.get());
  s.length = s.file->duration > 0 ? static_cast<double>(s.file->duration) / AV_TIME_BASE : 0;
  s.video = av_find_best_stream(s.file.get(), AVMEDIA_TYPE_VIDEO, -1, -1, nullptr, 0);
  s.lanes.assign(s.file->nb_streams, -1);
  for (unsigned i = 0; i < s.file->nb_streams; ++i) {
    if (s.file->streams[i]->codecpar->codec_type != AVMEDIA_TYPE_AUDIO) continue;
    s.lanes[i] = static_cast<int>(s.tracks.size());
    s.tracks.push_back(s.file->streams[i]);
  }
  return s;
}

std::vector<Source> OpenSources(const std::string& first, const EditSpec& spec) {
  std::vector<Source> all;
  all.push_back(OpenSource(first));
  for (const std::string& path : spec.sources) all.push_back(OpenSource(path));
  for (const EditSegment& s : spec.segments)
    if (s.source < 0 || static_cast<size_t>(s.source) >= all.size()) throw std::runtime_error(Tr("Ungültiges Segment."));
  return all;
}

// Cuts the end that lies under the next segment off a segment: first what plays alone, then the overlapping piece.
std::pair<EditSegment, EditSegment> SplitUnder(const EditSegment& s) {
  const TimeMap map(s);
  const double whole = map.OutputLength(), alone = whole - s.under, cut = map.ToSource(alone);
  EditSegment body = s, tail = s;
  if (s.ramp) {
    body.rampStart = tail.rampStart = s.rampStart >= 0 ? std::min(s.rampStart, s.start) : s.start;
    body.rampEnd = tail.rampEnd = std::max(s.rampEnd, s.end);
  }
  if (s.reverse) {
    body.start = tail.end = s.end - cut;
  } else if (s.freeze) {
    body.end = s.start + cut;
    tail.end = s.start + (map.length - cut);
  } else {
    body.end = tail.start = s.start + cut;
  }
  body.under = tail.under = 0;
  body.partLength = tail.partLength = whole;
  tail.partFrom = alone;
  body.fxOut = 0;
  body.fxOutVideo = tail.fxInVideo = false;
  tail.fxIn = tail.ghost = 0;
  return {body, tail};
}

// Video track: decode (GPU, otherwise CPU), crop, scale, color, motion, fades, titles, encode at a fixed frame rate
class VideoLane {
 public:
  enum class Use { Encode, Still, Off, GifScan, Gif, Under };

  // Off: only output audio (stream may then be null); Still: a single frame for the preview, without encoder;
  // GifScan: only collect the colors for gif; Gif: encode with the finished palette; Under: the pictures go into a queue (Overlap)
  VideoLane(const std::vector<Source>& sources, const EditSpec& spec, Use use, GifImage* gif = nullptr)
      : sources_(sources), spec_(spec), use_(use), gif_(gif), grader_(spec.color) {
    if (use == Use::Off) return;
    OpenDecoder(0);
    AVStream* stream = sources[0].Video();
    AVFormatContext* in = sources[0].file.get();
    rate_ = FrameRateOf(in, stream);
    if (spec.output.fps >= 1 && spec.output.fps <= 240) rate_ = av_d2q(spec.output.fps, 100000);
    frameW_ = stream->codecpar->width;
    frameH_ = stream->codecpar->height;
    const int w = frameW_, h = frameH_;
    const auto even = [](double v) { return static_cast<int>(v) & ~1; };
    cropX_ = std::clamp(even(spec.cropX * w + 0.5), 0, std::max(0, w - 16));
    cropY_ = std::clamp(even(spec.cropY * h + 0.5), 0, std::max(0, h - 16));
    cropW_ = std::clamp(even(spec.cropW * w + 1), 16, w - cropX_);
    cropH_ = std::clamp(even(spec.cropH * h + 1), 16, h - cropY_);
    double scale = 1;
    if (spec.maxHeight > 0 && std::min(cropW_, cropH_) > spec.maxHeight)  // "1080p" means the shorter side
      scale = static_cast<double>(spec.maxHeight) / std::min(cropW_, cropH_);
    if (spec.output.gif) scale = std::min(1.0, static_cast<double>(std::max(16, spec.output.gifSize)) / std::max(cropW_, cropH_));
    width_ = std::max(16, even(cropW_ * scale + 1));
    height_ = std::max(16, even(cropH_ * scale + 1));
    if (use == Use::Encode) OpenEncoder();
    if (use == Use::Gif) OpenGif();
    if (use == Use::Under) return;
    if (!spec.pictures.empty()) layers_ = std::make_unique<PictureLayers>(spec.pictures, width_, height_);
    if (!spec.titles.empty()) titles_ = std::make_unique<TitleRenderer>(spec.titles, width_, height_);
  }

  // One decoder at a time: a graphics card only has so many of them
  void OpenDecoder(int source) {
    if (source == source_) return;
    AVStream* stream = sources_[static_cast<size_t>(source)].Video();
    if (!stream) throw std::runtime_error(Tr("Die Datei enthält keinen Videostream."));
    current_.reset();
    dec_.reset();
    const AVCodec* codec = avcodec_find_decoder(stream->codecpar->codec_id);
    if (!codec) throw std::runtime_error(Tr("Kein Decoder für dieses Videoformat verfügbar."));
    dec_.reset(avcodec_alloc_context3(codec));
    AvCheck(avcodec_parameters_to_context(dec_.get(), stream->codecpar), "Decoder-Parameter");
    dec_->pkt_timebase = stream->time_base;
    AVBufferRef* device = nullptr;
    if (av_hwdevice_ctx_create(&device, AV_HWDEVICE_TYPE_D3D11VA, nullptr, nullptr, 0) >= 0) {
      dec_->hw_device_ctx = device;
      dec_->get_format = &PickD3d11;
      dec_->extra_hw_frames = 4;  // the last shown picture stays in use longer
    }
    dec_->thread_count = 0;
    AvCheck(avcodec_open2(dec_.get(), codec, nullptr), "Decoder öffnen");

    stream_ = stream;
    source_ = source;
    sourceRate_ = FrameRateOf(sources_[static_cast<size_t>(source)].file.get(), stream);
  }

  int Width() const { return width_; }
  int Height() const { return height_; }
  std::string EncoderName() const { return enc_ ? enc_->codec->name : "aac"; }
  bool Off() const { return use_ == Use::Off; }

  void AddTo(Muxer& mux) {
    if (!enc_) return;
    AVCodecParameters* par = avcodec_parameters_alloc();
    avcodec_parameters_from_context(par, enc_.get());
    outIndex_ = mux.AddStream(par, enc_->time_base, TitleOf(stream_));
    avcodec_parameters_free(&par);
    mux_ = &mux;
  }

  void Begin(const EditSegment& s, double absStart, double outStart, double outLength) {
    if (!Off() && !s.gap) OpenDecoder(s.source);
    if (dec_) avcodec_flush_buffers(dec_.get());
    segment_ = &s;
    map_ = std::make_unique<TimeMap>(s);
    absStart_ = absStart;
    outStart_ = outStart;
    outLength_ = outLength;
    current_.reset();
    picture_.reset();
    ghost_.reset();
    under_ = nullptr;
    if (s.ghost > 0) ghost_ = std::move(lastOut_);  // cross-dissolve: the last picture of the previous segment stays frozen
    lastOut_.reset();
    finished_ = s.gap || Off();
  }

  // The previous segment goes on under this one: asks for its next picture, once per picture of the finished clip
  void SetUnder(std::function<AvFramePtr()> next) { under_ = std::move(next); }

  // Use::Under: its first picture is the one the main track is at
  void StartAt(int64_t picture) { next_ = picture; }
  int64_t At() const { return next_; }
  std::deque<AvFramePtr>& Queue() { return queue_; }

  bool Finished() const { return finished_; }

  void Decode(const AVPacket* pkt) {
    if (finished_) return;
    const int sent = avcodec_send_packet(dec_.get(), pkt);
    if (sent < 0 && sent != AVERROR_EOF) return;  // skip single broken packets
    for (;;) {
      AvFramePtr f = MakeFrame();
      if (avcodec_receive_frame(dec_.get(), f.get()) != 0) break;
      if (finished_ || f->best_effort_timestamp == AV_NOPTS_VALUE) continue;
      const double at = static_cast<double>(f->best_effort_timestamp) * av_q2d(stream_->time_base) - absStart_;
      if (at >= map_->length) {
        finished_ = true;
        continue;
      }
      // freeze frame: the picture visible at the start of the segment stays frozen
      if (segment_->freeze && at > 0.0005 && current_) {
        finished_ = true;
        continue;
      }
      // The current picture applies until this one is due. Before the first output frame there is nothing to show yet.
      if (at > 0.0005 && current_) EmitUntil(outStart_ + map_->ToOutput(at) - 0.0005);
      current_ = std::move(f);
      picture_.reset();
    }
  }

  void End() {
    if (Off()) {
      clock_ = outStart_ + outLength_;
      return;
    }
    if (!finished_) Decode(nullptr);  // end of file: fetch held-back frames
    EmitUntil(outStart_ + outLength_ - 0.0005);
    finished_ = true;
  }

  void Flush() {
    if (!enc_) return;
    avcodec_send_frame(enc_.get(), nullptr);
    Drain();
  }

  double OutputTime() const { return Off() ? clock_ : static_cast<double>(next_) * rate_.den / rate_.num; }

  // ---- Reverse: the segment is decoded in blocks from back to front; per block the frames are in memory.
  void RenderReversed(AVFormatContext* in, double fileStart, AVPacket* pkt, const std::function<void()>& progress) {
    const double length = map_->length, absEnd = absStart_ + length, speed = std::max(map_->speed, 0.01);
    const double frameBytes = static_cast<double>(width_) * height_ * 1.5;
    const double chunk = std::clamp(200e6 / (frameBytes * std::max(av_q2d(sourceRate_), 1.0)), 0.25, 5.0);
    const double frameDur = 1 / std::max(av_q2d(sourceRate_), 1.0);
    const int videoIndex = stream_->index;
    struct Piece {
      double at;
      AvFramePtr picture;
    };
    std::vector<Piece> pieces;
    finished_ = true;
    for (double hi = absEnd; hi > absStart_ + 1e-9;) {
      const double lo = std::max(absStart_, hi - chunk);
      pieces.clear();
      avcodec_flush_buffers(dec_.get());
      AvCheck(av_seek_frame(in, -1, static_cast<int64_t>(std::max(fileStart, lo - 0.1 - 2 * frameDur) * AV_TIME_BASE), AVSEEK_FLAG_BACKWARD), "Springen in der Datei");
      bool done = false, flushed = false;
      while (!done) {
        int read = flushed ? AVERROR_EOF : av_read_frame(in, pkt);
        if (read >= 0 && pkt->stream_index != videoIndex) {
          av_packet_unref(pkt);
          continue;
        }
        if (read < 0) {  // end of file: fetch held-back frames
          if (flushed) break;
          flushed = true;
          avcodec_send_packet(dec_.get(), nullptr);
        } else {
          avcodec_send_packet(dec_.get(), pkt);
          av_packet_unref(pkt);
        }
        for (;;) {
          AvFramePtr f = MakeFrame();
          if (avcodec_receive_frame(dec_.get(), f.get()) != 0) break;
          if (f->best_effort_timestamp == AV_NOPTS_VALUE) continue;
          const double at = static_cast<double>(f->best_effort_timestamp) * av_q2d(stream_->time_base);
          if (at >= hi) {
            done = true;
            break;
          }
          if (at < lo - 2 * frameDur) continue;
          current_ = std::move(f);
          picture_.reset();
          PreparePicture();
          pieces.push_back({at, std::move(picture_)});
        }
        if (flushed) break;
      }
      current_.reset();
      // all output frames whose source time falls in this block
      for (;;) {
        const double u = OutputTime() - outStart_;
        if (u >= outLength_ - 0.0005) break;
        const double source = absStart_ + std::clamp(length - u * speed, 0.0, length);
        if (lo > absStart_ + 1e-9 && source < lo) break;
        const AVFrame* use = nullptr;
        for (const Piece& p : pieces)
          if (p.at <= source + 1e-4) use = p.picture.get();
        if (!use && !pieces.empty()) use = pieces.front().picture.get();
        if (!use) break;
        Encode(Compose(*use, OutputTime(), OutputTime()));
        lastShown_ = MakeFrame();
        AvCheck(av_frame_ref(lastShown_.get(), use), "Bild übernehmen");
        progress();
      }
      hi = lo;
    }
    // fill leftovers (rounding at the end) with the last shown picture
    if (lastShown_) picture_ = std::move(lastShown_);
    else current_.reset();
  }

  // ---- single frame for the preview
  void LoadStill(AVFormatContext* in, double fileStart, double absTarget) {
    AvPacketPtr pkt = MakePacket();
    const int videoIndex = stream_->index;
    AvCheck(av_seek_frame(in, -1, static_cast<int64_t>(std::max(fileStart, absTarget - 0.05) * AV_TIME_BASE), AVSEEK_FLAG_BACKWARD), "Springen in der Datei");
    bool done = false, flushed = false;
    while (!done) {
      const int read = flushed ? AVERROR_EOF : av_read_frame(in, pkt.get());
      if (read >= 0 && pkt->stream_index != videoIndex) {
        av_packet_unref(pkt.get());
        continue;
      }
      if (read < 0) {
        if (flushed) break;
        flushed = true;
        avcodec_send_packet(dec_.get(), nullptr);
      } else {
        avcodec_send_packet(dec_.get(), pkt.get());
        av_packet_unref(pkt.get());
      }
      for (;;) {
        AvFramePtr f = MakeFrame();
        if (avcodec_receive_frame(dec_.get(), f.get()) != 0) break;
        if (f->best_effort_timestamp == AV_NOPTS_VALUE) continue;
        const double at = static_cast<double>(f->best_effort_timestamp) * av_q2d(stream_->time_base);
        if (at > absTarget + 0.0005 && current_) {
          done = true;
          break;
        }
        current_ = std::move(f);
        picture_.reset();
      }
      if (flushed) break;
    }
  }

  // Finished picture at time u (seconds in the segment); seqTime: time in the finished clip (for titles)
  AvFramePtr StillFrame(double u, double seqTime) {
    PreparePicture();
    return Compose(*picture_, u, seqTime);
  }

  // How far the output already is (for the progress display when playing in reverse)
  double Progress() const { return OutputTime(); }

 private:
  void OpenGif() {
    const AVCodec* codec = avcodec_find_encoder(AV_CODEC_ID_GIF);
    if (!codec) throw std::runtime_error(Tr("Kein Video-Encoder verfügbar"));
    AvCodecCtxPtr e(avcodec_alloc_context3(codec));
    e->width = width_;
    e->height = height_;
    e->pix_fmt = AV_PIX_FMT_PAL8;
    e->time_base = av_inv_q(rate_);
    e->framerate = rate_;
    AvCheck(avcodec_open2(e.get(), codec, nullptr), "Kein Video-Encoder verfügbar");
    enc_ = std::move(e);
  }

  void OpenEncoder() {
    const bool hevc = spec_.codec == "hevc";
    const int q = std::clamp(spec_.quality, 0, 2);
    const int kbps = std::clamp(spec_.output.bitrateKbps, 0, 200000);
    static constexpr const char* kH264[] = {"h264_nvenc", "h264_amf", "h264_qsv", "libx264"};
    static constexpr const char* kHevc[] = {"hevc_nvenc", "hevc_amf", "hevc_qsv", "libx264"};
    static constexpr const char* kLevel[] = {"19", "24", "29"};
    int lastError = AVERROR_ENCODER_NOT_FOUND;
    for (const char* name : hevc ? kHevc : kH264) {
      const AVCodec* codec = avcodec_find_encoder_by_name(name);
      if (!codec) continue;
      AvCodecCtxPtr e(avcodec_alloc_context3(codec));
      e->width = width_;
      e->height = height_;
      e->pix_fmt = AV_PIX_FMT_NV12;
      e->time_base = av_inv_q(rate_);
      e->framerate = rate_;
      e->gop_size = static_cast<int>(std::lround(av_q2d(rate_) * 2));
      e->max_b_frames = 0;
      e->color_range = AVCOL_RANGE_MPEG;
      e->colorspace = dec_->colorspace;
      e->color_primaries = dec_->color_primaries;
      e->color_trc = dec_->color_trc;
      e->flags |= AV_CODEC_FLAG_GLOBAL_HEADER;
      const bool strict = kbps > 0 && spec_.output.maxBytes > 0;  // size limit: data rate never above the target (VBV with a small buffer)
      if (kbps > 0) {  // fixed target data rate (e.g. Discord limit)
        e->bit_rate = static_cast<int64_t>(kbps) * 1000;
        e->rc_max_rate = strict ? e->bit_rate : e->bit_rate * 3 / 2;
        e->rc_buffer_size = static_cast<int>(std::min<int64_t>(strict ? e->bit_rate / 2 : e->bit_rate * 2, INT32_MAX));
      }
      AVDictionary* o = nullptr;
      const std::string id = name;
      if (id.ends_with("nvenc")) {
        av_dict_set(&o, "preset", "p5", 0);
        av_dict_set(&o, "rc", strict ? "cbr" : "vbr", 0);
        if (kbps == 0) {
          av_dict_set(&o, "cq", kLevel[q], 0);
          av_dict_set(&o, "b", "0", 0);
        }
      } else if (id.ends_with("amf")) {
        av_dict_set(&o, "quality", "quality", 0);
        if (kbps > 0) {
          av_dict_set(&o, "rc", strict ? "cbr" : "vbr_peak", 0);
        } else {
          av_dict_set(&o, "rc", "cqp", 0);
          av_dict_set(&o, "qp_i", kLevel[q], 0);
          av_dict_set(&o, "qp_p", kLevel[q], 0);
        }
      } else if (id.ends_with("qsv")) {
        if (kbps == 0) av_dict_set(&o, "global_quality", kLevel[q], 0);
      } else {
        av_dict_set(&o, "preset", "veryfast", 0);
        if (kbps == 0) av_dict_set(&o, "crf", kLevel[q], 0);
      }
      lastError = avcodec_open2(e.get(), codec, &o);
      av_dict_free(&o);
      if (lastError >= 0) {
        enc_ = std::move(e);
        return;
      }
    }
    throw AvException(Tr("Kein Video-Encoder verfügbar"), lastError);
  }

  AvFramePtr NewPicture() const {
    AvFramePtr f = MakeFrame();
    f->format = AV_PIX_FMT_NV12;
    f->width = width_;
    f->height = height_;
    f->color_range = AVCOL_RANGE_MPEG;
    f->colorspace = enc_ && !gif_ ? enc_->colorspace : AVCOL_SPC_BT709;
    AvCheck(av_frame_get_buffer(f.get(), 0), "Bildpuffer");
    return f;
  }

  AvFramePtr Clone(const AVFrame& src) const {
    AvFramePtr f = NewPicture();
    for (int plane = 0; plane < 2; ++plane)
      for (int y = 0; y < (plane == 0 ? height_ : height_ / 2); ++y)
        std::memcpy(f->data[plane] + static_cast<ptrdiff_t>(y) * f->linesize[plane], src.data[plane] + static_cast<ptrdiff_t>(y) * src.linesize[plane], static_cast<size_t>(width_));
    return f;
  }

  // Another clip (w × h) fitted into the frame of the first one: from = its visible part, to = place in the finished picture. false = nothing visible
  bool Fit(int w, int h, int& fromX, int& fromY, int& fromW, int& fromH, int& toX, int& toY, int& toW, int& toH) const {
    const double f = std::min(static_cast<double>(frameW_) / w, static_cast<double>(frameH_) / h);
    const double left = (frameW_ - w * f) / 2, top = (frameH_ - h * f) / 2;
    const double x0 = std::max<double>(cropX_, left), y0 = std::max<double>(cropY_, top);
    const double x1 = std::min<double>(cropX_ + cropW_, left + w * f), y1 = std::min<double>(cropY_ + cropH_, top + h * f);
    const auto even = [](double v) { return static_cast<int>(std::lround(v / 2)) * 2; };
    const double sx = static_cast<double>(width_) / cropW_, sy = static_cast<double>(height_) / cropH_;
    toX = std::clamp(even((x0 - cropX_) * sx), 0, width_);
    toY = std::clamp(even((y0 - cropY_) * sy), 0, height_);
    toW = std::min(even((x1 - cropX_) * sx), width_) - toX;
    toH = std::min(even((y1 - cropY_) * sy), height_) - toY;
    fromX = std::clamp(even((x0 - left) / f), 0, w);
    fromY = std::clamp(even((y0 - top) / f), 0, h);
    fromW = std::min(even((x1 - left) / f), w) - fromX;
    fromH = std::min(even((y1 - top) / f), h) - fromY;
    return toW >= 2 && toH >= 2 && fromW >= 2 && fromH >= 2;
  }

  // cropped, scaled and color-corrected picture of the current source frame (black if there is none)
  void PreparePicture() {
    if (picture_) return;
    picture_ = NewPicture();
    if (!current_ || source_ > 0) {
      for (int y = 0; y < height_; ++y) std::memset(picture_->data[0] + y * picture_->linesize[0], 16, static_cast<size_t>(width_));
      for (int y = 0; y < height_ / 2; ++y) std::memset(picture_->data[1] + y * picture_->linesize[1], 128, static_cast<size_t>(width_));
      if (!current_) return;
    }
    AvFramePtr source = MakeFrame();
    if (current_->format == AV_PIX_FMT_D3D11) {
      AvCheck(av_hwframe_transfer_data(source.get(), current_.get(), 0), "Bild von der Grafikkarte lesen");
      source->width = current_->width;
      source->height = current_->height;
      source->color_range = current_->color_range;
    } else {
      AvCheck(av_frame_ref(source.get(), current_.get()), "Bild übernehmen");
    }
    // what of this picture is visible, and where it goes; another clip is fitted into the frame of the first, with black bars
    int fromX = cropX_, fromY = cropY_, fromW = cropW_, fromH = cropH_, toX = 0, toY = 0, toW = width_, toH = height_;
    if (source_ > 0 && !Fit(source->width, source->height, fromX, fromY, fromW, fromH, toX, toY, toW, toH)) return;
    source->crop_left = static_cast<size_t>(fromX);
    source->crop_top = static_cast<size_t>(fromY);
    source->crop_right = static_cast<size_t>(std::max(0, source->width - fromX - fromW));
    source->crop_bottom = static_cast<size_t>(std::max(0, source->height - fromY - fromH));
    AvCheck(av_frame_apply_cropping(source.get(), AV_FRAME_CROP_UNALIGNED), "Bild zuschneiden");
    sws_.reset(sws_getCachedContext(sws_.release(), source->width, source->height, static_cast<AVPixelFormat>(source->format),
                                    toW, toH, AV_PIX_FMT_NV12, SWS_BICUBIC, nullptr, nullptr, nullptr));
    if (!sws_) throw std::runtime_error(Tr("Das Bildformat kann nicht umgewandelt werden."));
    const int* table = sws_getCoefficients(SWS_CS_ITU709);
    sws_setColorspaceDetails(sws_.get(), table, source->color_range == AVCOL_RANGE_JPEG, table, 0, 0, 1 << 16, 1 << 16);
    uint8_t* to[4] = {picture_->data[0] + static_cast<ptrdiff_t>(toY) * picture_->linesize[0] + toX,
                      picture_->data[1] + static_cast<ptrdiff_t>(toY / 2) * picture_->linesize[1] + toX, nullptr, nullptr};
    sws_scale(sws_.get(), source->data, source->linesize, 0, source->height, to, picture_->linesize);
    if (grader_.Active()) grader_.Apply(*picture_);
  }

  // All picture effects on the prepared picture: motion, fades, cross-dissolve, titles
  AvFramePtr Compose(const AVFrame& base, double t, double seqTime) {
    AvFramePtr result = MakeFrame();
    AvCheck(av_frame_ref(result.get(), &base), "Bild übernehmen");
    const double u = t - outStart_;
    if (!segment_->gap) {
      if (segment_->HasMotion()) {
        const double offset = map_->ToSource(u);
        const MotionValues m = ValuesAt(*segment_, segment_->start + (segment_->reverse ? map_->length - offset : offset));
        AvFramePtr moved = NewPicture();
        if (m.x == 0 && m.y == 0 && m.scale == 1 && m.rotation == 0) FadeToward(*result, *moved, m.opacity, false);
        else ApplyMotion(*result, *moved, m.x, m.y, m.scale, m.rotation, m.opacity);
        result = std::move(moved);
      }
      const auto fade = [&](double level, bool white) {
        if (level >= 0.999) return;
        AvFramePtr faded = NewPicture();
        FadeToward(*result, *faded, level, white);
        result = std::move(faded);
      };
      fade(FadeAt(*segment_, u, outLength_), false);
      if (segment_->fxInVideo && segment_->fxIn > 0) fade(std::clamp(u / segment_->fxIn, 0.0, 1.0), segment_->fxInWhite);
      if (segment_->fxOutVideo && segment_->fxOut > 0) fade(std::clamp((outLength_ - u) / segment_->fxOut, 0.0, 1.0), segment_->fxOutWhite);
      if (under_ && u < segment_->ghost)  // overlapping clips: the one before goes on
        if (AvFramePtr next = under_()) ghost_ = std::move(next);
      if (ghost_ && segment_->ghost > 0 && u < segment_->ghost) {  // transition from the last picture of the previous segment
        const double done = u / segment_->ghost;
        if (segment_->transition == "dipBlack" || segment_->transition == "dipWhite") {
          AvFramePtr faded = NewPicture();
          FadeToward(done < 0.5 ? *ghost_ : *result, *faded, std::abs(done * 2 - 1), segment_->transition == "dipWhite");
          result = std::move(faded);
        } else {
          AvFramePtr mixed = NewPicture();
          ApplyTransition(segment_->transition, *ghost_, *result, *mixed, done);
          result = std::move(mixed);
        }
      }
    }
    if (use_ == Use::Under) return result;
    lastOut_ = MakeFrame();
    AvCheck(av_frame_ref(lastOut_.get(), result.get()), "Bild übernehmen");
    for (const EditEffect& fx : spec_.effects) {
      if (seqTime < fx.start || seqTime >= fx.end) continue;
      AvFramePtr changed = NewPicture();
      ApplyEffect(fx, *result, *changed, seqTime - fx.start);
      result = std::move(changed);
    }
    const bool pictures = layers_ && layers_->Active(seqTime), texts = titles_ && titles_->Active(seqTime);
    if (pictures || texts) result = Clone(*result);
    if (pictures) layers_->Draw(*result, seqTime);
    if (texts) {
      titles_->Draw(*result, seqTime);
    }
    return result;
  }

  void Encode(AvFramePtr f) {
    if (use_ == Use::Under) {
      queue_.push_back(std::move(f));
      ++next_;
      return;
    }
    if (use_ == Use::GifScan) {
      gif_->Collect(*f);
      ++next_;
      return;
    }
    if (gif_) f = gif_->Convert(*f);
    f->pts = next_++;
    f->pict_type = AV_PICTURE_TYPE_NONE;
    AvCheck(avcodec_send_frame(enc_.get(), f.get()), "Bild kodieren");
    Drain();
  }

  void EmitUntil(double outTime) {
    while (OutputTime() < outTime) {
      PreparePicture();
      Encode(Compose(*picture_, OutputTime(), OutputTime()));
    }
  }

  void Drain() {
    while (avcodec_receive_packet(enc_.get(), packet_.get()) == 0) {
      packet_->stream_index = outIndex_;
      mux_->Write(packet_.get());
      av_packet_unref(packet_.get());
    }
  }

  const std::vector<Source>& sources_;
  int source_ = -1;
  AVStream* stream_ = nullptr;
  const EditSpec& spec_;
  Use use_;
  GifImage* gif_ = nullptr;
  ColorGrader grader_;
  std::unique_ptr<TitleRenderer> titles_;
  std::unique_ptr<PictureLayers> layers_;
  AvCodecCtxPtr dec_, enc_;
  SwsPtr sws_;
  AVRational rate_{60, 1}, sourceRate_{60, 1};
  int cropX_ = 0, cropY_ = 0, cropW_ = 0, cropH_ = 0, width_ = 0, height_ = 0, frameW_ = 0, frameH_ = 0;
  std::function<AvFramePtr()> under_;
  std::deque<AvFramePtr> queue_;
  const EditSegment* segment_ = nullptr;
  std::unique_ptr<TimeMap> map_;
  double absStart_ = 0, outStart_ = 0, outLength_ = 0, clock_ = 0;
  int64_t next_ = 0;
  bool finished_ = false;
  AvFramePtr current_, picture_;  // last decoded frame and its finished version
  AvFramePtr lastOut_, ghost_, lastShown_;  // last output picture (for the cross-dissolve) and the picture that is fading out
  AvPacketPtr packet_ = MakePacket();
  Muxer* mux_ = nullptr;
  int outIndex_ = -1;
};

// Peak level of each audio track across all segments (with track level, segment volume and channel choice), for "Normalize".
// Result per track, over all clips; 0 if the track is muted or contains nothing.
void MeasurePeaks(AVFormatContext* in, int source, const EditSpec& spec, std::vector<double>& result) {
  std::vector<double> peaks(in->nb_streams, 0.0);
  struct Lane {
    AvCodecCtxPtr dec;
    StereoResampler resampler;
    int mode = 0;
    double gainDb = 0;
  };
  std::vector<Lane> lanes(in->nb_streams);
  size_t track = 0;
  bool any = false;
  for (unsigned i = 0; i < in->nb_streams; ++i) {
    AVStream* s = in->streams[i];
    if (s->codecpar->codec_type != AVMEDIA_TYPE_AUDIO) {
      s->discard = AVDISCARD_ALL;
      continue;
    }
    const EditTrack settings = track < spec.tracks.size() ? spec.tracks[track] : EditTrack{};
    ++track;
    if (settings.mute) {
      s->discard = AVDISCARD_ALL;
      continue;
    }
    lanes[i].dec = OpenAudioDecoder(s);
    lanes[i].mode = ChannelMode(settings.channels);
    lanes[i].gainDb = settings.gainDb;
    any = any || lanes[i].dec;
  }
  if (any) {
    const double fileStart = StartOf(in);
    AvPacketPtr pkt = MakePacket();
    AvFramePtr frame = MakeFrame();
    std::vector<float> pcm;
    while (av_read_frame(in, pkt.get()) >= 0) {
      Lane& lane = lanes[static_cast<size_t>(pkt->stream_index)];
      if (lane.dec && avcodec_send_packet(lane.dec.get(), pkt.get()) >= 0) {
        while (avcodec_receive_frame(lane.dec.get(), frame.get()) == 0) {
          const double at = static_cast<double>(frame->best_effort_timestamp) * av_q2d(in->streams[pkt->stream_index]->time_base) - fileStart;
          double loudest = -1000;  // the same section can occur several times, also at different volumes
          for (const EditSegment& s : spec.segments)
            if (s.source == source && !s.gap && !s.freeze && at >= s.start - 0.05 && at < s.end) loudest = std::max(loudest, s.volumeDb);
          if (loudest > -1000) {
            pcm = lane.resampler.Convert(frame.get());
            ApplyChannels(pcm.data(), pcm.size() / 2, lane.mode);
            const double gain = std::pow(10.0, (lane.gainDb + loudest) / 20);
            double& peak = peaks[static_cast<size_t>(pkt->stream_index)];
            for (float v : pcm) peak = std::max(peak, std::abs(static_cast<double>(v)) * gain);
          }
          av_frame_unref(frame.get());
        }
      }
      av_packet_unref(pkt.get());
    }
  }
  track = 0;
  for (unsigned i = 0; i < in->nb_streams; ++i) {
    in->streams[i]->discard = AVDISCARD_DEFAULT;
    if (in->streams[i]->codecpar->codec_type != AVMEDIA_TYPE_AUDIO) continue;
    if (track < result.size()) result[track] = std::max(result[track], peaks[i]);
    ++track;
  }
}

// copy of the job with preparation: keyframes sorted, transitions translated into fades and cross-dissolves
EditSpec MakePlan(const EditSpec& spec) {
  EditSpec plan = spec;
  for (EditSegment& s : plan.segments) {
    std::sort(s.keys.begin(), s.keys.end(), [](const EditSegment::Key& a, const EditSegment::Key& b) { return a.t < b.t; });
    std::sort(s.curve.begin(), s.curve.end(), [](const EditSegment::Pace& a, const EditSegment::Pace& b) { return a.t < b.t; });
    if (s.reverse || s.freeze) {
      s.ramp = false;
      s.curve.clear();
    }
    // soft course between the points: 12 straight pieces each, exactly like EditSegment.Dense in the preview
    if (s.curve.size() > 1) {
      std::vector<EditSegment::Pace> dense{s.curve.front()};
      for (size_t i = 1; i < s.curve.size(); ++i) {
        const auto a = s.curve[i - 1], b = s.curve[i];
        if (b.t - a.t < 1e-6) continue;
        for (int k = 1; k <= 12; ++k) {
          const double f = k / 12.0;
          dense.push_back({a.t + (b.t - a.t) * f, a.speed + (b.speed - a.speed) * f * f * (3 - 2 * f)});
        }
      }
      s.curve = std::move(dense);
    }
    s.fxIn = s.fxOut = s.ghost = 0;
    s.fxInVideo = s.fxInWhite = s.fxOutVideo = s.fxOutWhite = false;
  }
  for (size_t i = 0; i < plan.segments.size(); ++i) {  // overlapping clips: never more than half of either
    EditSegment& s = plan.segments[i];
    EditSegment* next = i + 1 < plan.segments.size() ? &plan.segments[i + 1] : nullptr;
    if (!next || s.gap || next->gap) s.under = 0;
    else s.under = std::clamp(s.under, 0.0, std::min(TimeMap(s).OutputLength(), TimeMap(*next).OutputLength()) / 2);
    if (s.under < 0.02) s.under = 0;
    else if (next->transition.empty() || next->transition == "none") next->transition = "dissolve";
  }
  for (size_t i = 0; i < plan.segments.size(); ++i) {
    EditSegment& s = plan.segments[i];
    if (i > 0 && plan.segments[i - 1].under > 0) {
      s.fxIn = s.ghost = plan.segments[i - 1].fxOut = plan.segments[i - 1].under;
      continue;
    }
    if (s.transition.empty() || s.transition == "none" || s.transitionLen <= 0 || s.gap) continue;
    const bool white = s.transition == "dipWhite";
    EditSegment* prev = i > 0 && !plan.segments[i - 1].gap ? &plan.segments[i - 1] : nullptr;
    const double length = TimeMap(s).OutputLength(), d = std::min(s.transitionLen, length);
    if (!prev) {  // at the start or after a gap: fade in from black or white
      s.fxIn = std::max(s.fxIn, std::min(d, length / 2));
      s.fxInVideo = true;
      s.fxInWhite = white;
      continue;
    }
    const double half = std::min({d / 2, length / 2, TimeMap(*prev).OutputLength() / 2});
    s.fxIn = std::max(s.fxIn, half);
    prev->fxOut = std::max(prev->fxOut, half);
    if (IsPictureTransition(s.transition)) {
      s.ghost = d;  // video: the last picture of the previous segment fades out over the whole duration; audio: as with the fade
    } else {
      s.fxInVideo = prev->fxOutVideo = true;
      s.fxInWhite = prev->fxOutWhite = white;
    }
  }
  std::erase_if(plan.effects, [](const EditEffect& fx) { return !IsEffect(fx.kind) || !(fx.end > fx.start); });
  for (EditEffect& fx : plan.effects) {  // from the whole picture to the crop
    fx.x = (fx.x - spec.cropX) / spec.cropW;
    fx.y = (fx.y - spec.cropY) / spec.cropH;
    fx.w /= spec.cropW;
    fx.h /= spec.cropH;
  }
  return plan;
}

// The pictures of a segment's end that lies under the next one. It reads the file a second time, because both run at once.
class Overlap {
 public:
  Overlap(const std::string& path, const EditSpec& plan, const std::vector<Source>& sources, const EditSegment& tail, double outStart, double length, int64_t picture)
      : file_(OpenSource(path)), tail_(tail), lane_(sources, plan, VideoLane::Use::Under) {
    lane_.StartAt(picture);
    lane_.Begin(tail_, file_.start + tail_.start, outStart, length);
    if (tail_.reverse) {
      lane_.RenderReversed(file_.file.get(), file_.start, packet_.get(), [] {});
      Finish();
      return;
    }
    const double from = std::max(file_.start, file_.start + tail_.start - 0.1);
    AvCheck(av_seek_frame(file_.file.get(), -1, static_cast<int64_t>(from * AV_TIME_BASE), AVSEEK_FLAG_BACKWARD), "Springen in der Datei");
  }

  // The next picture; nullptr when there is none left (the last one then stays)
  AvFramePtr Next() {
    while (lane_.Queue().empty() && !done_) {
      if (lane_.Finished() || av_read_frame(file_.file.get(), packet_.get()) < 0) {
        Finish();
        break;
      }
      if (packet_->stream_index == file_.video) lane_.Decode(packet_.get());
      av_packet_unref(packet_.get());
    }
    if (lane_.Queue().empty()) return nullptr;
    AvFramePtr f = std::move(lane_.Queue().front());
    lane_.Queue().pop_front();
    return f;
  }

 private:
  void Finish() {
    lane_.End();
    done_ = true;
  }

  Source file_;
  const EditSegment tail_;
  VideoLane lane_;
  AvPacketPtr packet_ = MakePacket();
  bool done_ = false;
};

// One pass over all segments. gif: palette; scan = true only collects its colors and writes no file.
EditResult RenderPass(const std::string& inPath, const std::wstring& outFile, const EditSpec& spec,
                      const std::function<void(double)>& onProgress, GifImage* gif = nullptr, bool scan = false) {
  if (spec.segments.empty()) throw std::runtime_error(Tr("Es ist kein Segment übrig."));
  for (const EditSegment& s : spec.segments) {
    if (s.start < -0.01 || !(s.end > s.start) || s.speed < 0.1 || s.speed > 10) throw std::runtime_error(Tr("Ungültiges Segment."));
  }

  if (!(spec.cropW > 0) || !(spec.cropH > 0) || spec.cropX < -0.01 || spec.cropY < -0.01)
    throw std::runtime_error(Tr("Ungültiger Bildausschnitt."));
  const bool audioOnly = spec.output.audioOnly;

  const std::vector<Source> sources = OpenSources(inPath, spec);
  EditSpec plan = spec;
  // Don't pad segments beyond the end of the file with a freeze frame: trim to the file length or drop them (with a warning)
  std::vector<std::string> warnings;
  {
    std::vector<EditSegment> kept;
    for (EditSegment s : plan.segments) {
      const double fileLength = sources[static_cast<size_t>(s.source)].length;
      if (fileLength > 0 && !s.gap && s.start >= fileLength - 0.05) {
        warnings.push_back(TrFormat("Segment {:.2f}–{:.2f} s liegt hinter dem Dateiende ({:.2f} s) und wurde weggelassen", s.start, s.end, fileLength));
        continue;
      }
      if (fileLength > 0 && !s.gap && s.end > fileLength + 0.05) {
        warnings.push_back(TrFormat("Segment {:.2f}–{:.2f} s ragt über das Dateiende ({:.2f} s) und wurde gekürzt", s.start, s.end, fileLength));
        s.end = fileLength;
      }
      kept.push_back(std::move(s));
    }
    plan.segments = std::move(kept);
    if (std::none_of(plan.segments.begin(), plan.segments.end(), [](const EditSegment& s) { return !s.gap; }))
      throw std::runtime_error(Tr("Ein Segment liegt hinter dem Ende des Videos."));
  }
  plan = MakePlan(plan);
  double total = 0;
  for (const EditSegment& s : plan.segments) total += TimeMap(s).OutputLength() - s.under;
  for (const std::string& w : warnings) log::Warn("Edit: {}", w);
  VideoLane video(sources, plan,
                  audioOnly ? VideoLane::Use::Off : !gif ? VideoLane::Use::Encode : scan ? VideoLane::Use::GifScan : VideoLane::Use::Gif, gif);

  size_t trackCount = 0;
  for (const Source& s : sources) trackCount = std::max(trackCount, s.tracks.size());
  std::vector<std::unique_ptr<AudioLane>> audio(trackCount);
  for (size_t track = 0; track < trackCount; ++track) {
    const EditTrack settings = track < plan.tracks.size() ? plan.tracks[track] : EditTrack{};
    std::vector<const AVStream*> streams;
    for (const Source& s : sources) streams.push_back(track < s.tracks.size() ? s.tracks[track] : nullptr);
    if (!settings.mute && !gif) audio[track] = std::make_unique<AudioLane>(std::move(streams), settings, plan.audio, plan.output.audioKbps);
  }
  const bool sounds = !plan.sounds.empty() && !gif;
  const bool silent = std::none_of(audio.begin(), audio.end(), [](const auto& lane) { return lane != nullptr; });
  if (audioOnly && silent && !sounds)
    throw std::runtime_error(Tr("Es ist keine Tonspur eingeschaltet."));
  if (plan.audio.normalize && !gif) {  // first pass: measure peak level
    std::vector<double> peaks(trackCount, 0.0);
    for (size_t i = 0; i < sources.size(); ++i) MeasurePeaks(sources[i].file.get(), static_cast<int>(i), plan, peaks);
    for (size_t i = 0; i < audio.size(); ++i)
      if (audio[i] && peaks[i] > 1e-4) audio[i]->SetNormalize(std::clamp(plan.audio.normalizeDb - 20 * std::log10(peaks[i]), -40.0, 40.0));
  }

  if (sounds && silent) audio.push_back(std::make_unique<AudioLane>(std::vector<const AVStream*>{}, EditTrack{}, plan.audio, plan.output.audioKbps));

  // mixing: only the first track is encoded, it gets the sum of all enabled tracks
  std::vector<AudioLane*> mixed;
  if (plan.output.mixTracks)
    for (auto& lane : audio)
      if (lane) mixed.push_back(lane.get());
  if (mixed.size() < 2) mixed.clear();
  // the music goes into the first track, that is the one every player plays
  if (sounds && mixed.empty()) mixed.push_back(std::find_if(audio.begin(), audio.end(), [](const auto& lane) { return lane != nullptr; })->get());
  const std::unique_ptr<SoundLayers> music = sounds ? std::make_unique<SoundLayers>(plan) : nullptr;
  int64_t mixedSamples = 0;
  for (AudioLane* lane : mixed) lane->SetMixSink();
  Dynamics mixLimiter(false, true);  // the sum of several tracks must not clip
  const auto drainMix = [&] {
    if (mixed.empty()) return;
    size_t n = SIZE_MAX;
    for (AudioLane* lane : mixed) n = std::min(n, lane->Queue().size() / 2);
    if (n == 0) return;
    std::vector<float> sum(n * 2, 0.0f);
    for (AudioLane* lane : mixed) {
      std::vector<float>& q = lane->Queue();
      for (size_t i = 0; i < n * 2; ++i) sum[i] += q[i];
      q.erase(q.begin(), q.begin() + static_cast<std::ptrdiff_t>(n * 2));
    }
    if (music) music->Mix(sum.data(), mixedSamples, n);
    mixedSamples += static_cast<int64_t>(n);
    mixLimiter.Process(sum.data(), n);
    for (float& v : sum) v = std::clamp(v, -1.0f, 1.0f);
    mixed.front()->PushMixed(sum.data(), n);
  };

  Muxer mux;
  if (!scan) mux.Open(outFile, Muxer::Mode::Clip);
  video.AddTo(mux);
  for (auto& lane : audio)
    if (lane && (std::find(mixed.begin(), mixed.end(), lane.get()) == mixed.end() || lane.get() == mixed.front())) lane->AddTo(mux);
  if (!scan) mux.WriteHeader();

  AvPacketPtr pkt = MakePacket();
  double outStart = 0;
  int64_t outSamples = 0;
  std::unique_ptr<Overlap> overlap;  // the end of the segment before, while it lies under the current one
  for (const EditSegment& whole : plan.segments) {
    const auto [body, tail] = whole.under > 0 ? SplitUnder(whole) : std::pair{whole, EditSegment{}};
    const EditSegment& s = body;
    const Source& source = sources[static_cast<size_t>(s.source)];
    AVFormatContext* in = source.file.get();
    const int videoIndex = source.video;
    const double fileStart = source.start;
    const TimeMap map(s);
    const double outLength = map.OutputLength();
    const double absStart = fileStart + s.start, absEnd = fileStart + s.end;
    const int64_t samplesEnd = std::llround((outStart + outLength) * kRate);
    video.Begin(s, absStart, outStart, outLength);
    if (overlap) video.SetUnder([&] { return overlap->Next(); });
    for (auto& lane : audio)
      if (lane) lane->Begin(s, absStart, outLength, samplesEnd - outSamples);

    // Reads a piece of the file; withVideo = false: audio only (in the reverse run the video is fetched separately)
    const auto readSegment = [&](bool withVideo, double absStart, double absEnd) {
      // start a little earlier so the audio has fully settled too
      const int64_t target = static_cast<int64_t>(std::max(fileStart, absStart - 0.1) * AV_TIME_BASE);
      AvCheck(av_seek_frame(in, -1, target, AVSEEK_FLAG_BACKWARD), "Springen in der Datei");
      const auto allFinished = [&] {
        return (!withVideo || video.Finished()) && std::all_of(audio.begin(), audio.end(), [](const auto& lane) { return !lane || lane->Finished(); });
      };
      int read = 0;
      double readEnd = 0;  // end of what has been read so far
      while (!allFinished() && (read = av_read_frame(in, pkt.get())) >= 0) {
        const int i = pkt->stream_index;
        const int track = source.lanes[static_cast<size_t>(i)];
        const int64_t ts = pkt->pts != AV_NOPTS_VALUE ? pkt->pts : pkt->dts;
        const double at = ts != AV_NOPTS_VALUE ? static_cast<double>(ts) * av_q2d(in->streams[i]->time_base) : absStart;
        if (ts != AV_NOPTS_VALUE)
          readEnd = std::max(readEnd, at + static_cast<double>(std::max<int64_t>(pkt->duration, 0)) * av_q2d(in->streams[i]->time_base));
        if (i == videoIndex) {
          if (withVideo) video.Decode(pkt.get());
        } else if (track >= 0 && audio[static_cast<size_t>(track)] && at < absEnd) {
          audio[static_cast<size_t>(track)]->Decode(pkt.get());
          drainMix();
        }
        av_packet_unref(pkt.get());
        if ((video.Finished() || !withVideo) && at > absEnd + 1) break;  // an audio track ends earlier than the video
        const double done = audioOnly ? outStart + std::clamp((at - absStart) / std::max(s.speed, 0.1), 0.0, outLength) : video.OutputTime();
        onProgress(std::clamp(done / total, 0.0, 1.0));
      }
      if (read != AVERROR_EOF) AvCheck(read, "Quelldatei lesen");  // otherwise a too short export would be created silently
      else if (absStart > readEnd + 0.5)                          // rounding leftovers at the end of the file are allowed
        throw std::runtime_error(Tr("Ein Segment liegt hinter dem Ende des Videos."));
    };

    if (s.reverse && !s.gap && !s.freeze) {
      readSegment(false, absStart, absEnd);
      if (!video.Off()) video.RenderReversed(in, fileStart, pkt.get(), [&] { onProgress(std::clamp(video.OutputTime() / total, 0.0, 1.0)); });
    } else if (!s.gap) {
      readSegment(true, absStart, absEnd);
    }
    video.End();
    for (auto& lane : audio)
      if (lane) lane->End();
    drainMix();
    outStart += outLength;
    outSamples = samplesEnd;
    overlap.reset();
    if (whole.under <= 0) continue;
    // what lies under the next segment: its sound at once, its pictures one by one as they are needed
    const double from = fileStart + tail.start, to = fileStart + tail.end;
    for (auto& lane : audio)
      if (lane) lane->Begin(tail, from, whole.under, std::llround(whole.under * kRate), true);
    if (!tail.freeze) readSegment(false, from, to);
    for (auto& lane : audio)
      if (lane) lane->End();
    if (!video.Off()) overlap = std::make_unique<Overlap>(s.source == 0 ? inPath : plan.sources[static_cast<size_t>(s.source) - 1], plan, sources, tail, outStart, whole.under, video.At());
  }
  video.Flush();
  drainMix();
  for (auto& lane : audio)
    if (lane) lane->Flush();
  if (!scan) mux.Close();
  onProgress(1);
  EditResult result{video.OutputTime(), video.Width(), video.Height(), video.EncoderName(), {}};
  result.warnings = std::move(warnings);
  return result;
}

} // namespace

EditResult RenderEdit(const std::string& inPath, const std::wstring& outFile, const EditSpec& spec,
                      const std::function<void(double)>& onProgress) {
  if (!spec.output.gif) return RenderPass(inPath, outFile, spec, onProgress);
  EditSpec plan = spec;
  plan.output.audioOnly = false;
  if (plan.output.fps < 1) plan.output.fps = 15;
  plan.output.fps = std::min(plan.output.fps, 50.0);  // browsers play display durations shorter than 0.02 s slowed down
  GifImage gif;
  RenderPass(inPath, outFile, plan, [&](double done) { onProgress(done / 2); }, &gif, true);
  gif.Build();
  return RenderPass(inPath, outFile, plan, [&](double done) { onProgress(0.5 + done / 2); }, &gif);
}

void RenderStill(const std::string& inPath, const std::wstring& outFile, const EditSpec& spec, double sequenceSec, int maxWidth) {
  if (spec.segments.empty()) throw std::runtime_error(Tr("Es ist kein Segment übrig."));
  for (const EditSegment& s : spec.segments)
    if (s.start < -0.01 || !(s.end > s.start) || s.speed < 0.1 || s.speed > 10) throw std::runtime_error(Tr("Ungültiges Segment."));
  if (!(spec.cropW > 0) || !(spec.cropH > 0) || spec.cropX < -0.01 || spec.cropY < -0.01)
    throw std::runtime_error(Tr("Ungültiger Bildausschnitt."));
  const EditSpec plan = MakePlan(spec);

  const std::vector<Source> sources = OpenSources(inPath, spec);
  VideoLane video(sources, plan, VideoLane::Use::Still);

  // Which segment is at this spot of the finished clip?
  const EditSegment* seg = &plan.segments.back();
  double at = 0, u = TimeMap(*seg).OutputLength();
  for (const EditSegment& s : plan.segments) {
    const double length = TimeMap(s).OutputLength() - s.under;
    if (sequenceSec < at + length) {
      seg = &s;
      u = std::max(0.0, sequenceSec - at);
      break;
    }
    at += length;
  }
  const auto load = [&](const EditSegment& s, double offset) {
    const Source& source = sources[static_cast<size_t>(s.source)];
    const double length = s.end - s.start;
    video.LoadStill(source.file.get(), source.start, source.start + s.start + std::clamp(s.freeze ? 0 : s.reverse ? length - offset : offset, 0.0, length));
  };
  const auto startOf = [&](const EditSegment& s) { return sources[static_cast<size_t>(s.source)].start + s.start; };
  const TimeMap map(*seg);
  u = std::min(u, std::max(0.0, map.OutputLength() - 0.001));
  if (seg != &plan.segments.front() && seg->ghost > 0 && u < seg->ghost) {  // in a transition: first the last picture of the segment before
    const EditSegment& prev = *(seg - 1);
    const TimeMap before(prev);
    const double length = before.OutputLength(), then = prev.under > 0 ? length - prev.under + u : length - 0.02;  // overlapping: it goes on
    video.Begin(prev, startOf(prev), 0, length);
    load(prev, prev.under > 0 ? before.ToSource(then) : before.length - 0.05);
    video.StillFrame(std::max(0.0, then), -1);
  }
  video.Begin(*seg, startOf(*seg), 0, map.OutputLength());
  if (!seg->gap) load(*seg, map.ToSource(u));
  const AvFramePtr frame = video.StillFrame(u, sequenceSec);
  WriteBmp(*frame, outFile, maxWidth);
}

WaveInfo ReadWaveform(const std::string& inPath, int buckets) {
  if (buckets != 0 && (buckets < 10 || buckets > 20000)) throw std::runtime_error(Tr("Ungültige Anzahl von Abschnitten."));
  FormatPtr in = OpenInput(inPath);
  WaveInfo info;
  info.durationSec = in->duration > 0 ? static_cast<double>(in->duration) / AV_TIME_BASE : 0;
  if (info.durationSec <= 0) throw std::runtime_error(Tr("Die Länge des Videos ist unbekannt."));

  struct Lane {
    AvCodecCtxPtr dec;
    StereoResampler resampler;
    size_t index = 0;
  };
  std::vector<Lane> lanes(in->nb_streams);
  const int videoIndex = av_find_best_stream(in.get(), AVMEDIA_TYPE_VIDEO, -1, -1, nullptr, 0);
  for (unsigned i = 0; i < in->nb_streams; ++i) {
    AVStream* s = in->streams[i];
    if (static_cast<int>(i) == videoIndex) {
      info.width = s->codecpar->width;
      info.height = s->codecpar->height;
      info.fps = av_q2d(FrameRateOf(in.get(), s));
    }
    if (s->codecpar->codec_type != AVMEDIA_TYPE_AUDIO) {
      s->discard = AVDISCARD_ALL;
      continue;
    }
    lanes[i].index = info.tracks.size();
    lanes[i].dec = OpenAudioDecoder(s);
    info.tracks.push_back({TitleOf(s), std::vector<int>(static_cast<size_t>(buckets), 0)});
  }

  const double fileStart = StartOf(in.get());
  AvPacketPtr pkt = MakePacket();
  AvFramePtr frame = MakeFrame();
  // 0 segments: only length, picture size and track names, without reading the whole file
  while (buckets > 0 && !info.tracks.empty() && av_read_frame(in.get(), pkt.get()) >= 0) {
    Lane& lane = lanes[static_cast<size_t>(pkt->stream_index)];
    if (lane.dec && avcodec_send_packet(lane.dec.get(), pkt.get()) >= 0) {
      while (avcodec_receive_frame(lane.dec.get(), frame.get()) == 0) {
        const std::vector<float>& pcm = lane.resampler.Convert(frame.get());
        const double at = static_cast<double>(frame->best_effort_timestamp) * av_q2d(in->streams[pkt->stream_index]->time_base) - fileStart;
        std::vector<int>& peaks = info.tracks[lane.index].peaks;
        for (size_t i = 0; i + 1 < pcm.size(); i += 2) {
          const double bucket = (at + static_cast<double>(i / 2) / kRate) / info.durationSec * buckets;
          if (bucket < 0 || bucket >= buckets) continue;
          const int level = static_cast<int>(std::min(1.0f, std::max(std::abs(pcm[i]), std::abs(pcm[i + 1]))) * 100);
          int& peak = peaks[static_cast<size_t>(bucket)];
          peak = std::max(peak, level);
        }
        av_frame_unref(frame.get());
      }
    }
    av_packet_unref(pkt.get());
  }
  return info;
}

} // namespace wrenclip
