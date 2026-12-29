// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "output/Muxer.h"

#include "util/Log.h"
#include "util/Strings.h"

namespace wrenclip {

namespace {
// Hundreds of MB at once would pile up in the file cache of Windows. While a game uses the whole CPU, Windows is slow to write
// them out and then holds up everybody who writes, the running recording too (20 s measured). So: large blocks, written through.
constexpr int kClipBlock = 4 << 20;
} // namespace

int Muxer::WriteClipBlock(void* self, const uint8_t* data, int size) {
  const Muxer& mux = *static_cast<Muxer*>(self);
  const HANDLE file = mux.clip_;
  if (mux.pace_) mux.pace_(static_cast<size_t>(size));
  DWORD done = 0;
  if (!WriteFile(file, data, static_cast<DWORD>(size), &done, nullptr)) return GetLastError() == ERROR_DISK_FULL ? AVERROR(ENOSPC) : AVERROR(EIO);
  return done == static_cast<DWORD>(size) ? size : AVERROR(EIO);
}

int64_t Muxer::SeekClip(void* self, int64_t offset, int whence) {
  const HANDLE file = static_cast<Muxer*>(self)->clip_;
  LARGE_INTEGER to, at;
  if (whence & AVSEEK_SIZE) return GetFileSizeEx(file, &at) ? at.QuadPart : AVERROR(EIO);
  to.QuadPart = offset;
  whence &= ~AVSEEK_FORCE;
  const DWORD from = whence == SEEK_SET ? FILE_BEGIN : whence == SEEK_CUR ? FILE_CURRENT : FILE_END;
  return SetFilePointerEx(file, to, &at, from) ? at.QuadPart : AVERROR(EIO);
}

Muxer::~Muxer() { Abort(); }

void Muxer::Open(const std::filesystem::path& file, Mode mode) {
  std::lock_guard lock(mutex_);
  file_ = file;
  std::string path = WideToUtf8(file.wstring());  // FFmpeg expects UTF-8 paths on Windows
  AvCheck(avformat_alloc_output_context2(&fmt_, nullptr, nullptr, path.c_str()),
          "Ausgabeformat bestimmen");
  tmp_ = MakePacket();

  AVDictionary* opts = nullptr;
  if (std::string(fmt_->oformat->name) == "mp4" || std::string(fmt_->oformat->name) == "mov") {
    av_dict_set(&opts, "movflags",
                mode == Mode::Clip ? "+faststart" : "+frag_keyframe+empty_moov+default_base_moof",
                0);
  }
  // options are passed to avformat_write_header()
  av_dict_set(&fmt_->metadata, "encoder", "WrenClip", 0);
  pendingOpts_ = opts;

  if (mode == Mode::Clip) {
    clip_ = CreateFileW(file.c_str(), GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, CREATE_ALWAYS,
                        FILE_ATTRIBUTE_NORMAL | FILE_FLAG_WRITE_THROUGH, nullptr);
    if (clip_ == INVALID_HANDLE_VALUE) AvCheck(AVERROR(EIO), "Datei öffnen");
    auto* buffer = static_cast<unsigned char*>(av_malloc(kClipBlock));
    if (buffer) fmt_->pb = avio_alloc_context(buffer, kClipBlock, 1, this, nullptr, WriteClipBlock, SeekClip);
    if (!fmt_->pb) {
      av_free(buffer);
      throw std::bad_alloc();
    }
    fmt_->flags |= AVFMT_FLAG_CUSTOM_IO;
  } else if (!(fmt_->oformat->flags & AVFMT_NOFILE)) {
    AvCheck(avio_open(&fmt_->pb, path.c_str(), AVIO_FLAG_WRITE), "Datei öffnen");
  }
}

int Muxer::AddStream(const AVCodecParameters* par, AVRational encoderTimeBase,
                     const std::string& title) {
  std::lock_guard lock(mutex_);
  AVStream* st = avformat_new_stream(fmt_, nullptr);
  if (!st) throw std::bad_alloc();
  AvCheck(avcodec_parameters_copy(st->codecpar, par), "avcodec_parameters_copy");
  st->codecpar->codec_tag = 0;  // the container picks a suitable tag (e.g. hvc1 for HEVC in MP4)
  st->time_base = encoderTimeBase;
  if (!title.empty()) {
    // MP4: track name via handler_name ("title" creates a udta atom that some readers,
    // including FFmpeg itself, complain about). MKV: "title".
    const bool mp4 = std::string(fmt_->oformat->name) == "mp4";
    av_dict_set(&st->metadata, mp4 ? "handler_name" : "title", title.c_str(), 0);
  }
  // mark the first audio track as default (otherwise players may play the wrong one)
  if (par->codec_type == AVMEDIA_TYPE_AUDIO) {
    bool firstAudio = true;
    for (unsigned i = 0; i + 1 < fmt_->nb_streams; ++i)
      if (fmt_->streams[i]->codecpar->codec_type == AVMEDIA_TYPE_AUDIO) firstAudio = false;
    st->disposition = firstAudio ? AV_DISPOSITION_DEFAULT : 0;
  }
  encoderTb_.push_back(encoderTimeBase);
  return st->index;
}

void Muxer::WriteHeader() {
  std::lock_guard lock(mutex_);
  AVDictionary* opts = pendingOpts_;
  pendingOpts_ = nullptr;
  // HEVC in MP4: "hvc1" tag so that Apple devices/browsers play the file too
  for (unsigned i = 0; i < fmt_->nb_streams; ++i)
    if (fmt_->streams[i]->codecpar->codec_id == AV_CODEC_ID_HEVC &&
        std::string(fmt_->oformat->name) == "mp4")
      fmt_->streams[i]->codecpar->codec_tag = MKTAG('h', 'v', 'c', '1');
  int ret = avformat_write_header(fmt_, &opts);
  av_dict_free(&opts);
  AvCheck(ret, "Header schreiben");
  headerWritten_ = true;
}

void Muxer::Write(const AVPacket* pkt, int64_t ptsOffset) {
  std::lock_guard lock(mutex_);
  if (!fmt_ || !headerWritten_) return;
  AvCheck(av_packet_ref(tmp_.get(), pkt), "av_packet_ref");
  if (tmp_->pts != AV_NOPTS_VALUE) tmp_->pts -= ptsOffset;
  tmp_->dts = tmp_->dts == AV_NOPTS_VALUE ? tmp_->pts : tmp_->dts - ptsOffset;
  AVStream* st = fmt_->streams[pkt->stream_index];
  av_packet_rescale_ts(tmp_.get(), encoderTb_[static_cast<size_t>(pkt->stream_index)],
                       st->time_base);
  int ret = av_interleaved_write_frame(fmt_, tmp_.get());  // takes over/empties tmp_
  av_packet_unref(tmp_.get());
  AvCheck(ret, "Paket schreiben");
}

int64_t Muxer::BytesWritten() const {
  return fmt_ && fmt_->pb ? avio_tell(fmt_->pb) : 0;
}

void Muxer::Close() {
  std::lock_guard lock(mutex_);
  if (!fmt_) return;
  int ret = 0;
  if (headerWritten_) ret = av_write_trailer(fmt_);
  if (fmt_->pb) {
    avio_flush(fmt_->pb);
    if (ret >= 0 && fmt_->pb->error < 0) ret = fmt_->pb->error;
  }
  CloseFile();
  avformat_free_context(fmt_);
  fmt_ = nullptr;
  headerWritten_ = false;
  encoderTb_.clear();
  AvCheck(ret, "Datei abschließen");
  log::Info("File written: {}", WideToUtf8(file_.wstring()));
}

void Muxer::CloseFile() {
  if (clip_ == INVALID_HANDLE_VALUE) {
    if (fmt_->pb) avio_closep(&fmt_->pb);
    return;
  }
  if (fmt_->pb) {
    avio_flush(fmt_->pb);
    av_freep(&fmt_->pb->buffer);
    avio_context_free(&fmt_->pb);
  }
  CloseHandle(clip_);
  clip_ = INVALID_HANDLE_VALUE;
}

void Muxer::Abort() {
  std::lock_guard lock(mutex_);
  if (!fmt_) return;
  if (headerWritten_) av_write_trailer(fmt_);  // best effort
  CloseFile();
  avformat_free_context(fmt_);
  fmt_ = nullptr;
  av_dict_free(&pendingOpts_);
  headerWritten_ = false;
  encoderTb_.clear();
}

} // namespace wrenclip
