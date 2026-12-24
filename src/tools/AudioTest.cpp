// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "tools/Commands.h"

#include <windows.h>
#include <winrt/base.h>

#include <algorithm>
#include <cmath>
#include <cstring>
#include <format>
#include <fstream>
#include <iterator>
#include <nlohmann/json.hpp>
#include <stdexcept>

#include "audio/AudioPipeline.h"
#include "config/Config.h"
#include "util/Log.h"
#include "util/Strings.h"

namespace wrenclip {

namespace {

void Out(DWORD handle, const std::string& text) {
  const HANDLE h = GetStdHandle(handle);
  DWORD written;
  if (h && h != INVALID_HANDLE_VALUE) WriteFile(h, text.data(), static_cast<DWORD>(text.size()), &written, nullptr);
}

void WriteWav(const std::wstring& file, const std::vector<int16_t>& samples) {
  std::ofstream out(std::filesystem::path(file), std::ios::binary | std::ios::trunc);
  if (!out) throw std::runtime_error("cannot write the WAV file");
  const auto put32 = [&](uint32_t v) { out.write(reinterpret_cast<const char*>(&v), 4); };
  const auto put16 = [&](uint16_t v) { out.write(reinterpret_cast<const char*>(&v), 2); };
  const uint32_t bytes = static_cast<uint32_t>(samples.size() * sizeof(int16_t));
  out.write("RIFF", 4);
  put32(36 + bytes);
  out.write("WAVEfmt ", 8);
  put32(16);
  put16(1);  // PCM
  put16(2);
  put32(48000);
  put32(48000 * 4);
  put16(4);
  put16(16);
  out.write("data", 4);
  put32(bytes);
  out.write(reinterpret_cast<const char*>(samples.data()), bytes);
  out.close();
  if (!out) throw std::runtime_error("cannot write the WAV file");
}

// ---- self-test ----

AudioSourceConfig Source(const char* kind) {
  AudioSourceConfig s;
  s.kind = kind;
  return s;
}

struct Result {
  std::vector<float> samples;
  std::vector<uint8_t> speech;
  size_t Frames() const { return speech.size(); }
  float Left(size_t i) const { return samples.at(i * 2); }
  float Right(size_t i) const { return samples.at(i * 2 + 1); }
};

void Feed(AudioProcessor& p, const float* data, size_t frames, Result& r) {
  p.Process(data, frames, [&](const AudioProcessor::Block& b) {
    r.samples.insert(r.samples.end(), b.samples, b.samples + b.frames * 2);
    r.speech.insert(r.speech.end(), b.speech, b.speech + b.frames);
  });
}

std::vector<float> Constant(size_t frames, float l, float r) {
  std::vector<float> v(frames * 2);
  for (size_t i = 0; i < frames; ++i) v[i * 2] = l, v[i * 2 + 1] = r;
  return v;
}

// sample n has the value (n+1) * 1e-5: so every shift can be read off
std::vector<float> Ramp(size_t from, size_t frames) {
  std::vector<float> v(frames * 2);
  for (size_t i = 0; i < frames; ++i) v[i * 2] = v[i * 2 + 1] = static_cast<float>((from + i + 1) * 1e-5);
  return v;
}

bool Near(float a, float b, float tolerance = 1e-4f) { return std::fabs(a - b) <= tolerance; }

Result Run(const AudioSourceConfig& cfg, const std::vector<float>& in) {
  AudioProcessor p(cfg);
  Result r;
  Feed(p, in.data(), in.size() / 2, r);
  return r;
}

} // namespace

int RunAudioSelfTest() {
  int failed = 0, total = 0;
  auto check = [&](const std::string& name, bool ok) {
    ++total;
    if (!ok) ++failed;
    Out(STD_OUTPUT_HANDLE, std::string(ok ? "OK    " : "FAIL  ") + name + "\n");
  };

  {
    auto s = Source("output");
    const auto in = Ramp(0, 48000);
    const Result r = Run(s, in);
    check("processor: neutral is bit exact", r.samples == in);
    s.gainDb = -6;
    const Result quiet = Run(s, Constant(4800, 0.5f, -0.25f));
    const float g = static_cast<float>(std::pow(10.0, -6 / 20.0));
    check("processor: gain exact", quiet.Frames() == 4800 && quiet.Left(0) == 0.5f * g && quiet.Right(4799) == -0.25f * g);
    s.muted = true;
    const Result off = Run(s, Constant(4800, 0.5f, 0.5f));
    check("processor: muted is silent but complete",
          off.Frames() == 4800 && std::all_of(off.samples.begin(), off.samples.end(), [](float v) { return v == 0; }));
  }
  {
    // volume and mute live: no jump
    auto s = Source("output");
    AudioProcessor p(s);
    Result r;
    const auto in = Constant(4800, 0.5f, 0.5f);
    Feed(p, in.data(), 4800, r);
    s.muted = true;
    p.SetParams(s);
    Feed(p, in.data(), 4800, r);
    float jump = 0;
    for (size_t i = 1; i < r.Frames(); ++i) jump = std::max(jump, std::fabs(r.Left(i) - r.Left(i - 1)));
    check("processor: live mute is ramped", jump < 0.001f && r.Left(r.Frames() - 1) == 0);
  }
  {
    auto s = Source("input");
    s.mono = true;
    const Result left = Run(s, Constant(48000, 0.4f, 0.0f));
    check("processor: mono puts a left-only mic on both sides", Near(left.Left(40000), 0.4f) && Near(left.Right(40000), 0.4f));
    const Result both = Run(s, Constant(48000, 0.4f, 0.4f));
    check("processor: mono does not boost a two-sided mic", Near(both.Left(40000), 0.4f) && Near(both.Right(40000), 0.4f));
    auto o = Source("output");
    o.mono = true;
    const Result out = Run(o, Constant(4800, 0.4f, 0.0f));
    check("processor: mono only for inputs", out.Right(4000) == 0);
  }
  {
    auto s = Source("input");
    s.gateDb = -40;  // 0,01
    s.gainDb = 12;   // the gate measures before that
    AudioProcessor p(s);
    Result r;
    const auto quiet = Constant(24000, 0.005f, 0.005f), loud = Constant(24000, 0.1f, 0.1f);
    Feed(p, quiet.data(), 24000, r);
    check("gate: closed below the raw threshold", r.Left(23999) == 0 && !r.speech[23999]);
    Feed(p, loud.data(), 24000, r);
    const float g = static_cast<float>(std::pow(10.0, 12 / 20.0));
    check("gate: opens fast", Near(r.Left(24000 + 480), 0.1f * g) && r.speech[24000]);
    Feed(p, nullptr, 48000, r);
    check("gate: speech ends after the hold", r.speech[48000 + 9000] && !r.speech[48000 + 10000]);
    Feed(p, quiet.data(), 24000, r);
    check("gate: closes again", r.Left(r.Frames() - 1) == 0);
    AudioProcessor tail(s);
    Result t;
    Feed(tail, loud.data(), 24000, t);
    Feed(tail, quiet.data(), 24000, t);
    float jump = 0;
    for (size_t i = 24001; i < t.Frames(); ++i) jump = std::max(jump, std::fabs(t.Left(i) - t.Left(i - 1)));
    check("gate: holds 200 ms, then releases softly",
          Near(t.Left(24000 + 9000), 0.005f * g) && t.Left(t.Frames() - 1) == 0 && jump < 0.001f);
  }
  {
    auto s = Source("output");
    const auto in = Ramp(0, 48000);
    s.offsetMs = 100;
    const Result late = Run(s, in);
    check("offset +100 ms: same length, delayed", late.Frames() == 48000 && late.Left(4799) == 0 && late.Left(4800) == in[0] &&
                                                      late.Left(47999) == in[(47999 - 4800) * 2]);
    s.offsetMs = -100;
    const Result early = Run(s, in);
    check("offset -100 ms: lags by 100 ms, earlier content",
          early.Frames() == 48000 - 4800 && early.Left(0) == in[4800 * 2] && early.Left(43199) == in[47999 * 2]);

    // live: after every change the length (received + min(offset, 0)) and the content are right
    s.offsetMs = 0;
    AudioProcessor p(s);
    Result r;
    size_t fed = 0;
    bool lengths = true, content = true;
    for (const int ms : {0, -300, 300, 50, -200, -200, 0}) {
      s.offsetMs = ms;
      p.SetParams(s);
      const auto part = Ramp(fed, 48000);
      Feed(p, part.data(), 48000, r);
      fed += 48000;
      const size_t expected = fed - static_cast<size_t>(std::max(0, -ms) * 48);
      lengths &= r.Frames() == expected;
      content &= Near(r.Left(expected - 1), static_cast<float>((expected - ms * 48) * 1e-5), 2e-5f);
    }
    check("offset live: stream stays gapless", lengths);
    check("offset live: content follows the offset", content);

    s.offsetMs = 200;
    AudioProcessor drain(s);
    Result d;
    const auto loud = Constant(4800, 0.3f, 0.3f);
    Feed(drain, loud.data(), 4800, d);
    Feed(drain, nullptr, 48000, d);
    check("offset: delayed audio still comes out during silence", d.Left(9600) == 0.3f && d.Left(14400) == 0);
  }
  {
    // two tracks as in the recording: mix (with ducking) and its own track
    auto music = Source("output"), mic = Source("input");
    music.duck = true;
    std::vector<float> mixed, own;
    AudioTrack mix, solo;
    mix.OpenPcm(2, [&](const float* d, size_t n) { mixed.insert(mixed.end(), d, d + n * 2); }, true);
    solo.OpenPcm(1, [&](const float* d, size_t n) { own.insert(own.end(), d, d + n * 2); });
    AudioProcessor pm(music), pi(mic);
    const auto feedMusic = [&](const float* d, size_t n) {
      pm.Process(d, n, [&](const AudioProcessor::Block& b) {
        mix.Write(0, b.samples, b.frames, b.speech, b.duckShare);
        solo.Write(0, b.samples, b.frames, b.speech, b.duckShare);
      });
    };
    const auto feedMic = [&](const float* d, size_t n) {
      pi.Process(d, n, [&](const AudioProcessor::Block& b) { mix.Write(1, b.samples, b.frames, b.speech, b.duckShare); });
    };
    const auto tone = Constant(48000, 0.4f, 0.4f), voice = Constant(48000, 0.1f, 0.1f);
    feedMusic(tone.data(), 48000);
    feedMic(nullptr, 48000);
    feedMusic(tone.data(), 48000);
    feedMic(voice.data(), 48000);
    feedMusic(tone.data(), 48000);
    feedMic(nullptr, 48000);
    mix.Flush();
    solo.Flush();
    const auto at = [](const std::vector<float>& v, size_t frame) { return v.at(frame * 2); };
    const float low = 0.4f * 0.251189f;
    check("duck: full level while nobody speaks", Near(at(mixed, 24000), 0.4f));
    check("duck: -12 dB in the mix while the mic speaks", Near(at(mixed, 72000), low + 0.1f));
    check("duck: attack about 80 ms", at(mixed, 48000 + 1920) > low + 0.1f + 0.05f && Near(at(mixed, 48000 + 4480), low + 0.1f));  // 10 ms more: the noise floor is determined with the first block
    check("duck: release about 500 ms", at(mixed, 96000 + 9600 + 12000) < 0.35f && Near(at(mixed, 96000 + 9600 + 24200), 0.4f));
    check("duck: the own track stays untouched", own.size() == 144000u * 2 && Near(at(own, 72000), 0.4f));

    {
      // loud noise floor (-34 dBFS peak) without gate: noise alone is not speaking, speaking above it is
      AudioProcessor noisy(mic);
      const auto noise = [](size_t frames, float level) {
        std::vector<float> v(frames * 2);
        uint32_t seed = 1;
        for (float& x : v) x = (static_cast<float>((seed = seed * 1664525 + 1013904223) >> 16) / 32768.0f - 1.0f) * level;
        return v;
      };
      Result n;
      Feed(noisy, nullptr, 24000, n);
      const auto hiss = noise(48000 * 8, 0.02f), talk = noise(24000, 0.2f), rest = noise(48000, 0.02f);
      Feed(noisy, hiss.data(), 48000 * 8, n);
      check("duck: steady noise is not speaking", std::all_of(n.speech.begin(), n.speech.end(), [](uint8_t v) { return !v; }));
      for (int i = 0; i < 12; ++i) {  // 12 s of speaking with pauses: the threshold must not drift along
        Result t;
        Feed(noisy, talk.data(), 24000, t);
        Result q;
        Feed(noisy, rest.data(), 24000, q);
        if (i != 0 && i != 11) continue;
        check("duck: speech above the noise counts", std::count(t.speech.begin(), t.speech.end(), 1) > 23000);
        check("duck: a pause in noisy speech ends it", q.speech.back() == 0);
      }
    }

    mic.muted = true;
    AudioProcessor silent(mic);
    Result r;
    Feed(silent, voice.data(), 4800, r);
    check("duck: a muted mic is not speaking", std::all_of(r.speech.begin(), r.speech.end(), [](uint8_t v) { return !v; }));
  }
  {
    // live change with swapped order: assignment by kind, program and track
    AudioConfig cfg;
    cfg.sources = {Source("app"), Source("app")};
    cfg.sources[0].app = "discord.exe";
    cfg.sources[1].app = "spotify.exe";
    cfg.mixTrack = false;
    AudioPipeline pipeline;
    pipeline.Start(cfg, 0, [](AudioTrack&, int, const std::string&, bool) { return false; }, {});  // without devices
    AudioConfig next = cfg;
    std::swap(next.sources[0], next.sources[1]);
    check("live: reordering alone changes nothing", pipeline.Update(next) == 0 && pipeline.LagMs() == 0);
    next.sources[0].offsetMs = -250;  // spotify
    check("live: one source changed, lag follows", pipeline.Update(next) == 1 && pipeline.LagMs() == 250);
  }

  Out(STD_OUTPUT_HANDLE, std::format("{} of {} passed\n", total - failed, total));
  return failed ? 1 : 0;
}

int RunAudioTest(const std::wstring& configFile, const std::wstring& wavFile, int seconds) {
  try {
    if (configFile.empty() || wavFile.empty() || seconds <= 0)
      throw std::runtime_error("usage: --audio-test <audio.json> <out.wav> <seconds>");
    seconds = std::min(seconds, 600);
    winrt::init_apartment(winrt::apartment_type::multi_threaded);

    std::ifstream in(std::filesystem::path(configFile), std::ios::binary);
    if (!in) throw std::runtime_error("cannot read the audio settings file");
    const std::string text{std::istreambuf_iterator<char>(in), std::istreambuf_iterator<char>()};
    const auto section = nlohmann::json::parse(text, nullptr, false, true);
    if (!section.is_object()) throw std::runtime_error("the audio settings are not a JSON object");
    Config cfg = Config::Parse(nlohmann::json{{"audio", section}}.dump());
    for (const std::string& fix : cfg.Validate()) log::Warn("Config: {}", fix);
    if (cfg.audio.sources.empty()) throw std::runtime_error("no audio sources");

    std::vector<int16_t> samples;  // only the first track, access under the track's lock
    std::string error;
    int tracks = 0;
    LARGE_INTEGER origin;
    QueryPerformanceCounter(&origin);
    {
      AudioPipeline pipeline;
      pipeline.Start(
          cfg.audio, origin.QuadPart,
          [&](AudioTrack& track, int inputs, const std::string&, bool mix) {
            if (tracks++) return false;
            track.OpenPcm(
                inputs,
                [&](const float* data, size_t frames) {
                  for (size_t i = 0; i < frames * 2; ++i)
                    samples.push_back(static_cast<int16_t>(std::lround(data[i] * 32767.0f)));
                },
                mix);
            return true;
          },
          [](const std::string& message) { log::Error("{}", message); });
      // run a little longer: audio arrives delayed, additionally with a negative offset
      Sleep(static_cast<DWORD>(seconds * 1000 + pipeline.LagMs() + 300));
      pipeline.Stop();
    }
    samples.resize(static_cast<size_t>(seconds) * 48000 * 2, 0);
    WriteWav(wavFile, samples);
    return 0;
  } catch (const winrt::hresult_error& e) {
    Out(STD_ERROR_HANDLE, EnglishHResultMessage(e.code()) + "\n");
  } catch (const std::exception& e) {
    Out(STD_ERROR_HANDLE, std::string(e.what()) + "\n");
  }
  return 1;
}

} // namespace wrenclip
