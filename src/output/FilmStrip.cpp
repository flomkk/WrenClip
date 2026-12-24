// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "output/FilmStrip.h"

extern "C" {
#include <libavcodec/avcodec.h>
#include <libavformat/avformat.h>
#include <libavutil/avutil.h>
#include <libavutil/imgutils.h>
#include <libswscale/swscale.h>
}

#include <algorithm>
#include <cmath>
#include <atomic>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <functional>
#include <memory>
#include <stdexcept>
#include <thread>
#include <vector>

#include "util/Lang.h"

namespace wrenclip {

namespace {

[[noreturn]] void Fail(const char* what, int err) {
  char buf[AV_ERROR_MAX_STRING_SIZE] = {};
  av_strerror(err, buf, sizeof(buf));
  throw std::runtime_error(std::string(Tr(what)) + ": " + buf);
}

constexpr int kMaxPackets = 1200;         // per thumbnail; no keyframe lies further back than this
constexpr double kKeyframeOnlySec = 2.5;  // from this frame spacing on, the keyframe before the target time is enough
constexpr double kReadOnSec = 1.5;        // this close to the last frame, reading continues instead of seeking again

struct FormatCtx {
  AVFormatContext* p = nullptr;
  ~FormatCtx() {
    if (p) avformat_close_input(&p);
  }
};
struct CodecCtx {
  AVCodecContext* p = nullptr;
  ~CodecCtx() { avcodec_free_context(&p); }
};
struct FramePtr {
  AVFrame* p = av_frame_alloc();
  ~FramePtr() { av_frame_free(&p); }
};
struct PacketPtr {
  AVPacket* p = av_packet_alloc();
  ~PacketPtr() { av_packet_free(&p); }
};
struct SwsPtr {
  SwsContext* p = nullptr;
  ~SwsPtr() { sws_freeContext(p); }
};

void PutLe32(std::vector<uint8_t>& v, uint32_t x) {
  for (int i = 0; i < 4; ++i) v.push_back(static_cast<uint8_t>(x >> (8 * i)));
}
void PutLe16(std::vector<uint8_t>& v, uint16_t x) {
  v.push_back(static_cast<uint8_t>(x));
  v.push_back(static_cast<uint8_t>(x >> 8));
}

// Its own handle on the file: several of them work side by side, each on its own frames
class Reader {
 public:
  // first: already open handle on the same file whose track data is taken over (nullptr for the first one)
  Reader(const std::string& path, const Reader* first) {
    int r = avformat_open_input(&in_.p, path.c_str(), nullptr, nullptr);
    if (r < 0) Fail("Datei kann nicht geöffnet werden", r);
    // In MKV and MP4 the tracks are in the file header: what the first handle determined also applies here. The analysis
    // (find_stream_info) would cost about 0.2 s per handle.
    const bool known = first && (std::strstr(in_.p->iformat->name, "matroska") || std::strstr(in_.p->iformat->name, "mov")) &&
                       in_.p->nb_streams == first->in_.p->nb_streams;
    if (!known) {
      r = avformat_find_stream_info(in_.p, nullptr);
      if (r < 0) Fail("Datei kann nicht gelesen werden", r);
    }
    videoIndex_ = known ? first->videoIndex_ : av_find_best_stream(in_.p, AVMEDIA_TYPE_VIDEO, -1, -1, nullptr, 0);
    if (videoIndex_ < 0) throw std::runtime_error(Tr("Die Datei enthält keinen Videostream."));
    stream_ = in_.p->streams[videoIndex_];
    for (unsigned i = 0; i < in_.p->nb_streams; ++i)
      if (static_cast<int>(i) != videoIndex_) in_.p->streams[i]->discard = AVDISCARD_ALL;

    const AVCodecParameters* par = known ? first->stream_->codecpar : stream_->codecpar;
    const AVCodec* decoder = avcodec_find_decoder(par->codec_id);
    if (!decoder) throw std::runtime_error(Tr("Kein Decoder für dieses Videoformat verfügbar."));
    codec_.p = avcodec_alloc_context3(decoder);
    if (!codec_.p) throw std::runtime_error(Tr("Speicher für Decoder nicht verfügbar."));
    r = avcodec_parameters_to_context(codec_.p, par);
    if (r < 0) Fail("Decoder-Parameter", r);
    codec_.p->skip_loop_filter = AVDISCARD_ALL;  // faster, not visible at this size
    codec_.p->thread_count = 1;  // the work is spread over several readers
    r = avcodec_open2(codec_.p, decoder, nullptr);
    if (r < 0) Fail("Decoder kann nicht geöffnet werden", r);

    if (known) {
      duration_ = first->duration_;
      fileStart_ = first->fileStart_;
      return;
    }
    duration_ = in_.p->duration > 0 ? static_cast<double>(in_.p->duration) / AV_TIME_BASE : 0;
    if (duration_ <= 0 && stream_->duration > 0) duration_ = stream_->duration * av_q2d(stream_->time_base);
    if (duration_ <= 0) throw std::runtime_error(Tr("Die Länge des Videos ist unbekannt."));
    fileStart_ = in_.p->start_time != AV_NOPTS_VALUE ? static_cast<double>(in_.p->start_time) / AV_TIME_BASE : 0;
  }

