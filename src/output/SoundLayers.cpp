// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "output/SoundLayers.h"

#include <algorithm>
#include <cmath>
#include <stdexcept>

#include "encode/FFmpeg.h"
#include "util/Lang.h"

namespace wrenclip {

namespace {
constexpr int kRate = 48000;
constexpr size_t kStep = 64;  // the volume is computed this often, in between it runs straight
}

struct SoundLayers::Layer {
  EditSound sound;
  AVFormatContext* in = nullptr;
  AvCodecCtxPtr decoder;
  SwrContext* swr = nullptr;
  int stream = -1;
  double fileStart = 0;
  AvPacketPtr packet = MakePacket();
  AvFramePtr frame = MakeFrame();
  std::vector<float> data;  // stereo, begins at sample "first" of the file
  int64_t first = 0;
  bool placed = false, ended = false;

  ~Layer() {
    swr_free(&swr);
    avformat_close_input(&in);
  }

  int64_t End() const { return first + static_cast<int64_t>(data.size() / 2); }

  void Open(int64_t from) {
    AvCheck(avformat_open_input(&in, sound.file.c_str(), nullptr, nullptr), "Datei kann nicht geöffnet werden");
    AvCheck(avformat_find_stream_info(in, nullptr), "Datei kann nicht gelesen werden");
    fileStart = in->start_time != AV_NOPTS_VALUE ? static_cast<double>(in->start_time) / AV_TIME_BASE : 0;
    const AVCodec* codec = nullptr;
    stream = av_find_best_stream(in, AVMEDIA_TYPE_AUDIO, -1, -1, &codec, 0);
    if (stream < 0 || !codec) throw std::runtime_error(Tr("Ein Ton der Musikspur kann nicht gelesen werden."));
    for (unsigned i = 0; i < in->nb_streams; ++i)
      if (static_cast<int>(i) != stream) in->streams[i]->discard = AVDISCARD_ALL;
    decoder.reset(avcodec_alloc_context3(codec));
    AvCheck(avcodec_parameters_to_context(decoder.get(), in->streams[stream]->codecpar), "Datei kann nicht gelesen werden");
    decoder->pkt_timebase = in->streams[stream]->time_base;
    AvCheck(avcodec_open2(decoder.get(), codec, nullptr), "Datei kann nicht gelesen werden");
    const double sec = static_cast<double>(from) / kRate - 0.2;  // a little earlier, the decoder has to settle
    if (sec > 0) av_seek_frame(in, -1, std::llround((sec + fileStart) * AV_TIME_BASE), AVSEEK_FLAG_BACKWARD);
  }

  // Reads on until the sample is there, or the file is over
  void ReadTo(int64_t to) {
    while (!ended && (!placed || End() < to)) {
      const int r = av_read_frame(in, packet.get());
      if (r < 0) ended = true;
      if (r >= 0 && packet->stream_index != stream) {
        av_packet_unref(packet.get());
        continue;
      }
      if (avcodec_send_packet(decoder.get(), r < 0 ? nullptr : packet.get()) >= 0)
        while (avcodec_receive_frame(decoder.get(), frame.get()) >= 0) {
          Append();
          av_frame_unref(frame.get());
        }
      if (r >= 0) av_packet_unref(packet.get());
    }
  }

  void Append() {
    const AVFrame* f = frame.get();
    if (f->nb_samples <= 0 || f->sample_rate <= 0) return;
    if (!swr) {
      const AVChannelLayout stereo = AV_CHANNEL_LAYOUT_STEREO;
      AvCheck(swr_alloc_set_opts2(&swr, &stereo, AV_SAMPLE_FMT_FLT, kRate, &f->ch_layout, static_cast<AVSampleFormat>(f->format), f->sample_rate, 0, nullptr), "Tonumwandlung");
      AvCheck(swr_init(swr), "Tonumwandlung");
    }
    if (!placed) {
      placed = true;
      if (f->best_effort_timestamp != AV_NOPTS_VALUE)
        first = std::llround((static_cast<double>(f->best_effort_timestamp) * av_q2d(in->streams[stream]->time_base) - fileStart) * kRate);
    }
    const int room = swr_get_out_samples(swr, f->nb_samples);
    if (room <= 0) return;
    const size_t before = data.size();
    data.resize(before + static_cast<size_t>(room) * 2);
    uint8_t* dst = reinterpret_cast<uint8_t*>(data.data() + before);
    const int got = swr_convert(swr, &dst, room, const_cast<const uint8_t**>(f->extended_data), f->nb_samples);
    data.resize(before + static_cast<size_t>(std::max(got, 0)) * 2);
  }

  void Drop(int64_t before) {
    const int64_t n = std::clamp<int64_t>(before - first, 0, static_cast<int64_t>(data.size() / 2));
    data.erase(data.begin(), data.begin() + static_cast<std::ptrdiff_t>(n * 2));
    first += n;
  }
};

SoundLayers::SoundLayers(const EditSpec& spec) : duck_(spec.duck) {
  for (const EditSound& s : spec.sounds) {
    if (!(s.end > s.start) || s.end <= 0) continue;
    layers_.push_back(std::make_unique<Layer>());
    layers_.back()->sound = s;
  }
}

SoundLayers::~SoundLayers() = default;

double SoundLayers::DuckAt(double t) const {
  if (duck_.empty()) return 0;
  const auto next = std::upper_bound(duck_.begin(), duck_.end(), t, [](double v, const EditLevel& l) { return v < l.t; });
  if (next == duck_.begin()) return duck_.front().db;
  const EditLevel& a = *(next - 1);
  if (next == duck_.end()) return a.db;
  return a.db + (next->db - a.db) * (t - a.t) / std::max(next->t - a.t, 1e-6);
}

void SoundLayers::Mix(float* stereo, int64_t at, size_t frames) {
  const int64_t to = at + static_cast<int64_t>(frames);
  for (const auto& l : layers_) {
    const EditSound& s = l->sound;
    const int64_t start = std::llround(s.start * kRate), end = std::llround(s.end * kRate), shift = std::llround(s.from * kRate) - start;
    const int64_t a = std::max(at, start), b = std::min(to, end);  // in the clip; plus "shift" = in the file
    if (a >= b) continue;
    if (!l->in) l->Open(a + shift);
    l->ReadTo(b + shift);
    const auto level = [&](int64_t sample) {
      const double t = static_cast<double>(sample) / kRate;
      double v = std::pow(10.0, (s.gainDb + (s.duck ? DuckAt(t) : 0)) / 20);
      if (s.fadeIn > 0) v *= std::clamp((t - s.start) / s.fadeIn, 0.0, 1.0);
      if (s.fadeOut > 0) v *= std::clamp((s.end - t) / s.fadeOut, 0.0, 1.0);
      return v;
    };
    for (int64_t i = a; i < b; i += kStep) {
      const int64_t stop = std::min<int64_t>(b, i + kStep);
      const double from = level(i), step = (level(stop) - from) / static_cast<double>(stop - i);
      for (int64_t k = std::max(i, l->first - shift); k < std::min(stop, l->End() - shift); ++k) {
        const float v = static_cast<float>(from + step * static_cast<double>(k - i));
        const float* src = l->data.data() + (k + shift - l->first) * 2;
        stereo[(k - at) * 2] += src[0] * v;
        stereo[(k - at) * 2 + 1] += src[1] * v;
      }
    }
    l->Drop(b + shift);
  }
}

} // namespace wrenclip
