# WrenClip guide

Everything WrenClip can do, in detail. For the overview, building and installing, see the [README](../README.md).

- [Starting and using](#starting-and-using)
- [Editor](#editor)
- [Statistics overlay](#statistics-overlay)
- [Anti-cheat](#anti-cheat)
- [Debug log (GUI)](#debug-log-gui)
- [Files](#files)
- [Important settings](#important-settings)
- [Updates and privacy](#updates-and-privacy)
- [Command line](#command-line)

## Starting and using

**First start:** On a new installation a short setup opens in three steps: what to record (game, screen or program), which sound (PC and microphone, with live levels), and the keys and length for clips. The choice is saved and the replay starts when the setup is finished. Skipping keeps what was already confirmed. An update never shows it. It can be opened again under Settings → Help and backup.

Start `wrenclip.exe` → icon in the notification area (click ^ to show it if needed).

| Default hotkey | Action |
|---|---|
| `Ctrl+Alt+F9` | Start/stop recording |
| `Ctrl+Alt+F10` | Save Replay clip |
| `Ctrl+Alt+F11` | Turn Replay on/off |
| `Ctrl+Alt+F8` | Show/hide overlay |
| `Ctrl+Alt+F6` | Select a region, with drawing tools; then image editor, save, copy and optionally upload |
| `Ctrl+Alt+F7` | Screenshot as PNG under `Pictures\WrenClip`, shown in the “Screenshots” tab |

(`Alt+F9`/`Alt+F10` are usually taken by the NVIDIA app.)

- **Right-click** the icon → menu · **Double-click** → settings. The menu stays open when toggling (recording, Replay,
  save clip, autostart); it only closes when an entry opens something or quits WrenClip.
- The window always opens in the middle of the main screen
- Icon colors: gray = ready, red = Replay or a recording is running (the tooltip and menu say which)
- Tooltip: Replay fill level, recording duration/size, upload progress
- “Start with Windows” in the menu or in the settings
- **Notifications:** WrenClip reports the start and end of a recording, saved clips, Replay on/off and errors with its
  own notification instead of the Windows ones. It grows out of the left edge of the screen near the top (on the game's monitor
  while a game is running), says in one sentence what happened and goes back into the edge. Under Settings → App behavior they can be
  turned off (errors always appear) and given their own sound (`notifications.enabled`, `notifications.sound`; sound off by default).
  When a Replay clip is saved, “Saving clip” and the sound come right with the key press; once the file is written it changes to
  “Clip saved” with a check mark. A second line only appears where it is needed, for example the reason of an error. The line on the
  left tells what it is about: red = running or error, accent color = saved, green = update, gray = note.
  At most three notifications are stacked, further ones wait and are shown below as “+ 2 more”.
- **Language:** The default is the Windows display language if there is a translation for it (German), otherwise English; you can change it under Settings → Language and look (`general.language`).
  The UI follows the language choice; the logs (core `wrenclip.log` and debug window) are always in English.
- **Start Replay automatically:** the “Start automatically” switch in the menu next to the Replay switch and under
  Settings → Replay (`general.startReplayOnLaunch`).
- **Startup behavior:** When WrenClip starts, the window (gallery) opens. If you only want the tray icon, turn on
  “Start minimized” under Settings → App behavior (`general.startMinimized`). Starting `wrenclip.exe` a second time
  brings the open window to the front, even if it is minimized.
- **UI** (`settings\wrenclip.exe`, dark design): The **gallery** is the start page – recordings and clips in the
  destination folder as tiles with thumbnail and duration, with a type filter (All/Clips/Recordings), search (`Ctrl+K`) and sorting. In the bar at the top are
  “Save clip”, “Start recording” and Replay with its fill level. Closing the window only hides it, “Exit” in the tray menu quits WrenClip. A
  click opens the built-in player in a window above the gallery (Esc = back). When the mouse is over a tile, the clip plays there as a preview: at the bottom a
  bar for skipping through, at the top right the sound button (applies to all previews and is remembered); all actions of a clip are behind the three dots next to the title
  (or on right-click). Transitions are lightly animated; if “Animation effects” is off in Windows, that is dropped. The list on the left leads to
  **Clips**, **Recordings**, **Screenshots**, **Uploads** (YouTube uploads), **Favorites**, your games and tags, and **Settings** (Recording, Audio, Replay, Storage, Screenshots, YouTube, Overlay, Hotkeys, Language and look, App behavior, Help and backup, Updates).
  The search field above the settings pages (`Ctrl+F`) shows only the matching settings.
  Thumbnails come from Windows Explorer, the duration is read from the MP4 header (running recordings don't
  show one yet).
  The player uses the Windows media library: H.264 always works, HEVC/AV1 need the Windows extensions
  “HEVC Video Extensions” or “AV1 Video Extension”, and only the first audio track is played. For
  further tracks or other codecs: “Open with default player” (e.g. VLC).
- **“Recording” page** (settings): With “Entire screen” you click the monitor on a map of your screens
  with a live picture. With “Single window” there is a list of open windows with search and live preview. The preview
  pauses, blurred, as soon as another program is in front; recording and Replay keep running. If the
  program isn't running yet, you type its name and click it; an enabled Replay then starts as soon as you
  open it. Below that are quality, resolution (original or smaller, e.g. 1080p), frame rate (30, 60 or 120 fps) and mouse pointer, window title
  (only with “Single window”), codec, encoder, rate control and bitrate or quality level.
- **Screenshots** (in the list on the left): A click on a tile opens the picture large. The mouse wheel zooms, dragging pans,
  double-click switches between fit and 100%. `Ctrl` + `+`/`−` zooms, `Ctrl+0` fits, `Ctrl+1` shows 100%,
  `F11` turns the large view on and off, ←/→ browses, `Ctrl+C` copies the picture, `Del` deletes it (after asking),
  `Esc` goes back. The image editor has the same design as the rest of the program.
- **Scrubbing:** While you drag on a bar (preview, player, editor), a dedicated frame reader in the core
  (`wrenclip.exe --scrub`) delivers the pictures; the video only jumps when you let go.
- **Player:** A window over the gallery, in the shape of the video. The controls lie in the picture and disappear while the
  clip plays and the mouse rests; above the seek line you see the picture for the position under the mouse. Below the picture are title,
  tags, “Share”, “YouTube” and “Edit”. The X, `Esc` or a click next to the window closes it, the gallery stays where it was. Hotkeys: Space
  play, ←/→ ±5 s (with Shift ±1 s), ↑/↓ volume, `M` mute, `L` loop, `F` full screen, `E` edit, `T` tags, Home to the
  start, Page Up/Down previous/next clip. WrenClip remembers the volume.
- **Your own tags:** Via “Tags…” in the context menu, the tag button on the tile, `T` or “+ Tag” in the player you can
  create and assign your own tags with a color. The chip row above the gallery filters (all selected tags must
  match), and the search also finds tag names. The video files stay
  unchanged. Name, tags and favorite stay with the clip even if it is renamed or moved in Explorer, and exported clips inherit the tags of the original.
- **Your own clip names:** “Name clip …” in the context menu. The file keeps its name. “Rename file …” changes the file itself.

## Editor

In the player, `E` (or “Edit” in the gallery context menu) opens the editor, `Esc` closes it. On the left is the
library with everything that can be added (Clips, Music, Text, Pictures, Effects, Filters, Transitions), in the middle the picture, on the right the settings of whatever is selected (Picture, Motion, Speed, Audio, Color; for a text or an effect only its own page), at the bottom the toolbar,
timeline and level meter. The side panels can be made wider or narrower at their inner edge. A right-click on an effect, filter or transition makes it a favorite. Editing only ever happens on a draft. If you leave the editor without exporting, you are
asked and thereby discard it; it is only saved so that nothing is lost after a crash. While the editor loads, a loading screen blocks the window and shows the
current step; `Esc` cancels. Exporting always creates a new file; the original is kept as long as
“Keep original” is on.

The button on the far left of the toolbar shows the current tool, the arrow next to it lists all of them.

| Tool | Key | Function |
|---|---|---|
| Selection | `V` | Select and **move** segments (see below), drag edges (a gap remains), drag the volume line |
| Delete and close gap | `B` | Drag edges, the rest moves up |
| Rolling edit | `N` | Drag the cut between two segments, both stay joined |
| Slip | `Y` | Drag a segment: a different part of the original, length and position stay (limit: start and end of the file) |
| Slide | `U` | Move a segment within the sequence, the content stays; the neighbors (segment or gap) get longer on the left and shorter on the right |
| Razor | `C` | split at the clicked point |
| Rate stretch | `R` | Dragging an edge changes the speed instead of the cut point |
| Hand | `H` | move the visible range |
| Zoom | `Z` | zoom in, with `Alt` zoom out |

| Key | Action |
|---|---|
| `Space` | start/pause playback |
| `J` / `K` / `L` | 1 s back, pause, play (repeatedly: 2×, 4×) |
| `←` / `→` | one frame back/forward, with `Shift` 5 frames |
| `↑` / `↓` | to the previous/next cut |
| `Home` / `End` | to the start/end |
| `I` / `O` | set In/Out, with `Shift` jump there |
| `;` | Lift: remove In to Out, a gap remains |
| `'` | Extract: remove In to Out and close up |
| `Ctrl+K` | split at the playhead |
| `Del` / `Shift+Del` | delete selection (a gap remains) / delete and close up |
| `Q` / `W` | trim start/end to the playhead |
| `M` | set a marker; right-click the marker: rename, color, delete |
| `Shift+M` / `Ctrl+Shift+M` | to the next/previous marker (marker list: button next to “Add marker”) |
| `S` | snapping on/off |
| `+` / `−` / `\` | zoom the timeline in, out, show all |
| `Ctrl+A` | select all segments |
| `Ctrl+C` / `Ctrl+X` / `Ctrl+V` | copy / cut segments (leaves a gap) / paste at the playhead (the rest moves up; in the middle of a segment it is split) |
| `Ctrl+D` | duplicate the selection right after it |
| `Ctrl+Z` / `Ctrl+Y` | undo/redo |
| `Ctrl+E` | save freeze frame |
| `Ctrl+M` | open the export window |

**Reordering:** The segments are listed in sequence order and may be arranged freely and occur more than once. A
segment (or the multi-selection) can be dragged with the mouse: an insertion marker shows the next cut point, the others
move up (insert). Holding `Ctrl` on release overwrites the target (the old position becomes a gap), `Alt` creates
copies. Markers, In/Out and titles are in sequence time, and playback jumps to the correct source position at the cuts.
Reordered or duplicated segments are always re-encoded frame-accurately on export. Older drafts are converted when opened.

**Fades on the clip:** With the selection tool, two dots appear in the upper corners of the selected clip and of the one under the mouse. Dragging a dot
inwards fades picture and sound in or out, for any length up to half the clip; the time is shown next to it. Back in the corner there is no fade.

At the left and right edge the timeline scrolls along while dragging, `Esc` cancels the drag.
In the timeline the mouse wheel moves the view, with `Ctrl` or `Alt` it zooms. Dragging across the segments draws a
selection box, `Ctrl`/`Shift`-click extends or shrinks the selection; `Del` and `Shift+Del` act on all
selected segments in one step. The header of each audio track has **M** (mute), **S** (solo), the lock (the
track then no longer reacts to the volume line, mute and solo) and the arrow (collapse; the track stays in the export).

- **Effects per segment:** speed 25–400% in steps or exactly (optionally with “Smooth slow motion”, i.e. a gentle change at both ends, or with a speed curve: a click sets a point, dragging changes the speed there, a right-click removes it), volume −24 to +12 dB, fade in
  and out. For the whole clip: crop original, 16:9, 9:16, 1:1 or free. When splitting, the ramp continues across the cut, the length stays the same.
- **Audio tracks:** volume, mute (M) and solo (S) per track. Muted tracks are missing from the finished clip. The preview plays
  all tracks that are turned on together. While the mix is on, you only hear the mix, because it already contains the others.
- **Text (“Text” in the library):** eight templates to start with (title, name, outline, neon, box, counter, corner, typing), a box or glow behind the letters and an entrance (typing, counting up to the number in the text, pop, rise, slide in); titles and texts as layers over the picture: text, time range in seconds of the finished clip,
  font, size, color, outline, bold/italic/shadow, position (grid and sliders), fade in and out. The preview in the picture is rough,
  the export draws the text sharply (re-encoding required).
  In the timeline a separate “Text” row shows the time ranges as bars: dragging moves them, dragging the edges changes
  start and end (with snapping, one step for “Undo”); a click selects the text and shows its settings on the right.
- **Export presets (left side of the export window):** like source, YouTube 1080p60, Discord ≤ 25 MB / ≤ 10 MB (bitrate calculated from the
  length), 9:16 portrait with crop, audio only, GIF; plus frame rate, target size, bitrate and audio bitrate.
  **GIF:** at most 60 seconds, without sound, longer side 320 to 800 pixels, 10 to 25 frames per second. With a target size
  the core shrinks the picture until the file fits. The GIF is saved under `Pictures\WrenClip` and plays in the “Screenshots” tab (`src/output/GifImage.*`, `settings/GifPlayer.cs`).
- **Export:** whole sequence or In to Out, as MKV or MP4.
  - *Lossless* copies without re-encoding; the start of each segment snaps up to a few seconds earlier.
  - *Frame-accurate* re-encodes in H.264 or HEVC, in original resolution, 1080p or 720p. Required for effects, changed
    volume, crop, 1080p/720p and gaps (black picture and silence).

### Editor effects (color, transitions, motion, audio)

Everything is stored in the draft and applied by the core on export (`src/output/EditEffects.*`, `ClipEditor.*`; our FFmpeg has
no libavfilter, so WrenClip computes the effects on the pictures and audio itself). Effects force “Frame-accurate”.

- **“Color” tab:** exposure, contrast, highlights, shadows, white, black, temperature, tint, saturation, vibrance,
  fade, sharpen, vignette; the 16 filters in the library set these sliders. Applies to the whole sequence. When the player is paused, `wrenclip.exe --edit-still`
  lays a still with all effects (color, motion, transition, titles) over the monitor; “Effect preview” turns it off.
- **“Picture”, “Motion” and “Speed” tabs, per segment:** transition at the start (dissolve, through black, through white, push, wipe, zoom, spin, whip pan, glitch, circle, flash, blur, stripes; 0.5/1/2 s, audio with constant power),
  fades in and out of any length, motion (position, scale, rotation, opacity, level) with keyframes at the playhead (even or soft movement between them), reverse, freeze frame.
  A transition holds the last frame of the previous segment. With “Overlap clips” both keep running instead, picture and sound; the video gets shorter by that time. Dragging a clip in the timeline
  a little over the one before it does the same, and the overlap shows two crossing curves and its length. An overlap can be at most half as long as the shorter clip.
- **“Clips” in the library (several clips in one video):** a click puts the clip behind the last one, “Add file from PC” takes any other video. Every clip can be cut, trimmed, moved and given effects like the first one;
  the size of the picture comes from the clip that was opened, others are fitted into it. A right-click offers to edit that clip instead. If a clip was deleted in the meantime, it is taken out of the draft.
- **“Pictures” in the library (second picture track):** your logo, any picture or a video from the PC (for example a face camera, silent) and the shapes arrow, circle, frame, line, star and cross.
  They lie over the video and below the texts in the “Picture 2” row; drag them in the picture, resize them at the corners. Square, rounded or round with a frame, rotation, opacity, fades and keyframes. The files stay where they are and must still be there for the export.
- **“Music” in the library:** six sound effects that WrenClip computes itself (free to use in any video), your own music from the PC, and “Record comment”: the clip plays from the playhead while you speak into the microphone.
  Everything lands on the “Music” row below the tracks: drag it, trim it at the ends, cut it with the razor blade, set volume and fades on the right. The row has its own volume, mute and solo.
  “Lower music” (Sound) makes the music 12 dB quieter while someone is speaking; it listens to the microphone track, or to the first track if there is none. In the finished clip the music is part of the first audio track, the one every player plays.
- **“Effects” in the library:** a click puts an effect at the playhead. It is a bar above the video like a text: move it, drag its ends, Del removes it, several may overlap.
  Motion: zoom in, pan, shake, pulse, flash. Hide: pixelate, blur, depth, spotlight. Style: glitch, color shift, VHS, film grain, mirror, vignette, cinema bars.
  The settings have the strength and the time; where an effect has a place, drag its frame in the picture. Pixelate and blur hide at full strength from the first
  to the last frame. While playing, the graphics card shows up to three effects at once (needs pixel shader 3.0); the still on pause and the export always have all of them.
- **“Audio” tab:** volume of the segment and of each track, normalize to peak level, noise reduction (spectral subtraction), compressor, limiter,
  channel choice per track (left/right/mono to both sides). Takes effect only in the export, not in the preview.
- **Export (core):** frame rate, fixed video bitrate or target size (Discord ≤ 25/10 MB), audio only as M4A; presets in the export window.
- The core's spec fields are in `settings/EditEffectsModel.cs` (`AddFxToSpec`) and `src/tools/Commands.cpp` (`ReadSpec`); older drafts load with the default values.

## Statistics overlay

Shows CPU, GPU and RAM usage, temperatures of the graphics card, SSD and (optionally) processor, the recording/Replay status and the
hotkey for saving a clip, either as a **card** (default, with usage bars), as a **bar** (one line)
or as **text only** (without a box). `showHistory` (“Show history”) draws the load of the last minute as a curve, in the card instead of
the bars. If load (from 80 %) or temperature (processor from 82 °C, graphics card from 77 °C, SSD from 67 °C) gets too high, the name, the
bar or curve and the number softly turn red; fully red is reached at 95 % or 90, 85 and 75 °C. Dropped frames only appear if some are actually missing.
The overlay appears while a **full-screen game** is visible
(even if another program currently has focus, e.g. Discord on the second monitor), with `alwaysShow` (“Always show”) also without a game on the primary screen. A window without a title bar that completely covers the monitor counts as a game (borderless full screen; only
limited with exclusive full screen). The default position is top right. It is click-through. It is
visible in the video unless `hideFromCapture` is on (Windows 10 2004 or later; see Anti-cheat).

| Key (`overlay.*`) | Values | Meaning |
|---|---|---|
| `enabled` | true/false | overlay on/off |
| `alwaysShow` | true/false | show permanently, even without a game (default: off) |
| `hideFromCapture` | true/false | don't record it (default: off, see Anti-cheat) |
| `style` | `card` / `bar` / `text` | card, bar or text only (default `card`; unknown values like `card`) |
| `position` | `top-left` / `top-center` / `top-right` / `bottom-left` / `bottom-center` / `bottom-right` | place on the game monitor (default `top-right`) |
| `opacity` | 20–100 | opacity in % |
| `scale` | 70–200 | size in % |
| `showHistory` | true/false | load of the last minute as a curve (default: off) |
| `showGpuTemp` `showDriveTemp` | true/false | temperatures of the graphics card and Windows drive |
| `showCpuTemp` | true/false | processor temperature (default: off, needs the sensor service, see below) |
| `showCpu` `showGpu` `showRam` `showStatus` `showDrops` `showHotkey` | true/false | individual sections |

Notes: The **hotkey** (`hotkeys.saveReplay`) is only shown while Replay
is running. The **GPU** load comes from the Windows performance counters (3D engine, as in
Task Manager), its **temperature** from the graphics driver. While idle, a timer checks the foreground window every 2 s.

**Settings:** All options are in the GUI under Settings → Overlay. With the hotkey `hotkeys.toggleOverlay` (default **Ctrl+Alt+F8**, “Hotkeys” page) the
overlay can be hidden and shown again during a game; this lasts until the next start of WrenClip.

### CPU temperature (optional, with a kernel driver)

Windows only exposes the processor temperature through a kernel driver. It is therefore **off** by default; without it
WrenClip installs and loads no driver. If you turn it on, two things are set up once with admin rights:

- the **PawnIO 2.2.0** driver (official installer),
- the Windows service **WrenClipSensor** (`wrenclip-sensor.exe`), which reads the temperature through PawnIO and provides it
  in shared memory, read-only for signed-in users.

After that WrenClip needs no admin rights: the service only runs on demand. WrenClip starts it as soon as the overlay is to show the
temperature, and stops it immediately when the overlay disappears, the option is turned off or WrenClip closes.
If WrenClip crashes, the service ends on its own after 60 s. From 90 °C the value is shown in red.

**Anti-cheat:** With CPU temperature turned on, Windows loads the PawnIO kernel driver. FACEIT has blocked older versions
of it, and no official approval by an anti-cheat vendor is known. Turning the option off
only stops the queries (and with them the service), but **does not unload the driver**; for that there is “Remove” in the
settings.

## Anti-cheat

WrenClip does not interfere with games. When developing it further, these rules apply:

- no DLL injection, no hooks in other processes, no access to game memory, no handle on the game process
- by default no kernel driver and no admin rights (the only exception: the optional
  [CPU temperature](#cpu-temperature-optional-with-a-kernel-driver)), no simulated input
- capture only via Windows Graphics Capture, hotkeys only via `RegisterHotKey`
- The overlay is a separate, normal window and does not draw into the game. By default it does not hide from
  screen captures, because cheat overlays do exactly that.

Recommendation: Don't run WrenClip as administrator, it needs no elevated rights.
There is no guarantee: each anti-cheat vendor sets its own rules.

## Debug log (GUI)

Extended logging: in addition to clicks/keys, it logs mouse releases, multi-clicks, mouse wheel, key releases, text input (length/cursor), focus changes, hover, button actions, menus, drop-down lists, tooltips, scrolling, drag & drop, window sizes/closing, WPF binding errors, all exceptions (including handled ones), system events, loaded assemblies, a 5 s status (RAM, threads, handles, CPU, GC) and a UI hang watchdog (> 1 s). Every line contains the thread ID. Also: full exceptions (stack, HResult, cause chain), hardware/drivers/disks/program files at startup, crash dumps, configuration changes per value (secrets masked), data of the core process, UI frame rate, thread pool, GC, network, input language, clipboard and aborted dispatcher operations.

Line format: `HH:mm:ss.fff T<Thread>  [CATEGORY] Text`, always in English. Categories: CLICK KEY SELECT TOGGLE SLIDER TEXT MENU MOUSE FOCUS HOVER SCROLL CMD DRAG POPUP (input), LAYOUT WINDOW DIALOG VIEW GALLERY (windows), CORE PROCESS (core), FILE CONFIG, ERROR EXCEPT STACK HANG BINDING CRASH WARN (problems), START SYSTEM LANG FONT STATUS DEVICE NET END, ACTION. The core writes the levels INFO, WARN and ERROR. Older German lines (FEHLER, AUSNAHM, WARNUNG, KERN …) remain readable, new lines use only the English names.

The “Debug” page is hidden, along with “Testing” and the debug window. It appears at the bottom left of the settings as soon as
`%APPDATA%\WrenClip\debug.json` contains `"debug": true` (WrenClip creates the file with `false`; it is enough to return to the window afterwards).
“Testing” is then turned on on the “Debug” page. The log keeps running regardless. “Testing” can also start the setup of the first start. As long as “Setup saves” is off there, nothing is saved.

On the “Debug” page you can show a “WrenClip debug log” window (off for new installations, takes no focus). It is
separate from the core log `wrenclip.log` and logs, among other things: system data and installed fonts, window sizes,
mouse clicks and hotkeys (for text fields only the length, never the content), selection and switch changes, dialogs including layout sizes,
gallery loading, configuration, new/changed/deleted files in the output folder and the lines of the core log.
Buttons: Copy, Clear, Layout dump (all sizes of the main window), File (log file in Explorer), Filter.
File: `%LOCALAPPDATA%\WrenClip\logs\wrenclip-debug.log` (previous run: `wrenclip-debug.prev.log`, after a crash additionally `wrenclip-debug.crash.log`).
All options (logging on/off, show window, always on top, opacity, font size, categories, file) are in the
settings on the “Debug” page and can also be changed directly in the debug window (section `debug`).
The opacity (30–100%) applies to the whole window.
The window's close button only hides it; show it again via the “Debug” page. The info bar continuously shows core status,
runtime, RAM, window size/DPI, output folder (files, free space), line and error count.
Starting with `--no-debug` hides the window for that run; the file is still written.

## Performance recording

If WrenClip stutters or needs too much of your PC, go to **Settings → Help and backup → Record performance** and choose **Start**. WrenClip then measures
itself for 30 seconds. Meanwhile, use it in the way that causes the problem. Afterwards `WrenClip-Performance-<date>.zip` is in your Downloads folder.
Nothing is sent, you decide whether to attach the file to a bug report.

| File in it | Contents |
|---|---|
| `report.txt` | overview: load, memory, reaction time and stalls of the window, frames of the recorder and lost frames, total load of the PC, what was open |
| `trace.json` | timeline of every task of the window and all values, four times per second. Opens in [Perfetto](https://ui.perfetto.dev) or `chrome://tracing` |
| `system_info.json` | versions, processor, graphics card, screens and the settings that matter for performance |

It contains no names of clips, folders, windows, other programs or users. No other program is opened for measuring: the recorder reports its
own values, everything else is the total load from Windows, as in Task Manager.

## Files

| What | Where |
|---|---|
| Settings, names, tags, favorites, edit drafts, upload queue | `%APPDATA%\WrenClip\wrenclip.db`, see [DATABASE.md](DATABASE.md) |
| Backups of it | `%LOCALAPPDATA%\WrenClip\backup\` and `<clip folder>\Databases\` |
| Recordings/clips | `Videos\WrenClip` (configurable) |
| Log | `%LOCALAPPDATA%\WrenClip\logs\wrenclip.log` |
| Logs of installer, uninstaller and updates | `setup_<date>.log`, `uninstall_<date>.log` and `update-install.log` in the same folder, see [UPDATES.md](UPDATES.md) |
| Replay file | `%LOCALAPPDATA%\WrenClip\replay\` (deleted on exit) |
| Thumbnails and waveforms of the editor | `%LOCALAPPDATA%\WrenClip\filmstrips\` (cache) |
| YouTube token, client secret | Windows Credential Manager (`WrenClip/YouTube/…`), never in plain text |

## Important settings

In the database as `settings.<key>`. To edit them by hand, export the settings and import them again.

| Key | Values | Meaning |
|---|---|---|
| `capture.source` | `monitor` / `window` / `game` | monitor (`monitorIndex`, 0 = primary), window (`windowTitle` and/or `windowExe`) or game: only while a game from the list is running, otherwise WrenClip shows “Waiting for game” and records nothing |
| `video.codec` | `h264` / `hevc` / `av1` | AV1 without a hardware encoder → HEVC live + conversion |
| `video.encoder` | `auto` / `nvenc` / `amf` / `qsv` / `x264` | `auto` uses the encoder of the GPU the monitor is connected to |
| `video.fps` | 30 / 60 / 120 | constant frame rate |
| `video.width`/`height` | 0 = same as source | scaling is done on the GPU |
| `video.rateControl` | `vbr` / `cbr` / `cqp` | with `bitrateKbps` or `quality` (0–51, lower = better) |
| `audio.sources` | list | Sources to record, each `{"kind": "output"\|"input"\|"app", "deviceId": "", "track": 1}`. `output` = playback device (loopback), `input` = microphone/line-in; empty `deviceId` = Windows default device; `track` 1–8, same number = mixed. Empty list = no audio. `wrenclip.exe --list-devices` shows the device IDs. For `app`, `app` holds the exe of a program from the fixed list (Discord, Spotify, browsers …; never games). In addition per source, effective immediately: `label` (your own name, also the track title), `muted`, `gainDb` (−30 to 12), `gateDb` (noise gate, −60 = off, up to −20, `input` only), `mono` (`input` only: on both ears), `offsetMs` (−300 to 300, positive = later), `duck` (`output`/`app` only: 12 dB quieter in the mix while a microphone is speaking). Old settings (`system`/`microphone`/`separateTracks`) are converted automatically. |
| `audio.mixTrack` | true/false | Additional track with all devices mixed, as the **first** track of the file (from 2 devices; default: on) |
| `audio.bitrateKbps` | 64–320 | AAC bitrate per track |
| `replay.seconds` | 30–7200 | Replay length (and thus the maximum length of a clip) |
| `general.language` | `en` / `de` | language of the UI, tray menu, overlay and notifications (default: same as Windows, otherwise `en`) |
| `general.festive` | true/false (default true) | small decoration in the window and on the notifications: Christmas from December 1 to 26, New Year's Eve from December 27 to January 1 |
| `general.festiveMotion` | true/false (default true) | falling snow and fireworks; pauses whenever the window is not in front |
| `general.discordPresence` | true/false (default true) | shows in your Discord profile which game you are clipping or recording, if it is in the game list; without a game "Desktop" when a whole screen is captured, otherwise nothing. Always in English. Only talks to the Discord program on the same PC |
| `general.accentColor` | `#RRGGBB` (default `#FCAF17`) | accent color of the UI, notifications, overlay and tray menu |
| `general.startReplayOnLaunch` | true/false | turn Replay on when WrenClip starts |
| `output.mode` | `local` / `youtube` / `both` | `deleteAfterUpload` moves the file to the Recycle Bin after the upload |
| `output.fileNamePattern` | e.g. `{programm}_{date}_{time}` | placeholders `{date}` `{time}` `{programm}` `{source}` `{type}` – see below |
| `output.limitStorage`, `output.maxStorageGB` | true/false, 5 – 10000 | delete the oldest clips as soon as all clips together take up more (default: off, 50) |
| `youtube.*` | | `clientId`, `titleTemplate`, `description`, `tags`, `privacy`, `categoryId`, `maxUploadKbps` |

Invalid values are corrected on loading and noted in the log.

### File names: `{programm}`

`{programm}` is the name of the recorded program without `.exe`, e.g. `Cyberpunk2077`:

- **Window capture:** the program of the captured window.
- **Monitor capture:** the program that is in the foreground when the recording starts or the clip is
  saved. WrenClip tracks focus changes event-driven (without polling); the taskbar,
  Start menu and WrenClip itself don't count – so the tray menu works as well.
  If nothing is known (e.g. only the desktop), it says `Desktop`.

The placeholder also applies to the YouTube title and description. `{program}` is recognized as an alias,
and capitalization doesn't matter.

### Long Replay

The ring file is stored on disk and takes up about `bitrate × 1.5 × length × 1.25`
(20 Mbit/s: ≈ 3 GB for 10 min, ≈ 17 GB for 60 min). The settings GUI shows the requirement and warns if there is
too little free space. Memory use hardly grows: only the packet index (≈ 4 MB per 10 min, ≈ 53 MB at 2 h).
A saved clip is at most as long as Replay – so with a Replay length of 20 min, 20 min. Saving empties Replay:
it starts over from that moment, so the next clip contains nothing from the previous one.

## Updates and privacy

WrenClip checks for news 2 minutes after startup and then daily (`updates.check`), and reports it once per
version as a clickable notification (`updates.notify`), never during a full-screen game or a recording. “Check now” really
checks every time, but rests for 5 to 60 seconds after each click, so that GitHub does not lock you out. If the
sensor service for the CPU temperature is set up, WrenClip asks **GitHub** for new versions and
security advisories of PawnIO and the **NVD** (nvd.nist.gov) for known vulnerabilities. Only what every
web request contains is transmitted (above all the IP address), with the identifier `update-check`; no data about the PC or
your usage. WrenClip itself is asked for at its releases on GitHub, driver and modules only if the
sensor service is set up. If there is a known vulnerability in the installed PawnIO version, the CPU temperature is paused
(`updates.pauseOnVulnerability`). The result is stored in the database; for the process see
[UPDATES.md](UPDATES.md).

## Command line

| Command | Purpose |
|---|---|
| `wrenclip.exe` | normal start (tray icon; opens the window unless “Start minimized” is on) |
| `wrenclip.exe --test-capture 5` | capture self-test, saves a test picture |
| `wrenclip.exe --test-record 6 hevc [nvenc]` | recording self-test with file check and CPU measurement |
| `wrenclip.exe --test-replay 30 40` | Replay self-test (fill Replay, save clip) |
| `wrenclip.exe --list-devices` | monitors, windows, audio devices (playback/input, with IDs), encoders as JSON (used by the GUI) |
| `wrenclip.exe --edit <in> <out> <job.json>` | export an edit (used by the GUI); progress as lines `P 0.420`, result as JSON. Does not overwrite an existing file |
| `wrenclip.exe --audio-test <audio.json> <out.wav> <seconds>` | records briefly with the audio settings from the file and writes the first track as WAV (used by the GUI) |
| `wrenclip.exe --waveform <in> <count>` | peak values of the audio tracks and key data of the video as JSON (used by the GUI) |
| `wrenclip.exe --check-updates` | check for updates now (exit code 0 = checked, 1 = no connection) |
| `wrenclip.exe --menu-still <out.bmp> [de\|en] [#RRGGBB] [idle\|replay\|recording] [n]` | test picture of the tray menu: opens it briefly at the top left, n = that many entries further |
| `wrenclip.exe --youtube-login` / `--youtube-logout` | connect/disconnect YouTube |
