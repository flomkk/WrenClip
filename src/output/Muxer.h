// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <filesystem>
#include <functional>
#include <string>
#include <mutex>
#include <vector>

#include "encode/FFmpeg.h"

namespace wrenclip {

// Writes already encoded packets into MP4/MKV (no re-encoding).
// Thread-safe: video and audio threads may write at the same time.
class Muxer {
 public:
  enum class Mode {
    Clip,       // MP4 with "faststart" (index at the start → playable/streamable right away)
    Recording,  // fragmented MP4: on a crash/power failure what has been recorded stays readable
  };

  Muxer() = default;
  ~Muxer();
  Muxer(const Muxer&) = delete;
  Muxer& operator=(const Muxer&) = delete;

  // Container is derived from the file extension (.mp4 / .mkv).
  void Open(const std::filesystem::path& file, Mode mode);
  // Mode::Clip: called with the size before every block that goes to the disk, to spread the work (before Open)
  void SetPace(std::function<void(size_t)> pace) { pace_ = std::move(pace); }
  // Must be called for every track before WriteHeader(); returns the stream index.
  int AddStream(const AVCodecParameters* par, AVRational encoderTimeBase,
                const std::string& title = {});
  void WriteHeader();
  // pkt->stream_index = index from AddStream; timestamps in the encoder timebase.
  // ptsOffset is subtracted from pts/dts first (zero point of the file).
  // The packet is not modified (copied internally).
  void Write(const AVPacket* pkt, int64_t ptsOffset = 0);
  // Finalizes the file. Throws on write errors (e.g. disk full).
  void Close();
  void Abort();  // closes without a trailer (the file may stay incomplete)

  bool IsOpen() const { return fmt_ != nullptr; }
  int64_t BytesWritten() const;
  const std::filesystem::path& File() const { return file_; }

 private:
  std::mutex mutex_;
  void CloseFile();  // caller holds mutex_
  static int WriteClipBlock(void* self, const uint8_t* data, int size);
  static int64_t SeekClip(void* self, int64_t offset, int whence);

  std::filesystem::path file_;
  HANDLE clip_ = INVALID_HANDLE_VALUE;  // Mode::Clip writes past the lazy writer of Windows
  std::function<void(size_t)> pace_;
  AVFormatContext* fmt_ = nullptr;
  std::vector<AVRational> encoderTb_;
  bool headerWritten_ = false;
  AvPacketPtr tmp_;
  AVDictionary* pendingOpts_ = nullptr;  // muxer options until WriteHeader()
};

} // namespace wrenclip
