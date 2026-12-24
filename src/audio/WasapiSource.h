// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <windows.h>
#include <audioclient.h>
#include <winrt/base.h>

#include <atomic>
#include <cstdint>
#include <functional>
#include <string>
#include <thread>

namespace wrenclip {

// Audio source via WASAPI (shared mode, event-driven).
//  - Loopback: everything that plays through the default playback device (system audio)
//  - Capture:  microphone (default device or by ID)
// Windows delivers 48 kHz / stereo / float directly (AUTOCONVERTPCM) → no resampler of our own.
//
// The output is a gapless sample stream on a shared timeline (QPC origin of the session): pauses (with loopback, no packets arrive
// at all without sound) are filled with silence, overlaps are cut off. This keeps audio in sync with video.
class WasapiSource {
 public:
  static constexpr int kSampleRate = 48000;
  static constexpr int kChannels = 2;

  // app: audio of one program (process loopback). If it isn't running, silence comes in; nothing is reported.
  enum class Kind { Loopback, Microphone, App };
  // data == nullptr means silence. frames = number of stereo samples.
  using DataFn = std::function<void(const float* data, size_t frames)>;

  // Device missing from the start, lost, or back again. A device change without an outage doesn't count.
  enum class DeviceEvent { Missing, Lost, Back };
  using EventFn = std::function<void(Kind kind, const std::wstring& deviceId, DeviceEvent event)>;
  // One receiver for all sources (empty = none). It runs on the audio thread under a lock: only pass data on.
  static void SetEventHandler(EventFn handler);

  WasapiSource() = default;
  ~WasapiSource() { Stop(); }
  WasapiSource(const WasapiSource&) = delete;
  WasapiSource& operator=(const WasapiSource&) = delete;

  // originQpc: QueryPerformanceCounter value that corresponds to sample 0. For Kind::App, deviceId is the exe.
  void Start(Kind kind, const std::wstring& deviceId, int64_t originQpc, DataFn onData);
  void Stop();

  const char* Name() const {
    return kind_ == Kind::Loopback ? "System audio" : kind_ == Kind::Microphone ? "Microphone" : "Program audio";
  }  // only for the (English) log

 private:
  void Run();
  void Report(DeviceEvent event) noexcept;
  bool CaptureLoop();  // false = device lost/changed → reinitialize
  winrt::com_ptr<IAudioClient> ActivateProgram(DWORD pid);  // empty = stop requested
  void WaitSilent(int milliseconds, bool& stopRequested);
  void Deliver(const float* data, size_t frames, int64_t startSample);
  void PadSilenceUntilNow();
  void FillSilence(int64_t target);  // silence up to target, in small chunks
  int64_t NowSample() const;

  Kind kind_ = Kind::Loopback;
  std::wstring deviceId_;
  int64_t originQpc_ = 0;
  int64_t qpcFreq_ = 1;
  DataFn onData_;
  int64_t position_ = 0;  // next sample to deliver
  HANDLE stopEvent_ = nullptr;
  HANDLE deviceChanged_ = nullptr;  // default device changed (e.g. headset plugged in)
  std::thread thread_;
  bool loggedFailure_ = false;
  bool loggedTimestamp_ = false;
  bool everActive_ = false;
  bool reportedGone_ = false;  // reported as missing, "back again" still pending
  int failures_ = 0;           // consecutive failures to open
  std::string app_;            // Kind::App: program file
  DWORD pid_ = 0;              // last captured root process
};

} // namespace wrenclip
