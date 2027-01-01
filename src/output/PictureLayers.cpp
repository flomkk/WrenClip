// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "output/PictureLayers.h"

#include <algorithm>
#include <cmath>
#include <filesystem>
#include <fstream>
#include <numbers>
#include <stdexcept>

#include "output/ParallelRows.h"
#include "util/Lang.h"
#include "util/Strings.h"

extern "C" {
#include <libavformat/avformat.h>
#include <libswscale/swscale.h>
}

namespace wrenclip {

namespace {

using Pixels = std::vector<uint8_t>;  // BGRA, colors multiplied by the opacity

Pixels ReadPixels(const std::string& file, int w, int h) {
  Pixels pixels(static_cast<size_t>(w) * h * 4);
  std::ifstream in(std::filesystem::path(Utf8ToWide(file)), std::ios::binary);
  if (!in.read(reinterpret_cast<char*>(pixels.data()), static_cast<std::streamsize>(pixels.size()))) throw std::runtime_error(Tr("Ein Bild der zweiten Spur kann nicht gelesen werden."));
  return pixels;
}

// A video on the second track, read forwards picture by picture
class SmallVideo {
 public:
  SmallVideo(const std::string& file, int w, int h) : w_(w), h_(h) {
    AvCheck(avformat_open_input(&in_, file.c_str(), nullptr, nullptr), "Datei öffnen");
    AvCheck(avformat_find_stream_info(in_, nullptr), "Datei öffnen");
    const AVCodec* codec = nullptr;
    index_ = av_find_best_stream(in_, AVMEDIA_TYPE_VIDEO, -1, -1, &codec, 0);
    if (index_ < 0 || !codec) throw std::runtime_error(Tr("Kein Decoder für dieses Videoformat verfügbar."));
    dec_.reset(avcodec_alloc_context3(codec));
    AvCheck(avcodec_parameters_to_context(dec_.get(), in_->streams[index_]->codecpar), "Decoder-Parameter");
    dec_->thread_count = 0;
    AvCheck(avcodec_open2(dec_.get(), codec, nullptr), "Decoder öffnen");
    start_ = in_->start_time == AV_NOPTS_VALUE ? 0 : static_cast<double>(in_->start_time) / AV_TIME_BASE;
  }
  ~SmallVideo() {
    sws_freeContext(sws_);
    avformat_close_input(&in_);
  }
  SmallVideo(const SmallVideo&) = delete;
  SmallVideo& operator=(const SmallVideo&) = delete;

  // Picture at this second of the video; the last one stays when the video is over
  const Pixels& At(double t) {
    if (t < at_ - 0.001 || t > at_ + 3) {  // backwards or far ahead
      av_seek_frame(in_, -1, static_cast<int64_t>((start_ + std::max(0.0, t - 0.05)) * AV_TIME_BASE), AVSEEK_FLAG_BACKWARD);
      avcodec_flush_buffers(dec_.get());
      next_.reset();
      over_ = false;
    }
    at_ = t;
    for (;;) {
      if (!next_ && !over_) next_ = Read();
      if (!next_ || (shown_ && TimeOf(*next_) > t + 0.0005)) break;
      shown_ = std::move(next_);
      fresh_ = true;
    }
    if (fresh_ && shown_) Convert();
    fresh_ = false;
    return pixels_;
  }

 private:
  double TimeOf(const AVFrame& f) const { return static_cast<double>(f.best_effort_timestamp) * av_q2d(in_->streams[index_]->time_base) - start_; }

  AvFramePtr Read() {
    AvPacketPtr pkt = MakePacket();
    for (;;) {
      AvFramePtr f = MakeFrame();
      const int got = avcodec_receive_frame(dec_.get(), f.get());
      if (got == 0) {
        if (f->best_effort_timestamp == AV_NOPTS_VALUE) continue;
        return f;
      }
      if (got != AVERROR(EAGAIN)) {
        over_ = true;
        return nullptr;
      }
      if (av_read_frame(in_, pkt.get()) < 0) {
        avcodec_send_packet(dec_.get(), nullptr);  // the pictures still held back come out now, then AVERROR_EOF
      } else {
        if (pkt->stream_index == index_) avcodec_send_packet(dec_.get(), pkt.get());
        av_packet_unref(pkt.get());
      }
    }
  }

