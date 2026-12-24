// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "audio/AudioPipeline.h"

#include <algorithm>
#include <map>

#include "audio/AudioApps.h"
#include "audio/AudioDevices.h"
#include "util/Lang.h"
#include "util/Strings.h"

namespace wrenclip {

namespace {
bool SameSource(const AudioSourceConfig& a, const AudioSourceConfig& b) {
  return a.kind == b.kind && a.deviceId == b.deviceId && a.app == b.app && a.track == b.track;
}
bool SameLive(const AudioSourceConfig& a, const AudioSourceConfig& b) {
  return a.muted == b.muted && a.gainDb == b.gainDb && a.gateDb == b.gateDb && a.mono == b.mono &&
         a.offsetMs == b.offsetMs && a.duck == b.duck && a.label == b.label;
}
} // namespace

std::string AudioPipeline::TitleOf(const std::vector<size_t>& members, bool mix) const {
  if (mix) return Tr("Mix (alle Geräte)");
  std::string title;  // names, several joined with " + "
  for (size_t k : members) {
    const Source& s = *sources_[k];
    title += (title.empty() ? "" : " + ") + (s.cfg.label.empty() ? s.deviceName : s.cfg.label);
  }
  return title;
}

void AudioPipeline::Start(const AudioConfig& cfg, int64_t originQpc, const OpenTrack& open, ErrorFn onError) {
  Stop();
  for (const AudioSourceConfig& c : cfg.sources) {
    auto s = std::make_unique<Source>();
    s->cfg = c;
    s->deviceName = c.kind == "app" ? audio::AppName(c.app) : audio::DeviceName(c.deviceId, c.kind == "input");
    if (s->deviceName.empty()) s->deviceName = c.app;
    s->processor = std::make_unique<AudioProcessor>(c);
    sources_.push_back(std::move(s));
  }
  UpdateLag();

  struct Target {
    AudioTrack* track;
    int input;  // input of this source in the track
  };
  std::vector<std::vector<Target>> targets(sources_.size());  // per source: all tracks it writes into
  auto addTrack = [&](const std::vector<size_t>& members, bool mix) {
    auto track = std::make_unique<AudioTrack>();
    if (!open(*track, static_cast<int>(members.size()), TitleOf(members, mix), mix)) return;
    for (size_t i = 0; i < members.size(); ++i) targets[members[i]].push_back({track.get(), static_cast<int>(i)});
    tracks_.push_back(std::move(track));
    layout_.push_back({members, mix});
  };

  if (cfg.mixTrack && sources_.size() >= 2) {
    std::vector<size_t> all(sources_.size());
    for (size_t k = 0; k < all.size(); ++k) all[k] = k;
    addTrack(all, true);
  }
  std::map<int, std::vector<size_t>> byTrack;  // track number → indices of the sources, ascending
  for (size_t k = 0; k < sources_.size(); ++k) byTrack[sources_[k]->cfg.track].push_back(k);
  for (const auto& entry : byTrack) addTrack(entry.second, false);

  using K = WasapiSource::Kind;
  for (size_t k = 0; k < sources_.size(); ++k) {
    Source& s = *sources_[k];
    if (targets[k].empty()) continue;  // no track needs it (--audio-test)
    const K kind = s.cfg.kind == "input" ? K::Microphone : s.cfg.kind == "app" ? K::App : K::Loopback;
    s.wasapi = std::make_unique<WasapiSource>();
    // empty ID = default device of Windows (follows changes, e.g. when plugging in a headset)
    s.wasapi->Start(kind, Utf8ToWide(kind == K::App ? s.cfg.app : s.cfg.deviceId), originQpc,
                    [processor = s.processor.get(), tg = targets[k], onError](const float* data, size_t frames) {
                      try {
                        processor->Process(data, frames, [&](const AudioProcessor::Block& b) {
                          for (const Target& t : tg) t.track->Write(t.input, b.samples, b.frames, b.speech, b.duckShare);
                        });
                      } catch (const std::exception& e) {
                        if (onError) onError(std::string("Audio: ") + e.what());
                      }
                    });
  }
}

void AudioPipeline::Stop() {
  for (auto& s : sources_) s->wasapi.reset();  // stop audio threads
  for (auto& t : tracks_) t->Flush();          // output last audio packets
  tracks_.clear();
  sources_.clear();
  layout_.clear();
  lagMs_ = 0;
}

int AudioPipeline::Update(const AudioConfig& cfg) {
  int changed = 0;
  for (auto& s : sources_) {
    const auto it = std::find_if(cfg.sources.begin(), cfg.sources.end(),
                                 [&](const AudioSourceConfig& c) { return SameSource(c, s->cfg); });
    if (it == cfg.sources.end() || SameLive(*it, s->cfg)) continue;
    s->cfg = *it;
    s->processor->SetParams(s->cfg);
    ++changed;
  }
  if (changed) UpdateLag();
  return changed;
}

std::vector<std::string> AudioPipeline::Titles() const {
  std::vector<std::string> titles;
  for (const TrackInfo& t : layout_) titles.push_back(TitleOf(t.members, t.mix));
  return titles;
}

void AudioPipeline::UpdateLag() {
  int lag = 0;
  for (const auto& s : sources_) lag = std::max(lag, -std::clamp(s->cfg.offsetMs, -300, 300));
  lagMs_ = lag;
}

} // namespace wrenclip
