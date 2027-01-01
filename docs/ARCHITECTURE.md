# WrenClip – Architecture

A lightweight screen capture tool for Windows 10/11 (ShadowPlay alternative).
Targets: < 3% CPU, < 150 MB RAM in idle/Replay mode.

## 1. Choice of language and technology

| Part | Choice | Reason |
|---|---|---|
| Core (`recorder\WrenClipEncoder.exe`) | **C++20**, Win32, C++/WinRT | Direct access to D3D11, Windows.Graphics.Capture, WASAPI and the FFmpeg C API without an interop layer, without a garbage collector and without a runtime environment. Base RAM of a Win32 process ≈ 5–10 MB (for comparison: .NET ≈ 30–60 MB). Rust would be about as fast, but the bindings for WinRT and FFmpeg hardware frames bring more friction than benefit. |
| Settings GUI (`settings\wrenclip.exe`) | **C# / WPF (.NET 9, Fluent theme)**, **separate process** | Modern look with little effort. The GUI only starts when the window is opened for the first time. Closing hides it: all timers and previews stop and the memory is given back, so the next click on the tray icon shows it at once. It ends together with WrenClip. The core stays free of GUI frameworks. |
| Encoding/muxing | FFmpeg (libavcodec/libavformat/libswresample) via vcpkg | NVENC, AMF, QSV and libx264 through one uniform API; MP4/MKV muxers. |
| Build | CMake + vcpkg (manifest mode), Visual Studio 2022 | Already installed. |

## 2. Modules (core)

```
src/
  main.cpp               entry point, single instance, message loop
  app/                   App            – connects all modules, state machine (Idle/Replay/Recording)
                         TrayIcon       – Shell_NotifyIcon, context menu, balloon notifications
                         Hotkeys        – RegisterHotKey
                         ForegroundTracker – last active program for {programm} (SetWinEventHook)
  config/                Config         – load/save JSON (nlohmann/json), defaults, validation
  capture/               GpuDevice      – D3D11 device (on the GPU with the encoder)
                         WgcCapture     – Windows.Graphics.Capture (monitor or window)
                         ColorConverter – D3D11 Video Processor: BGRA → NV12 on the GPU
  audio/                 WasapiSource   – loopback (playback devices) + capture devices, event-driven; one source per device
                         AudioTrack     – mixes all devices of one track number and encodes AAC
                         AudioDevices   – list devices, display names (for GUI and track names)
  encode/                EncoderProbe   – detects NVENC/AMF/QSV/x264 and supported codecs
                         VideoEncoder   – libavcodec with D3D11 hardware frames (zero-copy)
                         AudioEncoder   – AAC (48 kHz, stereo)
  buffer/                ReplayBuffer   – ring buffer for *encoded* packets (RAM index + file on disk)
  output/                Muxer          – write MP4/MKV (libavformat)
                         FileNamer      – file name scheme with date/time
                         StorageLimit   – limit storage space: counted clips, selection, deletion (test: --test-storage)
                         StorageKeeper  – applies the limit in the running core
                         FrameServer    – --scrub: single frames while dragging on the timeline (stdin/stdout)
                         AudioServer    – --edit-audio: all audio tracks of a clip, mixed by the editor while playing
                         ClipEditor     – --edit, --edit-still: cuts and encodes an edited video from one or more clips
                         PictureFx      – effects and transitions of the editor (same formulas as the shader of the window, settings/Shaders/PictureFx.hlsl)
                         PictureLayers  – second picture track: pictures, videos, shapes
                         SoundLayers    – music track of the editor: songs, sound effects, spoken comments
                         Transcoder     – HEVC → AV1 (SVT-AV1) while idle, for GPUs without an AV1 encoder
  upload/                OAuth          – Google OAuth 2.0 (loopback redirect + PKCE)
                         CredentialStore– Windows Credential Manager (CredWriteW/CredReadW)
                         YouTubeUploader– resumable upload (WinHTTP), background thread, retry
                         UploadQueue    – persistent queue (survives restarts)
  util/                  Log, Errors, ComPtr helpers
settings/                WPF project (separate process)
  EditProject.cs         everything the editor knows about a video; all clips share one time scale (EditSource)
  EditTimeline.cs        the timeline
  MainWindow.Decks.cs    players of the editor: one per clip that is visible, comes next or runs underneath
  MainWindow.LiveFx.cs   effects and transitions while playing
  MainWindow.Edit*.cs    library, several clips
tools/discord-icons.mjs  writes src/app/DiscordIcons.h (Discord's own pictures of the games, for the Discord status)
tools/icons/             draws settings/WrenClipIcons.ttf (icons for window, banner and tray menu)
```

## 3. Data flow