  // fills the frame: what is too wide or too high is cut off on both sides
  void Convert() {
    const double wanted = static_cast<double>(w_) / h_, have = static_cast<double>(shown_->width) / shown_->height;
    AvFramePtr part = MakeFrame();
    AvCheck(av_frame_ref(part.get(), shown_.get()), "Bild übernehmen");
    if (have > wanted) part->crop_left = part->crop_right = static_cast<size_t>((shown_->width - shown_->height * wanted) / 2) & ~size_t{1};
    else part->crop_top = part->crop_bottom = static_cast<size_t>((shown_->height - shown_->width / wanted) / 2) & ~size_t{1};
    AvCheck(av_frame_apply_cropping(part.get(), AV_FRAME_CROP_UNALIGNED), "Bild übernehmen");
    sws_ = sws_getCachedContext(sws_, part->width, part->height, static_cast<AVPixelFormat>(part->format), w_, h_, AV_PIX_FMT_BGRA, SWS_BICUBIC, nullptr, nullptr, nullptr);
    if (!sws_) throw std::runtime_error(Tr("Das Bildformat kann nicht umgewandelt werden."));
    const bool hd = part->colorspace == AVCOL_SPC_BT709 || (part->colorspace == AVCOL_SPC_UNSPECIFIED && part->height > 576);
    const int* table = sws_getCoefficients(hd ? SWS_CS_ITU709 : SWS_CS_ITU601);
    sws_setColorspaceDetails(sws_, table, part->color_range == AVCOL_RANGE_JPEG, sws_getCoefficients(SWS_CS_ITU709), 1, 0, 1 << 16, 1 << 16);
    pixels_.resize(static_cast<size_t>(w_) * h_ * 4);
    uint8_t* dst[] = {pixels_.data()};
    const int stride[] = {w_ * 4};
    sws_scale(sws_, part->data, part->linesize, 0, part->height, dst, stride);
  }

  AVFormatContext* in_ = nullptr;
  AvCodecCtxPtr dec_;
  SwsContext* sws_ = nullptr;
  int index_ = -1, w_, h_;
  double start_ = 0, at_ = -1e9;
  bool over_ = false, fresh_ = false;
  AvFramePtr shown_, next_;
  Pixels pixels_;
};

// Place at second u of the picture; between keyframes evenly or softly (EditPicture.At in the window does the same)
EditSegment::Key PlaceAt(const EditPicture& p, double u) {
  if (p.keys.empty()) return {u, p.x, p.y, p.w, p.rotation, p.opacity, 0};
  if (u <= p.keys.front().t) return p.keys.front();
  for (size_t i = 1; i < p.keys.size(); ++i) {
    const auto &a = p.keys[i - 1], &b = p.keys[i];
    if (u >= b.t) continue;
    double f = b.t > a.t ? (u - a.t) / (b.t - a.t) : 1;
    if (p.smooth) f = f * f * (3 - 2 * f);
    const auto mix = [f](double v0, double v1) { return v0 + (v1 - v0) * f; };
    return {u, mix(a.posX, b.posX), mix(a.posY, b.posY), mix(a.scale, b.scale), mix(a.rotation, b.rotation), mix(a.opacity, b.opacity), 0};
  }
  return p.keys.back();
}

} // namespace

struct PictureLayers::Layer {
  EditPicture p;
  Pixels image, mask, mixed;
  std::unique_ptr<SmallVideo> video;

