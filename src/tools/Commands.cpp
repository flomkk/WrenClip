// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "tools/Commands.h"

#include <windows.h>
#include <winrt/base.h>

#include <nlohmann/json.hpp>

#include <cmath>
#include <filesystem>
#include <format>
#include <fstream>

#include "audio/AudioApps.h"
#include "audio/AudioDevices.h"
#include "capture/CaptureTarget.h"
#include "capture/GpuDevice.h"
#include "config/Config.h"
#include "encode/EncoderInfo.h"
#include "encode/VideoEncoder.h"
#include "output/ClipEditor.h"
#include "output/ClipTrimmer.h"
#include "output/FileNamer.h"
#include "output/FilmStrip.h"
#include "output/AudioServer.h"
#include "output/FrameServer.h"
#include "output/StorageLimit.h"
#include "upload/GoogleAuth.h"
#include "upload/Http.h"
#include "util/Lang.h"
#include "util/Log.h"
#include "util/Paths.h"
#include "util/Strings.h"

namespace wrenclip {

using nlohmann::json;

namespace {

// warnings of the edit for the GUI's log: always English
std::string EnglishText(const std::string& s) { return lang::ToEnglish(EnglishSystemTexts(s)); }

std::vector<std::string> EnglishWarnings(const std::vector<std::string>& warnings) {
  std::vector<std::string> out;
  for (const std::string& w : warnings) out.push_back(EnglishText(w));
  return out;
}

void WriteStdout(const std::string& s) {
  HANDLE h = GetStdHandle(STD_OUTPUT_HANDLE);
  if (!h || h == INVALID_HANDLE_VALUE) return;
  DWORD written;
  WriteFile(h, s.data(), static_cast<DWORD>(s.size()), &written, nullptr);
}

// error texts from Windows or from files can contain invalid UTF-8 → replace instead of crashing
std::string Dump(const json& j, int indent = -1) {
  return j.dump(indent, ' ', false, json::error_handler_t::replace);
}

// Audio devices as a JSON list: capture = false → playback devices (system audio via loopback),
// capture = true → recording devices (microphones, line-in …)
json AudioDevices(bool capture) {
  json list = json::array();
  for (const auto& d : audio::EnumerateDevices(capture))
    list.push_back({{"id", d.id}, {"name", d.name}, {"default", d.isDefault}});
  return list;
}

// Briefly tries every hardware encoder (open at 1280×720, close again right away).
json Encoders() {
  json list = json::array();
  GpuVendor vendors[] = {GpuVendor::Nvidia, GpuVendor::Amd, GpuVendor::Intel};
  Backend backends[] = {Backend::NVENC, Backend::AMF, Backend::QSV};
  for (int b = 0; b < 3; ++b) {
    GpuDevice gpu;
    try {
      gpu.Create(vendors[b], nullptr);
    } catch (...) {
      continue;
    }
    if (gpu.Vendor() != vendors[b]) continue;  // no GPU of this vendor
    for (Codec c : {Codec::H264, Codec::HEVC, Codec::AV1}) {
      VideoEncoderSettings s;
      s.width = 1280;
      s.height = 720;
      s.fps = 60;
      VideoEncoder enc;
      bool ok = true;
      try {
        enc.Open(gpu, {{c, backends[b], false}}, s);
      } catch (...) {
        ok = false;
      }
      list.push_back({{"codec", CodecName(c)},
                      {"encoder", BackendName(backends[b])},
                      {"gpu", WideToUtf8(gpu.AdapterName())},
                      {"available", ok}});
    }
  }
  list.push_back({{"codec", "h264"}, {"encoder", "x264"}, {"gpu", "CPU"}, {"available", true}});
  return list;
}

} // namespace

// Existing clips not yet in the index, recognized by the configured pattern and by those that WrenClip itself uses
// or suggests in the manual: a changed pattern should not exclude older clips.
static std::vector<StorageLimit::Clip> UnknownClips(const StorageLimit& storage, const std::filesystem::path& folder) {
  std::vector<std::wstring> patterns = {Utf8ToWide(OutputConfig{}.fileNamePattern), L"WrenClip_{type}_{programm}_{date}_{time}"};
  try {
    patterns.push_back(Utf8ToWide(Config::Load().output.fileNamePattern));
  } catch (const std::exception&) {
    // unreadable config: only the fixed patterns
  }
  return storage.FindUnknown(folder, patterns);
}

int RunStoragePreview(const std::wstring& folder, int gigabytes) {
  json result;
  try {
    if (gigabytes < 1) throw std::runtime_error("invalid size");
    const StorageLimit storage(paths::DatabaseFile());
    const auto unknown = UnknownClips(storage, folder);
    const auto plan = storage.MakePlan(folder, static_cast<uint64_t>(gigabytes) << 30, 0, {}, unknown);
    if (!plan.safe) throw std::runtime_error("database unreadable");
    uint64_t adoptBytes = 0;
    for (const auto& c : unknown) adoptBytes += c.size;
    result = {{"ok", true}, {"used", plan.used}, {"count", plan.remove.size()}, {"bytes", plan.RemoveBytes()},
              {"adopt", unknown.size()}, {"adoptBytes", adoptBytes}, {"reachable", plan.reachable}};
  } catch (const std::exception& e) {
    result = {{"ok", false}, {"error", EnglishText(e.what())}};
  }
  WriteStdout(Dump(result));
  return result["ok"].get<bool>() ? 0 : 1;
}

int RunStorageAdopt(const std::wstring& folder) {
  json result;
  try {
    StorageLimit storage(paths::DatabaseFile());
    const auto unknown = UnknownClips(storage, folder);
    storage.Adopt(unknown);
    result = {{"ok", true}, {"adopt", unknown.size()}};
  } catch (const std::exception& e) {
    result = {{"ok", false}, {"error", EnglishText(e.what())}};
  }
  WriteStdout(Dump(result));
  return result["ok"].get<bool>() ? 0 : 1;
}

int RunTrim(const std::wstring& inFile, const std::wstring& outFile, double startSec, double endSec) {
  json result;
  int rc = 0;
  bool mayDeleteOutput = false;  // only true once we create the target file ourselves
  try {
    // An existing file is never overwritten and – on an error – never deleted either
    if (std::filesystem::exists(outFile)) throw std::runtime_error(Tr("Die Zieldatei existiert bereits."));
    mayDeleteOutput = true;
    const TrimResult r = TrimClip(WideToUtf8(inFile), WideToUtf8(outFile), startSec, endSec);
    result = {{"ok", true}, {"file", WideToUtf8(outFile)}, {"start", r.startSec}, {"duration", r.durationSec}};
  } catch (const std::exception& e) {
    if (mayDeleteOutput) {  // remove the incomplete target file
      std::error_code ec;
      std::filesystem::remove(outFile, ec);
    }
    result = {{"ok", false}, {"error", e.what()}, {"errorLog", EnglishText(e.what())}};
    rc = 1;
  }
  WriteStdout(Dump(result));
  return rc;
}

// Reads the UI's edit job. copy: cut without re-encoding.
static EditSpec ReadSpec(const std::wstring& specFile, bool& copy) {
  std::ifstream file{std::filesystem::path(specFile)};
  if (!file) throw std::runtime_error(Tr("Der Schnittauftrag kann nicht gelesen werden."));
  try {
    const json j = json::parse(file);
    EditSpec spec;
    for (const json& s : j.at("segments")) {
      EditSegment seg;
      seg.start = s.at("start");
      seg.end = s.at("end");
      seg.source = s.value("source", 0);
      seg.under = s.value("under", 0.0);
      seg.speed = s.value("speed", 1.0);
      seg.volumeDb = s.value("volume", 0.0);
      seg.fadeIn = s.value("fadeIn", 0.0);
      seg.fadeOut = s.value("fadeOut", 0.0);
      seg.ramp = s.value("ramp", false);
      seg.rampStart = s.value("rampStart", -1.0);
      seg.rampEnd = s.value("rampEnd", -1.0);
      seg.gap = s.value("gap", false);
      // effects per segment (all optional: older jobs come without)
      seg.transition = s.value("transition", "");
      seg.transitionLen = s.value("transitionLen", 0.0);
      seg.reverse = s.value("reverse", false);
      seg.freeze = s.value("freeze", false);
      seg.posX = s.value("posX", 0.0);
      seg.posY = s.value("posY", 0.0);
      seg.scale = s.value("scale", 1.0);
      seg.rotation = s.value("rotation", 0.0);
      seg.opacity = s.value("opacity", 1.0);
      seg.smooth = s.value("smooth", false);
      for (const json& c : s.value("curve", json::array()))
        seg.curve.push_back({c.value("t", 0.0), std::clamp(c.value("speed", 1.0), 0.1, 10.0)});
      for (const json& k : s.value("keys", json::array())) {
        EditSegment::Key key;
        key.t = k.value("t", 0.0);
        key.posX = k.value("posX", 0.0);
        key.posY = k.value("posY", 0.0);
        key.scale = k.value("scale", 1.0);
        key.rotation = k.value("rotation", 0.0);
        key.opacity = k.value("opacity", 1.0);
        key.volumeDb = k.value("volumeDb", 0.0);
        seg.keys.push_back(key);
      }
      spec.segments.push_back(std::move(seg));
    }
    for (const json& s : j.value("sources", json::array())) spec.sources.push_back(s.get<std::string>());
    for (const json& t : j.value("tracks", json::array())) {
      EditTrack track;
      track.gainDb = t.value("gain", 0.0);
      track.mute = t.value("mute", false);
      track.channels = t.value("channels", "");
      spec.tracks.push_back(track);
    }
    if (j.contains("color")) {
      const json& c = j["color"];
      EditColor& col = spec.color;
      col.exposure = c.value("exposure", 0.0);
      col.contrast = c.value("contrast", 0.0);
      col.highlights = c.value("highlights", 0.0);
      col.shadows = c.value("shadows", 0.0);
      col.whites = c.value("whites", 0.0);
      col.blacks = c.value("blacks", 0.0);
      col.temperature = c.value("temperature", 0.0);
      col.tint = c.value("tint", 0.0);
      col.saturation = c.value("saturation", 100.0);
      col.vibrance = c.value("vibrance", 0.0);
      col.sharpen = c.value("sharpen", 0.0);
      col.vignette = c.value("vignette", 0.0);
      col.fade = c.value("fade", 0.0);
    }
    for (const json& e : j.value("effects", json::array())) {
    EditEffect fx;
    fx.kind = e.value("kind", "");
    fx.start = e.value("start", 0.0);
    fx.end = e.value("end", 0.0);
    fx.strength = e.value("strength", 0.5);
    fx.x = e.value("x", 0.5);
    fx.y = e.value("y", 0.5);
    fx.w = std::clamp(e.value("w", 1.0), 0.01, 1.0);
    fx.h = std::clamp(e.value("h", 1.0), 0.01, 1.0);
    spec.effects.push_back(std::move(fx));
  }
  for (const json& e : j.value("pictures", json::array())) {
    EditPicture p;
    p.start = e.value("start", 0.0);
    p.end = e.value("end", 0.0);
    p.fadeIn = e.value("fadeIn", 0.0);
    p.fadeOut = e.value("fadeOut", 0.0);
    p.image = e.value("image", "");
    p.imageW = e.value("imageW", 0);
    p.imageH = e.value("imageH", 0);
    p.video = e.value("video", "");
    p.mask = e.value("mask", "");
    p.x = e.value("x", 0.5);
    p.y = e.value("y", 0.5);
    p.w = std::clamp(e.value("w", 0.3), 0.005, 5.0);
    p.rotation = e.value("rotation", 0.0);
    p.opacity = e.value("opacity", 1.0);
    p.smooth = e.value("smooth", false);
    for (const json& k : e.value("keys", json::array()))
      p.keys.push_back({k.value("t", 0.0), k.value("x", 0.5), k.value("y", 0.5), std::clamp(k.value("w", 0.3), 0.005, 5.0), k.value("rotation", 0.0), k.value("opacity", 1.0), 0});
    spec.pictures.push_back(std::move(p));
  }
  for (const json& e : j.value("sounds", json::array())) {
    EditSound s;
    s.file = e.value("file", "");
    s.start = e.value("start", 0.0);
    s.end = e.value("end", 0.0);
    s.from = std::max(0.0, e.value("from", 0.0));
    s.gainDb = std::clamp(e.value("gain", 0.0), -80.0, 24.0);
    s.fadeIn = e.value("fadeIn", 0.0);
    s.fadeOut = e.value("fadeOut", 0.0);
    s.duck = e.value("duck", false);
    spec.sounds.push_back(std::move(s));
  }
  for (const json& l : j.value("duck", json::array())) spec.duck.push_back({l.at(0).get<double>(), l.at(1).get<double>()});
  for (const json& t : j.value("titles", json::array())) {
      EditTitle title;
      title.text = t.value("text", "");
      title.start = t.value("start", 0.0);
      title.end = t.value("end", 0.0);
      title.font = t.value("font", "Segoe UI");
      title.size = t.value("size", 0.08);
      title.color = t.value("color", 0xFFFFFFu);
      title.outlineColor = t.value("outlineColor", 0u);
      title.x = t.value("x", 0.5);
      title.y = t.value("y", 0.85);
      title.bold = t.value("bold", true);
      title.italic = t.value("italic", false);
      title.shadow = t.value("shadow", true);
      title.outline = t.value("outline", 0.0);
      title.fadeIn = t.value("fadeIn", 0.0);
      title.fadeOut = t.value("fadeOut", 0.0);
      title.pitch = std::clamp(t.value("pitch", 0.0), 0.0, 4.0);
      title.baseline = std::clamp(t.value("baseline", 0.0), 0.0, 4.0);
      title.box = t.value("box", -1);
      title.glow = t.value("glow", -1);
      title.animation = t.value("animation", "");
      spec.titles.push_back(std::move(title));
    }
    if (j.contains("audio")) {
      const json& a = j["audio"];
      spec.audio.normalize = a.value("normalize", false);
      spec.audio.normalizeDb = a.value("normalizeDb", -1.0);
      spec.audio.noise = a.value("noise", 0.0);
      spec.audio.compressor = a.value("compressor", false);
      spec.audio.limiter = a.value("limiter", false);
    }
    if (j.contains("output")) {
      const json& o = j["output"];
      spec.output.fps = o.value("fps", 0.0);
      spec.output.bitrateKbps = o.value("bitrate", 0);
      spec.output.audioKbps = o.value("audioKbps", 192);
      spec.output.audioOnly = o.value("audioOnly", false);
      spec.output.maxBytes = o.value("maxBytes", 0LL);
      spec.output.mixTracks = o.value("mixTracks", false);
      spec.output.gif = o.value("gif", false);
      spec.output.gifSize = o.value("gifSize", 480);
    }
    if (const json crop = j.value("crop", json::array()); crop.size() == 4) {
      spec.cropX = crop[0];
      spec.cropY = crop[1];
      spec.cropW = crop[2];
      spec.cropH = crop[3];
    }
    spec.maxHeight = j.value("maxHeight", 0);
    spec.codec = j.value("codec", "h264");
    spec.quality = j.value("quality", 1);
    copy = j.value("mode", "encode") == "copy";
    return spec;
  } catch (const json::exception&) {
    throw std::runtime_error(Tr("Der Schnittauftrag ist beschädigt."));
  }
}

int RunEdit(const std::wstring& inFile, const std::wstring& outFile, const std::wstring& specFile) {
  SetPriorityClass(GetCurrentProcess(), BELOW_NORMAL_PRIORITY_CLASS);
  json result;
  int rc = 0;
  bool mayDeleteOutput = false;
  try {
    if (std::filesystem::exists(outFile)) throw std::runtime_error(Tr("Die Zieldatei existiert bereits."));
    bool copy = false;
    const EditSpec spec = ReadSpec(specFile, copy);
    mayDeleteOutput = true;
    if (copy) {
      std::vector<std::pair<double, double>> ranges;
      for (const EditSegment& s : spec.segments) ranges.emplace_back(s.start, s.end);
      std::vector<bool> drop;
      for (const EditTrack& t : spec.tracks) drop.push_back(t.mute);
      const TrimResult r = TrimClip(WideToUtf8(inFile), WideToUtf8(outFile), ranges, drop);
      result = {{"ok", true}, {"duration", r.durationSec}, {"encoder", "copy"}};
    } else {
      double reported = -1;
      EditSpec attempt = spec;
      EditResult r;
      long long size = 0;
      // With a size limit: measure after the export; if the file is too large, re-encode once with a lowered data rate
      // (GIF: has no data rate, there the picture size goes down)
      const bool gif = attempt.output.gif;
      for (int pass = 0; pass < (gif ? 6 : 3); ++pass) {
        reported = -1;
        r = RenderEdit(WideToUtf8(inFile), outFile, attempt, [&](double done) {
          if (done - reported < 0.005) return;
          reported = done;
          WriteStdout(std::format("P {:.3f}\n", done));
        });
        std::error_code ec;
        size = static_cast<long long>(std::filesystem::file_size(outFile, ec));
        if (attempt.output.maxBytes <= 0 || attempt.output.audioOnly || ec || size <= attempt.output.maxBytes || (!gif && attempt.output.bitrateKbps <= 0)) break;
        if (gif) {
          const int longest = std::max(r.width, r.height);
          if (longest <= 120 || pass == 5) break;
          attempt.output.gifSize = std::max(120, static_cast<int>(longest * std::clamp(std::sqrt(static_cast<double>(attempt.output.maxBytes) / static_cast<double>(size)) * 0.95, 0.25, 0.95)));
          std::filesystem::remove(outFile, ec);
          continue;
        }
        const double factor = std::clamp(static_cast<double>(attempt.output.maxBytes) * 0.88 / static_cast<double>(size), 0.3, 0.95);
        attempt.output.bitrateKbps = std::max(150, static_cast<int>(attempt.output.bitrateKbps * factor));
        std::filesystem::remove(outFile, ec);
      }
      if (attempt.output.maxBytes > 0 && !attempt.output.audioOnly && size > attempt.output.maxBytes)
        throw std::runtime_error(gif ? Tr("Das GIF bleibt auch verkleinert über der Größengrenze. Kürze den Bereich oder nimm weniger Bilder pro Sekunde.")
                                     : Tr("Die Datei bleibt trotz niedrigerer Datenrate über der Größengrenze."));
      result = {{"ok", true}, {"duration", r.durationSec}, {"encoder", r.encoder}, {"width", r.width}, {"height", r.height}, {"bytes", size}, {"warnings", r.warnings}, {"warningsLog", EnglishWarnings(r.warnings)}};
    }
  } catch (const std::exception& e) {
    if (mayDeleteOutput) {  // remove the incomplete target file
      std::error_code ec;
      std::filesystem::remove(outFile, ec);
    }
    result = {{"ok", false}, {"error", e.what()}, {"errorLog", EnglishText(e.what())}};
    rc = 1;
  }
  WriteStdout(Dump(result) + "\n");
  return rc;
}

int RunEditStill(const std::wstring& inFile, const std::wstring& outFile, const std::wstring& specFile, double sequenceSec, int maxWidth) {
  json result;
  int rc = 0;
  try {
    bool copy = false;
    const EditSpec spec = ReadSpec(specFile, copy);
    RenderStill(WideToUtf8(inFile), outFile, spec, sequenceSec, maxWidth);
    result = {{"ok", true}, {"file", WideToUtf8(outFile)}};
  } catch (const std::exception& e) {
    std::error_code ec;
    std::filesystem::remove(outFile, ec);
    result = {{"ok", false}, {"error", e.what()}, {"errorLog", EnglishText(e.what())}};
    rc = 1;
  }
  WriteStdout(Dump(result) + "\n");
  return rc;
}

int RunWaveform(const std::wstring& inFile, int buckets) {
  json result;
  int rc = 0;
  try {
    const WaveInfo info = ReadWaveform(WideToUtf8(inFile), buckets);
    json tracks = json::array();
    for (const WaveTrack& t : info.tracks) tracks.push_back({{"name", t.name}, {"peaks", t.peaks}});
    result = {{"ok", true}, {"duration", info.durationSec}, {"fps", info.fps}, {"width", info.width}, {"height", info.height}, {"tracks", tracks}};
  } catch (const std::exception& e) {
    result = {{"ok", false}, {"error", e.what()}, {"errorLog", EnglishText(e.what())}};
    rc = 1;
  }
  WriteStdout(Dump(result));
  return rc;
}

int RunFilmStrip(const std::wstring& inFile, const std::wstring& outFile, int count, int thumbWidth, int thumbHeight, const std::wstring& earlyFile) {
  json result;
  int rc = 0;
  const bool existed = std::filesystem::exists(outFile);  // never delete an existing file
  SetPriorityClass(GetCurrentProcess(), BELOW_NORMAL_PRIORITY_CLASS);  // the user may be recording right now
  try {
    const int frames = WriteFilmStrip(WideToUtf8(inFile), WideToUtf8(outFile), count, thumbWidth, thumbHeight,
                                      WideToUtf8(earlyFile), [] { WriteStdout("EARLY\n"); });
    result = {{"ok", true}, {"frames", frames}};
  } catch (const std::exception& e) {
    if (!existed) {  // remove the incomplete file
      std::error_code ec;
      std::filesystem::remove(outFile, ec);
    }
    result = {{"ok", false}, {"error", e.what()}, {"errorLog", EnglishText(e.what())}};
    rc = 1;
  }
  WriteStdout(Dump(result));
  return rc;
}

int RunScrub(const std::wstring& inFile, int width, int height) {
  SetPriorityClass(GetCurrentProcess(), BELOW_NORMAL_PRIORITY_CLASS);  // the user may be recording right now
  try {
    RunFrameServer(WideToUtf8(inFile), width, height);
    return 0;
  } catch (const std::exception& e) {
    const std::string text = std::string(e.what()) + "\n";
    HANDLE err = GetStdHandle(STD_ERROR_HANDLE);
    DWORD written;
    if (err && err != INVALID_HANDLE_VALUE) WriteFile(err, text.data(), static_cast<DWORD>(text.size()), &written, nullptr);
    return 1;
  }
}

int RunEditAudio(const std::wstring& inFile) {
  try {
    RunAudioServer(WideToUtf8(inFile));
    return 0;
  } catch (const std::exception&) {  // the editor then stays with the sound of the player
    return 1;
  }
}

int RunListDevices() {
  winrt::init_apartment(winrt::apartment_type::multi_threaded);
  json out;
  out["monitors"] = json::array();
  int idx = 0;
  for (const auto& m : EnumerateMonitors()) {
    out["monitors"].push_back({{"index", idx++},
                               {"id", WideToUtf8(m.id)},
                               {"hdr", m.hdr},
                               {"name", WideToUtf8(m.deviceName)},
                               {"width", m.rect.right - m.rect.left},
                               {"height", m.rect.bottom - m.rect.top},
                               {"primary", m.primary}});
  }
  out["windows"] = json::array();
  for (const auto& w : EnumerateWindows())
    out["windows"].push_back({{"title", WideToUtf8(w.title)}, {"exe", WideToUtf8(w.exeName)}});
  out["outputs"] = AudioDevices(/*capture=*/false);
  out["inputs"] = AudioDevices(/*capture=*/true);
  out["apps"] = json::array();
  for (const audio::AppInfo& a : audio::RunningApps()) out["apps"].push_back({{"exe", a.exe}, {"name", a.name}});
  out["encoders"] = Encoders();
  out["youtubeConnected"] = GoogleAuth::IsConnected();
  WriteStdout(Dump(out, 2));
  return 0;
}

int RunDefaultConfig() {
  WriteStdout(Config{}.ToJson());
  return 0;
}

int RunConfigSelfTest() {
  int failed = 0, total = 0;
  auto check = [&](const std::string& name, bool ok) {
    ++total;
    if (!ok) ++failed;
    WriteStdout(std::string(ok ? "OK    " : "FAIL  ") + name + "\n");
  };

  // PipelineKey: only what the pipeline uses may restart it
  auto same = [](const Config& base, auto change) {
    Config other = base;
    change(other);
    return other.PipelineKey() == base.PipelineKey();
  };
  Config base;
  base.audio.sources = {AudioSourceConfig{}, AudioSourceConfig{"input", "mic", 2, "Mic"}};
  Config cqp = base;
  cqp.video.rateControl = "cqp";
  check("key: AV1-only-when-idle keeps it", same(base, [](Config& c) { c.video.av1TranscodeOnlyWhenIdle = false; }));
  check("key: audio display name keeps it", same(base, [](Config& c) { c.audio.sources[1].name = "Other"; }));
  check("key: live audio values keep it", same(base, [](Config& c) {
    AudioSourceConfig& s = c.audio.sources[1];
    s.label = "x", s.muted = true, s.gainDb = 6, s.gateDb = -40, s.mono = true, s.offsetMs = -100, s.duck = true;
  }));
  check("key: audio program", !same(base, [](Config& c) { c.audio.sources[1].app = "discord.exe"; }));
  check("key: quality unused with VBR", same(base, [](Config& c) { c.video.quality = 30; }));
  check("key: bitrate unused with constant quality", same(cqp, [](Config& c) { c.video.bitrateKbps = 9000; }));
  check("key: quality used with constant quality", !same(cqp, [](Config& c) { c.video.quality = 30; }));
  check("key: bitrate used with VBR", !same(base, [](Config& c) { c.video.bitrateKbps = 9000; }));
  check("key: capture source", !same(base, [](Config& c) { c.capture.source = "window"; }));
  check("key: monitor index", !same(base, [](Config& c) { c.capture.monitorIndex = 1; }));
  check("key: monitor id", !same(base, [](Config& c) { c.capture.monitorId = "id"; }));
  check("key: cursor", !same(base, [](Config& c) { c.capture.captureCursor = false; }));
  check("key: codec", !same(base, [](Config& c) { c.video.codec = "hevc"; }));
  check("key: encoder", !same(base, [](Config& c) { c.video.encoder = "x264"; }));
  check("key: fps", !same(base, [](Config& c) { c.video.fps = 30; }));
  check("key: resolution", !same(base, [](Config& c) { c.video.width = 1280, c.video.height = 720; }));
  check("key: rate control", !same(base, [](Config& c) { c.video.rateControl = "cbr"; }));
  check("key: keyframe interval", !same(base, [](Config& c) { c.video.keyframeIntervalSec = 4; }));
  check("key: audio device", !same(base, [](Config& c) { c.audio.sources[1].deviceId = "other"; }));
  check("key: audio kind", !same(base, [](Config& c) { c.audio.sources[1].kind = "output"; }));
  check("key: audio track", !same(base, [](Config& c) { c.audio.sources[1].track = 1; }));
  check("key: mix track", !same(base, [](Config& c) { c.audio.mixTrack = false; }));
  check("key: audio bitrate", !same(base, [](Config& c) { c.audio.bitrateKbps = 192; }));
  check("key: replay length", !same(base, [](Config& c) { c.replay.seconds = 300; }));
  check("key: replay folder", !same(base, [](Config& c) { c.replay.bufferDir = "D:\\x"; }));

  // a wrong type discards only this value
  auto parse = [&](const std::string& name, const std::string& text, auto expect) {
    try {
      Config cfg = Config::Parse(text);
      const auto fixes = cfg.Validate();
      check(name, expect(cfg) && !fixes.empty());
    } catch (const std::exception&) {
      check(name, false);
    }
  };
  parse("config: wrong type keeps the rest", R"({"video":{"fps":"fast","bitrateKbps":12345}})",
        [](const Config& c) { return c.video.fps == 60 && c.video.bitrateKbps == 12345; });
  parse("config: wrong section type", R"({"video":5,"replay":{"seconds":300}})",
        [](const Config& c) { return c.replay.seconds == 300; });
  parse("config: bad audio entry", R"({"audio":{"sources":[7,{"deviceId":"d","track":"two"}]}})",
        [](const Config& c) { return c.audio.sources.size() == 1 && c.audio.sources[0].deviceId == "d" && c.audio.sources[0].track == 1; });
  parse("config: null and huge number", R"({"hotkeys":{"saveReplay":null},"replay":{"seconds":1e300}})",
        [](const Config& c) { return c.hotkeys.saveReplay == HotkeyConfig{}.saveReplay && c.replay.seconds == ReplayConfig{}.seconds; });
  try {  // old switches with a wrong type: default instead of error, without a message
    check("config: old audio format with wrong type", Config::Parse(R"({"audio":{"system":"yes","microphone":true}})").audio.sources.size() == 2);
  } catch (const std::exception&) {
    check("config: old audio format with wrong type", false);
  }
  parse("config: unreadable storage limit deletes nothing", R"({"output":{"limitStorage":true,"maxStorageGB":"200"}})",
        [](const Config& c) { return !c.output.limitStorage; });
  parse("config: blank file name pattern", R"({"output":{"fileNamePattern":"   "}})",
        [](const Config& c) { return c.output.fileNamePattern == OutputConfig{}.fileNamePattern; });
  parse("config: default screenshot hotkey yields to an existing one", R"({"hotkeys":{"saveReplay":"strg + alt + f7"}})",
        [](const Config& c) { return c.hotkeys.screenshot.empty(); });
  parse("config: audio values clamped",
        R"({"audio":{"sources":[{"kind":"input","gainDb":99,"gateDb":-99,"offsetMs":-999}]}})", [](const Config& c) {
          const AudioSourceConfig& s = c.audio.sources.at(0);
          return s.gainDb == 12 && s.gateDb == -60 && s.offsetMs == -300;
        });
  parse("config: audio wrong types dropped one by one",
        R"({"audio":{"sources":[{"kind":"input","muted":"yes","gainDb":-6,"label":5,"mono":true}]}})", [](const Config& c) {
          const AudioSourceConfig& s = c.audio.sources.at(0);
          return !s.muted && s.gainDb == -6 && s.label.empty() && s.mono;
        });
  parse("config: unknown source kind", R"({"audio":{"sources":[{"kind":"game"}]}})",
        [](const Config& c) { return c.audio.sources.at(0).kind == "output"; });
  parse("config: only allowed programs",
        R"({"audio":{"sources":[{"kind":"app","app":"Discord.exe","deviceId":"x"},{"kind":"app","app":"game.exe"},{"kind":"app"}]}})",
        [](const Config& c) {
          return c.audio.sources.size() == 1 && c.audio.sources[0].app == "discord.exe" && c.audio.sources[0].deviceId.empty();
        });
  parse("config: two programs on one track stay, the same twice not",
        R"({"audio":{"sources":[{"kind":"app","app":"discord.exe"},{"kind":"app","app":"spotify.exe"},{"kind":"app","app":"discord.exe"}]}})",
        [](const Config& c) { return c.audio.sources.size() == 2; });
  {
    Config old = Config::Parse(R"({"audio":{"sources":[{"kind":"input","deviceId":"m","track":2,"name":"Mic"}]}})");
    const bool clean = old.Validate().empty();
    const AudioSourceConfig& s = old.audio.sources.at(0);
    check("config: old audio source unchanged", clean && s.app.empty() && s.label.empty() && !s.muted && s.gainDb == 0 &&
                                                    s.gateDb == -60 && !s.mono && s.offsetMs == 0 && !s.duck);
  }
  check("language: default is de or en", Config{}.general.language == DefaultLanguage() &&
                                             (DefaultLanguage() == "de" || DefaultLanguage() == "en"));
  check("language: missing keeps the default", Config::Parse("{}").general.language == DefaultLanguage());
  {
    const bool german = lang::Current() == Language::German;
    bool follows = true, own = true;
    for (const char* language : {"en", "de", "en"}) {
      lang::Set(language);
      const std::string want = std::string(language) == "de" ? "Aufgenommen mit WrenClip" : "Recorded with WrenClip";
      for (const char* stored : {"Aufgenommen mit WrenClip", "Recorded with WrenClip"}) {
        Config c;
        c.youtube.description = stored;
        c.LocalizeTexts();
        follows = follows && c.youtube.description == want;
      }
      for (const char* stored : {"", "My own text"}) {
        Config c;
        c.youtube.description = stored;
        c.LocalizeTexts();
        own = own && c.youtube.description == stored;
      }
    }
    lang::Set(german ? "de" : "en");
    check("youtube: standard description follows the language", follows);
    check("youtube: own description stays", own);
  }
  for (const char* broken : {"{\"video\":", "[1,2]"}) {
    bool threw = false;
    try {
      Config::Parse(broken);
    } catch (const std::exception&) {
      threw = true;
    }
    check(std::string("config: rejects ") + broken, threw);
  }

  // file names: even after 999 namesakes nothing is overwritten
  std::error_code ec;
  const std::filesystem::path dir =
      std::filesystem::temp_directory_path(ec) / std::format(L"wrenclip-test-config-{}", GetCurrentProcessId());
  std::filesystem::create_directories(dir, ec);
  std::ofstream(dir / L"x.mp4").put('x');
  for (int i = 2; i < 1000; ++i) std::ofstream(dir / std::format(L"x ({}).mp4", i)).put('x');
  bool fresh = false;
  try {
    fresh = !std::filesystem::exists(MakeFilePath(dir, "x", NameContext{}, L".mp4"), ec);
  } catch (const std::exception&) {
  }
  check("file name: never an existing file", fresh);
  std::filesystem::remove_all(dir, ec);

  WriteStdout(std::format("{} of {} passed\n", total - failed, total));
  return failed ? 1 : 0;
}

int RunYouTubeLogin() {
  try {
    Config cfg = Config::Load();
    Http http;
    GoogleAuth auth(cfg.youtube.clientId);
    auth.Login(http);
    WriteStdout("OK\n");
    return 0;
  } catch (const std::exception& e) {
    log::Error("YouTube sign-in: {}", e.what());
    WriteStdout(std::string(Tr("FEHLER: ")) + e.what() + "\n");
    return 1;
  }
}

int RunYouTubeLogout() {
  try {
    Http http;
    GoogleAuth::Logout(http);
    WriteStdout("OK\n");
    return 0;
  } catch (const std::exception& e) {
    WriteStdout(std::string(Tr("FEHLER: ")) + e.what() + "\n");
    return 1;
  }
}

} // namespace wrenclip
