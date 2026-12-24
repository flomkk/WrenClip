// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "app/ToastSound.h"

#include <mmsystem.h>
#pragma comment(lib, "winmm.lib")

#include <array>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <vector>

#include "util/Log.h"

namespace wrenclip {

namespace {

constexpr int kRate = 44100;
constexpr double kVolume = 0.8;  // chosen this way by the user, at full level it was too loud
constexpr double kPi = 3.14159265358979323846;

struct Note {
  double start;      // seconds
  double frequency;  // Hz
  double decay;      // seconds until decay to 1/e
  double level;
};

// upward = it is running or is saved, downward = off, twice low = error
std::vector<Note> NotesOf(ToastKind kind) {
  switch (kind) {
    case ToastKind::ClipSaved:
    case ToastKind::Saved: return {{0, 659.26, 0.10, 0.8}, {0.08, 987.77, 0.12, 0.8}, {0.16, 1318.51, 0.22, 1.0}};
    case ToastKind::Recording: return {{0, 587.33, 0.10, 0.9}, {0.11, 880.00, 0.20, 1.0}};
    case ToastKind::ReplayOn: return {{0, 783.99, 0.09, 0.8}, {0.09, 1174.66, 0.18, 0.9}};
    case ToastKind::ReplayOff: return {{0, 880.00, 0.10, 0.8}, {0.11, 587.33, 0.20, 0.9}};
    case ToastKind::SecurityUpdate:
    case ToastKind::Error: return {{0, 329.63, 0.12, 1.0}, {0.17, 261.63, 0.22, 1.0}};
    default: return {{0, 880.00, 0.18, 0.9}};
  }
}

// complete WAV file in memory (16 bit, mono), as PlaySound expects it
std::vector<uint8_t> Synthesize(ToastKind kind) {
  const auto notes = NotesOf(kind);
  const double length = notes.back().start + notes.back().decay * 5;
  const uint32_t count = static_cast<uint32_t>(length * kRate);
  const uint32_t bytes = count * 2;
  std::vector<uint8_t> wav(44 + bytes);
  auto put = [&](size_t at, auto value) { std::memcpy(&wav[at], &value, sizeof(value)); };
  std::memcpy(&wav[0], "RIFF", 4);
  put(4, uint32_t{36 + bytes});
  std::memcpy(&wav[8], "WAVEfmt ", 8);
  put(16, uint32_t{16});
  put(20, uint16_t{1});
  put(22, uint16_t{1});
  put(24, uint32_t{kRate});
  put(28, uint32_t{kRate * 2});
  put(32, uint16_t{2});
  put(34, uint16_t{16});
  std::memcpy(&wav[36], "data", 4);
  put(40, bytes);
  for (uint32_t i = 0; i < count; ++i) {
    const double t = static_cast<double>(i) / kRate;
    double sum = 0;
    for (const Note& n : notes) {
      const double u = t - n.start;
      if (u < 0) continue;
      const double attack = u < 0.005 ? u / 0.005 : 1;  // without an attack ramp it would click
      const double phase = 2 * kPi * n.frequency * u;
      sum += n.level * attack *
             (std::exp(-u / n.decay) * std::sin(phase) + 0.25 * std::exp(-u / (n.decay * 0.5)) * std::sin(2 * phase) +
              0.10 * std::exp(-u / (n.decay * 0.25)) * std::sin(4 * phase));
    }
    const double tail = (length - t) / 0.02;
    put(44 + i * 2, static_cast<int16_t>(std::tanh(sum * 0.28 * (tail < 1 ? tail : 1)) * kVolume * 32767));
  }
  return wav;
}

} // namespace

void PlayToastSound(ToastKind kind) {
  if (kind == ToastKind::ClipSaving) return;  // silent: the sound comes once the clip is saved
  log::Debug("Notification sound {}", static_cast<int>(kind));
  // With SND_ASYNC Windows keeps reading from the buffer: it must exist until the program ends
  static std::array<std::vector<uint8_t>, static_cast<size_t>(ToastKind::SecurityUpdate) + 1> sounds;
  auto& wav = sounds.at(static_cast<size_t>(kind));
  if (wav.empty()) wav = Synthesize(kind);
  if (!PlaySoundW(reinterpret_cast<LPCWSTR>(wav.data()), nullptr, SND_MEMORY | SND_ASYNC | SND_NODEFAULT))
    log::Warn("Notification sound could not be played");
}

} // namespace wrenclip
