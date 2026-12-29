// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "pipeline/ReplayBuffer.h"

#include <algorithm>
#include <chrono>
#include <cmath>
#include <format>
#include <iterator>
#include <memory>

#include "output/FileNamer.h"
#include "output/Muxer.h"
#include "util/Lang.h"
#include "util/Log.h"
#include "util/Strings.h"

namespace wrenclip {

namespace {
constexpr size_t kWriteBuffer = 1 << 20;            // 1 MB
constexpr uint64_t kReadBlock = 4ull << 20;         // a clip is read in blocks: per packet that would be over 100,000 accesses
constexpr uint64_t kChunk = 4ull << 20;             // RAM is taken and given back in pieces of this size
constexpr uint64_t kReserve = 32ull << 20;          // fixed reserve in the ring file
constexpr double kExtraSeconds = 3.0;               // oldest keyframe before the window
// The requested keyframe is there after about 100 ms. If it doesn't come, a regular one does (default: every 2 s).
constexpr auto kCutTimeout = std::chrono::milliseconds(3000);
// audio and video arrive offset: wait this long after the cut keyframe for stragglers
constexpr auto kCutSettle = std::chrono::milliseconds(250);

void PositionalIo(HANDLE file, uint64_t offset, void* data, DWORD size, bool write) {
  OVERLAPPED ov = {};
  ov.Offset = static_cast<DWORD>(offset);
  ov.OffsetHigh = static_cast<DWORD>(offset >> 32);
  DWORD done = 0;
  BOOL ok = write ? WriteFile(file, data, size, &done, &ov) : ReadFile(file, data, size, &done, &ov);
  if (!ok || done != size)
    throw std::runtime_error(write ? TrFormat("Schreiben der Replay-Datei fehlgeschlagen: {}", LastErrorMessage())
                                   : TrFormat("Lesen der Replay-Datei fehlgeschlagen: {}", LastErrorMessage()));
}
} // namespace

void ReplayBuffer::Start(CaptureSession& session, int seconds, int videoKbps, int audioKbpsTotal,
                         const std::filesystem::path& dir, double peakFactor) {
  Stop();
  seconds_ = seconds;

  // size: peak bitrate (VBR up to 1.5×) × duration, +25 % and a fixed reserve
  const double bytesPerSec = (videoKbps * peakFactor + audioKbpsTotal) * 1000.0 / 8.0;
  capacity_ = static_cast<uint64_t>(bytesPerSec * (seconds + kExtraSeconds) * 1.25) + kReserve;

  inRam_ = FitsInRam(capacity_);
  if (!inRam_) OpenFile(dir);
  Prepare(session);
}

void ReplayBuffer::OpenFile(const std::filesystem::path& dir) {
  std::error_code ec;
  std::filesystem::create_directories(dir, ec);
  const std::optional<uint64_t> space = FreeDiskBytes(dir);
  if (!space)
    throw std::runtime_error(TrFormat("Ordner oder Laufwerk für das Replay nicht erreichbar: {}", WideToUtf8(dir.wstring())));
  const uint64_t free = *space;
  if (free < capacity_ + (1ull << 30))
    throw std::runtime_error(TrFormat("Zu wenig Speicherplatz für das Replay ({:.1Lf} GB "
                                      "nötig + 1 GB Reserve, {:.1Lf} GB frei)",
                                      capacity_ / 1e9, free / 1e9));

  path_ = dir / std::format(L"replay-{}.ring", GetCurrentProcessId());
  // DELETE_ON_CLOSE: the file disappears automatically, even after a crash.
  file_ = CreateFileW(path_.c_str(), GENERIC_READ | GENERIC_WRITE,
                      FILE_SHARE_READ | FILE_SHARE_DELETE, nullptr, CREATE_ALWAYS,
                      FILE_ATTRIBUTE_NOT_CONTENT_INDEXED | FILE_FLAG_DELETE_ON_CLOSE, nullptr);
  if (file_ == INVALID_HANDLE_VALUE)
    throw std::runtime_error(TrFormat("Replay-Datei kann nicht angelegt werden: {}", LastErrorMessage()));
  // reserve space so the disk doesn't fill up in the middle of a game
  LARGE_INTEGER size;
  size.QuadPart = static_cast<LONGLONG>(capacity_);
  if (!SetFilePointerEx(file_, size, nullptr, FILE_BEGIN) || !SetEndOfFile(file_)) {
    std::string err = LastErrorMessage();
    CloseHandle(file_);
    file_ = INVALID_HANDLE_VALUE;
    throw std::runtime_error(TrFormat("Replay-Datei kann nicht reserviert werden: {}", err));
  }
}

void ReplayBuffer::Prepare(CaptureSession& session) {
  {
    std::scoped_lock lock(ioMutex_, mutex_);
    index_.clear();
    chunks_.clear();
    firstChunk_ = 0;
    clipFrom_ = UINT64_MAX;
    written_ = flushed_ = 0;
    out_.clear();
    out_.reserve(kWriteBuffer + 512 * 1024);
    wbuf_.clear();
    wbuf_.reserve(kWriteBuffer + 512 * 1024);
    error_.clear();
    wrapWarned_ = false;
    cutPending_ = cutNow_ = false;
    cutPts_ = lastVideo_ = AV_NOPTS_VALUE;
    for (auto* p : params_) avcodec_parameters_free(&p);
    params_.clear();
    streams_ = session.Streams();
    for (auto& s : streams_) {
      AVCodecParameters* copy = avcodec_parameters_alloc();
      avcodec_parameters_copy(copy, s.params);
      params_.push_back(copy);
      s.params = copy;
    }
    streamEnd_.assign(streams_.size(), AV_NOPTS_VALUE);
  }

  session_ = &session;
  sinkId_ = session.AddSink([this](const AVPacket* p) { OnPacket(p); }, /*needKeyframe=*/true);
  if (inRam_) log::Info("Replay active: {} s, in memory, at most {:.0f} MB", seconds_, capacity_ / 1048576.0);
  else log::Info("Replay active: {} s, ring file {:.0f} MB ({})", seconds_, capacity_ / 1048576.0, WideToUtf8(path_.wstring()));
}

// Only if games still have plenty afterwards: the buffer must never push them into the page file
bool ReplayBuffer::FitsInRam(uint64_t bytes) {
  if (GetEnvironmentVariableW(L"LC_REPLAY_DISK", nullptr, 0) > 0) return false;  // for tests
  MEMORYSTATUSEX m = {sizeof(m)};
  if (!GlobalMemoryStatusEx(&m)) return false;
  return m.ullAvailPhys > bytes + std::max<uint64_t>(4ull << 30, m.ullTotalPhys / 4) && m.ullAvailPageFile > bytes + (4ull << 30);
}

void ReplayBuffer::StoreInRam(const uint8_t* data, size_t size) {
  for (uint64_t at = written_; size > 0;) {
    if (chunks_.empty()) firstChunk_ = at / kChunk;
    while (at / kChunk >= firstChunk_ + chunks_.size()) {
      auto* p = static_cast<uint8_t*>(VirtualAlloc(nullptr, kChunk, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE));
      if (!p) throw std::runtime_error(TrFormat("Zu wenig Arbeitsspeicher für das Replay: {}", LastErrorMessage()));
      chunks_.emplace_back(p);
    }
    const size_t part = static_cast<size_t>(std::min<uint64_t>(size, kChunk - at % kChunk));
    std::copy_n(data, part, chunks_[static_cast<size_t>(at / kChunk - firstChunk_)].get() + at % kChunk);
    data += part;
    at += part;
    size -= part;
  }
}

void ReplayBuffer::FreeOldRam() {
  const uint64_t needed = std::min(clipFrom_, index_.empty() ? written_ : index_.front().logicalOffset);
  while (!chunks_.empty() && (firstChunk_ + 1) * kChunk <= needed) {
    chunks_.pop_front();
    ++firstChunk_;
  }
}

void ReplayBuffer::Stop() {
  if (session_) {
    session_->RemoveSink(sinkId_);
    session_ = nullptr;
  }
  std::scoped_lock lock(ioMutex_, mutex_);
  if (Open()) log::Info("Replay stopped");
  if (file_ != INVALID_HANDLE_VALUE) CloseHandle(file_);  // deletes the file (DELETE_ON_CLOSE)
  file_ = INVALID_HANDLE_VALUE;
  inRam_ = false;
  chunks_.clear();
  index_.clear();
  wbuf_.clear();
  wbuf_.shrink_to_fit();
  out_.clear();
  out_.shrink_to_fit();
  for (auto* p : params_) avcodec_parameters_free(&p);
  params_.clear();
}

void ReplayBuffer::OnPacket(const AVPacket* pkt) {
  std::unique_lock lock(mutex_);
  if (!Open() || !error_.empty()) return;
  if (pkt->size <= 0 || static_cast<uint64_t>(pkt->size) > capacity_ / 4) return;
  try {
    Entry e{written_, static_cast<uint32_t>(pkt->size), pkt->stream_index, pkt->pts,
            pkt->dts == AV_NOPTS_VALUE ? pkt->pts : pkt->dts, pkt->duration, pkt->flags};
    if (inRam_) StoreInRam(pkt->data, e.size);
    else wbuf_.insert(wbuf_.end(), pkt->data, pkt->data + pkt->size);
    written_ += static_cast<uint64_t>(pkt->size);
    index_.push_back(e);
    if (cutPending_ && cutPts_ == AV_NOPTS_VALUE && e.stream == 0 && (e.flags & AV_PKT_FLAG_KEY) &&
        e.pts >= cutFrom_) {
      cutPts_ = e.pts;
      cutCv_.notify_all();
    }
    if (static_cast<size_t>(e.stream) < streamEnd_.size()) streamEnd_[static_cast<size_t>(e.stream)] = e.pts + e.duration;
    if (e.stream != 0 && cutPending_) cutCv_.notify_all();
    if (e.stream == 0) {
      lastVideo_ = e.pts;
      if (cutPending_ && clipFull_ && ClipComplete()) cutCv_.notify_all();
    }
    TrimLocked();
    if (inRam_) FreeOldRam();
    const bool full = wbuf_.size() >= kWriteBuffer;
    lock.unlock();
    if (full) FlushWriteBuffer();
  } catch (const std::exception& ex) {
    if (!lock) lock.lock();
    error_ = ex.what();
    log::Error("Replay: {}", error_);
    cutCv_.notify_all();
  }
}

void ReplayBuffer::FlushWriteBuffer() {
  std::lock_guard io(ioMutex_);
  {
    std::lock_guard lock(mutex_);
    if (file_ == INVALID_HANDLE_VALUE) return;
    out_.swap(wbuf_);  // out_ is empty here
  }
  size_t done = 0;
  while (done < out_.size()) {
    uint64_t phys = flushed_ % capacity_;
    size_t chunk = static_cast<size_t>(std::min<uint64_t>(out_.size() - done, capacity_ - phys));
    PositionalIo(file_, phys, out_.data() + done, static_cast<DWORD>(chunk), true);
    done += chunk;
    flushed_ += chunk;
  }
  out_.clear();
}

void ReplayBuffer::ReadRing(HANDLE file, uint64_t logical, uint8_t* dst, size_t size) const {
  size_t done = 0;
  while (inRam_ && done < size) {
    const uint64_t at = logical + done;
    const uint8_t* chunk;
    {
      std::lock_guard lock(mutex_);  // the chunk itself stays: clipFrom_ holds on to it
      chunk = chunks_.at(static_cast<size_t>(at / kChunk - firstChunk_)).get();
    }
    const size_t part = static_cast<size_t>(std::min<uint64_t>(size - done, kChunk - at % kChunk));
    std::copy_n(chunk + at % kChunk, part, dst + done);
    done += part;
  }
  while (done < size) {
    uint64_t phys = (logical + done) % capacity_;
    size_t chunk = static_cast<size_t>(std::min<uint64_t>(size - done, capacity_ - phys));
    PositionalIo(file, phys, dst + done, static_cast<DWORD>(chunk), false);
    done += chunk;
  }
}

void ReplayBuffer::TrimLocked() {
  // 1) What the ring file has already overwritten (or is about to overwrite) has to go
  double overwritten = -1;  // time of the last video frame lost in the process
  while (!index_.empty() && written_ - index_.front().logicalOffset > capacity_ - kWriteBuffer) {
    const Entry& e = index_.front();
    if (e.stream == 0 && !streams_.empty()) overwritten = e.pts * av_q2d(streams_[0].timeBase);
    index_.pop_front();
  }
  // 2) older than the Replay window (+ reserve for the keyframe before it)
  if (index_.empty() || streams_.empty()) return;
  const AVRational vtb = streams_[0].timeBase;
  int64_t latest = AV_NOPTS_VALUE;
  for (auto it = index_.rbegin(); it != index_.rend(); ++it)
    if (it->stream == 0) {
      latest = it->pts;
      break;
    }
  if (latest == AV_NOPTS_VALUE) return;
  const double now = latest * av_q2d(vtb);
  if (!wrapWarned_ && overwritten >= 0 && overwritten > now - seconds_) {
    wrapWarned_ = true;
    log::Warn("Replay: ring file too small for this bitrate, the buffer holds only about {:.0f} of {} s", now - overwritten,
              seconds_);
  }
  const double cutoff = now - seconds_ - kExtraSeconds;
  while (!index_.empty()) {
    const Entry& e = index_.front();
    double t = e.pts * av_q2d(streams_[static_cast<size_t>(e.stream)].timeBase);
    if (t >= cutoff) break;
    index_.pop_front();
  }
}

// Tooltip, menu and window ask for it on the UI thread. While the disk is stuck, the writer thread holds the mutex for
// seconds: then the last value has to do, otherwise the hotkeys would be stuck too.
double ReplayBuffer::BufferedSeconds() const {
  std::unique_lock lock(mutex_, std::try_to_lock);
  if (!lock) return bufferedSeen_;
  return bufferedSeen_ = BufferedLocked();
}

double ReplayBuffer::BufferedLocked() const {
  if (index_.empty() || streams_.empty()) return 0;
  // Search for the first and last video packet from both ends instead of walking the whole index:
  // with long buffers (hours) it has hundreds of thousands of entries, and this function runs
  // every few seconds under the mutex that the writer thread needs too.
  // If a clip is marked, only what comes after the cut counts.
  if (cutPending_ && cutPts_ == AV_NOPTS_VALUE) return 0;
  int64_t first = cutPending_ ? cutPts_ : AV_NOPTS_VALUE, last = AV_NOPTS_VALUE;
  if (!cutPending_)
    for (auto it = index_.begin(); it != index_.end(); ++it)
      if (it->stream == 0) {
        first = it->pts;
        break;
      }
  for (auto it = index_.rbegin(); it != index_.rend(); ++it)
    if (it->stream == 0) {
      last = it->pts;
      break;
    }
  if (first == AV_NOPTS_VALUE || last == AV_NOPTS_VALUE) return 0;
  return std::min<double>((last - first) * av_q2d(streams_[0].timeBase), seconds_);
}

uint64_t ReplayBuffer::ClipBytes() const {
  std::lock_guard lock(mutex_);
  return index_.empty() ? 0 : written_ - index_.front().logicalOffset;
}

std::string ReplayBuffer::Error() const {
  std::lock_guard lock(mutex_);
  return error_;
}

double ReplayBuffer::RequestCut() {
  std::lock_guard lock(mutex_);
  if (!session_ || index_.empty() || !error_.empty() || cutPending_) return 0;
  // a clip needs at least one keyframe and one frame after it
  auto key = std::find_if(index_.begin(), index_.end(),
                          [](const Entry& e) { return e.stream == 0 && (e.flags & AV_PKT_FLAG_KEY); });
  auto last = std::find_if(index_.rbegin(), index_.rend(), [](const Entry& e) { return e.stream == 0; });
  if (key == index_.end() || last->pts <= key->pts) return 0;

  clipProgress_ = 0;
  cutPending_ = true;
  cutNow_ = false;
  cutPts_ = AV_NOPTS_VALUE;
  // The clock thread may be up to one frame behind the clock. Older keyframes still stuck in a
  // queue don't count: otherwise the clip would be missing the last seconds.
  const int64_t pressed = session_->RequestKeyframe();
  cutFrom_ = std::max(pressed - 2, last->pts + 1);

  const int64_t length = std::llround(seconds_ / av_q2d(streams_[0].timeBase));
  const int64_t windowStart = std::max(pressed, last->pts + 1) - length;
  clipStart_ = key->pts;
  clipFull_ = key->pts <= windowStart;
  if (clipFull_)
    for (auto it = key; it != index_.end(); ++it)
      if (it->stream == 0 && (it->flags & AV_PKT_FLAG_KEY)) {
        clipStart_ = it->pts;
        if (it->pts >= windowStart) break;
      }
  clipEnd_ = clipStart_ + length;
  return std::min<double>((last->pts - key->pts) * av_q2d(streams_[0].timeBase), seconds_);
}

void ReplayBuffer::CancelCut() {
  std::lock_guard lock(mutex_);
  cutPending_ = false;
}

void ReplayBuffer::FinishCut() {
  std::lock_guard lock(mutex_);
  cutNow_ = true;
  cutCv_.notify_all();
}

bool ReplayBuffer::ClipComplete() const { return lastVideo_ != AV_NOPTS_VALUE && lastVideo_ >= clipEnd_ - 1; }

bool ReplayBuffer::AudioReached(int64_t videoPts) const {
  for (size_t i = 1; i < streams_.size(); ++i)
    if (streamEnd_[i] == AV_NOPTS_VALUE || streamEnd_[i] < av_rescale_q(videoPts, streams_[0].timeBase, streams_[i].timeBase))
      return false;
  return true;
}

void ReplayBuffer::Retitle(const std::vector<StreamInfo>& streams) {
  std::lock_guard lock(mutex_);
  for (size_t i = 0; i < streams.size() && i < streams_.size(); ++i) streams_[i].title = streams[i].title;
}

bool ReplayBuffer::Before(const Entry& e, int64_t videoPts) const {
  // same rounding as when writing, so that audio and video are split at the same point
  return e.pts < av_rescale_q(videoPts, streams_[0].timeBase, streams_[static_cast<size_t>(e.stream)].timeBase);
}

std::vector<ReplayBuffer::Entry> ReplayBuffer::TakeClip() {
  std::unique_lock lock(mutex_);
  auto stop = [this] { return cutNow_ || !error_.empty() || !Open(); };
  if (!cutCv_.wait_for(lock, kCutTimeout, [&] { return cutPts_ != AV_NOPTS_VALUE || stop(); }))
    log::Warn("Replay: no keyframe for the cut, the next clip starts a little later");
  if (clipFull_ && !stop() && !cutCv_.wait_for(lock, kCutTimeout, [&] { return ClipComplete() || stop(); }))
    log::Warn("Replay: the clip ends a little early, no new frames arrived");
  if (!stop()) {
    const int lag = session_ ? session_->AudioLagMs() : 0;
    if (lag == 0) {
      cutCv_.wait_for(lock, kCutSettle, stop);
    } else {
      // audio lags behind (negative offset): fix the end of the video and wait until the audio is there
      clipEnd_ = std::min(clipEnd_, std::max(lastVideo_ + 1, cutPts_));
      cutCv_.wait_for(lock, std::chrono::milliseconds(lag + 700), [&] { return stop() || AudioReached(clipEnd_); });
    }
  }

  cutPending_ = false;
  if (!Open()) throw std::runtime_error(Tr("Replay ist aus"));
  if (!error_.empty()) throw std::runtime_error(error_);
  // Split by timestamp, not by order: the audio is a few packets ahead of the video.
  // If the clip runs past the cut, the piece in between belongs to both.
  std::vector<Entry> clip;
  std::deque<Entry> rest;
  clip.reserve(index_.size());
  for (const Entry& e : index_) {
    if (Before(e, clipEnd_)) clip.push_back(e);
    if (cutPts_ != AV_NOPTS_VALUE && !Before(e, cutPts_)) rest.push_back(e);
  }
  index_.swap(rest);
  if (!clip.empty()) clipFrom_ = clip.front().logicalOffset;
  lock.unlock();
  if (inRam_) return clip;
  try {
    FlushWriteBuffer();  // everything up to now must be in the file
  } catch (const std::exception& ex) {
    lock.lock();
    error_ = ex.what();  // half-written buffer: don't keep using it
    throw;
  }
  return clip;
}

double ReplayBuffer::SaveClip(const std::filesystem::path& file) {
  bool pending;
  {
    std::lock_guard lock(mutex_);
    if (!Open()) throw std::runtime_error(Tr("Replay ist aus"));
    if (!error_.empty()) throw std::runtime_error(error_);
    pending = cutPending_;
  }
  if (!pending && RequestCut() <= 0) throw std::runtime_error(Tr("Das Replay ist noch leer"));

  using Clock = std::chrono::steady_clock;
  const auto ms = [](Clock::duration d) { return std::chrono::duration_cast<std::chrono::milliseconds>(d).count(); };
  const auto began = Clock::now();
  const std::vector<Entry> entries = TakeClip();
  const auto taken = Clock::now();
  try {
    const double seconds = WriteClip(file, entries);
    std::error_code ec;
    log::Info("Clip timing: waited {} ms for the end, wrote {} MB in {} ms", ms(taken - began), std::filesystem::file_size(file, ec) >> 20, ms(Clock::now() - taken));
    std::lock_guard lock(mutex_);
    clipFrom_ = UINT64_MAX;
    if (inRam_) FreeOldRam();
    return seconds;
  } catch (...) {
    // Not saved: everything the ring file still contains goes back into the index (TrimLocked throws out the rest)
    std::lock_guard lock(mutex_);
    clipFrom_ = UINT64_MAX;
    if (Open() && error_.empty()) {
      std::deque<Entry> merged;
      std::merge(entries.begin(), entries.end(), index_.begin(), index_.end(), std::back_inserter(merged),
                 [](const Entry& a, const Entry& b) { return a.logicalOffset < b.logicalOffset; });
      merged.erase(std::unique(merged.begin(), merged.end(),
                               [](const Entry& a, const Entry& b) { return a.logicalOffset == b.logicalOffset; }),
                   merged.end());
      index_.swap(merged);
      TrimLocked();
    }
    throw;
  }
}

double ReplayBuffer::WriteClip(const std::filesystem::path& file, const std::vector<Entry>& entries) {
  // params_ and file_ only change in Start/Stop, and both wait for the running clip first
  // (App::StopReplay). The mutex here only protects the index and the write position.
  std::vector<StreamInfo> streams;
  {
    std::lock_guard lock(mutex_);  // track names can change live
    streams = streams_;
  }

  // first keyframe from the start chosen in RequestCut on (by now it can only be missing due to overwriting)
  const AVRational vtb = streams[0].timeBase;
  int64_t startPts = AV_NOPTS_VALUE, lastVideo = AV_NOPTS_VALUE;
  for (const Entry& e : entries) {
    if (e.stream != 0) continue;
    if (startPts == AV_NOPTS_VALUE && (e.flags & AV_PKT_FLAG_KEY) && e.pts >= clipStart_) startPts = e.pts;
    lastVideo = e.pts;
  }
  if (lastVideo == AV_NOPTS_VALUE) throw std::runtime_error(Tr("Das Replay ist noch leer"));
  if (startPts == AV_NOPTS_VALUE) throw std::runtime_error(Tr("Kein Keyframe im Replay"));

  // under a temporary name first: a crash in the middle leaves no broken file that looks like a clip
  std::filesystem::path tmp = file;
  tmp.replace_extension(kClipTmp + file.extension().wstring());
  Muxer mux;
  // A handle of its own: Windows lets only one access at a time through a handle, the running recording would have to wait
  const HANDLE own = inRam_ ? INVALID_HANDLE_VALUE : CreateFileW(path_.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING,
                                 FILE_FLAG_SEQUENTIAL_SCAN, nullptr);
  const std::unique_ptr<void, decltype([](void* h) { CloseHandle(h); })> closer(own == INVALID_HANDLE_VALUE ? nullptr : own);
  const HANDLE ring = own == INVALID_HANDLE_VALUE ? file_ : own;
  std::vector<uint8_t> block;
  uint64_t blockStart = 0;
  const uint64_t end = entries.back().logicalOffset + entries.back().size;
  try {
    mux.Open(tmp, Muxer::Mode::Clip);
    for (const StreamInfo& s : streams) mux.AddStream(s.params, s.timeBase, s.title);
    mux.WriteHeader();

    // at the end MP4 writes the index to the front and shifts everything once more for that: the rest is left for that
    const double share = _wcsicmp(file.extension().c_str(), L".mp4") == 0 ? 0.8 : 1.0;
    uint64_t total = 1, done = 0;
    for (const Entry& e : entries) total += e.size;
    AvPacketPtr pkt = MakePacket();
    for (const Entry& e : entries) {
      done += e.size;
      clipProgress_ = share * static_cast<double>(done) / static_cast<double>(total);
      const int64_t offset = av_rescale_q(startPts, vtb, streams[static_cast<size_t>(e.stream)].timeBase);
      // Before the first frame. By time instead of position: audio for the start frame can be before it in the index.
      if (e.pts < offset) continue;
      // An audio packet lasts about 20 ms: what sounds beyond the last frame would lengthen the clip. MKV also
      // counts the encoder's lead-in (initial_padding) into the length of the file.
      if (e.stream != 0) {
        const StreamInfo& s = streams[static_cast<size_t>(e.stream)];
        const int64_t padding = s.params->sample_rate > 0 ? av_rescale_q(s.params->initial_padding, AVRational{1, s.params->sample_rate}, s.timeBase) : 0;
        if (e.pts + e.duration + padding > av_rescale_q(lastVideo + 1, vtb, s.timeBase)) continue;
      }

      AvCheck(av_new_packet(pkt.get(), static_cast<int>(e.size)), "av_new_packet");
      if (block.empty() || e.logicalOffset < blockStart || e.logicalOffset + e.size > blockStart + block.size()) {
        blockStart = e.logicalOffset;
        block.resize(static_cast<size_t>(std::max<uint64_t>(e.size, std::min(kReadBlock, end - blockStart))));
        ReadRing(ring, blockStart, block.data(), block.size());
        // has the range been overwritten in the meantime? (only with extremely long saving)
        std::lock_guard lock(mutex_);
        if (!inRam_ && written_ - blockStart > capacity_)
          throw std::runtime_error(Tr("Die Replay-Datei wurde während des Speicherns überschrieben"));
      }
      std::copy_n(block.data() + (e.logicalOffset - blockStart), e.size, pkt->data);
      pkt->stream_index = e.stream;
      pkt->pts = e.pts;
      pkt->dts = e.dts;
      pkt->duration = e.duration;
      pkt->flags = e.flags;
      mux.Write(pkt.get(), offset);
      av_packet_unref(pkt.get());
    }
    mux.Close();
    if (!MoveFileExW(tmp.c_str(), file.c_str(), MOVEFILE_WRITE_THROUGH))
      throw std::runtime_error(TrFormat("Der Clip kann nicht umbenannt werden: {}", LastErrorMessage()));
  } catch (...) {
    mux.Abort();
    std::error_code ec;
    std::filesystem::remove(tmp, ec);
    throw;
  }
  const double secs = (lastVideo + 1 - startPts) * av_q2d(vtb);  // the last frame stays for one more tick
  log::Info("Clip saved ({:.3f} s): {}", secs, WideToUtf8(file.wstring()));
  return secs;
}

} // namespace wrenclip
