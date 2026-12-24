// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "output/FrameServer.h"

#include <windows.h>

extern "C" {
#include <libavcodec/avcodec.h>
#include <libavformat/avformat.h>
#include <libavutil/avutil.h>
#include <libavutil/hwcontext.h>
#include <libswscale/swscale.h>
}

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cmath>
#include <condition_variable>
#include <cstdint>
#include <cstdlib>
#include <cstring>
#include <iterator>
#include <map>
#include <mutex>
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

constexpr uint32_t kMagic = 0x4653434C;
constexpr size_t kCacheBytes = 150u * 1024 * 1024;
constexpr double kHwDenseSec = 0.5;  // graphics card decoder: copying every frame back costs more than
constexpr int kHwSparse = 8;         // decoding, so far ahead of the target keep only every eighth one
constexpr int kMaxPackets = 1200;    // no keyframe lies further back than this
constexpr double kMaxGopSec = 12;    // further ahead always means a new seek
constexpr int kMaxThreads = 8;       // more frame threads only add startup time and load
// Shortly after a seek into another GOP, first wait for a newer request before the main decoder
// starts up: when dragging fast it almost always comes, and flushing it again right away is expensive
constexpr auto kSettle = std::chrono::milliseconds(10);
constexpr auto kJustJumped = std::chrono::milliseconds(40);

// ---- requests from stdin: only the newest counts ----

struct Request {
  int32_t id = 0;
  double sec = 0;
};

std::mutex g_mutex;
std::condition_variable g_cv;
Request g_latest;
std::atomic<uint64_t> g_seq{0};

void ReadRequests() {
  const HANDLE in = GetStdHandle(STD_INPUT_HANDLE);
  std::string line;
  char buf[4096];
  DWORD got = 0;
  while (ReadFile(in, buf, sizeof(buf), &got, nullptr) && got > 0) {
    Request newest;
    bool have = false;
    for (DWORD i = 0; i < got; ++i) {
      if (buf[i] != '\n') {
        if (line.size() < 64) line += buf[i];
        continue;
      }
      char* end = nullptr;
      const long id = std::strtol(line.c_str(), &end, 10);
      if (end != line.c_str()) {
        char* end2 = nullptr;
        const double sec = std::strtod(end, &end2);
        if (end2 != end && std::isfinite(sec)) {
          newest = {static_cast<int32_t>(id), std::max(0.0, sec)};
          have = true;
        }
      }
      line.clear();
    }
    if (!have) continue;
    {
      std::lock_guard lock(g_mutex);
      g_latest = newest;
      ++g_seq;
    }
    g_cv.notify_one();
  }
  // end of input: leave immediately, even in the middle of decoding or while writing into a full pipe
  TerminateProcess(GetCurrentProcess(), 0);
}