  // Picture at second u: for a video its picture in the chosen form with the frame on top
  const Pixels& At(double u) {
    if (!video) return image;
    const Pixels& now = video->At(u);
    if (now.empty()) return image;
    mixed.resize(image.size());
    for (size_t i = 0; i < mixed.size(); i += 4) {
      const int form = mask[i + 3], over = 255 - image[i + 3];
      for (size_t c = 0; c < 4; ++c) {
        const int below = (c == 3 ? 255 : now[i + c]) * form / 255;
        mixed[i + c] = static_cast<uint8_t>(std::min(255, image[i + c] + below * over / 255));
      }
    }
    return mixed;
  }
};

PictureLayers::PictureLayers(const std::vector<EditPicture>& pictures, int width, int height) : width_(width), height_(height) {
  for (const EditPicture& p : pictures) {
    if (!(p.end > p.start) || p.imageW < 1 || p.imageH < 1 || p.imageW > 8192 || p.imageH > 8192) continue;
    auto layer = std::make_unique<Layer>();
    layer->p = p;
    layer->image = ReadPixels(p.image, p.imageW, p.imageH);
    if (!p.video.empty()) {
      layer->mask = ReadPixels(p.mask, p.imageW, p.imageH);
      layer->video = std::make_unique<SmallVideo>(p.video, p.imageW, p.imageH);
    }
    layers_.push_back(std::move(layer));
  }
}

PictureLayers::~PictureLayers() = default;

bool PictureLayers::Active(double t) const {
  return std::any_of(layers_.begin(), layers_.end(), [t](const auto& l) { return t >= l->p.start && t < l->p.end; });
}

void PictureLayers::Draw(AVFrame& f, double t) {
  for (const auto& layer : layers_) {
    const EditPicture& p = layer->p;
    if (t < p.start || t >= p.end) continue;
    const double u = t - p.start;
    const EditSegment::Key at = PlaceAt(p, u);
    double alpha = std::clamp(at.opacity, 0.0, 1.0);
    if (p.fadeIn > 0) alpha *= std::clamp(u / p.fadeIn, 0.0, 1.0);
    if (p.fadeOut > 0) alpha *= std::clamp((p.end - t) / p.fadeOut, 0.0, 1.0);
    const Pixels& pixels = layer->At(u);
    if (alpha < 0.002) continue;
    const int iw = p.imageW, ih = p.imageH;
    const double w = std::max(1.0, at.scale * width_), zoom = iw / w, h = ih / zoom;
    const double cx = at.posX * width_, cy = at.posY * height_, turn = at.rotation * std::numbers::pi / 180, cs = std::cos(turn), sn = std::sin(turn);
    const double bw = (std::abs(w * cs) + std::abs(h * sn)) / 2 + 1, bh = (std::abs(w * sn) + std::abs(h * cs)) / 2 + 1;
    const int x0 = static_cast<int>(std::clamp(cx - bw, 0.0, static_cast<double>(width_))) & ~1, x1 = static_cast<int>(std::clamp(cx + bw + 1, 0.0, static_cast<double>(width_)));
    const int y0 = static_cast<int>(std::clamp(cy - bh, 0.0, static_cast<double>(height_))) & ~1, y1 = static_cast<int>(std::clamp(cy + bh + 1, 0.0, static_cast<double>(height_)));
    if (x0 >= x1 || y0 >= y1) continue;
    // color at a point of the output picture, 0 outside (so the edges come out smooth)
    const auto sample = [&](double x, double y, double out[4]) {
      const double dx = x - cx, dy = y - cy, sx = (dx * cs + dy * sn) * zoom + iw / 2.0 - 0.5, sy = (dy * cs - dx * sn) * zoom + ih / 2.0 - 0.5;
      out[0] = out[1] = out[2] = out[3] = 0;
      if (sx <= -1 || sy <= -1 || sx >= iw || sy >= ih) return;
      const int ix = static_cast<int>(std::floor(sx)), iy = static_cast<int>(std::floor(sy));
      const double fx = sx - ix, fy = sy - iy;
      for (int k = 0; k < 4; ++k) {
        const int px = ix + (k & 1), py = iy + (k >> 1);
        if (px < 0 || py < 0 || px >= iw || py >= ih) continue;
        const double weight = ((k & 1) ? fx : 1 - fx) * ((k >> 1) ? fy : 1 - fy) * alpha;
        const uint8_t* from = pixels.data() + (static_cast<size_t>(py) * iw + px) * 4;
        for (int c = 0; c < 4; ++c) out[c] += from[c] * weight;
      }
    };
    ParallelRows((y1 - y0 + 1) / 2, [&](int from, int to) {
      for (int row = from; row < to; ++row) {
        uint8_t* uv = f.data[1] + static_cast<ptrdiff_t>(y0 / 2 + row) * f.linesize[1];
        for (int x = x0; x < x1; x += 2) {
          double sum[4] = {0, 0, 0, 0};
          for (int k = 0; k < 4; ++k) {
            const int px = x + (k & 1), py = y0 + row * 2 + (k >> 1);
            if (px >= width_ || py >= height_) continue;
            double v[4];
            sample(px + 0.5, py + 0.5, v);
            for (int c = 0; c < 4; ++c) sum[c] += v[c] / 4;
            if (v[3] <= 0.2) continue;
            uint8_t& luma = f.data[0][static_cast<ptrdiff_t>(py) * f.linesize[0] + px];
            const double a = v[3] / 255, yf = 0.2126 * v[2] + 0.7152 * v[1] + 0.0722 * v[0];
            luma = static_cast<uint8_t>(std::clamp(luma * (1 - a) + 16 * a + yf * 219 / 255 + 0.5, 0.0, 255.0));
          }
          if (sum[3] <= 0.2) continue;
          const double a = sum[3] / 255, yf = 0.2126 * sum[2] + 0.7152 * sum[1] + 0.0722 * sum[0];
          uv[x] = static_cast<uint8_t>(std::clamp(uv[x] * (1 - a) + 128 * a + (sum[0] - yf) / 1.8556 * 224 / 255 + 0.5, 0.0, 255.0));
          uv[x + 1] = static_cast<uint8_t>(std::clamp(uv[x + 1] * (1 - a) + 128 * a + (sum[2] - yf) / 1.5748 * 224 / 255 + 0.5, 0.0, 255.0));
        }
      }
    });
  }
}

} // namespace wrenclip
