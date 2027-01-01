// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "config/Config.h"

#include <windows.h>

#include <algorithm>
#include <cmath>
#include <fstream>
#include <iterator>
#include <nlohmann/json.hpp>
#include <stdexcept>

#include "app/Hotkeys.h"
#include "audio/AudioApps.h"
#include "util/DataStore.h"
#include "util/Database.h"
#include "util/Lang.h"
#include "util/Paths.h"
#include "util/Strings.h"

namespace wrenclip {

using nlohmann::json;
namespace fs = std::filesystem;

std::string DefaultLanguage() {
  return PRIMARYLANGID(GetUserDefaultUILanguage()) == LANG_GERMAN ? "de" : "en";
}

NLOHMANN_DEFINE_TYPE_NON_INTRUSIVE_WITH_DEFAULT(GeneralConfig, autostart, startReplayOnLaunch, startMinimized,
                                                logLevel, language, accentColor, festive, festiveMotion, discordPresence)
NLOHMANN_DEFINE_TYPE_NON_INTRUSIVE_WITH_DEFAULT(CaptureConfig, source, monitorIndex, monitorId, windowTitle,
                                                windowExe, captureCursor)
NLOHMANN_DEFINE_TYPE_NON_INTRUSIVE_WITH_DEFAULT(VideoConfig, codec, encoder, fps, width, height,
                                                rateControl, bitrateKbps, quality,
                                                keyframeIntervalSec, av1TranscodeOnlyWhenIdle)
NLOHMANN_DEFINE_TYPE_NON_INTRUSIVE_WITH_DEFAULT(AudioSourceConfig, kind, deviceId, track, name, app, label, muted,
                                                gainDb, gateDb, mono, offsetMs, duck)
NLOHMANN_DEFINE_TYPE_NON_INTRUSIVE_WITH_DEFAULT(AudioConfig, sources, mixTrack, bitrateKbps)
NLOHMANN_DEFINE_TYPE_NON_INTRUSIVE_WITH_DEFAULT(ReplayConfig, seconds, bufferDir)
NLOHMANN_DEFINE_TYPE_NON_INTRUSIVE_WITH_DEFAULT(OutputConfig, mode, folder, container,
                                                fileNamePattern, deleteAfterUpload, minFreeSpaceMB,
                                                limitStorage, maxStorageGB)
NLOHMANN_DEFINE_TYPE_NON_INTRUSIVE_WITH_DEFAULT(YouTubeConfig, clientId, channelName,
                                                titleTemplate, description, tags, privacy,
                                                categoryId, maxUploadKbps)
NLOHMANN_DEFINE_TYPE_NON_INTRUSIVE_WITH_DEFAULT(HotkeyConfig, toggleRecording, saveReplay,
                                                toggleReplay, toggleOverlay, screenshot, region, lastRegion, activeWindow)
NLOHMANN_DEFINE_TYPE_NON_INTRUSIVE_WITH_DEFAULT(ScreenshotsConfig, edit, save, copyImage, upload, copyLink, openLink, showCursor,
                                                imageUploader, fileUploader, textUploader)
NLOHMANN_DEFINE_TYPE_NON_INTRUSIVE_WITH_DEFAULT(NotificationConfig, enabled, sound)
NLOHMANN_DEFINE_TYPE_NON_INTRUSIVE_WITH_DEFAULT(UpdatesConfig, check, notify, paused, beta, security, pauseOnVulnerability)
NLOHMANN_DEFINE_TYPE_NON_INTRUSIVE_WITH_DEFAULT(OverlayConfig, enabled, alwaysShow, hideFromCapture, style, position, opacity, scale,
                                                showCpu, showGpu, showGpuTemp, showCpuTemp, showDriveTemp, showRam, showStatus,
                                                showDrops, showHistory, showHotkey)
NLOHMANN_DEFINE_TYPE_NON_INTRUSIVE_WITH_DEFAULT(DebugConfig, enabled, showWindow, alwaysOnTop, raiseOnStart, opacity,
                                                fontSize, autoScroll, logInput, logLayout, logCore,
                                                logFiles, writeFile, testTab)
NLOHMANN_DEFINE_TYPE_NON_INTRUSIVE_WITH_DEFAULT(Config, version, general, capture, video, audio,
                                                replay, output, youtube, hotkeys, notifications,
                                                overlay, debug, updates, screenshots)

namespace {
// Older configs have no device list, only "system", "microphone",
// "microphoneDeviceId" and "separateTracks". The equivalent list is built from these here,
// so that existing settings keep working unchanged.
void MigrateLegacyAudio(json& root) {
  if (!root.is_object()) return;
  auto it = root.find("audio");
  if (it == root.end() || !it->is_object() || it->contains("sources")) return;
  json& audio = *it;
  const bool hasLegacy = audio.contains("system") || audio.contains("microphone") ||
                         audio.contains("microphoneDeviceId") || audio.contains("separateTracks");
  if (!hasLegacy) return;

  // value() throws on a wrong type, then the default applies
  auto flag = [&](const char* key, bool fallback) {
    const auto v = audio.find(key);
    return v != audio.end() && v->is_boolean() ? v->get<bool>() : fallback;
  };
  const bool system = flag("system", true);
  const bool microphone = flag("microphone", false);
  const bool separate = flag("separateTracks", true);
  const auto micId = audio.find("microphoneDeviceId");
  const std::string micDevice = micId != audio.end() && micId->is_string() ? micId->get<std::string>() : std::string();
  json sources = json::array();
  if (system) sources.push_back({{"kind", "output"}, {"deviceId", ""}, {"track", 1}});
  if (microphone) {
    // Formerly: system = track 1, microphone = track 2 (separate) or both on track 1 (mixed)
    sources.push_back({{"kind", "input"},
                       {"deviceId", micDevice},
                       {"track", (system && separate) ? 2 : 1}});
  }
  audio["sources"] = std::move(sources);
}

// If the type doesn't match the default value, only this one value is thrown out; everything else is kept.
void DropWrongTypes(json& user, const json& defaults, const std::string& path, std::vector<std::string>& warnings,
                    std::vector<std::string>& dropped) {
  std::vector<std::string> bad;
  for (auto it = user.begin(); it != user.end(); ++it) {
    const std::string key = it.key();
    json& value = it.value();
    const auto def = defaults.find(key);
    if (def == defaults.end()) continue;  // unknown keys do no harm
    const std::string name = path + key;
    bool ok = true;
    if (def->is_object()) {
      ok = value.is_object();
      if (ok) DropWrongTypes(value, *def, name + ".", warnings, dropped);
    } else if (def->is_array()) {
      ok = value.is_array();
      if (ok) {
        const bool sources = name == "audio.sources";
        json kept = json::array();
        for (size_t i = 0; i < value.size(); ++i) {
          json& item = value[i];
          const std::string itemName = name + "[" + std::to_string(i) + "]";
          if (sources ? !item.is_object() : !item.is_string()) {
            warnings.push_back(itemName + ": wrong type, entry dropped");
            continue;
          }
          if (sources) DropWrongTypes(item, json(AudioSourceConfig{}), itemName + ".", warnings, dropped);
          kept.push_back(std::move(item));
        }
        value = std::move(kept);
      }
    } else if (def->is_string()) {
      ok = value.is_string();
    } else if (def->is_boolean()) {
      ok = value.is_boolean();
    } else if (def->is_number()) {  // all numbers in the config are int
      ok = value.is_number() && std::abs(value.get<double>()) <= 2'000'000'000.0;
    }
    if (!ok) bad.push_back(key);
  }
  for (const std::string& key : bad) {
    user.erase(key);
    warnings.push_back(path + key + ": wrong type, using the default");
    dropped.push_back(path + key);
  }
}
} // namespace

Config Config::Parse(const std::string& text) {
  try {
    json j = json::parse(text, nullptr, /*allow_exceptions=*/true, /*ignore_comments=*/true);
    if (!j.is_object()) throw std::runtime_error(TrFormat("Die Einstellungen sind fehlerhaft: {}", std::string("not a JSON object")));
    MigrateLegacyAudio(j);
    std::vector<std::string> warnings, dropped;
    DropWrongTypes(j, json(Config{}), "", warnings, dropped);
    Config cfg = j.get<Config>();
    // Without the configured limit or folder, no clips may be deleted
    for (const std::string& name : dropped)
      if ((name == "output.maxStorageGB" || name == "output.folder") && cfg.output.limitStorage) {
        cfg.output.limitStorage = false;
        warnings.push_back(name + " was unreadable, storage limit turned off");
      }
    cfg.loadWarnings = std::move(warnings);
    return cfg;
  } catch (const json::exception& e) {
    throw std::runtime_error(TrFormat("Die Einstellungen sind fehlerhaft: {}", e.what()));
  }
}

std::string Config::ToJson() const { return json(*this).dump(2); }

Config Config::Load(db::Database& db) { return Parse(datastore::ReadSettings(db).dump(-1, ' ', false, json::error_handler_t::replace)); }

std::string Config::ReadLanguage() noexcept {
  try {
    std::string value;
    std::error_code ec;
    if (std::filesystem::exists(paths::DatabaseFile(), ec)) {
      // own short-lived connection: one kept open would prevent Prepare from replacing a damaged file
      db::Database db(paths::DatabaseFile());
      if (const auto text = db.Get("settings.general.language")) value = json::parse(*text).get<std::string>();
    } else if (std::ifstream in(paths::OldConfigFile(), std::ios::binary); in) {  // before the import into the database
      value = json::parse(in, nullptr, /*allow_exceptions=*/true, /*ignore_comments=*/true).at("general").value("language", "");
    }
    value = ToLower(value);
    if (value == "de" || value == "en") return value;
  } catch (...) {
  }
  return DefaultLanguage();
}

void Config::Save(db::Database& db) const { datastore::WriteSettings(db, json(*this)); }

namespace {
template <class T>
void OneOf(std::vector<std::string>& fixes, const std::string& name, std::string& value,
           std::initializer_list<const char*> allowed, T fallback) {
  std::string v = ToLower(value);
  for (const char* a : allowed)
    if (v == a) {
      value = v;
      return;
    }
  fixes.push_back(name + ": invalid value \"" + value + "\", using \"" + fallback + "\"");
  value = fallback;
}

void Clamp(std::vector<std::string>& fixes, const std::string& name, int& value, int lo, int hi) {
  int c = std::clamp(value, lo, hi);
  if (c != value) {
    fixes.push_back(name + ": " + std::to_string(value) + " is outside [" + std::to_string(lo) + ", " +
                    std::to_string(hi) + "], using " + std::to_string(c));
    value = c;
  }
}
} // namespace

void Config::LocalizeTexts() {
  if (youtube.description == "Aufgenommen mit WrenClip" || youtube.description == YouTubeConfig{}.description)
    youtube.description = Tr("Aufgenommen mit WrenClip");
}

std::vector<std::string> Config::Validate() {
  std::vector<std::string> f = std::move(loadWarnings);
  loadWarnings.clear();
  OneOf(f, "general.logLevel", general.logLevel, {"debug", "info", "warn", "error"}, "info");
  OneOf(f, "general.language", general.language, {"en", "de"}, DefaultLanguage() == "de" ? "de" : "en");
  if (general.accentColor.size() != 7 || general.accentColor[0] != '#' ||
      general.accentColor.find_first_not_of("0123456789abcdefABCDEF", 1) != std::string::npos) {
    f.push_back("general.accentColor: invalid value \"" + general.accentColor + "\", using \"#FCAF17\"");
    general.accentColor = "#FCAF17";
  }
  OneOf(f, "capture.source", capture.source, {"monitor", "window", "game"}, "monitor");
  Clamp(f, "capture.monitorIndex", capture.monitorIndex, 0, 15);
  if (capture.monitorId.size() > 1024) {
    f.push_back("capture.monitorId: too long, ignored");
    capture.monitorId.clear();
  }
  OneOf(f, "video.codec", video.codec, {"h264", "hevc", "av1"}, "h264");
  OneOf(f, "video.encoder", video.encoder, {"auto", "nvenc", "amf", "qsv", "x264"}, "auto");
  if (video.fps != 30 && video.fps != 60 && video.fps != 120) {
    f.push_back("video.fps: only 30/60/120 allowed, using 60");
    video.fps = 60;
  }
  if (video.width != 0 || video.height != 0) {
    Clamp(f, "video.width", video.width, 320, 7680);
    Clamp(f, "video.height", video.height, 240, 4320);
    video.width &= ~1;  // encoders need even dimensions
    video.height &= ~1;
  }
  OneOf(f, "video.rateControl", video.rateControl, {"cbr", "vbr", "cqp"}, "vbr");
  Clamp(f, "video.bitrateKbps", video.bitrateKbps, 1000, 150000);
  Clamp(f, "video.quality", video.quality, 0, 51);
  Clamp(f, "video.keyframeIntervalSec", video.keyframeIntervalSec, 1, 10);
  Clamp(f, "audio.bitrateKbps", audio.bitrateKbps, 64, 320);
  if (audio.sources.size() > static_cast<size_t>(kMaxAudioSources)) {
    f.push_back("audio.sources: at most " + std::to_string(kMaxAudioSources) + " devices, the rest is ignored");
    audio.sources.resize(static_cast<size_t>(kMaxAudioSources));
  }
  std::vector<AudioSourceConfig> uniqueSources;
  for (size_t i = 0; i < audio.sources.size(); ++i) {
    AudioSourceConfig s = audio.sources[i];
    const std::string prefix = "audio.sources[" + std::to_string(i) + "].";
    OneOf(f, prefix + "kind", s.kind, {"output", "input", "app"}, "output");
    Clamp(f, prefix + "track", s.track, 1, kMaxAudioTracks);
    if (s.kind == "app") {
      s.app = ToLower(s.app);
      if (audio::AppName(s.app).empty()) {
        f.push_back(prefix + "app: \"" + s.app + "\" is not an allowed program, entry ignored");
        continue;
      }
      s.deviceId.clear();
    } else {
      s.app.clear();
    }
    Clamp(f, prefix + "gainDb", s.gainDb, -30, 12);
    Clamp(f, prefix + "gateDb", s.gateDb, -60, -20);
    Clamp(f, prefix + "offsetMs", s.offsetMs, -300, 300);
    // the same device twice on the same track would double the level
    const bool duplicate =
        std::any_of(uniqueSources.begin(), uniqueSources.end(), [&](const AudioSourceConfig& u) {
          return u.kind == s.kind && u.deviceId == s.deviceId && u.app == s.app && u.track == s.track;
        });
    if (duplicate) {
      f.push_back(prefix + "duplicate entry for track " + std::to_string(s.track) + " ignored");
      continue;
    }
    uniqueSources.push_back(std::move(s));
  }
  audio.sources = std::move(uniqueSources);
  Clamp(f, "replay.seconds", replay.seconds, kMinReplaySeconds, kMaxReplaySeconds);
  OneOf(f, "output.mode", output.mode, {"local", "youtube", "both"}, "local");
  OneOf(f, "output.container", output.container, {"mp4", "mkv"}, "mp4");
  if (output.fileNamePattern.find_first_not_of(" \t\r\n") == std::string::npos) {
    f.push_back("output.fileNamePattern: empty, using the default");
    output.fileNamePattern = OutputConfig{}.fileNamePattern;
  }
  Clamp(f, "output.minFreeSpaceMB", output.minFreeSpaceMB, 256, 1 << 20);
  // Don't snap to the next allowed value: a limit that is too small would delete almost all clips
  if (output.maxStorageGB < 5 || output.maxStorageGB > 10000) {
    f.push_back("output.maxStorageGB: " + std::to_string(output.maxStorageGB) + " is outside [5, 10000], storage limit turned off");
    output.limitStorage = false;
    output.maxStorageGB = 50;
  }
  OneOf(f, "youtube.privacy", youtube.privacy, {"private", "unlisted", "public"}, "private");
  Clamp(f, "youtube.maxUploadKbps", youtube.maxUploadKbps, 0, 1 << 20);
  OneOf(f, "overlay.position", overlay.position,
        {"top-left", "top-center", "top-right", "bottom-left", "bottom-center", "bottom-right"},
        "top-right");
  Clamp(f, "overlay.opacity", overlay.opacity, 20, 100);
  Clamp(f, "overlay.scale", overlay.scale, 70, 200);
  // The new default for screenshots must not disturb an existing binding. Self-chosen double bindings
  // stay: the registration reports them.
  const auto yield = [&](const char* name, std::string& own, const std::string& standard, std::initializer_list<const std::string*> others) {
    if (own != standard) return;
    const auto mine = ParseHotkey(own);
    for (const std::string* other : others) {
      const auto key = ParseHotkey(*other);
      if (!mine || !key || key->vk != mine->vk || key->modifiers != mine->modifiers) continue;
      f.push_back(std::string("hotkeys.") + name + ": " + own + " is already used by another action, " + name + " hotkey off");
      own.clear();
      break;
    }
  };
  yield("screenshot", hotkeys.screenshot, HotkeyConfig{}.screenshot,
        {&hotkeys.toggleRecording, &hotkeys.saveReplay, &hotkeys.toggleReplay, &hotkeys.toggleOverlay});
  yield("region", hotkeys.region, HotkeyConfig{}.region,
        {&hotkeys.toggleRecording, &hotkeys.saveReplay, &hotkeys.toggleReplay, &hotkeys.toggleOverlay, &hotkeys.screenshot,
         &hotkeys.lastRegion, &hotkeys.activeWindow});
  return f;
}

std::string Config::PipelineKey() const {
  // Only what CaptureSession, encoder and Replay buffer really use: nothing else may empty the buffer
  const bool window = capture.source == "window";
  json c = {{"source", capture.source}, {"cursor", capture.captureCursor}};
  if (window) {
    c["title"] = capture.windowTitle;
    c["exe"] = capture.windowExe;
  } else if (capture.source == "game") {  // the monitor doesn't count then
  } else if (!capture.monitorId.empty()) {
    c["id"] = capture.monitorId;  // the index doesn't count then
  } else {
    c["index"] = capture.monitorIndex;
  }
  json v = {{"codec", video.codec},   {"encoder", video.encoder}, {"fps", video.fps},
            {"width", video.width},   {"height", video.height},   {"rc", video.rateControl},
            {"gop", video.keyframeIntervalSec}};
  // av1TranscodeOnlyWhenIdle only takes effect in post-processing
  if (video.rateControl == "cqp") v["quality"] = video.quality;
  else v["bitrate"] = video.bitrateKbps;
  json sources = json::array();
  for (const AudioSourceConfig& s : audio.sources) sources.push_back({s.kind, s.deviceId, s.app, s.track});  // without names and live values
  json a = {{"sources", sources}};
  if (!audio.sources.empty()) a["bitrate"] = audio.bitrateKbps;
  if (audio.sources.size() >= 2) a["mix"] = audio.mixTrack;
  return json{{"c", c}, {"v", v}, {"a", a}, {"r", {replay.seconds, replay.bufferDir}}}.dump();
}

fs::path Config::OutputFolder() const {
  if (output.folder.empty()) return paths::DefaultVideoDir();
  return paths::ExpandEnv(Utf8ToWide(output.folder));
}

fs::path Config::ReplayBufferDir() const {
  if (replay.bufferDir.empty()) return paths::LocalDataDir() / L"replay";
  return paths::ExpandEnv(Utf8ToWide(replay.bufferDir));
}

} // namespace wrenclip