// ---- FFmpeg helpers ----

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
struct BufferPtr {
  AVBufferRef* p = nullptr;
  ~BufferPtr() { av_buffer_unref(&p); }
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

AVPixelFormat PickD3d11(AVCodecContext*, const AVPixelFormat* formats) {
  for (const AVPixelFormat* f = formats; *f != AV_PIX_FMT_NONE; ++f)
    if (*f == AV_PIX_FMT_D3D11) return *f;
  return formats[0];
}

// scaled-down picture in the cache: YUV 4:2:0 needs 3/8 of the space of BGRA
struct Picture {
  std::vector<uint8_t> yuv;
  int colorspace = SWS_CS_ITU709;
  int fullRange = 0;
};

class Server {
 public:
  Server(const std::string& path, int width, int height) : width_(width), height_(height) {
    int r = avformat_open_input(&in_.p, path.c_str(), nullptr, nullptr);
    if (r < 0) Fail("Datei kann nicht geöffnet werden", r);
    r = avformat_find_stream_info(in_.p, nullptr);
    if (r < 0) Fail("Datei kann nicht gelesen werden", r);
    video_ = av_find_best_stream(in_.p, AVMEDIA_TYPE_VIDEO, -1, -1, nullptr, 0);
    if (video_ < 0) throw std::runtime_error(Tr("Die Datei enthält keinen Videostream."));
    stream_ = in_.p->streams[video_];
    for (unsigned i = 0; i < in_.p->nb_streams; ++i)
      if (static_cast<int>(i) != video_) in_.p->streams[i]->discard = AVDISCARD_ALL;

    tb_ = av_q2d(stream_->time_base);
    start_ = in_.p->start_time != AV_NOPTS_VALUE ? static_cast<double>(in_.p->start_time) / AV_TIME_BASE : 0;
    double fps = av_q2d(stream_->avg_frame_rate);
    if (!(fps >= 1 && fps <= 1000)) fps = 60;
    half_ = 0.5 / fps;

    // without dav1d FFmpeg can only do AV1 with the graphics card's decoder
    if (stream_->codecpar->codec_id == AV_CODEC_ID_AV1) {
      const int e = av_hwdevice_ctx_create(&device_.p, AV_HWDEVICE_TYPE_D3D11VA, nullptr, nullptr, 0);
      if (e < 0) Fail("Decoder kann nicht geöffnet werden", e);
    }
    // separate decoder for keyframes: without frame threads it delivers the picture with no startup time
    Open(key_, FF_THREAD_SLICE, device_.p);
    Open(main_, FF_THREAD_FRAME, device_.p);

    frameBytes_ = static_cast<size_t>(width_) * height_ + 2 * static_cast<size_t>((width_ + 1) / 2) * ((height_ + 1) / 2);
    capacity_ = std::max<size_t>(4, kCacheBytes / frameBytes_);
    bgra_.resize(static_cast<size_t>(width_) * height_ * 4 + 256);  // swscale may write past the end of the line
  }

  ~Server() {
    if (hwInit_.joinable()) hwInit_.join();
  }

  void Run() {
    uint64_t served = 0;
    for (;;) {
      Request req;
      {
        std::unique_lock lock(g_mutex);
        g_cv.wait(lock, [&] { return g_seq.load() != served; });
        served = g_seq.load();
        req = g_latest;
      }
      Serve(req, served);
    }
  }

 private:
  enum class State { Lost, KeyRead, Running, Drained };

  void Open(CodecCtx& ctx, int threadType, AVBufferRef* device) {
    const AVCodec* decoder = avcodec_find_decoder(stream_->codecpar->codec_id);
    if (!decoder) throw std::runtime_error(Tr("Kein Decoder für dieses Videoformat verfügbar."));
    ctx.p = avcodec_alloc_context3(decoder);
    if (!ctx.p) throw std::runtime_error(Tr("Speicher für Decoder nicht verfügbar."));
    int r = avcodec_parameters_to_context(ctx.p, stream_->codecpar);
    if (r < 0) Fail("Decoder-Parameter", r);
    ctx.p->pkt_timebase = stream_->time_base;
    ctx.p->thread_type = threadType;
    const int cores = std::max(1u, std::thread::hardware_concurrency());
    ctx.p->thread_count = std::min(cores, kMaxThreads);
    if (device) {
      ctx.p->hw_device_ctx = av_buffer_ref(device);
      ctx.p->get_format = &PickD3d11;
      ctx.p->thread_count = 1;
      ctx.p->extra_hw_frames = 4;  // last_ holds on to a frame longer
    }
    r = avcodec_open2(ctx.p, decoder, nullptr);
    if (r < 0) Fail("Decoder kann nicht geöffnet werden", r);
  }

  double Seconds(int64_t ts) const { return ts * tb_ - start_; }
  int64_t Stamp(double sec) const { return std::llround((sec + start_) / tb_); }
  int IndexOf(double sec) const { return av_index_search_timestamp(stream_, Stamp(sec), AVSEEK_FLAG_BACKWARD); }