  double Duration() const { return duration_; }
  void KeyframesOnly(bool on) {
    keyframeOnly_ = on;
    have_ = ended_ = fileEnd_ = false;
    keyAt_ = AV_NOPTS_VALUE;
  }
  // number of the keyframe of the position according to the file's index, -1 without an index
  int Key(double sec) const {
    const int64_t ts = static_cast<int64_t>((fileStart_ + sec) / av_q2d(stream_->time_base));
    return av_index_search_timestamp(stream_, ts, AVSEEK_FLAG_BACKWARD);
  }
  // loads the index (for MKV only on the first seek)
  void LoadIndex() { av_seek_frame(in_.p, -1, static_cast<int64_t>((fileStart_ + duration_ / 2) * AV_TIME_BASE), AVSEEK_FLAG_BACKWARD); }
  // aspect ratio of the picture as it is shown
  double Aspect() const {
    const AVRational sar = av_guess_sample_aspect_ratio(in_.p, stream_, nullptr);
    const double pixel = sar.num > 0 && sar.den > 0 ? av_q2d(sar) : 1.0;
    return stream_->codecpar->height > 0 ? pixel * stream_->codecpar->width / stream_->codecpar->height : 16.0 / 9;
  }

  // Writes the picture of the position (seconds from the start) to dst; false if none can be read there
  bool Grab(double sec, uint8_t* dst, int stride, int width, int height) {
    const double target = fileStart_ + sec;
    // short clips: several positions fall on the same frame
    const bool same = have_ && !keyframeOnly_ && (target > at_ ? ended_ && fileEnd_ : target > before_);
    if (!same && !Find(target)) return false;
    sws_.p = sws_getCachedContext(sws_.p, best_.p->width, best_.p->height, static_cast<AVPixelFormat>(best_.p->format), width, height,
                                  AV_PIX_FMT_BGR24, SWS_BILINEAR, nullptr, nullptr, nullptr);
    if (!sws_.p) return false;
    uint8_t* planes[4] = {dst, nullptr, nullptr, nullptr};
    int strides[4] = {stride, 0, 0, 0};
    sws_scale(sws_.p, best_.p->data, best_.p->linesize, 0, best_.p->height, planes, strides);
    return true;
  }

