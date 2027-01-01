<p align="center">
  <img src="docs/images/banner.png" alt="WrenClip: Something great just happened? Press a key and keep it." width="100%">
</p>

<p align="center">
  <a href="https://github.com/flomkk/WrenClip/releases/latest"><img src="docs/images/badges/version.svg" alt="Version"></a>
  <a href="https://github.com/flomkk/WrenClip/releases"><img src="https://raw.githubusercontent.com/flomkk/WrenClip/badges/downloads.svg" alt="Downloads"></a>
  <a href="#will-it-run-on-my-pc"><img src="docs/images/badges/windows.svg" alt="Windows 10 and 11"></a>
  <a href="LICENSE"><img src="docs/images/badges/license.svg" alt="License: GPL v3"></a>
  <a href="#for-developers"><img src="docs/images/badges/made-with.svg" alt="Made with C++20 and .NET 9"></a>
  <a href="docs/GUIDE.md"><img src="docs/images/badges/languages.svg" alt="Languages: English, German"></a>
  <a href="../../issues"><img src="docs/images/badges/issues.svg" alt="Issues: welcome"></a>
</p>

<p align="center">
  <b>Instant replay, screen recording and a clip editor for Windows 10 and 11.</b><br>
  Free, open source, no account, and light enough to leave running all day.
</p>

<p align="center">
  <a href="https://github.com/flomkk/WrenClip/releases/download/v0.7.4/WrenClip-Setup-0.7.4.exe"><b>Download</b></a> &nbsp;|&nbsp;
  <a href="#install-it">Install it</a> &nbsp;|&nbsp;
  <a href="#save-your-first-clip">First clip</a> &nbsp;|&nbsp;
  <a href="#build-it-yourself">Build it</a> &nbsp;|&nbsp;
  <a href="docs/GUIDE.md">Full guide</a> &nbsp;|&nbsp;
  <a href="#troubleshooting">Troubleshooting</a> &nbsp;|&nbsp;
  <a href="#developer-mode">Developer mode</a>
</p>

WrenClip keeps the last minutes of your screen at all times. When something happens that you want to keep, press
`Ctrl+Alt+F10` and it is saved as a clip. The graphics card does the work, so your game barely notices: **0.18% CPU and
90 MB of memory** with Replay running next to a game that uses the graphics card fully
([how this was measured](docs/PERFORMANCE.md)).

<p><img src="docs/images/in-game.jpg" alt="A game with the WrenClip overlay at the top right and the notification “Clip saved” at the top left" width="100%"></p>

## What you get

| Feature | What it does |
|---|---|
| **Replay** | Keeps the last 30 seconds to 2 hours and saves them with one key |
| **Recording** | Only your game, the whole screen or a single window, up to 120 fps, in H.264, HEVC or AV1 |
| **Game detection** | Recognizes [241 games](docs/GAMES.md) and only records while one of them is running, if you want that |
| **Separate audio tracks** | PC sound, programs such as Discord or Spotify, and your microphone each on a track of their own |
| **Gallery** | All clips by day with preview, search, favorites, names and your own tags, filtered by game, tag or date |
| **Editor** | Several clips in one video, transitions, 16 effects, 16 filters, text, music, spoken comments, export for Discord, YouTube, portrait video or GIF |
| **Discord** | Your profile shows which game you are clipping. Can be turned off under **Settings → App behavior** |
| **Screenshots** | Whole screen or a region, with drawing tools and an image editor |
| **Overlay** | CPU, GPU, memory and temperatures on top of the game, as a card, a bar or text only, with a curve of the last minute if you like |
| **Sharing** | Upload to YouTube or to a server of your own, if you want to |

### Gallery

Your clips are sorted by day, the newest first. On the left you pick a game or a tag, at the top you filter by game, tags and
date. Move the mouse over a clip and it plays right there. **Save clip**, **Start recording** and the Replay switch are always
in the bar at the top.

<p><img src="docs/images/gallery.jpg" alt="Gallery with the clips sorted by day, on the left games and tags" width="100%"></p>

### Editor

Everything you can add is on the left: clips, music, text, pictures, effects, filters and transitions. The picture is in the
middle, the settings of whatever you selected are on the right. The original always stays untouched until you decide otherwise.

<p><img src="docs/images/editor.jpg" alt="Editor with the library, two clips that fade into each other and a timeline with text, video, audio and music" width="100%"></p>

<details>
<summary><b>More pictures: player, overlay, Replay settings, hotkeys, screenshots</b></summary>
<br>

**Player** as a window over the gallery

<p><img src="docs/images/player.jpg" alt="Player with the controls in the picture" width="100%"></p>

