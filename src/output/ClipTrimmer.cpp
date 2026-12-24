// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "output/ClipTrimmer.h"

extern "C" {
#include <libavcodec/avcodec.h>
#include <libavformat/avformat.h>
#include <libavutil/avutil.h>
#include <libavutil/mathematics.h>
}

#include <algorithm>
#include <cmath>
#include <stdexcept>
#include <vector>

#include "util/Lang.h"

namespace wrenclip {

namespace {

[[noreturn]] void Fail(const char* what, int err) {
  char buf[AV_ERROR_MAX_STRING_SIZE] = {};
  av_strerror(err, buf, sizeof(buf));
  throw std::runtime_error(std::string(Tr(what)) + ": " + buf);
}

void Check(int ret, const char* what) {
  if (ret < 0) Fail(what, ret);
}

struct InputFile {
  AVFormatContext* ctx = nullptr;
  ~InputFile() {
    if (ctx) avformat_close_input(&ctx);
  }
};

struct OutputFile {
  AVFormatContext* ctx = nullptr;
  bool ioOpen = false;
  ~OutputFile() {
    if (!ctx) return;
    if (ioOpen) avio_closep(&ctx->pb);
    avformat_free_context(ctx);
  }
};

struct PacketHolder {
  AVPacket* pkt = av_packet_alloc();
  ~PacketHolder() { av_packet_free(&pkt); }
};

int64_t TimestampOf(const AVPacket* p) { return p->pts != AV_NOPTS_VALUE ? p->pts : p->dts; }

} // namespace

TrimResult TrimClip(const std::string& inPath, const std::string& outPath, double startSec, double endSec) {
  return TrimClip(inPath, outPath, {{std::max(0.0, startSec), endSec}});
}

TrimResult TrimClip(const std::string& inPath, const std::string& outPath,
                    const std::vector<std::pair<double, double>>& ranges, const std::vector<bool>& dropTrack) {
  if (ranges.empty()) throw std::runtime_error(Tr("Es ist kein Bereich gewählt."));
  for (const auto& [from, to] : ranges)
    if (from < 0 || !(to > from)) throw std::runtime_error(Tr("Das Ende liegt nicht hinter dem Anfang."));

  InputFile in;
  Check(avformat_open_input(&in.ctx, inPath.c_str(), nullptr, nullptr), "Datei kann nicht geöffnet werden");
  Check(avformat_find_stream_info(in.ctx, nullptr), "Datei kann nicht gelesen werden");

  OutputFile out;
  Check(avformat_alloc_output_context2(&out.ctx, nullptr, nullptr, outPath.c_str()),
        "Ausgabeformat nicht erkannt (Endung .mp4 oder .mkv verwenden)");

  // take over video and audio tracks (subtitles, data and thumbnails are dropped)
  std::vector<int> outIndex(in.ctx->nb_streams, -1);
  int videoIn = -1;
  size_t audioTrack = 0;
  for (unsigned i = 0; i < in.ctx->nb_streams; ++i) {
    AVStream* s = in.ctx->streams[i];
    const AVMediaType type = s->codecpar->codec_type;
    const bool isCover = (s->disposition & AV_DISPOSITION_ATTACHED_PIC) != 0;
    if ((type != AVMEDIA_TYPE_VIDEO && type != AVMEDIA_TYPE_AUDIO) || isCover) continue;
    if (type == AVMEDIA_TYPE_AUDIO) {
      const size_t index = audioTrack++;
      if (index < dropTrack.size() && dropTrack[index]) continue;
    }
    AVStream* o = avformat_new_stream(out.ctx, nullptr);
    if (!o) throw std::runtime_error(Tr("Speicher für Stream nicht verfügbar"));
    Check(avcodec_parameters_copy(o->codecpar, s->codecpar), "Stream kopieren");
    o->codecpar->codec_tag = 0;  // the container picks a suitable tag itself (mp4 ↔ mkv)
    o->time_base = s->time_base;
    av_dict_copy(&o->metadata, s->metadata, 0);  // e.g. track names
    outIndex[i] = o->index;
    if (type == AVMEDIA_TYPE_VIDEO && videoIn < 0) videoIn = static_cast<int>(i);
  }
  if (videoIn < 0) throw std::runtime_error(Tr("Die Datei enthält keinen Videostream."));
  av_dict_copy(&out.ctx->metadata, in.ctx->metadata, 0);
  out.ctx->avoid_negative_ts = AVFMT_AVOID_NEG_TS_MAKE_ZERO;

  if (!(out.ctx->oformat->flags & AVFMT_NOFILE)) {
    Check(avio_open(&out.ctx->pb, outPath.c_str(), AVIO_FLAG_WRITE), "Zieldatei kann nicht angelegt werden");
    out.ioOpen = true;
  }
  AVDictionary* options = nullptr;
  if (std::string(out.ctx->oformat->name).find("mp4") != std::string::npos)
    av_dict_set(&options, "movflags", "+faststart", 0);  // playable/streamable right away
  const int headerResult = avformat_write_header(out.ctx, &options);
  av_dict_free(&options);
  Check(headerResult, "Kopfdaten schreiben");

  TrimResult result;
  double base = 0;  // length of the clip written so far
  std::vector<int64_t> lastDts(in.ctx->nb_streams, AV_NOPTS_VALUE);
  for (const auto& [startSec, endSec] : ranges) {
    // seek to the keyframe before the start
    const int64_t fileStart = in.ctx->start_time != AV_NOPTS_VALUE ? in.ctx->start_time : 0;  // in AV_TIME_BASE
    if (startSec > 0 || base > 0) {
      const int64_t target = fileStart + static_cast<int64_t>(startSec * AV_TIME_BASE);
      if (av_seek_frame(in.ctx, -1, target, AVSEEK_FLAG_BACKWARD) < 0)
        Check(av_seek_frame(in.ctx, -1, fileStart, AVSEEK_FLAG_BACKWARD), "Springen in der Datei");
    }

    const AVRational videoTb = in.ctx->streams[videoIn]->time_base;
    const double endAbs = static_cast<double>(fileStart) / AV_TIME_BASE + endSec;  // seconds in the timestamp space of the file
    bool haveOrigin = false;
    int64_t originVideoTs = 0;  // timestamp (video timebase) that becomes 0 in the new clip
    double lastVideoEndSec = base;
    std::vector<char> finished(in.ctx->nb_streams, 0);
    int remaining = 0;
    for (unsigned i = 0; i < in.ctx->nb_streams; ++i)
      if (outIndex[i] >= 0) ++remaining;

    PacketHolder holder;
    AVPacket* pkt = holder.pkt;
    int read = 0;
    double readEnd = 0;  // end of what has been read so far, seconds in the timestamp space of the file
    while (remaining > 0 && (read = av_read_frame(in.ctx, pkt)) >= 0) {
      const unsigned si = static_cast<unsigned>(pkt->stream_index);
      if (si >= in.ctx->nb_streams || outIndex[si] < 0 || finished[si]) {
        av_packet_unref(pkt);
        continue;
      }
      AVStream* is = in.ctx->streams[si];
      const int64_t ts = TimestampOf(pkt);
      if (ts == AV_NOPTS_VALUE) {
        av_packet_unref(pkt);
        continue;
      }
      readEnd = std::max(readEnd, static_cast<double>(ts + std::max<int64_t>(pkt->duration, 0)) * av_q2d(is->time_base));

      // the clip starts with the first keyframe after the seek; audio before it is discarded
      if (!haveOrigin) {
        if (static_cast<int>(si) != videoIn || !(pkt->flags & AV_PKT_FLAG_KEY)) {
          av_packet_unref(pkt);
          continue;
        }
        originVideoTs = pkt->dts != AV_NOPTS_VALUE ? pkt->dts : pkt->pts;
        haveOrigin = true;
      }
      const int64_t origin = av_rescale_q(originVideoTs, videoTb, is->time_base);
      const int64_t shift = origin - static_cast<int64_t>(std::llround(base / av_q2d(is->time_base)));

      // End reached? (time of the packet in the timestamp space of the file)
      if (static_cast<double>(ts) * av_q2d(is->time_base) >= endAbs) {
        finished[si] = 1;
        --remaining;
        av_packet_unref(pkt);
        continue;
      }
      if (ts - origin < 0) {  // audio that lies before the start of the clip
        av_packet_unref(pkt);
        continue;
      }

      // If only the PTS is missing, it is filled in from the DTS (MKV as target requires it). A missing DTS
      // deliberately stays unchanged: with B-frames "DTS = PTS" would not be monotonic and would be rejected.
      if (pkt->pts == AV_NOPTS_VALUE) pkt->pts = pkt->dts;
      if (pkt->pts != AV_NOPTS_VALUE) pkt->pts -= shift;
      if (pkt->dts != AV_NOPTS_VALUE) pkt->dts -= shift;
      if (static_cast<int>(si) == videoIn) {
        const int64_t endTs = (pkt->pts != AV_NOPTS_VALUE ? pkt->pts : 0) + std::max<int64_t>(pkt->duration, 0);
        lastVideoEndSec = std::max(lastVideoEndSec, static_cast<double>(endTs) * av_q2d(videoTb));
      }
      AVStream* os = out.ctx->streams[outIndex[si]];
      av_packet_rescale_ts(pkt, is->time_base, os->time_base);
      pkt->stream_index = outIndex[si];
      pkt->pos = -1;
      // At the seam the audio can overlap by fractions of a packet; the container rejects times running backwards
      const int64_t order = pkt->dts != AV_NOPTS_VALUE ? pkt->dts : pkt->pts;
      if (static_cast<int>(si) != videoIn && lastDts[si] != AV_NOPTS_VALUE && order <= lastDts[si]) {
        av_packet_unref(pkt);
        continue;
      }
      lastDts[si] = order;
      const int w = av_interleaved_write_frame(out.ctx, pkt);  // takes over the packet's reference
      if (w < 0) Fail("Schreiben der Zieldatei", w);
    }
    if (read < 0 && read != AVERROR_EOF) Fail("Quelldatei lesen", read);  // otherwise a too short clip would be created silently
    // rounding leftovers at the end of the file are allowed
    if (read == AVERROR_EOF && static_cast<double>(fileStart) / AV_TIME_BASE + startSec > readEnd + 0.5)
      throw std::runtime_error(Tr("Der gewählte Bereich liegt hinter dem Ende des Videos."));
    if (!haveOrigin) throw std::runtime_error(Tr("Im gewählten Bereich liegt kein Video."));
    // for videos with B-frames the first DTS is slightly negative: never report before the start of the file
    if (base == 0)
      result.startSec = std::max(0.0, static_cast<double>(originVideoTs) * av_q2d(videoTb) - static_cast<double>(fileStart) / AV_TIME_BASE);
    base = result.durationSec = lastVideoEndSec;
  }
  Check(av_write_trailer(out.ctx), "Zieldatei abschließen");
  return result;
}

} // namespace wrenclip