 private:
  // First frame from the target time on; if there is none anymore (end of the video track), the last one before.
  // With a large gap only the keyframe: after its packet the decoder is flushed right away.
  bool Find(double target) {
    const bool readOn = have_ && !keyframeOnly_ && !ended_ && target > at_ && (target - at_ <= kReadOnSec || SameGop(at_, target));
    if (!readOn) {
      if (av_seek_frame(in_.p, -1, static_cast<int64_t>(target * AV_TIME_BASE), AVSEEK_FLAG_BACKWARD) < 0) return false;
      avcodec_flush_buffers(codec_.p);
      have_ = ended_ = fileEnd_ = false;
    }
    bool reached = false, keySent = false, drained = false;
    for (int packets = 0; !ended_;) {
      while (!reached && avcodec_receive_frame(codec_.p, frame_.p) >= 0) {
        const int64_t pts = frame_.p->best_effort_timestamp;
        before_ = have_ ? at_ : -1e9;
        at_ = pts == AV_NOPTS_VALUE ? target : pts * av_q2d(stream_->time_base);
        reached = at_ >= target;
        av_frame_unref(best_.p);
        av_frame_move_ref(best_.p, frame_.p);
        have_ = true;
        keyAt_ = keyframeOnly_ ? sentKey_ : AV_NOPTS_VALUE;
      }
      if (reached) break;
      if (drained) {
        ended_ = true;
        break;
      }
      const bool more = !keySent && packets < kMaxPackets;
      if (more && av_read_frame(in_.p, packet_.p) >= 0) {
        if (packet_.p->stream_index == videoIndex_) {
          ++packets;
          if (keyframeOnly_ && !keySent && (packet_.p->flags & AV_PKT_FLAG_KEY)) {
            // same keyframe as just now: already decoded
            if (packet_.p->pts != AV_NOPTS_VALUE && packet_.p->pts == keyAt_) {
              av_packet_unref(packet_.p);
              have_ = true;
              break;
            }
            sentKey_ = packet_.p->pts;
          }
          if (!keyframeOnly_ || (packet_.p->flags & AV_PKT_FLAG_KEY)) {
            const int sent = avcodec_send_packet(codec_.p, packet_.p);  // a damaged packet is skipped
            keySent = keyframeOnly_ && sent >= 0;
          }
        }
        av_packet_unref(packet_.p);
      } else {
        fileEnd_ = more;
        avcodec_send_packet(codec_.p, nullptr);  // fetch the frames still waiting in the decoder
        drained = true;
      }
    }
    return have_;
  }

  // Do both times lie after the same keyframe (and does the index also know the next one)?
  bool SameGop(double a, double b) const {
    const int ka = Key(a - fileStart_), kb = Key(b - fileStart_);
    return ka >= 0 && ka == kb && kb + 1 < avformat_index_get_entries_count(stream_);
  }