**Overlay** as a card, a bar or text only

<p><img src="docs/images/settings-overlay.jpg" alt="Overlay settings with live preview" width="100%"></p>

**Replay** from 30 seconds to 2 hours

<p><img src="docs/images/settings-replay.png" alt="Replay settings with the selected length" width="100%"></p>

**Hotkeys**: click one and press the new combination

<p><img src="docs/images/settings-hotkeys.png" alt="Hotkey settings" width="100%"></p>

**Screenshots**, frames and GIFs from your clips

<p><img src="docs/images/screenshots.jpg" alt="Screenshots page" width="100%"></p>

</details>

## How Replay works

<p><img src="docs/images/how-replay-works.svg" alt="The screen is encoded on the graphics card and kept in a replay file. Ctrl+Alt+F10 saves it as a clip." width="100%"></p>

## Install it

1. Download **[WrenClip-Setup-0.7.4.exe](https://github.com/flomkk/WrenClip/releases/download/v0.7.4/WrenClip-Setup-0.7.4.exe)**.
2. Start it and click **Install**. No administrator rights are needed.
3. WrenClip opens by itself and asks three short questions: what to record, which sound, and how long a clip should be.
   You can skip them, and repeat them later under **Settings → Help and backup**.

<p><img src="docs/images/installer.png" alt="The installer: folder, Start menu, desktop icon and start with Windows on one page, then the progress" width="100%"></p>

> [!NOTE]
> The program is not signed. If Windows shows a blue SmartScreen window, choose **More info → Run anyway**. Virus scanners
> can be suspicious of any screen recorder, because recording the screen and sound looks similar to spyware. That is what
> the open source code is for: you can read it and [build it yourself](#build-it-yourself).

**Without installing:** download the ZIP from the [release page](https://github.com/flomkk/WrenClip/releases/latest), extract it anywhere and start
`wrenclip.exe`. Keep the folders together.

**Updates:** WrenClip looks for a new version once a day and tells you about it. One click under **Settings → Updates**
downloads it, checks its signature and installs it. You can pause this or turn it off there. If you want to try new versions
earlier, turn on **Get beta updates** on the same page. They may still have bugs, and you can opt out again at any time.

**Uninstall:** under Windows Settings → Apps. With the ZIP version, turn off **Start with Windows** under **Settings → App behavior**, quit WrenClip and delete
its folder. Your clips always stay.

## Save your first clip

1. Start WrenClip. The window opens and an icon appears next to the clock (click **^** if it is hidden).
2. Check that **Replay** is on: the switch is in the bar at the top, next to the time.
3. Play. When something great happens, press `Ctrl+Alt+F10`.
4. The clip is in the gallery, and as a file in `Videos\WrenClip`.

**Closing the window does not stop WrenClip.** It keeps running next to the clock, so that Replay can go on. To quit it
completely, right-click the icon there and choose **Exit**.

| Hotkey | Action |
|---|---|
| `Ctrl+Alt+F10` | save the Replay as a clip |
| `Ctrl+Alt+F9` | start or stop a recording |
| `Ctrl+Alt+F11` | turn Replay on or off |
| `Ctrl+Alt+F8` | show or hide the overlay |
| `Ctrl+Alt+F7` | screenshot of the whole screen |
| `Ctrl+Alt+F6` | screenshot of a region |

All of them can be changed under **Settings → Hotkeys**.

## Will it run on my PC?

Windows 10 version 1903 or later, 64-bit. Windows 11 is better, because it does not draw a yellow border around the
recorded screen.

| Graphics card | Encoder | Requirement |
|---|---|---|
| NVIDIA | NVENC | GeForce GTX 900 or later, driver 531.61 or later |
| AMD | AMF | Radeon, or Ryzen with integrated graphics, current driver |
| Intel | Quick Sync | HD, UHD, Iris Xe, Core Ultra or Arc, current driver |
| none of these | x264 | works everywhere, but the processor has much more to do |

AV1 is recorded directly on GeForce RTX 40 and 50, Radeon RX 7000 and 9000, Intel Arc and Core Ultra. On other cards
WrenClip records in HEVC and converts to AV1 later, while the PC is idle.

## Games and anti-cheat

WrenClip stays out of your games: nothing is injected, no game memory is read, and no driver is installed. It only uses
the capture function that Windows offers, and the overlay is a normal window. The one exception is the optional CPU
temperature, which needs a driver and is off until you turn it on. Every anti-cheat vendor sets its own rules, so there is
no guarantee. [Details in the guide](docs/GUIDE.md#anti-cheat).

## Privacy

No account, no telemetry, no advertising. Clips stay on your PC unless you upload them yourself. The
[privacy policy](docs/PRIVACY.md) lists every connection WrenClip can make.

## Build it yourself

You don't have to, there is a [ready-made installer](#install-it). But one script does everything, you only need to install
three free tools first.

<p><img src="docs/images/build-steps.svg" alt="Install the tools, get the source, double-click Build WrenClip.cmd, install" width="100%"></p>

**You need:** Windows 10 or 11 (64-bit), an internet connection and about 15 GB of free disk space.

### 1. Install the tools

Right-click the Start button, choose **Terminal (Admin)** or **PowerShell (Admin)** and run these lines one after the
other:

```powershell
winget install Git.Git
```

```powershell
winget install Microsoft.DotNet.SDK.9
```

```powershell
winget install Microsoft.VisualStudio.2022.BuildTools --override "--quiet --wait --add Microsoft.VisualStudio.Workload.VCTools --includeRecommended"
```

The last one takes a while and shows no progress. Afterwards, **close the window**, otherwise the new programs are not
found.

<details>
<summary>I already have Visual Studio, or I'd rather download by hand</summary>
<br>

Visual Studio 2022 (Community is enough) with the workload **“Desktop development with C++”** replaces the Build Tools.

- [Git](https://git-scm.com/download/win)
- [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)
- [Visual Studio 2022 or the Build Tools](https://visualstudio.microsoft.com/downloads/)

</details>

### 2. Get the source

```powershell
git clone https://github.com/flomkk/WrenClip
```

Or choose **Code → Download ZIP** at the top of this page and extract the whole ZIP.

### 3. Build

Open the folder and double-click **`Build WrenClip.cmd`**.

The first build takes **20 to 40 minutes**, because FFmpeg and the other libraries are compiled once. It may look as if
nothing is happening for a long time. Every later build takes about 2 minutes.

At the end the script asks `Install and start now? [Y/N]`. Press `Y` and you are done: WrenClip is copied to
`%LocalAppData%\Programs\WrenClip`, gets a Start menu entry and starts.

<details>
<summary>Build from the command line, with options</summary>
<br>

```powershell
powershell -ExecutionPolicy Bypass -File .\Build-WrenClip.ps1
```

| Option | Effect |
|---|---|
| `-Install` | installs and starts WrenClip after building |
| `-InstallOnly` | installs the last build without building again |
| `-BuildRoot D:\Folder` | uses a different work folder than `C:\wrenclip-build` |
| `-SourceDir <folder>` | builds the source from a different folder |

The script copies the source to `C:\wrenclip-build\src` and builds there. That folder is replaced on every build, so
never make changes in it.

</details>

**The result** is in `C:\wrenclip-build`:

| Path | What it is |
|---|---|
| `WrenClip-win-x64\` | the finished program, start `wrenclip.exe` |
| `WrenClip-win-x64.zip` | the same as a ZIP |
| `installer\WrenClip-Setup-<version>.exe` | the installer, only with Inno Setup |

<details>
<summary>Build the installer too</summary>
<br>

1. Install [Inno Setup 7](https://jrsoftware.org/isdl.php) and choose `C:\wrenclip-build\inno` as its folder.
2. Run `Build WrenClip.cmd` again.
3. Start `C:\wrenclip-build\installer\WrenClip-Setup-<version>.exe`.

</details>

**New version:** run `git pull` or get a new ZIP, and build again. Clips and settings are kept.

## Troubleshooting

| Message or problem | What to do |
|---|---|
| “Git was not found”, “The .NET 9 SDK was not found” | Install the tool from step 1, then open a **new** window |
| “No C++ build tools found”, “vswhere.exe is missing” | Run the third line from step 1 |
| “Running scripts is disabled on this system” | Use `Build WrenClip.cmd`, not the `.ps1` file directly |
| “Step failed: …” | The reason is in the lines above. If a download failed, simply start again, finished parts are kept |
| “WrenClip is still running” | Right-click the icon next to the clock, choose **Exit**, start again |
| “No installer built: Inno Setup is missing” | Only a note. The program itself is finished |
| A hotkey does nothing | Another program is using it. Choose a different one under **Settings → Hotkeys** |
| The window is gone, but WrenClip is still running | That is intended. Click the icon next to the clock to open it, or right-click it and choose **Exit** |
| WrenClip only waits for a game | Your game is not in the [list](docs/GAMES.md). Choose the screen or the program under **Settings → Recording** |
| WrenClip stutters or slows the PC down | **Settings → Help and backup → Record performance** measures for 30 seconds and puts a file without personal data into Downloads. Attach it to your [issue](../../issues/new/choose) |
| Something else | The logs are in `%LocalAppData%\WrenClip\logs`. For more detail, turn on the [developer mode](#developer-mode) |

## Developer mode

The developer mode adds a **Debug** page to the settings. There you can watch a live log of everything WrenClip does, and turn
on a **Testing** page that triggers notifications, updates and the first setup on purpose. It is off by default, and you don't
need it for normal use.

**Turn it on:**

1. Start WrenClip at least once, so that the file for it exists.
2. Open the file. Press `Win+R`, paste this line and press Enter:

   ```text
   notepad %APPDATA%\WrenClip\debug.json
   ```

3. Change `false` to `true` and save with `Ctrl+S`:

   ```json
   { "debug": true }
   ```

4. Go back to the WrenClip window and open **Settings**. **Debug** is now at the bottom left. A restart is not needed.

| On the Debug page | What it does |
|---|---|
| **Show window** | opens the live log in a window of its own |
| **Write to file** | keeps the log in `%LocalAppData%\WrenClip\logs\wrenclip-debug.log` |
| **Show Testing tab** | adds the **Testing** page below it |

**Turn it off:** set the file back to `false`. Both pages and the log window disappear again.
[More about the log](docs/GUIDE.md#debug-log-gui).

## Bugs, ideas and security

- **Something doesn't work, or something is missing?** [Open an issue](../../issues/new/choose). A form asks for everything
  that is needed.
- **Pull requests are not accepted.** Why, and what helps instead, is in [CONTRIBUTING.md](CONTRIBUTING.md).
- **Found a security vulnerability?** Please report it privately, not as an issue: [SECURITY.md](SECURITY.md).

## For developers

| Folder | Contents |
|---|---|
| `src\` | recorder and main process, C++20: capture, encoding, audio, Replay, overlay, tray |
| `settings\` | the window, C# and WPF on .NET 9 |
| `installer\` | installer and uninstaller |
| `games\` | the list of games that WrenClip recognizes |
| `sensor\` | PawnIO, for the optional CPU temperature |
| `res\` | program icon and version details of the recorder |
| `ports\` | build recipe for AMD AMF |
| `licenses\` | licenses of all libraries used |
| `tools\` | checks for translations and games, icons, logo, banner, badges, publishing a release |
| `docs\` | documentation |

<details>
<summary>Tests, translations, versions and a quick build</summary>
<br>

**Self-tests** of the finished recorder, in `C:\wrenclip-build\WrenClip-win-x64\recorder`:

```powershell
.\WrenClipEncoder.exe --test-config
.\WrenClipEncoder.exe --test-updates
.\WrenClipEncoder.exe --test-database
.\WrenClipEncoder.exe --test-storage
.\WrenClipEncoder.exe --test-games
.\WrenClipEncoder.exe --test-discord
```

**Translations** (German and English) **and the game list**, needs Node.js, in the source folder:

```powershell
node tools/check-lang.mjs
node tools/check-lang-ui.mjs
node tools/check-games.mjs
```

**New version:** change the number in `VERSION` and describe it in `CHANGES.json`, in German and English.
Then run `node tools/badges.mjs`, which updates the version at the top of this page and the download links.
Signing updates needs a secret key that is not part of this repository, see [UPDATES.md](docs/UPDATES.md).

**Quick build inside the source folder**, with Visual Studio 2022 (not the plain Build Tools):

```powershell
.\build.cmd release
```

The result in `build\Release\` needs the .NET 9 Desktop Runtime. For passing WrenClip on, use `Build WrenClip.cmd`.

</details>

## More documentation

- [Guide](docs/GUIDE.md): every feature, all editor keys, all settings, command line
- [Games that WrenClip recognizes](docs/GAMES.md)
- [Set up YouTube uploads](docs/YOUTUBE.md)
- [Architecture](docs/ARCHITECTURE.md), [performance](docs/PERFORMANCE.md), [database](docs/DATABASE.md),
  [updates and installer](docs/UPDATES.md)
- [Privacy policy](docs/PRIVACY.md)

## License

WrenClip is free software under the [GNU GPL v3](LICENSE) with [additional terms](ADDITIONAL-TERMS.md). In short:

- **You may** use, change, share and even sell it.
- **You must** publish the source code of your version under the same license when you pass it on, keep the copyright
  notices and name WrenClip as the origin.
- **You may not** claim you wrote it, or pass your version off as the original. The name and the logo are not included.

WrenClip is built on
[LiteCap](https://github.com/fabianpriv4t/litecap) by fabianpriv4t (GNU GPL v2 or later). The licenses of all libraries
used are in [`licenses`](licenses).

Call of Duty and the game scenes in the pictures belong to Activision. WrenClip is not connected to Activision.