  // Is t in the group (GOP) whose frames are currently in the cache?
  bool SameGop(double t) const {
    if (!haveGop_ || t < gopStart_ - half_ || t > gopStart_ + kMaxGopSec) return false;
    if (t <= decodedTo_ + half_) return true;
    const int a = IndexOf(t), b = IndexOf(gopStart_ + half_);
    return a >= 0 ? a == b : t < gopStart_ + 2;
  }

  void NewGop(double sec) {
    cache_.clear();
    haveGop_ = true;
    gopStart_ = decodedTo_ = sec;
    stride_ = 1;
    count_ = 0;
  }

  void Store(double sec, const Picture& pic) {
    if (cache_.size() >= capacity_) {  // full: from now on keep only every other frame
      bool drop = false;
      for (auto it = cache_.begin(); it != cache_.end(); drop = !drop) it = drop ? cache_.erase(it) : std::next(it);
      stride_ *= 2;
    }
    cache_[sec] = pic;
  }

  // ---- scale down and send frame ----

  bool Shrink(const AVFrame* f, Picture& out) {
    if (f->format == AV_PIX_FMT_D3D11) {
      av_frame_unref(sw_.p);
      if (av_hwframe_transfer_data(sw_.p, f, 0) < 0) return false;
      av_frame_copy_props(sw_.p, f);
      f = sw_.p;
    }
    // one context each for graphics card (NV12) and CPU frames: the two alternate, and every re-creation costs time
    SwsPtr& scale = f == sw_.p ? hwScale_ : scale_;
    scale.p = sws_getCachedContext(scale.p, f->width, f->height, static_cast<AVPixelFormat>(f->format), width_, height_,
                                    AV_PIX_FMT_YUV420P, SWS_AREA, nullptr, nullptr, nullptr);
    if (!scale.p) return false;
    out.yuv.resize(frameBytes_ + 256);
    uint8_t* dst[4];
    int stride[4];
    Planes(out.yuv.data(), dst, stride);
    sws_scale(scale.p, f->data, f->linesize, 0, f->height, dst, stride);
    switch (f->colorspace) {
      case AVCOL_SPC_BT470BG:
      case AVCOL_SPC_SMPTE170M: out.colorspace = SWS_CS_ITU601; break;
      case AVCOL_SPC_BT2020_NCL:
      case AVCOL_SPC_BT2020_CL: out.colorspace = SWS_CS_BT2020; break;
      case AVCOL_SPC_UNSPECIFIED: out.colorspace = f->height >= 720 ? SWS_CS_ITU709 : SWS_CS_ITU601; break;
      default: out.colorspace = SWS_CS_ITU709; break;
    }
    // for YUVJ swscale already converts to the usual range when scaling down
    out.fullRange = f->color_range == AVCOL_RANGE_JPEG && f->format != AV_PIX_FMT_YUVJ420P;
    return true;
  }

  void Planes(uint8_t* base, uint8_t* data[4], int stride[4]) const {
    const int cw = (width_ + 1) / 2, ch = (height_ + 1) / 2;
    data[0] = base;
    data[1] = base + static_cast<size_t>(width_) * height_;
    data[2] = data[1] + static_cast<size_t>(cw) * ch;
    data[3] = nullptr;
    stride[0] = width_;
    stride[1] = stride[2] = cw;
    stride[3] = 0;
  }

  static void WriteAll(const void* data, size_t size) {
    const HANDLE out = GetStdHandle(STD_OUTPUT_HANDLE);
    const char* p = static_cast<const char*>(data);
    while (size > 0) {
      DWORD written = 0;
      if (!WriteFile(out, p, static_cast<DWORD>(size), &written, nullptr) || written == 0)
        TerminateProcess(GetCurrentProcess(), 0);  // the other side is gone
      p += written;
      size -= written;
    }
  }