  bool keyframeOnly_ = false;
  int64_t keyAt_ = AV_NOPTS_VALUE;    // keyframe that is currently in best_
  int64_t sentKey_ = AV_NOPTS_VALUE;  // keyframe last given to the decoder
  FormatCtx in_;
  CodecCtx codec_;
  SwsPtr sws_;
  FramePtr frame_, best_;
  PacketPtr packet_;
  AVStream* stream_ = nullptr;
  int videoIndex_ = -1;
  double duration_ = 0, fileStart_ = 0;
  double at_ = 0, before_ = 0;  // time of the current frame and of the frame before
  bool have_ = false, ended_ = false, fileEnd_ = false;
};

void WriteBmp(const std::string& outBmpPath, const std::vector<uint8_t>& pixels, int stripWidth, int thumbHeight) {
  // write BMP: 14 bytes file header + 40 bytes info header, negative height = rows top to bottom
  std::vector<uint8_t> file;
  file.reserve(54 + pixels.size());
  file.push_back('B');
  file.push_back('M');
  PutLe32(file, static_cast<uint32_t>(54 + pixels.size()));
  PutLe32(file, 0);
  PutLe32(file, 54);
  PutLe32(file, 40);
  PutLe32(file, static_cast<uint32_t>(stripWidth));
  PutLe32(file, static_cast<uint32_t>(-thumbHeight));
  PutLe16(file, 1);
  PutLe16(file, 24);
  PutLe32(file, 0);
  PutLe32(file, static_cast<uint32_t>(pixels.size()));
  PutLe32(file, 2835);
  PutLe32(file, 2835);
  PutLe32(file, 0);
  PutLe32(file, 0);
  file.insert(file.end(), pixels.begin(), pixels.end());

  std::FILE* out = std::fopen(outBmpPath.c_str(), "wb");
  if (!out) throw std::runtime_error(Tr("Die Bilddatei kann nicht angelegt werden."));
  const size_t written = std::fwrite(file.data(), 1, file.size(), out);
  std::fclose(out);
  if (written != file.size()) throw std::runtime_error(Tr("Die Bilddatei konnte nicht vollständig geschrieben werden."));
}

} // namespace

int WriteFilmStrip(const std::string& inPath, const std::string& outBmpPath, int count, int thumbWidth, int thumbHeight,
                   const std::string& earlyBmpPath, const std::function<void()>& earlyReady) {
  if (count < 1 || count > 200 || thumbWidth < 0 || (thumbWidth > 0 && thumbWidth < 8) || thumbWidth > 1024 || thumbHeight < 8 || thumbHeight > 1024)
    throw std::runtime_error(Tr("Ungültige Größe oder Anzahl der Vorschaubilder."));

  Reader first(inPath, nullptr);
  const double durationSec = first.Duration();
  if (thumbWidth == 0) thumbWidth = std::clamp(static_cast<int>(std::lround(thumbHeight * first.Aspect())), 32, 480);

  // strip in memory: top-down, BGR24, rows padded to 4 bytes
  const int stripWidth = thumbWidth * count;
  const int rowBytes = (stripWidth * 3 + 3) & ~3;
  std::vector<uint8_t> pixels(static_cast<size_t>(rowBytes) * thumbHeight, 0);

  // Each thread takes a few neighboring positions: close together it just keeps reading instead of seeking again
  const bool keyframeOnly = durationSec / count > kKeyframeOnlySec;
  const int workers = std::clamp(static_cast<int>(std::thread::hardware_concurrency()) / 2, 1, 6);
  first.LoadIndex();
  // A job is neighboring positions after the same keyframe: it is read and decoded only once
  struct Job { int from, to; };
  std::vector<Job> jobs;
  for (int i = 0, key = -1; i < count; ++i) {
    const int k = first.Key(durationSec * (i + 0.5) / count);
    const int limit = k < 0 ? std::max(1, keyframeOnly ? 2 : count / workers) : std::max(1, count / workers);
    if (jobs.empty() || k != key || i - jobs.back().from >= limit) jobs.push_back({i, i});
    jobs.back().to = i + 1;
    key = k;
  }
  std::vector<std::unique_ptr<Reader>> readers(workers);  // stay open for the second pass
  const auto fill = [&](bool onlyKeys) {
    std::atomic<int> next = 0, decoded = 0;
    const auto work = [&](int w) {
      try {
        if (w > 0 && !readers[w]) readers[w] = std::make_unique<Reader>(inPath, &first);
        Reader& reader = w > 0 ? *readers[w] : first;
        reader.KeyframesOnly(onlyKeys);
        std::vector<uint8_t> thumb(static_cast<size_t>(thumbWidth) * 3 * thumbHeight);
        for (int j; (j = next.fetch_add(1)) < static_cast<int>(jobs.size());)
          for (int i = jobs[j].from; i < jobs[j].to; ++i) {
            if (!reader.Grab(durationSec * (i + 0.5) / count, thumb.data(), thumbWidth * 3, thumbWidth, thumbHeight)) continue;
            for (int y = 0; y < thumbHeight; ++y)
              std::memcpy(pixels.data() + static_cast<size_t>(y) * rowBytes + static_cast<size_t>(i) * thumbWidth * 3,
                          thumb.data() + static_cast<size_t>(y) * thumbWidth * 3, static_cast<size_t>(thumbWidth) * 3);
            ++decoded;
          }
      } catch (const std::exception&) {
        // The file can't be read right now: what the others managed counts
      }
    };
    {
      std::vector<std::jthread> threads;
      for (int i = 1; i < workers; ++i) threads.emplace_back(work, i);
      work(0);
    }
    return decoded.load();
  };
  // Decoding all frames in between takes several seconds for clips up to about 2 minutes: the keyframes first
  if (!keyframeOnly && !earlyBmpPath.empty() && fill(true) == count) {
    try {
      WriteBmp(earlyBmpPath, pixels, stripWidth, thumbHeight);
      if (earlyReady) earlyReady();
    } catch (const std::exception&) {
      // only the foretaste is missing, the exact frames still come
    }
  }
  const int decodedCount = fill(keyframeOnly);
  if (decodedCount == 0) throw std::runtime_error(Tr("Es konnte kein Vorschaubild dekodiert werden."));

  WriteBmp(outBmpPath, pixels, stripWidth, thumbHeight);
  return decodedCount;
}

} // namespace wrenclip
