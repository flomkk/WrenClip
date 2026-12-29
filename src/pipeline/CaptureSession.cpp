// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "pipeline/CaptureSession.h"

#include <avrt.h>

#include <algorithm>
#include <chrono>
#include <cstring>
#include <format>
#include <utility>

#include "util/Lang.h"
#include "util/Log.h"
#include "util/PriorityThread.h"
#include "util/Strings.h"

namespace wrenclip {

static GpuVendor PreferredVendor(const std::string& encoder) {
  if (encoder == "nvenc") return GpuVendor::Nvidia;
  if (encoder == "amf") return GpuVendor::Amd;
  if (encoder == "qsv") return GpuVendor::Intel;
  return GpuVendor::Unknown;  // auto → GPU of the monitor
}

std::string CaptureSession::Description() const {
  std::string d = encoder_.Description();
  for (size_t i = 1; i < streams_.size(); ++i) d += (i == 1 ? ", audio: " : " | ") + streams_[i].title;
  return d;
}

void CaptureSession::Start(const Config& cfg, Callbacks cb) {
  Stop();
  try {
    StartImpl(cfg, std::move(cb));
  } catch (...) {
    Cleanup();
    throw;
  }
}

void CaptureSession::StartImpl(const Config& cfg, Callbacks cb) {
  cb_ = std::move(cb);
  fps_ = cfg.video.fps;

  std::string err;
  auto target = ResolveTarget(cfg.capture, err);
  if (!target) throw std::runtime_error(err);
  target_ = *target;

  gpu_.Create(PreferredVendor(cfg.video.encoder), target_.HostMonitor());

  // Start capture to know the source size; frames are discarded until everything is set up.
  capture_.Start(
      gpu_, target_, cfg.capture.captureCursor, fps_,
      [this](const CapturedFrame& f) { OnCapturedFrame(f); },
      [this] {
        if (cb_.onSourceClosed) cb_.onSourceClosed();
      });

  auto src = capture_.SourceSize();
  int outW = cfg.video.width ? cfg.video.width : src.Width;
  int outH = cfg.video.height ? cfg.video.height : src.Height;
  outW &= ~1;
  outH &= ~1;

  VideoEncoderSettings vs;
  vs.width = outW;
  vs.height = outH;
  vs.fps = fps_;
  vs.rateControl = cfg.video.rateControl;
  vs.bitrateKbps = cfg.video.bitrateKbps;
  vs.quality = cfg.video.quality;
  vs.keyframeIntervalSec = cfg.video.keyframeIntervalSec;
  encoder_.Open(gpu_, EncoderCandidates(cfg.video.codec, cfg.video.encoder, gpu_.Vendor()), vs);

  {
    GpuLock lock(gpu_.Multithread());
    converter_.Init(gpu_, static_cast<UINT>(outW), static_cast<UINT>(outH), fps_);
    D3D11_TEXTURE2D_DESC td = {};
    td.Width = static_cast<UINT>(outW);
    td.Height = static_cast<UINT>(outH);
    td.MipLevels = 1;
    td.ArraySize = 1;
    td.Format = DXGI_FORMAT_NV12;
    td.SampleDesc.Count = 1;
    td.Usage = D3D11_USAGE_DEFAULT;
    td.BindFlags = D3D11_BIND_RENDER_TARGET;
    winrt::check_hresult(gpu_.Device()->CreateTexture2D(&td, nullptr, latest_.put()));
  }

  videoParams_ = avcodec_parameters_alloc();
  AvCheck(avcodec_parameters_from_context(videoParams_, encoder_.Context()),
          "avcodec_parameters_from_context");
  streams_ = {{videoParams_, encoder_.TimeBase(), "Video"}};

  stopEvent_ = CreateEventW(nullptr, TRUE, FALSE, nullptr);
  LARGE_INTEGER origin;
  QueryPerformanceCounter(&origin);
  originQpc_ = origin.QuadPart;
  SetupAudio(cfg.audio);
  errorReported_ = false;
  statDelivered_ = 0;
  statsDue_ = false;
  queueClosed_ = false;
  writeClosed_ = false;
  captureCursor_ = cfg.capture.captureCursor;
  {
    std::lock_guard lock(shotMutex_);
    shotStop_ = false;
    shotOpen_ = true;
  }
  running_ = true;
  writerThread_ = std::thread([this] { WriterLoop(); });
  submitThread_ = std::thread([this] { SubmitLoop(); });
  thread_ = std::thread([this] { EncodeLoop(); });
  log::Info("Session started: {}", Description());
}

void CaptureSession::Stop() {
  if (!running_ && !thread_.joinable()) return;
  Cleanup();
  log::Info("Session ended");
}

// Sources and mixing: audio/AudioPipeline. Here each track gets its AAC encoder and stream
// (order = order in the file).
void CaptureSession::SetupAudio(const AudioConfig& cfg) {
  audio_.Start(
      cfg, originQpc_,
      [&](AudioTrack& track, int inputs, const std::string& title, bool mix) {
        const int streamIndex = static_cast<int>(streams_.size());
        track.Open(
            cfg.bitrateKbps, inputs, title,
            [this, streamIndex](AVPacket* p) {
              p->stream_index = streamIndex;
              Dispatch(p);
            },
            mix);
        AVCodecParameters* par = avcodec_parameters_alloc();
        AvCheck(avcodec_parameters_from_context(par, track.Context()), "Audio-Parameter");
        audioParams_.push_back(par);
        streams_.push_back({par, track.TimeBase(), title});
        return true;
      },
      [this](const std::string& error) { ReportError(error); });
}

bool CaptureSession::UpdateAudio(const AudioConfig& cfg) {
  if (!running_) return false;
  const int changed = audio_.Update(cfg);
  if (!changed) return false;
  const std::vector<std::string> titles = audio_.Titles();
  for (size_t i = 0; i < titles.size() && i + 1 < streams_.size(); ++i) streams_[i + 1].title = titles[i];
  log::Info("Audio settings applied live ({} source(s) changed)", changed);
  return true;
}

void CaptureSession::Cleanup() {
  capture_.Stop();
  StopScreenshots();
  audio_.Stop();  // stop audio threads, output last audio packets
  for (auto*& p : audioParams_) avcodec_parameters_free(&p);
  audioParams_.clear();
  if (stopEvent_) SetEvent(stopEvent_);
  if (thread_.joinable()) thread_.join();              // closes the queue
  if (submitThread_.joinable()) submitThread_.join();  // empties it and flushes the encoder
  queue_.clear();
  {
    std::lock_guard lock(writeMutex_);
    writeClosed_ = true;  // the writer thread still works off the queue
  }
  writeCv_.notify_all();
  if (writerThread_.joinable()) writerThread_.join();
  writeQueue_.clear();
  writeQueueBytes_ = 0;
  LogStats(true);
  running_ = false;
  if (stopEvent_) {
    CloseHandle(stopEvent_);
    stopEvent_ = nullptr;
  }
  {
    std::lock_guard lock(sinkMutex_);
    sinks_.clear();
  }
  encoder_.Close();
  if (gpu_.Multithread()) {
    GpuLock lock(gpu_.Multithread());
    converter_.Reset();
    latest_ = nullptr;
    pictureConverter_.Reset();
    pictureNv12_ = nullptr;
    pictureStaging_ = nullptr;
  }
  pictureState_ = PictureState::None;
  haveFrame_ = false;
  streams_.clear();
  avcodec_parameters_free(&videoParams_);
}

void CaptureSession::OnCapturedFrame(const CapturedFrame& f) {
  GpuLock lock(gpu_.Multithread());
  if (!latest_) return;  // pipeline is still being built
  converter_.Convert(f.texture, f.width, f.height, latest_.get());
  gpu_.Context()->Flush();  // queue the conversion right away (see VideoEncoder::Encode)
  haveFrame_ = true;

  if (shotWanted_.exchange(false)) {
    try {
      auto staging = CopyToStaging(gpu_, f.texture, f.width, f.height);
      std::lock_guard shotLock(shotMutex_);
      shotStaging_ = std::move(staging);
    } catch (const winrt::hresult_error& e) {
      log::Warn("Screenshot copy failed: {}", EnglishHResultMessage(e.code()));
    }
    shotCv_.notify_all();
  }
}

void CaptureSession::RequestScreenshot(ScreenshotDone done) {
  if (!done) return;
  std::string error;
  try {
    std::lock_guard lock(shotMutex_);
    if (shotOpen_) {
      if (!shotThread_.joinable()) shotThread_ = std::thread([this] { ScreenshotLoop(); });
      shotQueue_.push_back(done);
      shotCv_.notify_all();
      return;
    }
    error = Tr("Es läuft keine Aufnahme");
  } catch (const std::exception& e) {
    error = e.what();
  }
  try {
    done({}, 0, 0, error);
  } catch (...) {
    log::Warn("Screenshot callback failed");
  }
}

void CaptureSession::ScreenshotLoop() {
  try {
    winrt::init_apartment(winrt::apartment_type::multi_threaded);
  } catch (const winrt::hresult_error& e) {
    log::Warn("Screenshot thread: {}", EnglishHResultMessage(e.code()));
  }
  for (;;) {
    ScreenshotDone done;
    {
      std::unique_lock lock(shotMutex_);
      shotCv_.wait(lock, [this] { return !shotQueue_.empty() || shotStop_; });
      if (shotQueue_.empty()) break;  // ended and all requests answered
      done = std::move(shotQueue_.front());
      shotQueue_.pop_front();
    }
    TakeScreenshot(done);
  }
  winrt::uninit_apartment();
}

void CaptureSession::TakeScreenshot(const ScreenshotDone& done) {
  BgraImage image;
  std::string error;
  try {
    if (shotStop_) throw std::runtime_error(Tr("Die Aufnahme wurde beendet"));
    winrt::com_ptr<ID3D11Texture2D> staging;
    {
      std::unique_lock lock(shotMutex_);
      shotStaging_ = nullptr;
      shotWanted_ = true;
      shotCv_.wait_for(lock, std::chrono::milliseconds(300), [this] { return shotStaging_ || shotStop_; });
      shotWanted_ = false;
      staging = std::move(shotStaging_);
      shotStaging_ = nullptr;
    }
    if (staging) image = ReadStaging(gpu_, staging.get());
    else image = GrabOnce(target_, captureCursor_, &shotStop_);  // still picture: WGC delivers nothing new
  } catch (const winrt::hresult_error& e) {
    error = NoteSystemText(WideToUtf8(e.message()), static_cast<DWORD>(e.code()));
  } catch (const std::exception& e) {
    error = e.what();
  }
  if (!error.empty()) log::Warn("Screenshot failed: {}", lang::ToEnglish(error));
  try {
    done(std::move(image.pixels), image.width, image.height, error);
  } catch (...) {
    log::Warn("Screenshot callback failed");
  }
}

void CaptureSession::StopScreenshots() {
  {
    std::lock_guard lock(shotMutex_);
    shotOpen_ = false;
    shotStop_ = true;
    shotWanted_ = false;
  }
  shotCv_.notify_all();
  if (shotThread_.joinable()) shotThread_.join();
  shotStaging_ = nullptr;
}

void CaptureSession::RequestPicture() noexcept {
  pictureState_ = running_ ? PictureState::Wanted : PictureState::None;
  Picture none;
  TakePicture(none);
}

bool CaptureSession::TakePicture(Picture& out) noexcept {
  try {
    if (pictureState_ == PictureState::Wanted && haveFrame_) {
      BlitPicture();
      return false;
    }
    return pictureState_ == PictureState::Copying && ReadPicture(out);
  } catch (const winrt::hresult_error& e) {
    log::Warn("Picture for the notification failed: 0x{:08X}", static_cast<uint32_t>(e.code()));
  } catch (const std::exception& e) {  // also bad_alloc when graphics memory is short
    log::Warn("Picture for the notification failed: {}", e.what());
  }
  pictureState_ = PictureState::None;  // don't try again, the card goes without a picture
  return false;
}

void CaptureSession::BlitPicture() {
  pictureState_ = PictureState::None;
  GpuLock lock(gpu_.Multithread());
  if (!latest_ || gpu_.IsLost()) return;
  if (!pictureStaging_) {
    const double scale = std::min({1.0, 320.0 / encoder_.Context()->width, 180.0 / encoder_.Context()->height});
    D3D11_TEXTURE2D_DESC td = {};
    td.Width = std::max(2u, static_cast<UINT>(encoder_.Context()->width * scale) & ~1u);
    td.Height = std::max(2u, static_cast<UINT>(encoder_.Context()->height * scale) & ~1u);
    td.MipLevels = 1;
    td.ArraySize = 1;
    td.Format = DXGI_FORMAT_NV12;
    td.SampleDesc.Count = 1;
    td.Usage = D3D11_USAGE_DEFAULT;
    td.BindFlags = D3D11_BIND_RENDER_TARGET;
    pictureNv12_ = nullptr;
    winrt::check_hresult(gpu_.Device()->CreateTexture2D(&td, nullptr, pictureNv12_.put()));
    pictureConverter_.Init(gpu_, td.Width, td.Height, fps_, /*fromNv12=*/true);
    td.Usage = D3D11_USAGE_STAGING;
    td.BindFlags = 0;
    td.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
    winrt::check_hresult(gpu_.Device()->CreateTexture2D(&td, nullptr, pictureStaging_.put()));
  }
  D3D11_TEXTURE2D_DESC from;
  latest_->GetDesc(&from);
  pictureConverter_.Convert(latest_.get(), from.Width, from.Height, pictureNv12_.get());
  gpu_.Context()->CopyResource(pictureStaging_.get(), pictureNv12_.get());
  gpu_.Context()->Flush();
  pictureState_ = PictureState::Copying;
}

bool CaptureSession::ReadPicture(Picture& out) {
  D3D11_TEXTURE2D_DESC td;
  std::vector<uint8_t> nv12;
  size_t pitch = 0;
  {
    // capture and encoder share the lock: never wait for the GPU here, only copy
    GpuLock lock(gpu_.Multithread());
    if (!pictureStaging_) return false;
    pictureStaging_->GetDesc(&td);
    const size_t rows = static_cast<size_t>(td.Height) * 3 / 2;
    nv12.resize(rows * td.Width);  // before Map: after that nothing may throw
    D3D11_MAPPED_SUBRESOURCE map;
    const HRESULT hr = gpu_.Context()->Map(pictureStaging_.get(), 0, D3D11_MAP_READ, D3D11_MAP_FLAG_DO_NOT_WAIT, &map);
    if (hr == DXGI_ERROR_WAS_STILL_DRAWING) return false;
    pictureState_ = PictureState::None;
    if (FAILED(hr)) return false;
    pitch = td.Width;
    const auto* data = static_cast<const uint8_t*>(map.pData);
    for (size_t row = 0; row < rows; ++row) std::memcpy(nv12.data() + row * pitch, data + row * map.RowPitch, pitch);
    gpu_.Context()->Unmap(pictureStaging_.get(), 0);
  }
  out.width = static_cast<int>(td.Width);
  out.height = static_cast<int>(td.Height);
  out.pixels.resize(static_cast<size_t>(td.Width) * td.Height);
  const auto byte = [](double v) { return static_cast<uint32_t>(std::clamp(v + 0.5, 0.0, 255.0)); };
  for (size_t y = 0; y < td.Height; ++y) {
    const uint8_t* luma = nv12.data() + y * pitch;
    const uint8_t* chroma = nv12.data() + (td.Height + y / 2) * pitch;
    for (size_t x = 0; x < td.Width; ++x) {
      const double l = 1.1644 * (luma[x] - 16), u = chroma[x & ~size_t{1}] - 128.0, v = chroma[x | 1] - 128.0;  // BT.709
      out.pixels[y * td.Width + x] = 0xFF000000u | byte(l + 1.7927 * v) << 16 | byte(l - 0.2132 * u - 0.5329 * v) << 8 | byte(l + 2.1124 * u);
    }
  }
  return true;
}

int CaptureSession::AddSink(PacketSink sink, bool needKeyframe) {
  std::lock_guard lock(sinkMutex_);
  int id = nextSinkId_++;
  sinks_.push_back({id, std::move(sink), needKeyframe});
  if (needKeyframe) forceKeyframe_ = true;
  return id;
}

void CaptureSession::RemoveSink(int id) {
  std::lock_guard lock(sinkMutex_);
  std::erase_if(sinks_, [id](const Sink& s) { return s.id == id; });
}

int64_t CaptureSession::RequestKeyframe() {
  LARGE_INTEGER freq, now;
  QueryPerformanceFrequency(&freq);
  QueryPerformanceCounter(&now);
  forceKeyframe_ = true;
  return static_cast<int64_t>((now.QuadPart - originQpc_) * static_cast<double>(fps_) / freq.QuadPart);
}

// From encoder and audio threads: only queue (reference, no copy of the data), never wait.
void CaptureSession::Dispatch(const AVPacket* pkt) {
  constexpr size_t kMaxQueuedBytes = 256u << 20;  // ~100 s at 20 Mbit/s – emergency brake
  AvPacketPtr copy(av_packet_clone(pkt));
  if (!copy) return;
  {
    std::lock_guard lock(writeMutex_);
    if (writeQueueBytes_ + static_cast<size_t>(pkt->size) > kMaxQueuedBytes) {
      ++statWriteDrops_;
      ++totalWriteDrops_;  // disk stays stuck → better discard than fill RAM
      return;
    }
    writeQueueBytes_ += static_cast<size_t>(pkt->size);
    writeQueue_.push_back(std::move(copy));
    uint64_t n = writeQueue_.size();
    if (n > statWriteQueueMax_) statWriteQueueMax_ = n;
  }
  writeCv_.notify_one();
}

void CaptureSession::WriterLoop() {
  // little work, but the hotkey and the cut of a clip wait for it: a game using the whole CPU must not hold it up
  const PriorityThread priority;
  LARGE_INTEGER freq, t0, t1;
  QueryPerformanceFrequency(&freq);
  for (;;) {
    AvPacketPtr pkt;
    {
      std::unique_lock lock(writeMutex_);
      writeCv_.wait(lock, [this] { return !writeQueue_.empty() || writeClosed_ || statsDue_; });
      if (!writeQueue_.empty()) {
        pkt = std::move(writeQueue_.front());
        writeQueue_.pop_front();
        writeQueueBytes_ -= static_cast<size_t>(pkt->size);
      } else if (writeClosed_) {
        return;
      }
    }
    if (statsDue_.exchange(false)) LogStats(false);
    if (!pkt) continue;
    QueryPerformanceCounter(&t0);
    DeliverToSinks(pkt.get());
    QueryPerformanceCounter(&t1);
    uint64_t us = static_cast<uint64_t>((t1.QuadPart - t0.QuadPart) * 1'000'000 / freq.QuadPart);
    if (us > statWriteMaxUs_) statWriteMaxUs_ = us;
  }
}

void CaptureSession::LogStats(bool final) {
  uint64_t prepared = statPrepared_.exchange(0), late = statLate_.exchange(0),
           drops = statQueueDrops_.exchange(0), wdrops = statWriteDrops_.exchange(0),
           submitMax = statSubmitMaxUs_.exchange(0), writeMax = statWriteMaxUs_.exchange(0),
           qmax = statWriteQueueMax_.exchange(0);
  const uint64_t delivered = capture_.FramesDelivered();
  const uint64_t fresh = delivered - std::exchange(statDelivered_, delivered);
  if (!prepared && !final) return;
  auto fmt = [&] {
    return std::format("{} frames ({} new), skipped {} (late) + {} (encoder full), encoder max {:.1f} ms, "
                       "write max {:.1f} ms (queue max {}{})",
                       prepared, fresh, late, drops, submitMax / 1000.0, writeMax / 1000.0, qmax,
                       wdrops ? std::format(", {} packets DROPPED", wdrops) : "");
  };
  if (late + drops + wdrops > 0) log::Warn("Pipeline: {}", fmt());
  else log::Info("Pipeline: {}", fmt());
}

// Writer thread: distribute packets to recording / Replay buffer.
void CaptureSession::DeliverToSinks(const AVPacket* pkt) {
  std::lock_guard lock(sinkMutex_);
  const bool key = (pkt->flags & AV_PKT_FLAG_KEY) != 0 && pkt->stream_index == 0;
  for (auto& s : sinks_) {
    if (s.waitingForKey) {
      if (!key) continue;
      s.waitingForKey = false;
    }
    s.fn(pkt);
  }
}

void CaptureSession::ReportError(const std::string& msg) {
  bool expected = false;
  if (!errorReported_.compare_exchange_strong(expected, true)) return;  // only the first error
  log::Error("Encoder error: {}", msg);
  SetEvent(stopEvent_);
  if (cb_.onError) cb_.onError(msg);
}

// Clock thread: delivers exactly fps frames per second (constant frame rate). It only copies the
// current picture on the GPU and queues it – handing it to the encoder happens in
// SubmitLoop, so that a waiting encoder doesn't miss a tick.
void CaptureSession::EncodeLoop() {
  // MMCSS: Windows briefly favors the thread when it wakes up → frames on time even
  // under game load, without claiming compute time permanently.
  DWORD taskIndex = 0;
  HANDLE mmcss = AvSetMmThreadCharacteristicsW(L"Capture", &taskIndex);
  if (mmcss) AvSetMmThreadPriority(mmcss, AVRT_PRIORITY_HIGH);

  HANDLE timer = CreateWaitableTimerExW(nullptr, nullptr, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION,
                                        TIMER_ALL_ACCESS);
  if (!timer) timer = CreateWaitableTimerW(nullptr, FALSE, nullptr);  // before Windows 10 1803

  LARGE_INTEGER freq, now;
  QueryPerformanceFrequency(&freq);
  const int64_t start = originQpc_;  // same zero point as the audio
  const double ticksPerFrame = static_cast<double>(freq.QuadPart) / fps_;
  int64_t frameIndex = 0, statsPeriod = 0;
  uint64_t lateSkips = 0, queueDrops = 0, prepared = 0;

  HANDLE waits[2] = {stopEvent_, timer};
  try {
    for (;;) {
      // Absolute schedule (no accumulating of errors): frame n is due at start + n/fps
      QueryPerformanceCounter(&now);
      int64_t due = start + static_cast<int64_t>(frameIndex * ticksPerFrame);
      int64_t waitTicks = due - now.QuadPart;
      if (waitTicks > 0) {
        LARGE_INTEGER rel;
        rel.QuadPart = -static_cast<int64_t>(waitTicks * 10'000'000.0 / freq.QuadPart);
        SetWaitableTimer(timer, &rel, 0, nullptr, nullptr, FALSE);
        if (WaitForMultipleObjects(2, waits, FALSE, INFINITE) == WAIT_OBJECT_0) break;
      } else if (WaitForSingleObject(stopEvent_, 0) == WAIT_OBJECT_0) {
        break;
      }

      // Woke up too late? Skip missed ticks instead of catching up;
      // the timestamps stay correct anyway.
      QueryPerformanceCounter(&now);
      int64_t behind = static_cast<int64_t>((now.QuadPart - start) / ticksPerFrame);
      if (behind > frameIndex + 1) {
        lateSkips += static_cast<uint64_t>(behind - frameIndex);
        statLate_ += static_cast<uint64_t>(behind - frameIndex);
        totalLate_ += static_cast<uint64_t>(behind - frameIndex);
        frameIndex = behind;
      }
      // a statistics line every 10 s (makes dropouts visible in the log). The writer thread writes it: a stuck disk
      // must not hold up the clock.
      if (frameIndex / (fps_ * 10) != statsPeriod) {
        statsPeriod = frameIndex / (fps_ * 10);
        statsDue_ = true;
        writeCv_.notify_one();
      }

      capture_.Deliver();  // newest picture → latest_

      if (haveFrame_) {
        if (gpu_.IsLost())
          throw std::runtime_error(Tr("Die GPU wurde zurückgesetzt (Treiber-Neustart)"));
        bool full;
        {
          std::lock_guard lock(queueMutex_);
          full = queue_.size() >= kMaxQueuedFrames;
        }
        if (full) {
          ++queueDrops;  // encoder can't keep up → drop the frame, don't block
          ++statQueueDrops_;
          ++totalQueueDrops_;
        } else {
          AvFramePtr f =
              encoder_.PrepareFrame(latest_.get(), frameIndex, forceKeyframe_.exchange(false));
          {
            std::lock_guard lock(queueMutex_);
            queue_.push_back(std::move(f));
          }
          queueCv_.notify_one();
          ++prepared;
          ++statPrepared_;
        }
      }
      ++frameIndex;
    }
  } catch (const std::exception& e) {
    ReportError(e.what());
  } catch (const winrt::hresult_error& e) {
    ReportError(NoteSystemText(WideToUtf8(e.message()), static_cast<DWORD>(e.code())));
  }

  {
    std::lock_guard lock(queueMutex_);
    queueClosed_ = true;
  }
  queueCv_.notify_one();
  log::Info("Frame clock: {} frames produced, skipped: {} (woken late), {} (encoder full)",
            prepared, lateSkips, queueDrops);
  CloseHandle(timer);
  if (mmcss) AvRevertMmThreadCharacteristics(mmcss);
}

// Encoder thread: passes the prepared frames to the encoder and distributes the packets.
void CaptureSession::SubmitLoop() {
  DWORD taskIndex = 0;
  HANDLE mmcss = AvSetMmThreadCharacteristicsW(L"Capture", &taskIndex);
  auto onPacket = [this](AVPacket* p) {
    p->stream_index = 0;
    if (p->duration <= 0) p->duration = 1;  // one frame (timebase 1/fps)
    Dispatch(p);
  };
  double maxMs = 0, sumMs = 0;
  uint64_t count = 0;
  LARGE_INTEGER freq, t0, t1;
  QueryPerformanceFrequency(&freq);

  try {
    for (;;) {
      AvFramePtr f;
      {
        std::unique_lock lock(queueMutex_);
        queueCv_.wait(lock, [this] { return !queue_.empty() || queueClosed_; });
        if (queue_.empty()) break;  // closed and empty
        f = std::move(queue_.front());
        queue_.pop_front();
      }
      if (errorReported_) continue;  // after an error only drain
      QueryPerformanceCounter(&t0);
      // If a forced keyframe got lost, the request applies to the next frame
      if (!encoder_.Submit(f.get(), onPacket) && (f->flags & AV_FRAME_FLAG_KEY)) forceKeyframe_ = true;
      QueryPerformanceCounter(&t1);
      double ms = (t1.QuadPart - t0.QuadPart) * 1000.0 / freq.QuadPart;
      if (uint64_t us = static_cast<uint64_t>(ms * 1000); us > statSubmitMaxUs_) statSubmitMaxUs_ = us;
      ++totalSubmitted_;
      totalSubmitUs_ += static_cast<uint64_t>(ms * 1000);
      sumMs += ms;
      maxMs = std::max(maxMs, ms);
      ++count;
    }
    if (!errorReported_) encoder_.Flush(onPacket);
  } catch (const std::exception& e) {
    ReportError(e.what());
  } catch (const winrt::hresult_error& e) {
    ReportError(NoteSystemText(WideToUtf8(e.message()), static_cast<DWORD>(e.code())));
  }
  if (count)
    log::Info("Encoder: {} frames submitted, avg {:.2f} ms, max {:.1f} ms per frame", count,
              sumMs / count, maxMs);
  if (mmcss) AvRevertMmThreadCharacteristics(mmcss);
}

} // namespace wrenclip
