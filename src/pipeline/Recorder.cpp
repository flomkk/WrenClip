// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "pipeline/Recorder.h"

#include "util/Log.h"
#include "util/Strings.h"

namespace wrenclip {

void Recorder::Start(CaptureSession& session, const std::filesystem::path& file) {
  Stop();
  failed_ = false;
  error_.clear();
  startPts_ = AV_NOPTS_VALUE;
  lastVideoPts_ = 0;
  stopPts_ = AV_NOPTS_VALUE;
  for (auto& end : streamEnd_) end = 0;

  try {
    muxer_.Open(file, Muxer::Mode::Recording);
    tb_.clear();
    for (const auto& s : session.Streams()) {
      muxer_.AddStream(s.params, s.timeBase, s.title);
      tb_.push_back(s.timeBase);
    }
    muxer_.WriteHeader();
  } catch (...) {
    muxer_.Abort();
    std::error_code ec;
    std::filesystem::remove(file, ec);  // don't leave an empty file behind
    throw;
  }

  session_ = &session;
  sinkId_ = session.AddSink([this](const AVPacket* p) { OnPacket(p); }, /*needKeyframe=*/true);
  log::Info("Recording started: {}", WideToUtf8(file.wstring()));
}

void Recorder::OnPacket(const AVPacket* pkt) {
  if (failed_) return;
  const size_t si = static_cast<size_t>(pkt->stream_index);
  if (si >= tb_.size()) return;

  // shared zero point = first video keyframe (the session delivers to us from that one on)
  if (startPts_ == AV_NOPTS_VALUE) {
    if (si != 0) return;  // discard audio before the first video frame
    startPts_ = pkt->pts;
  }
  const int64_t offset = av_rescale_q(startPts_, tb_[0], tb_[si]);
  if (pkt->pts - offset < 0) return;
  if (const int64_t stop = stopPts_; stop != AV_NOPTS_VALUE && pkt->pts >= av_rescale_q(stop, tb_[0], tb_[si])) return;

  try {
    muxer_.Write(pkt, offset);
    if (si == 0) lastVideoPts_ = pkt->pts - startPts_;
    if (si < streamEnd_.size()) streamEnd_[si] = pkt->pts + pkt->duration;
  } catch (const std::exception& e) {
    std::lock_guard lock(errMutex_);
    error_ = e.what();
    failed_ = true;
    log::Error("Recording: {}", e.what());
  }
}

// negative offset: the audio packets for the last frame are still to come (a good half second at most)
void Recorder::AwaitLaggingAudio() {
  const int lag = session_->AudioLagMs();
  if (lag <= 0 || failed_ || startPts_ == AV_NOPTS_VALUE) return;
  const int64_t stop = startPts_ + lastVideoPts_ + 1;
  stopPts_ = stop;
  const ULONGLONG deadline = GetTickCount64() + static_cast<ULONGLONG>(lag) + 300;
  const auto missing = [&] {
    for (size_t i = 1; i < tb_.size() && i < streamEnd_.size(); ++i)
      if (streamEnd_[i] < av_rescale_q(stop, tb_[0], tb_[i])) return true;
    return false;
  };
  while (missing() && !failed_ && GetTickCount64() < deadline) Sleep(10);
}

std::filesystem::path Recorder::Stop() {
  if (!session_) return {};
  AwaitLaggingAudio();
  session_->RemoveSink(sinkId_);  // no more packets from here on
  session_ = nullptr;
  auto file = muxer_.File();
  if (failed_) {
    muxer_.Abort();
    throw std::runtime_error(FailureReason());
  }
  muxer_.Close();  // throws e.g. when the disk is full
  log::Info("Recording ended ({:.1f} s)", DurationSec());
  return file;
}

std::string Recorder::FailureReason() const {
  std::lock_guard lock(errMutex_);
  return error_;
}

double Recorder::DurationSec() const {
  return tb_.empty() ? 0.0 : lastVideoPts_ * av_q2d(tb_[0]);
}

} // namespace wrenclip