  void Send(const Request& req, bool exact, double sec, Picture& pic) {
    SwsContext* before = rgb_.p;
    rgb_.p = sws_getCachedContext(rgb_.p, width_, height_, AV_PIX_FMT_YUV420P, width_, height_, AV_PIX_FMT_BGRA,
                                  SWS_BILINEAR, nullptr, nullptr, nullptr);
    if (!rgb_.p) throw std::runtime_error(Tr("Speicher für Decoder nicht verfügbar."));
    if (rgb_.p != before || pic.colorspace != rgbSpace_ || pic.fullRange != rgbRange_) {
      rgbSpace_ = pic.colorspace;
      rgbRange_ = pic.fullRange;
      sws_setColorspaceDetails(rgb_.p, sws_getCoefficients(rgbSpace_), rgbRange_, sws_getCoefficients(SWS_CS_DEFAULT), 1,
                               0, 1 << 16, 1 << 16);
    }
    uint8_t* src[4];
    int srcStride[4];
    Planes(pic.yuv.data(), src, srcStride);
    uint8_t* dst[4] = {bgra_.data(), nullptr, nullptr, nullptr};
    int dstStride[4] = {width_ * 4, 0, 0, 0};
    sws_scale(rgb_.p, src, srcStride, 0, height_, dst, dstStride);

#pragma pack(push, 1)
    struct Header {
      uint32_t magic;
      int32_t id, exact, reserved;
      double pts;
    } h{kMagic, req.id, exact ? 1 : 0, 0, sec};
#pragma pack(pop)
    static_assert(sizeof(Header) == 24);
    WriteAll(&h, sizeof(h));
    WriteAll(bgra_.data(), static_cast<size_t>(width_) * height_ * 4);
    lastSent_ = sec;
  }

  // ---- seeking and decoding ----

  // Seeks before t and reads the keyframe packet into keyPkt_. Returns its time.
  bool SeekKey(double t, double& keySec) {
    state_ = State::Lost;
    double aim = t + half_;
    for (int attempt = 0; attempt < 4; ++attempt) {
      if (av_seek_frame(in_.p, video_, Stamp(std::max(0.0, aim)), AVSEEK_FLAG_BACKWARD) < 0 &&
          av_seek_frame(in_.p, video_, Stamp(0), AVSEEK_FLAG_ANY | AVSEEK_FLAG_BACKWARD) < 0)
        return false;
      bool found = false;
      for (int packets = 0; !found && packets < kMaxPackets;) {
        av_packet_unref(keyPkt_.p);
        if (av_read_frame(in_.p, keyPkt_.p) < 0) break;
        if (keyPkt_.p->stream_index != video_) continue;
        ++packets;
        found = (keyPkt_.p->flags & AV_PKT_FLAG_KEY) != 0;
      }
      const int64_t ts = keyPkt_.p->pts != AV_NOPTS_VALUE ? keyPkt_.p->pts : keyPkt_.p->dts;
      if (found) {
        keySec = Seconds(ts);
        if (keySec <= t + half_ || aim <= 0) {
          state_ = State::KeyRead;
          return true;
        }
      }
      // index by dts (MP4) or past the last keyframe: start further back
      aim = (found ? std::min(aim, keySec) : aim) - (attempt + 1) * 1.0;
    }
    return false;
  }

  // The graphics card decodes a single keyframe about three times as fast as the CPU, but takes
  // longer to start up than the first picture may take: so prepare it on the side (incl. a test frame).
  // Further decoding stays on the CPU, which is faster without copying every frame back.
  void PrepareHardware() {
    if (device_.p || hwInit_.joinable()) return;
    AVPacket* probe = av_packet_clone(keyPkt_.p);
    hwInit_ = std::thread([this, probe]() mutable {
      bool ok = false;
      try {
        if (probe && av_hwdevice_ctx_create(&hwDevice_.p, AV_HWDEVICE_TYPE_D3D11VA, nullptr, nullptr, 0) >= 0) {
          Open(hwKey_, FF_THREAD_SLICE, hwDevice_.p);
          FramePtr f;
          if (avcodec_send_packet(hwKey_.p, probe) >= 0) {
            avcodec_send_packet(hwKey_.p, nullptr);
            while (avcodec_receive_frame(hwKey_.p, f.p) >= 0) {
              if (f.p->format == AV_PIX_FMT_D3D11) ok = true;
              av_frame_unref(f.p);
            }
          }
          avcodec_flush_buffers(hwKey_.p);
        }
      } catch (const std::exception&) {  // then it stays on the CPU
      }
      av_packet_free(&probe);
      hwReady_ = ok;  // only now: from here on the decoder belongs to the main thread
    });
  }

