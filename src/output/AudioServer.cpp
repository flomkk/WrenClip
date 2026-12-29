// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "output/AudioServer.h"

#include <windows.h>

#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstdlib>
#include <vector>

#include "encode/FFmpeg.h"

namespace wrenclip {

namespace {

constexpr int kRate = 48000;
constexpr int32_t kMagic = 0x4143434C;
constexpr int64_t kLead = kRate / 5;             // decode this much earlier after a seek, the decoder has to settle
constexpr int64_t kReadOn = kRate * 3;           // up to here reading on is faster than seeking
constexpr int64_t kLate = kRate;                 // a track without data this far behind the others is silent there

struct Track {
  int stream = -1;
  AvCodecCtxPtr decoder;
  SwrContext* swr = nullptr;
  std::vector<int16_t> data;  // stereo, starts at sample "first"
  int64_t first = 0;
  bool placed = false;        // position known since the last seek

  int64_t End() const { return first + static_cast<int64_t>(data.size() / 2); }
};

class Server {
 public:
  explicit Server(const std::string& path) {
    AvCheck(avformat_open_input(&in_, path.c_str(), nullptr, nullptr), "Datei kann nicht geöffnet werden");
    AvCheck(avformat_find_stream_info(in_, nullptr), "Datei kann nicht gelesen werden");
    start_ = in_->start_time != AV_NOPTS_VALUE ? static_cast<double>(in_->start_time) / AV_TIME_BASE : 0;
    for (unsigned i = 0; i < in_->nb_streams; ++i) {
      AVStream* s = in_->streams[i];
      if (s->codecpar->codec_type != AVMEDIA_TYPE_AUDIO) {
        s->discard = AVDISCARD_ALL;
        continue;
      }
      Track t;
      t.stream = static_cast<int>(i);
      const AVCodec* codec = avcodec_find_decoder(s->codecpar->codec_id);
      t.decoder.reset(codec ? avcodec_alloc_context3(codec) : nullptr);
      // a track that can't be decoded stays silent, so that the numbering is right
      if (t.decoder && (avcodec_parameters_to_context(t.decoder.get(), s->codecpar) < 0 || avcodec_open2(t.decoder.get(), codec, nullptr) < 0)) t.decoder.reset();
      if (t.decoder) t.decoder->pkt_timebase = s->time_base;
      tracks_.push_back(std::move(t));
    }
    if (tracks_.empty()) throw std::runtime_error("no audio track");
  }

  ~Server() {
    for (Track& t : tracks_) swr_free(&t.swr);
    avformat_close_input(&in_);
  }

  void Serve(int64_t from) {
    if (from < base_ || from > base_ + kReadOn) Seek(from);
    base_ = from;
    const int64_t to = from + kAudioBlock;
    while (!ended_ && std::any_of(tracks_.begin(), tracks_.end(), [&](const Track& t) { return t.decoder && t.End() < to; })) {
      int64_t furthest = 0;
      for (const Track& t : tracks_) furthest = std::max(furthest, t.End());
      if (furthest > to + kLate) break;
      ReadPacket();
    }
    out_.assign(static_cast<size_t>(kAudioBlock) * 2, 0);
    const int32_t head[2] = {kMagic, static_cast<int32_t>(tracks_.size())};
    Write(head, sizeof(head));
    Write(&from, sizeof(from));
    for (Track& t : tracks_) {
      std::fill(out_.begin(), out_.end(), int16_t{0});
      const int64_t a = std::max(from, t.first), b = std::min(to, t.End());
      if (a < b) std::copy(t.data.begin() + (a - t.first) * 2, t.data.begin() + (b - t.first) * 2, out_.begin() + (a - from) * 2);
      Write(out_.data(), out_.size() * sizeof(int16_t));
      const int64_t drop = std::clamp<int64_t>(from - t.first, 0, static_cast<int64_t>(t.data.size() / 2));
      t.data.erase(t.data.begin(), t.data.begin() + drop * 2);
      t.first += drop;
    }
  }

 private:
  void Seek(int64_t from) {
    const double sec = std::max<double>(0, static_cast<double>(from - kLead) / kRate) + start_;
    if (av_seek_frame(in_, -1, std::llround(sec * AV_TIME_BASE), AVSEEK_FLAG_BACKWARD) < 0) av_seek_frame(in_, -1, 0, AVSEEK_FLAG_ANY | AVSEEK_FLAG_BACKWARD);
    for (Track& t : tracks_) {
      if (t.decoder) avcodec_flush_buffers(t.decoder.get());
      swr_free(&t.swr);
      t.data.clear();
      t.first = 0;
      t.placed = false;
    }
    base_ = from;
    ended_ = false;
  }