```
            GPU (no copy into RAM)                                           CPU / Disk
 ┌───────────────────────────────────────────────────────┐
 │ WGC FramePool ──► ID3D11Texture2D (BGRA)               │
 │        │                                               │
 │        ▼                                               │
 │ D3D11 VideoProcessor  BGRA → NV12 (+ scaling)          │
 │        │                                               │
 │        ▼                                               │
 │ AVFrame (AV_PIX_FMT_D3D11) ──► NVENC / AMF / QSV ──────┼──► AVPacket (H.264/HEVC/AV1, ~KB)
 └───────────────────────────────────────────────────────┘          │
                                                                    │
 WASAPI loopback ───┐                                                │
 WASAPI microphone ─┴► resample 48 kHz ► AAC encoder ───────────────►┤
                                                                    ▼
                                                  ┌─────────────────────────────────┐
                                    Replay mode   │ ReplayBuffer (ring)             │
                                                  │  RAM: packet index (a few KB)   │
                                                  │  Disk: ring file (preallocated) │
                                                  └────────────┬────────────────────┘
                                                 "Clip" hotkey  │ from keyframe, max. Replay length
                                                                ▼
                               Recording mode ───────────► Muxer (MP4/MKV) ──► File
                                                                               │
                                       Output = Local / YouTube / Both         ▼
                                                                 UploadQueue ─► YouTubeUploader
                                                                               (resumable, retry)
                                                                               │
                                                     optional: delete local file after success
```

**x264 fallback (no HW encoder):** texture → staging texture → `sws_scale` → libx264
(`preset=veryfast`, `tune=zerolatency`). Only here do frames pass through RAM.

## 4. Key design decisions for low load

1. **Zero-copy video path:** capture, color conversion and encoding stay on the GPU.
   The D3D11 device is shared with FFmpeg (`AV_HWDEVICE_TYPE_D3D11VA`), and the NV12 textures
   come straight from FFmpeg's hardware frame pool.
2. **Buffer encoded packets, not raw frames:** 1 min of 1080p60 at 20 Mbit/s ≈ 150 MB.
   So the packet data lives in a **preallocated ring file** in the temp folder,
   with only an index in RAM (≈ 40 bytes/packet) → RAM use independent of the Replay length.
   Saving a clip: the notification comes first, everything that touches the disk happens afterwards on its own thread.
   The clip is written in large blocks past the file cache of Windows, so that it can't slow down other programs.
   If the CPU is more than 40 % busy when saving, only 80 MB per second are written: an encrypted drive otherwise takes several
   cores away from the game.
3. **Event-driven instead of polling:** WGC `FrameArrived`, WASAPI events,
   `MsgWaitForMultipleObjects` in the main thread. No thread spins idly.
4. **Frame pacing:** WGC delivers every refresh of the monitor (at most four times the frame rate). A frame waits
   until the frame clock ticks; only the newest one is then converted, the others go back unused. If nothing has changed,
   the last frame is repeated (CFR). Never limit WGC to exactly the frame rate: it can only deliver in steps of the
   refresh rate, so 60 fps would become 48 on a 144 Hz monitor.
5. **Encoder settings:** NVENC `p4`/`ll`, AMF `speed`, QSV `veryfast`;
   rate control CBR/VBR or CQP (quality level). B-frames off → less latency/VRAM.
6. **GUI outside the process:** the core loads no UI frameworks. Both share
   an SQLite database ([DATABASE.md](DATABASE.md)); the GUI saves and reports it by window message → the core reloads.
7. **GPU priority:** `D3DKMTSetProcessSchedulingPriorityClass` + `SetGPUThreadPriority`, so that
   our tiny GPU commands don't wait behind several frames of a GPU-limited game.
8. **Thread priority:** capture/encoder thread `ABOVE_NORMAL`, upload thread `BELOW_NORMAL`
   + bandwidth limit, so the game doesn't suffer.

## 4a. AV1 on GPUs without an AV1 hardware encoder (e.g. RTX 20/30, Intel UHD)

The NVENC unit of RTX 20/30 (7th gen.) cannot encode AV1. So that AV1 can still be
selected, the tool offers the following modes depending on the detected hardware:

| Setting `video.codec` | RTX 40+ / Arc / RX 7000 | RTX 30 and older |
|---|---|---|
| `h264`, `hevc` | NVENC/AMF/QSV live | NVENC live |
| `av1` | hardware AV1 live | **AV1 (afterwards):** live recording in HEVC via NVENC, then conversion to AV1 with SVT-AV1 |

Live AV1 in software is deliberately **not** offered (CPU load too high while gaming).