  bool DecodeOne(AVCodecContext* ctx, Picture& pic) {
    bool ok = false;
    if (avcodec_send_packet(ctx, keyPkt_.p) >= 0) {
      avcodec_send_packet(ctx, nullptr);
      while (avcodec_receive_frame(ctx, frame_.p) >= 0) {
        if (!ok) ok = Shrink(frame_.p, pic);
        av_frame_unref(frame_.p);
      }
    }
    avcodec_flush_buffers(ctx);
    return ok;
  }

  // decodes only the keyframe that was read
  bool DecodeKey(double keySec, Picture& pic) {
    const bool ok = (hwReady_ && DecodeOne(hwKey_.p, pic)) || DecodeOne(key_.p, pic);
    if (ok) {
      NewGop(keySec);
      Store(keySec, pic);
    }
    return ok;
  }

  // One frame from the main decoder; true if it is the one sought (then it is in pic/sec)
  bool Take(double t, Picture& pic, double& sec) {
    const int64_t pts = frame_.p->best_effort_timestamp;
    sec = pts != AV_NOPTS_VALUE ? Seconds(pts) : decodedTo_ + 2 * half_;
    if ((frame_.p->flags & AV_FRAME_FLAG_KEY) && sec > gopStart_ + half_) NewGop(sec);
    decodedTo_ = std::max(decodedTo_, sec);
    lastOut_ = sec;
    const bool hit = sec >= t - half_;
    const bool sparse = frame_.p->format == AV_PIX_FMT_D3D11 && sec < t - kHwDenseSec;
    const bool keep = ++count_ % (sparse ? std::max(stride_, kHwSparse) : stride_) == 0;
    bool ok = false;
    // remember the last frame before the target: if the file ends before it, that is the one sought
    if (hit || keep) {
      ok = Shrink(frame_.p, pic);
      av_frame_unref(last_.p);
    } else {
      av_frame_unref(last_.p);
      av_frame_ref(last_.p, frame_.p);
    }
    if (ok && (keep || hit)) Store(sec, pic);
    av_frame_unref(frame_.p);
    return hit && ok;
  }

  bool Cached(double t, double& sec, Picture*& pic) {
    auto it = cache_.lower_bound(t - half_);
    if (it != cache_.end() && it->first <= t + half_) {
      sec = it->first;
      pic = &it->second;
      return true;
    }
    if (endSec_ >= 0 && t >= endSec_ - half_ && !cache_.empty() && std::abs(cache_.rbegin()->first - endSec_) < half_) {
      sec = cache_.rbegin()->first;
      pic = &cache_.rbegin()->second;
      return true;
    }
    return false;
  }

