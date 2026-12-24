// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "encode/VideoEncoder.h"

#include <algorithm>
#include <cmath>
#include <format>

#include "util/Lang.h"
#include "util/Log.h"
#include "util/Strings.h"

namespace wrenclip {

namespace {

void D3DLock(void* ctx) { static_cast<ID3D11Multithread*>(ctx)->Enter(); }
void D3DUnlock(void* ctx) { static_cast<ID3D11Multithread*>(ctx)->Leave(); }

} // namespace

int EstimateKbps(const VideoConfig& video, int width, int height) {
  if (video.rateControl == "cbr") return video.bitrateKbps;
  if (video.rateControl != "cqp") return video.bitrateKbps * 3 / 2;  // = rc_max_rate
  if (width <= 0 || height <= 0) {
    width = 1920;
    height = 1080;
  }
  // Moving game picture in H.264: a generous 0.3 bits per pixel at level 23, halved or doubled every 6 levels.
  // No reduction for HEVC/AV1 since both can fall back to H.264; better too high than a buffer that is too short.
  const double bitsPerPixel = std::min(3.0, 0.32 * std::pow(2.0, (23 - std::clamp(video.quality, 1, 51)) / 6.0));
  const double kbps = bitsPerPixel * width * height * std::max(1, video.fps) / 1000.0;
  return static_cast<int>(std::clamp(kbps, 2000.0, 800000.0));
}

std::string VideoEncoder::Description() const {
  if (!ctx_) return "–";
  return std::format("{} ({}), {}x{} @ {} fps", ctx_->codec->name, IsHardware(choice_.backend)
                         ? "Hardware" : "Software", ctx_->width, ctx_->height, settings_.fps);
}

void VideoEncoder::Open(const GpuDevice& gpu, const std::vector<EncoderChoice>& candidates,
                        const VideoEncoderSettings& settings) {
  Close();
  gpu_ = &gpu;
  settings_ = settings;
  settings_.width &= ~1;
  settings_.height &= ~1;
  packet_ = MakePacket();

  std::string errors;
  for (const auto& c : candidates) {
    std::string err;
    if (TryOpen(c, err)) {
      choice_ = c;
      log::Info("Video encoder: {}{}", Description(),
                c.transcodeToAv1 ? " - AV1 is created afterwards" : "");
      return;
    }
    log::Info("Encoder {} not available: {}", FFmpegEncoderName(c.codec, c.backend), err);
    errors += std::string(FFmpegEncoderName(c.codec, c.backend)) + ": " + err + "\n";
  }
  throw std::runtime_error(TrFormat("Kein Video-Encoder verfügbar:\n{}", errors));
}

void VideoEncoder::Close() {
  ctx_.reset();
  qsvFrames_.reset();
  qsvDevice_.reset();
  d3dFrames_.reset();
  d3dDevice_.reset();
  staging_ = nullptr;
}

void VideoEncoder::SetupHwFrames(Backend b) {
  // 1) FFmpeg device context that uses our existing D3D11 device
  d3dDevice_.reset(av_hwdevice_ctx_alloc(AV_HWDEVICE_TYPE_D3D11VA));
  if (!d3dDevice_) throw std::bad_alloc();
  auto* hw = reinterpret_cast<AVHWDeviceContext*>(d3dDevice_->data);
  auto* d3d = static_cast<AVD3D11VADeviceContext*>(hw->hwctx);
  d3d->device = gpu_->Device();
  d3d->device->AddRef();  // FFmpeg releases the references again when freeing
  d3d->device_context = gpu_->Context();
  d3d->device_context->AddRef();
  // same lock as capture/conversion → safe access from several threads
  d3d->lock = D3DLock;
  d3d->unlock = D3DUnlock;
  d3d->lock_ctx = gpu_->Multithread();
  AvCheck(av_hwdevice_ctx_init(d3dDevice_.get()), "av_hwdevice_ctx_init(d3d11va)");

  // 2) pool of NV12 textures we copy into, one per frame
  d3dFrames_.reset(av_hwframe_ctx_alloc(d3dDevice_.get()));
  auto* fc = reinterpret_cast<AVHWFramesContext*>(d3dFrames_->data);
  fc->format = AV_PIX_FMT_D3D11;
  fc->sw_format = AV_PIX_FMT_NV12;
  fc->width = settings_.width;
  fc->height = settings_.height;
  // initial_pool_size = 0 → individual textures instead of a texture array. NV12 arrays are rejected
  // by the NVIDIA driver, among others, with E_INVALIDARG; individual textures are reused by the pool,
  // so only as many are created as the encoder holds at once.
  fc->initial_pool_size = 0;
  static_cast<AVD3D11VAFramesContext*>(fc->hwctx)->BindFlags = D3D11_BIND_RENDER_TARGET;
  AvCheck(av_hwframe_ctx_init(d3dFrames_.get()), "av_hwframe_ctx_init(d3d11)");

  if (b == Backend::QSV) {
    // Quick Sync works on its own surfaces, which are mapped directly onto the D3D11 textures
    // (no copying). Requires the device to be on the Intel GPU.
    AVBufferRef* dev = nullptr;
    AvCheck(av_hwdevice_ctx_create_derived(&dev, AV_HWDEVICE_TYPE_QSV, d3dDevice_.get(), 0),
            "QSV-Gerät ableiten");
    qsvDevice_.reset(dev);
    AVBufferRef* frames = nullptr;
    AvCheck(av_hwframe_ctx_create_derived(&frames, AV_PIX_FMT_QSV, qsvDevice_.get(),
                                          d3dFrames_.get(), AV_HWFRAME_MAP_DIRECT),
            "QSV-Frames ableiten");
    qsvFrames_.reset(frames);
  }
}

void VideoEncoder::ApplyOptions(const EncoderChoice& choice, AVDictionary** o) {
  const Backend b = choice.backend;
  const auto& s = settings_;
  const int64_t bitrate = static_cast<int64_t>(s.bitrateKbps) * 1000;
  const bool cqp = s.rateControl == "cqp";
  const bool cbr = s.rateControl == "cbr";
  // The UI scale is 0…51 like H.264/HEVC. Depending on the encoder, 0 would mean lossless (x264: unreadable
  // for many players) or "not set" (QSV) → at least 1.
  const int quality = std::clamp(s.quality, 1, 51);
  // AV1 counts from 0 to 255 on NVENC and AMF; QSV (ICQ) stays at 1…51 for AV1 too
  const int qp = choice.codec == Codec::AV1 ? quality * 5 : quality;
  AVCodecContext* c = ctx_.get();

  if (!cqp) {
    c->bit_rate = bitrate;
    c->rc_max_rate = cbr ? bitrate : bitrate * 3 / 2;
    c->rc_buffer_size = static_cast<int>(cbr ? bitrate : bitrate * 2);
  }

  switch (b) {
    case Backend::NVENC:
      av_dict_set(o, "preset", "p4", 0);       // good ratio of quality to encoder load
      av_dict_set(o, "tune", "hq", 0);
      av_dict_set(o, "rc", cqp ? "constqp" : cbr ? "cbr" : "vbr", 0);
      if (cqp) av_dict_set_int(o, "qp", qp, 0);
      av_dict_set(o, "rc-lookahead", "0", 0);  // no lookahead → less VRAM, no latency
      // Asynchronous: packets arrive delayed by up to 6 frames. With delay=0 every call would
      // wait until the GPU (which is busy rendering the game) has executed our copy.
      av_dict_set(o, "delay", "6", 0);
      av_dict_set(o, "forced-idr", "1", 0);
      break;
    case Backend::AMF:
      av_dict_set(o, "usage", "lowlatency", 0);
      av_dict_set(o, "quality", "balanced", 0);
      av_dict_set(o, "rc", cqp ? "cqp" : cbr ? "cbr" : "vbr_peak", 0);
      av_dict_set(o, "forced_idr", "1", 0);  // otherwise a forced I-frame doesn't produce a keyframe
      if (cqp) {
        av_dict_set_int(o, "qp_i", qp, 0);
        av_dict_set_int(o, "qp_p", qp, 0);
      }
      break;
    case Backend::QSV:
      av_dict_set(o, "preset", "veryfast", 0);
      av_dict_set(o, "look_ahead", "0", 0);
      av_dict_set(o, "forced_idr", "1", 0);
      if (cqp) {
        c->global_quality = quality;  // ICQ mode
        c->rc_max_rate = 0;
      }
      break;
    case Backend::X264:
      av_dict_set(o, "preset", "veryfast", 0);
      av_dict_set(o, "tune", "zerolatency", 0);  // no lookahead buffers, little RAM
      av_dict_set(o, "forced-idr", "1", 0);
      if (cqp) av_dict_set_int(o, "crf", quality, 0);
      break;
    case Backend::SVTAV1:
      break;
  }
}

bool VideoEncoder::TryOpen(const EncoderChoice& choice, std::string& error) {
  ctx_.reset();
  qsvFrames_.reset();
  qsvDevice_.reset();
  d3dFrames_.reset();
  d3dDevice_.reset();
  staging_ = nullptr;

  const char* name = FFmpegEncoderName(choice.codec, choice.backend);
  const AVCodec* codec = name ? avcodec_find_encoder_by_name(name) : nullptr;
  if (!codec) {
    error = Tr("nicht in FFmpeg enthalten");
    return false;
  }
  try {
    ctx_.reset(avcodec_alloc_context3(codec));
    AVCodecContext* c = ctx_.get();
    c->width = settings_.width;
    c->height = settings_.height;
    c->time_base = {1, settings_.fps};
    c->framerate = {settings_.fps, 1};
    c->gop_size = settings_.fps * settings_.keyframeIntervalSec;
    c->max_b_frames = 0;  // dts == pts → simple ring buffer/cut, less latency
    c->color_range = AVCOL_RANGE_MPEG;
    c->colorspace = AVCOL_SPC_BT709;
    c->color_primaries = AVCOL_PRI_BT709;
    c->color_trc = AVCOL_TRC_BT709;
    c->sample_aspect_ratio = {1, 1};
    // SPS/PPS in extradata instead of in every keyframe → required for MP4/MKV
    c->flags |= AV_CODEC_FLAG_GLOBAL_HEADER;

    if (IsHardware(choice.backend)) {
      SetupHwFrames(choice.backend);
      if (choice.backend == Backend::QSV) {
        c->pix_fmt = AV_PIX_FMT_QSV;
        c->hw_frames_ctx = av_buffer_ref(qsvFrames_.get());
      } else {
        c->pix_fmt = AV_PIX_FMT_D3D11;
        c->hw_frames_ctx = av_buffer_ref(d3dFrames_.get());
      }
    } else {
      c->pix_fmt = AV_PIX_FMT_NV12;
      // software encoder: few threads so the game isn't slowed down
      c->thread_count = 4;
    }

    AVDictionary* opts = nullptr;
    ApplyOptions(choice, &opts);
    int ret = avcodec_open2(c, codec, &opts);
    av_dict_free(&opts);
    AvCheck(ret, "avcodec_open2");

    if (!IsHardware(choice.backend)) {
      D3D11_TEXTURE2D_DESC td = {};
      td.Width = static_cast<UINT>(settings_.width);
      td.Height = static_cast<UINT>(settings_.height);
      td.MipLevels = 1;
      td.ArraySize = 1;
      td.Format = DXGI_FORMAT_NV12;
      td.SampleDesc.Count = 1;
      td.Usage = D3D11_USAGE_STAGING;
      td.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
      winrt::check_hresult(gpu_->Device()->CreateTexture2D(&td, nullptr, staging_.put()));
    }
    return true;
  } catch (const std::exception& e) {
    error = e.what();
  } catch (const winrt::hresult_error& e) {
    error = NoteSystemText(WideToUtf8(e.message()), static_cast<DWORD>(e.code()));
  }
  ctx_.reset();
  return false;
}

AvFramePtr VideoEncoder::PrepareFrame(ID3D11Texture2D* nv12, int64_t pts, bool forceKeyframe) {
  AvFramePtr frame = MakeFrame();
  AVFrame* f = frame.get();

  if (IsHardware(choice_.backend)) {
    AvCheck(av_hwframe_get_buffer(d3dFrames_.get(), f, 0), "av_hwframe_get_buffer");
    auto* dst = reinterpret_cast<ID3D11Texture2D*>(f->data[0]);
    UINT slice = static_cast<UINT>(reinterpret_cast<intptr_t>(f->data[1]));
    {
      GpuLock lock(gpu_->Multithread());
      // GPU-internal copy (≈ 3 MB at 1080p) – CPU cost negligible
      gpu_->Context()->CopySubresourceRegion(dst, slice, 0, 0, 0, nv12, 0, nullptr);
      // hand over to the GPU right away instead of waiting in the command buffer for the next flush
      gpu_->Context()->Flush();
    }
    if (choice_.backend == Backend::QSV) {
      AvFramePtr q = MakeFrame();
      q->format = AV_PIX_FMT_QSV;
      q->hw_frames_ctx = av_buffer_ref(qsvFrames_.get());
      AvCheck(av_hwframe_map(q.get(), f, AV_HWFRAME_MAP_DIRECT | AV_HWFRAME_MAP_READ),
              "av_hwframe_map(qsv)");
      frame = std::move(q);
      f = frame.get();
    }
  } else {
    // software: GPU → RAM (the only path with a CPU copy)
    f->format = AV_PIX_FMT_NV12;
    f->width = settings_.width;
    f->height = settings_.height;
    AvCheck(av_frame_get_buffer(f, 0), "av_frame_get_buffer");
    GpuLock lock(gpu_->Multithread());
    gpu_->Context()->CopyResource(staging_.get(), nv12);
    D3D11_MAPPED_SUBRESOURCE map;
    winrt::check_hresult(gpu_->Context()->Map(staging_.get(), 0, D3D11_MAP_READ, 0, &map));
    auto* src = static_cast<const uint8_t*>(map.pData);
    av_image_copy_plane(f->data[0], f->linesize[0], src, static_cast<int>(map.RowPitch),
                        settings_.width, settings_.height);
    av_image_copy_plane(f->data[1], f->linesize[1],
                        src + static_cast<size_t>(map.RowPitch) * settings_.height,
                        static_cast<int>(map.RowPitch), settings_.width, settings_.height / 2);
    gpu_->Context()->Unmap(staging_.get(), 0);
  }

  f->pts = pts;
  if (forceKeyframe) {
    f->pict_type = AV_PICTURE_TYPE_I;
    f->flags |= AV_FRAME_FLAG_KEY;
  }
  return frame;
}

bool VideoEncoder::Submit(AVFrame* frame, const PacketCallback& onPacket) {
  int ret = avcodec_send_frame(ctx_.get(), frame);
  if (ret == AVERROR(EAGAIN)) {
    // encoder queue full → fetch packets first, drop the frame (don't block)
    Drain(onPacket);
    return false;
  }
  AvCheck(ret, "avcodec_send_frame");
  Drain(onPacket);
  return true;
}

void VideoEncoder::Drain(const PacketCallback& onPacket) {
  for (;;) {
    int ret = avcodec_receive_packet(ctx_.get(), packet_.get());
    if (ret == AVERROR(EAGAIN) || ret == AVERROR_EOF) return;
    AvCheck(ret, "avcodec_receive_packet");
    onPacket(packet_.get());
    av_packet_unref(packet_.get());
  }
}

void VideoEncoder::Flush(const PacketCallback& onPacket) {
  if (!ctx_) return;
  avcodec_send_frame(ctx_.get(), nullptr);
  Drain(onPacket);
}

} // namespace wrenclip
