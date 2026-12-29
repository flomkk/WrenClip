// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <windows.h>

#include <atomic>
#include <condition_variable>
#include <cstdint>
#include <deque>
#include <filesystem>
#include <memory>
#include <mutex>
#include <string>
#include <vector>

#include "pipeline/CaptureSession.h"

namespace wrenclip {

// Replay: keeps the last N seconds of the encoded packets.
//
// Storage: the packet data is in RAM if there is plenty of it free (see FitsInRam): then nothing is written
// while playing, and saving a clip doesn't have to read it back first. Otherwise it is in a ring file on disk, and in RAM there is only a
// small index (~48 bytes per packet; at 60 fps and two audio tracks ≈ 7 KB per second, so
// 10 min ≈ 4 MB, 1 h ≈ 26 MB, 2 h ≈ 53 MB) plus a 1 MB write buffer. The RAM demand is then
// independent of the bitrate and grows only slightly with the length; the ring file, however,
// grows proportionally to length × bitrate (see Start()).
// Clip that is currently being written: "Name.clip-tmp.mkv"
inline constexpr wchar_t kClipTmp[] = L".clip-tmp";

class ReplayBuffer {
 public:
  ReplayBuffer() = default;
  ~ReplayBuffer() { Stop(); }
  ReplayBuffer(const ReplayBuffer&) = delete;
  ReplayBuffer& operator=(const ReplayBuffer&) = delete;

  // Creates the buffer (size from bitrate × duration + reserve) and attaches to the session.
  void Start(CaptureSession& session, int seconds, int videoKbps, int audioKbpsTotal,
             const std::filesystem::path& dir, double peakFactor = 1.5);  // peaks above the video bitrate (VBR)
  void Stop();
  bool Active() const { return session_ != nullptr; }
  // new track names (renamed during operation) for the next clips
  void Retitle(const std::vector<StreamInfo>& streams);
  int Seconds() const { return seconds_; }

  // Save clip, step 1 (on the key press, returns immediately): marks the cut at this moment and
  // requests a keyframe for it, with which the new buffer begins.
  // Length: never above Seconds(). A clip can only start with a keyframe; it therefore starts with the first one
  // inside the window and with a full buffer keeps running a bit (at most one keyframe interval, otherwise 2 s),
  // until it is exactly Seconds() long. These last frames are then also at the start of the new buffer.
  // Returns the length of the clip in seconds; 0 = nothing to save yet (then nothing is marked).
  double RequestCut();
  // Step 2: waits for the cut (usually under 0.5 s), empties the buffer and writes the clip (MP4 with
  // faststart / MKV) on the calling thread – so call from a background thread. Throws on errors;
  // whatever is then still in the ring file goes back into the buffer. Without RequestCut the moment of the call counts.
  // Returns the actual clip length in seconds.
  double SaveClip(const std::filesystem::path& file);
  // how much of the running clip is written, 0..1 (from any thread)
  double ClipProgress() const { return clipProgress_; }
  // Something else went wrong before SaveClip: forget the cut, the buffer simply continues
  void CancelCut();
  // stop waiting for the keyframe (before exiting, when perhaps no more packets come)
  void FinishCut();

  // buffered duration (for tooltip/log); counts from 0 again after RequestCut
  double BufferedSeconds() const;
  uint64_t FileCapacity() const { return capacity_; }
  // approximate size of a clip saved now (rather slightly too high)
  uint64_t ClipBytes() const;
  // first write error, empty = fine. After that the buffer accepts nothing anymore → App polls periodically.
  std::string Error() const;

 private:
  double BufferedLocked() const;
  struct Entry {
    uint64_t logicalOffset;  // continuous; physical = logicalOffset % capacity_
    uint32_t size;
    int32_t stream;
    int64_t pts, dts, duration;
    int32_t flags;
  };

  void OnPacket(const AVPacket* pkt);
  bool Open() const { return inRam_ || file_ != INVALID_HANDLE_VALUE; }
  void OpenFile(const std::filesystem::path& dir);
  void Prepare(CaptureSession& session);
  static bool FitsInRam(uint64_t bytes);
  void StoreInRam(const uint8_t* data, size_t size);  // mutex_ held
  void FreeOldRam();                                  // mutex_ held: chunks that neither the index nor a running clip needs
  void FlushWriteBuffer();                           // caller must NOT hold mutex_: the hotkey needs it while the disk is busy
  void ReadRing(HANDLE file, uint64_t logical, uint8_t* dst, size_t size) const;
  void TrimLocked();
  bool Before(const Entry& e, int64_t videoPts) const;  // is the entry earlier in time than this frame?
  bool ClipComplete() const;             // last frame of the clip is there
  bool AudioReached(int64_t videoPts) const;  // every audio track is there up to this frame
  std::vector<Entry> TakeClip();         // waits for the cut and splits the index there
  double WriteClip(const std::filesystem::path& file, const std::vector<Entry>& entries);

  CaptureSession* session_ = nullptr;
  int sinkId_ = 0;
  int seconds_ = 0;
  bool wrapWarned_ = false;  // ring file too small for the window: to the log once
  std::vector<StreamInfo> streams_;          // copy of the stream descriptions
  std::vector<AVCodecParameters*> params_;   // own copies (session can restart)
  std::vector<int64_t> streamEnd_;           // per stream: end of the newest packet

  std::mutex ioMutex_;           // writing to the ring file; always taken before mutex_
  std::vector<uint8_t> out_;     // being written right now (ioMutex_)
  mutable std::mutex mutex_;     // only ever held briefly
  std::deque<Entry> index_;
  struct FreeChunk { void operator()(uint8_t* p) const { VirtualFree(p, 0, MEM_RELEASE); } };
  bool inRam_ = false;
  std::deque<std::unique_ptr<uint8_t, FreeChunk>> chunks_;  // consecutive pieces of the packet data
  uint64_t firstChunk_ = 0;                                 // number of chunks_.front() (logical offset / chunk size)
  uint64_t clipFrom_ = UINT64_MAX;                          // a running clip still reads from here on
  HANDLE file_ = INVALID_HANDLE_VALUE;
  std::filesystem::path path_;
  uint64_t capacity_ = 0;
  uint64_t written_ = 0;       // logical write position (file + buffer)
  uint64_t flushed_ = 0;       // up to here everything is in the file (ioMutex_)
  std::vector<uint8_t> wbuf_;  // write buffer (bundles many small packets)
  mutable std::atomic<double> bufferedSeen_{0};
  std::string error_;          // first write error

  // cut between the clip and the new buffer
  std::condition_variable cutCv_;
  bool cutPending_ = false;        // RequestCut until TakeClip
  bool cutNow_ = false;            // FinishCut
  int64_t cutFrom_ = 0;            // earliest keyframe that counts as the cut (video timebase)
  int64_t cutPts_ = AV_NOPTS_VALUE;  // this keyframe is the first frame of the new buffer
  int64_t clipStart_ = 0;          // first frame of the clip (keyframe)
  int64_t clipEnd_ = 0;            // first frame that no longer belongs to the clip
  bool clipFull_ = false;          // full length: wait until the frame before clipEnd_ is there
  std::atomic<double> clipProgress_{0};
  int64_t lastVideo_ = AV_NOPTS_VALUE;  // newest frame in the buffer
};

} // namespace wrenclip