  void Serve(const Request& req, uint64_t seq) {
    const double t = endSec_ >= 0 ? std::min(req.sec, endSec_) : req.sec;
    auto overtaken = [&] { return g_seq.load(std::memory_order_relaxed) != seq; };
    double sec = 0;
    Picture* hit = nullptr;

    // phase 1: immediately the best that is within reach
    if (SameGop(t) && !cache_.empty()) {
      if (Cached(t, sec, hit)) {
        Send(req, true, sec, *hit);
        return;
      }
      auto it = cache_.lower_bound(t);
      if (it == cache_.end() || (it != cache_.begin() && t - std::prev(it)->first < it->first - t)) --it;
      if (it->first != lastSent_) Send(req, false, it->first, it->second);
    } else {
      double keySec = 0;
      Picture pic;
      if (SeekKey(t, keySec) && DecodeKey(keySec, pic)) {
        const bool exact = keySec >= t - half_;
        if (exact || keySec != lastSent_) Send(req, exact, keySec, pic);
        PrepareHardware();
        jumped_ = std::chrono::steady_clock::now();
        if (exact) return;
      } else {
        // graphics card without a suitable decoder (AV1): report right away instead of reading through the whole file
        if (device_.p && state_ == State::KeyRead && !haveGop_ && lastSent_ < 0)
          throw std::runtime_error(Tr("Kein Decoder für dieses Videoformat verfügbar."));
        haveGop_ = false;
      }
    }
    if (state_ != State::Running && std::chrono::steady_clock::now() - jumped_ < kJustJumped) {
      std::unique_lock lock(g_mutex);
      g_cv.wait_for(lock, kSettle, overtaken);
    }
    if (overtaken()) return;

    // phase 2: keep decoding up to the exact frame; the position is kept if aborted
    const bool ahead = SameGop(t) && ((state_ == State::Running && lastOut_ < t - half_) || state_ == State::KeyRead);
    if (!ahead) {
      double keySec = 0;
      if (!SeekKey(t, keySec)) throw std::runtime_error(Tr("Datei kann nicht gelesen werden"));
      if (!haveGop_ || std::abs(keySec - gopStart_) > half_) NewGop(keySec);
    }
    if (state_ == State::KeyRead) {
      avcodec_flush_buffers(main_.p);
      av_frame_unref(last_.p);
      count_ = -1;
      avcodec_send_packet(main_.p, keyPkt_.p);
      lastOut_ = -1;
      state_ = State::Running;
    }

    Picture pic;
    for (;;) {
      while (avcodec_receive_frame(main_.p, frame_.p) >= 0) {
        if (!Take(t, pic, sec)) continue;
        if (!overtaken()) Send(req, true, sec, pic);
        return;
      }
      if (overtaken()) return;
      if (state_ == State::Drained) break;
      av_packet_unref(packet_.p);
      if (av_read_frame(in_.p, packet_.p) >= 0) {
        if (packet_.p->stream_index == video_) avcodec_send_packet(main_.p, packet_.p);  // skip broken packets
      } else {
        avcodec_send_packet(main_.p, nullptr);
        state_ = State::Drained;
      }
    }

    // end of file before the target: the last frame counts
    state_ = State::Lost;
    endSec_ = decodedTo_;
    if (last_.p->buf[0] && Shrink(last_.p, pic)) {
      Store(decodedTo_, pic);
    }
    if (cache_.empty()) throw std::runtime_error(Tr("Datei kann nicht gelesen werden"));
    Send(req, true, cache_.rbegin()->first, cache_.rbegin()->second);
  }

  int width_, height_;
  FormatCtx in_;
  AVStream* stream_ = nullptr;
  int video_ = -1;
  double tb_ = 0, start_ = 0, half_ = 0;
  BufferPtr device_, hwDevice_;
  CodecCtx key_, main_, hwKey_;
  std::thread hwInit_;
  std::atomic<bool> hwReady_{false};
  FramePtr frame_, sw_, last_;
  PacketPtr keyPkt_, packet_;
  SwsPtr scale_, hwScale_, rgb_;
  int rgbSpace_ = -1, rgbRange_ = -1;
  std::vector<uint8_t> bgra_;

  std::map<double, Picture> cache_;  // time in seconds -> frame, current GOP only
  size_t frameBytes_ = 0, capacity_ = 0;
  int stride_ = 1, count_ = 0;
  bool haveGop_ = false;
  double gopStart_ = 0, decodedTo_ = 0, lastOut_ = -1, lastSent_ = -1, endSec_ = -1;
  State state_ = State::Lost;
  std::chrono::steady_clock::time_point jumped_{};
};

} // namespace

void RunFrameServer(const std::string& inPath, int width, int height) {
  if (width < 8 || width > 1920 || height < 8 || height > 1080) throw std::runtime_error(Tr("Ungültige Bildgröße."));
  // read first: if stdin ends already while opening, it should be over right then too
  std::thread(ReadRequests).detach();
  Server(inPath, width, height).Run();
}

} // namespace wrenclip