**AV1 (afterwards)** runs in the `Transcoder` module (own thread, `IDLE_PRIORITY_CLASS`,
limited number of threads). Optionally the conversion only starts when no full-screen game is running
(`SHQueryUserNotificationState`). Only then is the file saved or uploaded.
While gaming, the load stays as low as with normal HEVC recording.

## 5. Threads

| Thread | Task |
|---|---|
| Main/UI | message loop, tray, hotkeys, state changes |
| Capture (WGC thread pool) | keeps the newest frame ready, returns older ones |
| Frame clock (MMCSS) | wakes exactly every 1/fps, converts the newest frame BGRA→NV12 (GPU commands only), copies it into an encoder frame, queues it. Never touches the disk, not even for the log |
| Encoder (MMCSS) | `avcodec_send_frame` / `receive_packet`, distributes packets to recording/Replay. Separate from the clock because NVENC may wait until the GPU (busy with the game) has executed our copy |
| Audio (per source, MMCSS "Audio") | WASAPI events → fill gaps with silence → mix track → AAC. Windows converts directly to 48 kHz/stereo/float via `AUTOCONVERTPCM`, so no resampler of our own. Video frame 0 and audio sample 0 share the same QPC zero point → in sync |
| Writer (MMCSS) | takes all packets (video + audio) from a queue and writes them to the recording file and the Replay ring file. This way the encoder never waits for the disk – a briefly hanging drive (antivirus, cloud sync) costs no frames. Statistics to the log every 10 s |
| Upload | OAuth refresh, resumable upload, retry with backoff |

## 6. Error handling

| Situation | Behavior |
|---|---|
| No HW encoder | libx264 automatically + tray notice "Using software encoding" (higher CPU load) |
| Codec (HEVC/AV1) not supported | fall back to H.264, notice |
| WGC not available (before Windows 10 1903) | clear error message; the minimum version is Windows 10 1903 |
| Window closed | recording stops cleanly, the file is finalized |
| Disk full / write error | check in advance with `GetDiskFreeSpaceEx`; on error abort recording, finalize file, notice |
| Upload failed | exponential backoff, resume via `Content-Range`; the queue stays persistent |
| Token expired/revoked | refresh; on `invalid_grant` → notice to reconnect YouTube |
| GPU device lost (driver reset) | recreate device + encoder, continue recording |

## 7. Implementation steps

1. ✅ Architecture (this document)
2. ✅ Project skeleton: CMake, vcpkg, config, logging, tray icon, hotkeys
3. ✅ Video capture (WGC) + GPU color conversion
4. ✅ Hardware encoder + muxer → manual recording working
5. ✅ Audio (WASAPI loopback + microphone)
6. ✅ Replay + save clip (+ AV1 post-processing)
7. ✅ YouTube: OAuth, Credential Manager, resumable upload
8. ✅ Settings GUI (WPF)
9. ✅ Instructions (README, docs/YOUTUBE.md) + measuring/optimizing (docs/PERFORMANCE.md)

## Processes

| In Task Manager | File | Runs |
|---|---|---|
| WrenClip | `wrenclip.exe` | always; starts everything else and brings the recorder back |
| WrenClip | `settings\wrenclip.exe` | only while a window is open; same name, so both form one group |
| WrenClipEncoder | `recorder\WrenClipEncoder.exe` | always; records, tray icon, hotkeys. Short-lived copies do the work for the editor |
| WrenClip Sensor | `wrenclip-sensor.exe` | only with CPU temperature turned on, as a service |

## Setup of the first start

The recorder creates the row `setup` when it sets up a new database (`DataStore.cpp`). As long as it exists, the replay does not start by itself (`App::SetupOpen`) and the window opens the setup (`settings/SetupView.xaml`, `settings/MainWindow.Setup.cs`). Nothing is saved before the last button. The row disappears when the setup ends.

## Fault tolerance

| What fails | What happens |
|---|---|
| Recorder (`recorder\WrenClipEncoder.exe`) | The main process restarts it after 1 s. Replay and recording continue, the recording in a new file. The buffer contents are lost. After 3 failures in 5 min it gives up with a message. |
| Main process (`wrenclip.exe`, `src/launcher`) | The recorder keeps running unchanged and restarts it after 5 to 10 s (`--adopt`). |
| Both at once | Nothing restarts (whole group ended in Task Manager). The UI offers "Start WrenClip". |
| UI | Buffer, recording and clips are not affected. It shows individual errors as a message and keeps running. |
| Crash while writing a clip | The clip is called `Name.clip-tmp.mkv` until the end. The next start turns an MKV into the normal clip and removes an MP4. |
| Replay can't be started | New attempts after 3 s up to 5 min, then every 5 min. |

Recorder exit code 0 means "ended on purpose", 20 "start failed, already reported". The agreement between
the processes is in `src/app/Supervision.h`.
