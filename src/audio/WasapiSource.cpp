// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#define NTDDI_VERSION 0x0A00000A  // NTDDI_WIN10_FE: process loopback in audioclientactivationparams.h
#include "audio/WasapiSource.h"

#include <audioclient.h>
#include <audioclientactivationparams.h>
#include <avrt.h>
#include <mmdeviceapi.h>

#include <algorithm>
#include <cmath>
#include <cstdlib>
#include <mutex>
#include <vector>

#include "audio/AudioApps.h"
#include "util/Log.h"
#include "util/Strings.h"

namespace wrenclip {

namespace {

constexpr REFERENCE_TIME kBufferDuration = 200'000;  // 20 ms in 100 ns units
constexpr int64_t kTolerance = WasapiSource::kSampleRate / 500;  // 2 ms timestamp jitter
constexpr int64_t kSilenceLag = WasapiSource::kSampleRate / 10;  // silence only after 100 ms

std::mutex g_eventMutex;
WasapiSource::EventFn g_eventHandler;

// Reports changes of the default device (e.g. Bluetooth headphones connected).
struct DeviceWatcher : winrt::implements<DeviceWatcher, IMMNotificationClient> {
  DeviceWatcher(EDataFlow flow, HANDLE event) : flow_(flow), event_(event) {}
  HRESULT STDMETHODCALLTYPE OnDefaultDeviceChanged(EDataFlow flow, ERole role, LPCWSTR) override {
    if (flow == flow_ && role == eConsole) SetEvent(event_);
    return S_OK;
  }
  HRESULT STDMETHODCALLTYPE OnDeviceStateChanged(LPCWSTR, DWORD) override { return S_OK; }
  HRESULT STDMETHODCALLTYPE OnDeviceAdded(LPCWSTR) override { return S_OK; }
  HRESULT STDMETHODCALLTYPE OnDeviceRemoved(LPCWSTR) override { return S_OK; }
  HRESULT STDMETHODCALLTYPE OnPropertyValueChanged(LPCWSTR, const PROPERTYKEY) override {
    return S_OK;
  }
  EDataFlow flow_;
  HANDLE event_;
};

// Result of the asynchronous activation. Owns its event itself: if the reply only arrives after a stop,
// it goes nowhere instead of into freed memory. winrt::implements is agile, as required.
struct Activation : winrt::implements<Activation, IActivateAudioInterfaceCompletionHandler> {
  winrt::handle done{CreateEventW(nullptr, TRUE, FALSE, nullptr)};
  HRESULT STDMETHODCALLTYPE ActivateCompleted(IActivateAudioInterfaceAsyncOperation*) noexcept override {
    SetEvent(done.get());
    return S_OK;
  }
};

constexpr int64_t kArrivalGap = WasapiSource::kSampleRate / 20;  // without timestamps: a gap only from 50 ms

} // namespace

winrt::com_ptr<IAudioClient> WasapiSource::ActivateProgram(DWORD pid) {
  AUDIOCLIENT_ACTIVATION_PARAMS params = {};
  params.ActivationType = AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK;
  params.ProcessLoopbackParams.TargetProcessId = pid;
  params.ProcessLoopbackParams.ProcessLoopbackMode = PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE;
  PROPVARIANT blob = {};
  blob.vt = VT_BLOB;
  blob.blob.cbSize = sizeof(params);
  blob.blob.pBlobData = reinterpret_cast<BYTE*>(&params);

  auto handler = winrt::make_self<Activation>();
  winrt::com_ptr<IActivateAudioInterfaceAsyncOperation> operation;
  winrt::check_hresult(ActivateAudioInterfaceAsync(VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK, __uuidof(IAudioClient), &blob,
                                                   handler.get(), operation.put()));
  HANDLE waits[2] = {stopEvent_, handler->done.get()};
  const DWORD w = WaitForMultipleObjects(2, waits, FALSE, 5000);
  if (w == WAIT_OBJECT_0) return nullptr;
  if (w != WAIT_OBJECT_0 + 1) winrt::throw_hresult(HRESULT_FROM_WIN32(ERROR_TIMEOUT));
  HRESULT result = E_FAIL;
  winrt::com_ptr<IUnknown> unknown;
  winrt::check_hresult(operation->GetActivateResult(&result, unknown.put()));
  winrt::check_hresult(result);
  return unknown.as<IAudioClient>();
}

void WasapiSource::SetEventHandler(EventFn handler) {
  std::lock_guard lock(g_eventMutex);
  g_eventHandler = std::move(handler);
}

void WasapiSource::Report(DeviceEvent event) noexcept {
  if (kind_ == Kind::App) return;  // a closed program is not a lost device
  try {
    std::lock_guard lock(g_eventMutex);
    if (g_eventHandler) g_eventHandler(kind_, deviceId_, event);
  } catch (...) {  // the notification is a side matter, the recording keeps running
  }
}

void WasapiSource::Start(Kind kind, const std::wstring& deviceId, int64_t originQpc,
                         DataFn onData) {
  Stop();
  kind_ = kind;
  deviceId_ = deviceId;
  app_ = kind == Kind::App ? ToLower(WideToUtf8(deviceId)) : std::string();
  pid_ = 0;
  originQpc_ = originQpc;
  LARGE_INTEGER f;
  QueryPerformanceFrequency(&f);
  qpcFreq_ = f.QuadPart;
  onData_ = std::move(onData);
  position_ = 0;
  loggedFailure_ = false;
  everActive_ = reportedGone_ = false;
  failures_ = 0;
  stopEvent_ = CreateEventW(nullptr, TRUE, FALSE, nullptr);
  deviceChanged_ = CreateEventW(nullptr, FALSE, FALSE, nullptr);
  thread_ = std::thread([this] { Run(); });
}

void WasapiSource::Stop() {
  if (stopEvent_) SetEvent(stopEvent_);
  if (thread_.joinable()) thread_.join();
  if (stopEvent_) CloseHandle(stopEvent_), stopEvent_ = nullptr;
  if (deviceChanged_) CloseHandle(deviceChanged_), deviceChanged_ = nullptr;
}

int64_t WasapiSource::NowSample() const {
  LARGE_INTEGER now;
  QueryPerformanceCounter(&now);
  return (now.QuadPart - originQpc_) * kSampleRate / qpcFreq_;
}

void WasapiSource::PadSilenceUntilNow() { FillSilence(NowSample() - kSilenceLag); }

// At most 1 s at a time: even after a long standstill (standby) the memory use stays small,
// and a stop does not have to wait for the rest of the gap.
void WasapiSource::FillSilence(int64_t target) {
  while (position_ < target && WaitForSingleObject(stopEvent_, 0) != WAIT_OBJECT_0) {
    const int64_t n = std::min<int64_t>(target - position_, kSampleRate);
    onData_(nullptr, static_cast<size_t>(n));
    position_ += n;
  }
}

void WasapiSource::Deliver(const float* data, size_t frames, int64_t start) {
  if (start > position_ + kTolerance) {
    // gap (e.g. sound dropped out) → fill with silence
    FillSilence(start);
    if (position_ < start) return;  // stop requested
  } else if (start < position_ - kTolerance) {
    // overlaps what was already delivered (after filling silence) → cut off the start
    int64_t skip = std::min<int64_t>(position_ - start, static_cast<int64_t>(frames));
    frames -= static_cast<size_t>(skip);
    if (data) data += skip * kChannels;
  }
  if (frames == 0) return;
  onData_(data, frames);
  position_ += static_cast<int64_t>(frames);
}

void WasapiSource::Run() {
  winrt::init_apartment(winrt::apartment_type::multi_threaded);
  DWORD taskIndex = 0;
  HANDLE mmcss = AvSetMmThreadCharacteristicsW(L"Audio", &taskIndex);

  winrt::com_ptr<IMMDeviceEnumerator> enumerator;
  winrt::com_ptr<DeviceWatcher> watcher;
  try {
    enumerator = winrt::create_instance<IMMDeviceEnumerator>(__uuidof(MMDeviceEnumerator));
    if (deviceId_.empty() && kind_ != Kind::App) {
      watcher = winrt::make_self<DeviceWatcher>(kind_ == Kind::Loopback ? eRender : eCapture,
                                                deviceChanged_);
      enumerator->RegisterEndpointNotificationCallback(watcher.get());
    }
  } catch (const winrt::hresult_error& e) {
    log::Error("{}: audio devices not available: {}", Name(), EnglishHResultMessage(e.code()));
  }

  for (;;) {
    bool stop = false;
    try {
      if (kind_ == Kind::App)
        stop = CaptureLoop();
      else if (enumerator)
        stop = CaptureLoop();
    } catch (const winrt::hresult_error& e) {
      if (!loggedFailure_) {
        log::Warn("{}: {} - retrying every 2 s, silence until then", Name(),
                  EnglishHResultMessage(e.code()));
        loggedFailure_ = true;
      }
      // only if the attempt 2 s later fails too: a short switch is not a failure
      if (++failures_ >= 2 && !reportedGone_) {
        reportedGone_ = true;
        Report(everActive_ ? DeviceEvent::Lost : DeviceEvent::Missing);
      }
    }
    if (stop) break;
    // device gone/changed: wait briefly, deliver silence meanwhile (the track stays in sync)
    bool stopRequested = false;
    // a program that is not running yet is looked for more often: until then its sound is missing at the start
    WaitSilent(kind_ == Kind::App && !pid_ ? 1000 : 2000, stopRequested);
    if (stopRequested) break;
  }

  if (watcher) enumerator->UnregisterEndpointNotificationCallback(watcher.get());
  if (mmcss) AvRevertMmThreadCharacteristics(mmcss);
}

void WasapiSource::WaitSilent(int milliseconds, bool& stopRequested) {
  for (int i = 0; i < milliseconds / 50 && !stopRequested; ++i) {
    stopRequested = WaitForSingleObject(stopEvent_, 50) == WAIT_OBJECT_0;
    PadSilenceUntilNow();
  }
}

// Returns true on a regular stop, false if it should be initialized again.
bool WasapiSource::CaptureLoop() {
  const bool program = kind_ == Kind::App;
  winrt::com_ptr<IMMDevice> device;
  winrt::com_ptr<IAudioClient> client;
  if (program) {
    pid_ = audio::FindAppProcess(app_, pid_);
    if (!pid_) return false;  // not running: silence, look again in 1 s
    client = ActivateProgram(pid_);
    if (!client) return true;
  } else {
    auto enumerator = winrt::create_instance<IMMDeviceEnumerator>(__uuidof(MMDeviceEnumerator));
    if (!deviceId_.empty()) {
      winrt::check_hresult(enumerator->GetDevice(deviceId_.c_str(), device.put()));
    } else {
      winrt::check_hresult(enumerator->GetDefaultAudioEndpoint(
          kind_ == Kind::Loopback ? eRender : eCapture, eConsole, device.put()));
    }
    winrt::check_hresult(
        device->Activate(__uuidof(IAudioClient), CLSCTX_ALL, nullptr, client.put_void()));
  }

  WAVEFORMATEX wf = {};
  wf.wFormatTag = WAVE_FORMAT_IEEE_FLOAT;
  wf.nChannels = kChannels;
  wf.nSamplesPerSec = kSampleRate;
  wf.wBitsPerSample = 32;
  wf.nBlockAlign = static_cast<WORD>(wf.nChannels * wf.wBitsPerSample / 8);
  wf.nAvgBytesPerSec = wf.nSamplesPerSec * wf.nBlockAlign;

  DWORD flags = AUDCLNT_STREAMFLAGS_EVENTCALLBACK | AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM |
                AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
  if (kind_ != Kind::Microphone) flags |= AUDCLNT_STREAMFLAGS_LOOPBACK;
  winrt::check_hresult(
      client->Initialize(AUDCLNT_SHAREMODE_SHARED, flags, kBufferDuration, 0, &wf, nullptr));

  winrt::handle dataEvent{CreateEventW(nullptr, FALSE, FALSE, nullptr)};
  winrt::check_hresult(client->SetEventHandle(dataEvent.get()));
  winrt::com_ptr<IAudioCaptureClient> capture;
  winrt::check_hresult(client->GetService(__uuidof(IAudioCaptureClient), capture.put_void()));
  winrt::check_hresult(client->Start());

  std::string deviceIdText = program ? std::format("{}, pid {}", app_, pid_) : "?";
  if (device) {
    LPWSTR id = nullptr;
    device->GetId(&id);
    if (id) deviceIdText = WideToUtf8(id);
    CoTaskMemFree(id);
  }
  log::Info("{} active: {}", Name(), deviceIdText);
  loggedFailure_ = false;
  everActive_ = true;
  failures_ = 0;
  if (reportedGone_) {
    reportedGone_ = false;
    Report(DeviceEvent::Back);
  }

  // seconds and remainder separately: the direct product overflows once the PC has been on for a good 25 hours
  const int64_t origin100ns =
      originQpc_ / qpcFreq_ * 10'000'000 + originQpc_ % qpcFreq_ * 10'000'000 / qpcFreq_;
  HANDLE waits[3] = {stopEvent_, deviceChanged_, dataEvent.get()};
  bool result = false;
  ULONGLONG nextProgramCheck = GetTickCount64() + 2000;

  // Diagnostics: shows whether the device delivers any signal at all. A loopback device that no
  // program outputs to delivers only silence – that is not a capture error then, but
  // routing. First message after 10 s (info), then every 30 s in the debug log.
  uint64_t packets = 0, silentPackets = 0;
  float peak = 0.0f;
  ULONGLONG nextReport = GetTickCount64() + 10'000;
  bool firstReport = true;

  for (;;) {
    // 50 ms timeout: loopback delivers no packets during silence → then insert silence ourselves
    DWORD w = WaitForMultipleObjects(3, waits, FALSE, 50);
    if (w == WAIT_OBJECT_0) {
      result = true;
      break;
    }
    if (w == WAIT_OBJECT_0 + 1) {
      log::Info("{}: default device changed", Name());
      break;
    }

    HRESULT hr = S_OK;
    UINT32 packet = 0;
    while (SUCCEEDED(hr = capture->GetNextPacketSize(&packet)) && packet > 0) {
      BYTE* data = nullptr;
      UINT32 frames = 0;
      DWORD bufFlags = 0;
      UINT64 qpc100ns = 0;
      hr = capture->GetBuffer(&data, &frames, &bufFlags, nullptr, &qpc100ns);
      if (FAILED(hr)) break;
      int64_t start = (bufFlags & AUDCLNT_BUFFERFLAGS_TIMESTAMP_ERROR)
                          ? position_
                          : (static_cast<int64_t>(qpc100ns) - origin100ns) * kSampleRate / 10'000'000;
      // process loopback sometimes delivers no timestamps: then the arrival counts, without treating jitter as a gap
      if (program && (qpc100ns == 0 || (bufFlags & AUDCLNT_BUFFERFLAGS_TIMESTAMP_ERROR) ||
                      std::llabs(start - NowSample()) > kSampleRate)) {
        const int64_t arrived = NowSample() - static_cast<int64_t>(frames);
        start = arrived > position_ + kArrivalGap ? arrived : position_;
      }
      // no sound comes from the future: do not follow a wrong timestamp, otherwise endless silence would result
      if (start > NowSample() + kSampleRate) {
        if (!loggedTimestamp_) log::Warn("{}: invalid timestamp from the device, using arrival order", Name());
        loggedTimestamp_ = true;
        start = position_;
      }
      const bool silent = (bufFlags & AUDCLNT_BUFFERFLAGS_SILENT) != 0;
      ++packets;
      if (silent || !data) {
        ++silentPackets;
      } else {
        const float* samples = reinterpret_cast<const float*>(data);
        const size_t count = static_cast<size_t>(frames) * kChannels;
        for (size_t i = 0; i < count; ++i) peak = std::max(peak, std::fabs(samples[i]));
      }
      if (start + static_cast<int64_t>(frames) > 0)  // ignore data before session start
        Deliver(silent ? nullptr : reinterpret_cast<const float*>(data), frames, start);
      capture->ReleaseBuffer(frames);
    }
    if (FAILED(hr)) {
      // AUDCLNT_E_DEVICE_INVALIDATED: device removed or similar
      log::Warn("{}: device lost ({})", Name(), HResultMessage(hr));
      break;
    }
    if (GetTickCount64() >= nextReport) {
      const bool audible = peak > 0.0f;
      const std::string level = audible ? std::format("{:.1f} dBFS", 20.0 * std::log10(peak)) : "no signal";
      if (firstReport && !audible && !program)
        log::Info("{} ({}): only silence in the first 10 s ({} packets, {} of them silent). "
                  "Nothing is playing there - is a program outputting to this device?",
                  Name(), deviceIdText, packets, silentPackets);
      else if (firstReport)
        log::Info("{} ({}): signal present, peak level {} ({} packets)", Name(), deviceIdText, level, packets);
      else
        log::Debug("{} ({}): {} packets, {} silent, peak level {}", Name(), deviceIdText, packets,
                   silentPackets, level);
      firstReport = false;
      packets = silentPackets = 0;
      peak = 0.0f;
      nextReport = GetTickCount64() + 30'000;
    }
    PadSilenceUntilNow();
    // if the program exits, no error comes: check ourselves
    if (program && GetTickCount64() >= nextProgramCheck) {
      nextProgramCheck = GetTickCount64() + 2000;
      if (audio::FindAppProcess(app_, pid_) != pid_) {
        log::Info("Program audio: {} closed or restarted", app_);
        break;
      }
    }
  }
  client->Stop();
  return result;
}

} // namespace wrenclip