  void ReadPacket() {
    const int r = av_read_frame(in_, packet_.get());
    if (r < 0) {
      ended_ = true;
      for (Track& t : tracks_)
        if (t.decoder && avcodec_send_packet(t.decoder.get(), nullptr) >= 0) Receive(t);
      return;
    }
    for (Track& t : tracks_)
      if (t.stream == packet_->stream_index && t.decoder && avcodec_send_packet(t.decoder.get(), packet_.get()) >= 0) Receive(t);
    av_packet_unref(packet_.get());
  }

  void Receive(Track& t) {
    AVFrame* f = frame_.get();
    while (avcodec_receive_frame(t.decoder.get(), f) >= 0) {
      Append(t, f);
      av_frame_unref(f);
    }
  }

  void Append(Track& t, const AVFrame* f) {
    if (f->nb_samples <= 0 || f->sample_rate <= 0) return;
    if (!t.swr) {
      const AVChannelLayout stereo = AV_CHANNEL_LAYOUT_STEREO;
      if (swr_alloc_set_opts2(&t.swr, &stereo, AV_SAMPLE_FMT_S16, kRate, &f->ch_layout, static_cast<AVSampleFormat>(f->format), f->sample_rate, 0, nullptr) < 0 ||
          swr_init(t.swr) < 0) {
        swr_free(&t.swr);
        return;
      }
    }
    int64_t at = t.End();
    if (f->best_effort_timestamp != AV_NOPTS_VALUE) {
      const double sec = f->best_effort_timestamp * av_q2d(in_->streams[t.stream]->time_base) - start_;
      const int64_t stamp = std::llround(sec * kRate);
      if (!t.placed) at = stamp;
      else if (stamp > at + kRate / 20) at = stamp;  // a real gap; smaller deviations are only rounding in the container
    }
    if (!t.placed) t.first = at, t.placed = true;
    const int room = swr_get_out_samples(t.swr, f->nb_samples);
    if (room <= 0) return;
    if (at > t.End()) t.data.resize(t.data.size() + static_cast<size_t>(std::min<int64_t>(at - t.End(), kRate * 60)) * 2, 0);
    const size_t before = t.data.size();
    t.data.resize(before + static_cast<size_t>(room) * 2);
    uint8_t* dst = reinterpret_cast<uint8_t*>(t.data.data() + before);
    const int got = swr_convert(t.swr, &dst, room, const_cast<const uint8_t**>(f->extended_data), f->nb_samples);
    t.data.resize(before + static_cast<size_t>(std::max(got, 0)) * 2);
  }

  static void Write(const void* data, size_t size) {
    const HANDLE out = GetStdHandle(STD_OUTPUT_HANDLE);
    const char* p = static_cast<const char*>(data);
    while (size > 0) {
      DWORD written = 0;
      if (!WriteFile(out, p, static_cast<DWORD>(size), &written, nullptr) || written == 0) TerminateProcess(GetCurrentProcess(), 0);  // the editor is gone
      p += written;
      size -= written;
    }
  }

  AVFormatContext* in_ = nullptr;
  double start_ = 0;
  std::vector<Track> tracks_;
  AvPacketPtr packet_ = MakePacket();
  AvFramePtr frame_ = MakeFrame();
  std::vector<int16_t> out_;
  int64_t base_ = 0;
  bool ended_ = false;
};

} // namespace

void RunAudioServer(const std::string& inPath) {
  Server server(inPath);
  const HANDLE in = GetStdHandle(STD_INPUT_HANDLE);
  std::string line;
  char buf[256];
  DWORD got = 0;
  while (ReadFile(in, buf, sizeof(buf), &got, nullptr) && got > 0)
    for (DWORD i = 0; i < got; ++i) {
      if (buf[i] != '\n') {
        if (line.size() < 32) line += buf[i];
        continue;
      }
      char* end = nullptr;
      const long long from = std::strtoll(line.c_str(), &end, 10);
      if (end != line.c_str()) server.Serve(std::clamp<long long>(from, 0, 48000ll * 3600 * 100));
      line.clear();
    }
}

} // namespace wrenclip
