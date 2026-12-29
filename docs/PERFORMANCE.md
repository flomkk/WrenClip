# Measuring and optimizing resource use

## Measured values (development PC)

RTX 3070 + Intel UHD 770, 20 cores, 1080p60, H.264/NVENC, 20 Mbit/s, system audio.
Measured **while a GPU-limited game was running (GPU load 98%)**.

| State | CPU (total) | Working set | Private memory |
|---|---|---|---|
| Tray, no Replay | 0.0% | 12 MB | 11 MB |
| Replay running (120 s) | **0.18%** | **90 MB** | 144 MB |
| Recording (+ audio) | 0.2–0.5% | 90 MB | 150 MB |
| Settings GUI open (separate process) | – | ~130 MB | – (0 MB once closed) |
| AV1 conversion (own child process, idle priority) | 2 cores | – | ~540 MB (only during it) |

- Frame clock: 60.0 fps, **0 skipped frames** despite 98% GPU load from the game.
- GPU work per frame: one color conversion + one copy (≈ 0.1 ms), handover to NVENC avg. 0.22 ms CPU time.
- Saving a clip (10 s from Replay): 11 ms.

**Where does the private memory come from?** About 70 MB is taken by the NVIDIA driver alone for the
D3D11 device + Windows.Graphics.Capture, another ~70 MB by the NVENC session in the driver. FFmpeg already
uses the minimum number of 4 NVENC surfaces (B-frames off, no lookahead). WrenClip's own
code is in the single-digit MB range. Replay comes on top when plenty of memory is free and it is kept there
(at 20 Mbit/s ≈ 1.5 GB for 10 min); otherwise it is stored on disk (RAM index ≈ 3 MB for 10 min). Other NVENC programs (OBS, ShadowPlay) have the same driver base.

## Measuring it yourself

### WrenClip's quick tests

```powershell
.\build\Release\recorder\WrenClipEncoder.exe --test-record 10 hevc    # CPU load + file check
.\build\Release\recorder\WrenClipEncoder.exe --test-replay 30 40      # fill Replay, save clip, RAM peak
```

After each session, the log (`%LOCALAPPDATA%\WrenClip\logs\wrenclip.log`) contains lines such as

```
Frame clock: 1683 frames produced, skipped: 0 (woken late), 0 (encoder full)
Encoder: 1683 frames submitted, avg 0.24 ms, max 2.5 ms per frame
```

“encoder full” > 0 means: the hardware encoder can't keep up (resolution/FPS too high
or GPU fully loaded). “woken late” > 0 means: the CPU was so busy
that the clock thread ran too late.

### Task Manager

Details tab → select columns: **CPU**, **Memory (private working set)**,
**GPU**, **GPU engine**. Under “Performance → GPU”, the **Video Encode** graph shows the NVENC load.

### PowerShell: log CPU and RAM over one minute

```powershell
$p = Get-Process wrenclip; $c0 = $p.TotalProcessorTime; $t0 = Get-Date
1..60 | % { Start-Sleep 1; $p.Refresh(); "{0:N1} MB WS, {1:N1} MB private" -f ($p.WorkingSet64/1MB), ($p.PrivateMemorySize64/1MB) }
$p.Refresh(); "CPU: {0:N2} %" -f (($p.TotalProcessorTime - $c0).TotalMilliseconds / ((Get-Date) - $t0).TotalMilliseconds / [Environment]::ProcessorCount * 100)
```

### Performance counters (typeperf)

```powershell
typeperf "\Process(wrenclip)\% Processor Time" "\Process(wrenclip)\Private Bytes" "\Process(wrenclip)\IO Write Bytes/sec" -si 1 -sc 60
```

`% Processor Time` refers to **one** core (divide by the number of cores).

### NVIDIA encoder load

```powershell
nvidia-smi dmon -s u        # column "enc" = NVENC load in %
```

### Impact on the game (the most important part)

Use [PresentMon](https://github.com/GameTechDev/PresentMon) or CapFrameX to measure the same game scene
twice – once without WrenClip, once with Replay running – and compare **average
FPS and 1% low frame times**. Goal: no measurable difference.

### In-depth analysis

```powershell
wpr -start CPU -start GPU -start DiskIO    # as administrator
# … play, save a clip …
wpr -stop wrenclip.etl
```

Open `wrenclip.etl` with Windows Performance Analyzer (WPA) → filter “CPU Usage (Precise)” by
process `WrenClipEncoder.exe`, or use “GPU Utilization” for engine usage.

## Optimizing

| Measure | Effect |
|---|---|
| **Turn off NVIDIA App Instant Replay (ShadowPlay)** | If it runs in parallel, everything is encoded twice (on the development PC, NVENC was already 14% busy without WrenClip). |
| **HEVC instead of H.264** | Same quality at ~30% less bitrate → smaller files, less write load, faster uploads. |
| **30 instead of 60 fps** | Halves the encoder and write work (perfectly sufficient for desktop/tutorials). |
| **Reduce resolution** (e.g. 4K → 1440p) | Scaling happens for free in the GPU's video processor; less encoder load and bitrate. |
| **Replay file on an SSD** | Only used when little memory is free. The ring file is then written continuously (at 20 Mbit/s ≈ 2.5 MB/s). |
| **Microphone/separate tracks only when needed** | Each audio track costs one AAC encoder (≈ 0.1–0.2% CPU). |
| **Hardware-accelerated GPU scheduling (HAGS)** on, Windows Game Mode on | Better prioritization of small GPU jobs next to games. |
| **Avoid x264** | Only a last resort without a hardware encoder: 1080p60 costs more than one CPU core and won't manage all frames next to a game. |

### Possible future improvements

- **Variable frame rate (VFR):** don't encode at all while the picture is static, instead of producing duplicates
  (saves encoder work for desktop recordings; YouTube and most players cope with it).
- **True HDR videos** (so far HDR is converted to SDR): capture in `R16G16B16A16Float`, HEVC/AV1 Main10 with PQ.
- **Persistent post-processing:** resume AV1 conversions that weren't finished on exit at the
  next start (currently the file then stays in its original format).
