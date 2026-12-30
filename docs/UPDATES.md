# Version number, updates and installer

## Version
The only source is the file `VERSION` (e.g. `0.1.0`). CMake (core, rc), `WrenClipSettings.csproj` and the installer read it.
Added to it is the build date (`2026-12-22`). Every log starts with version, build date, Windows build and PawnIO version;
crash lines also state the version.

## Process
1. The **core** checks (2 minutes after startup, then every 24 h; everything with `updates.check` and without `updates.paused`, otherwise only security updates with `updates.security`) and writes the result to the
   database (`key_values`, key `updates`). `WrenClipEncoder.exe --check-updates [security]` checks immediately, writes the same value and
   exits with 0 (checked) or 1 (no connection). An error does not delete earlier results, it only sets `error`.
   So that nobody is locked out by pressing “Check now” often: WrenClip itself is asked for with every click (one small file), but the button
   then rests for 5 to 60 s, and whoever keeps clicking gets a hint. Driver and modules need up to six requests and are asked for again after 10 minutes at the earliest (3 after an
   error, at once after an installation). If a server replies “too many requests”, it is left alone until the time it names, at most an hour.
2. The core reports news once per version as a notification, never during a full-screen game or a recording (then later).
   A click opens `settings\wrenclip.exe --page updates`.
3. The **UI** reads it, shows the “Updates” page, downloads, verifies and starts the installation.

## Config
`updates.paused` (false; on = neither look for nor report normal updates), `updates.security` (true; look for and report security updates and vulnerabilities
daily, independently of `paused`, `check` and `notify`; normal new versions do not enter the state this way), `updates.beta` (false; also offer beta versions), `updates.check` (true), `updates.notify` (true), `updates.pauseOnVulnerability` (true)

## Structure of the value
```json
{
  "checked": 1798000000, "error": "",
  "app":     { "installed": "0.1.0", "available": "0.2.0", "url": "https://…/WrenClip-Update.exe", "size": 1, "sha256": "hex",
               "signature": "base64", "notes": { "de": ["…"], "en": ["…"] }, "page": "https://…", "hasSource": true, "beta": false, "stable": "0.2.0" },
  "driver":  { "installed": "2.2.0", "available": "2.2.1", "url": "https://github.com/…/PawnIO_setup.exe", "size": 1, "sha256": "hex",
               "notes": "Vendor's text", "published": "2026-03-15T18:20:00Z", "page": "https://github.com/…/releases/tag/2.2.1",
               "security": [ { "id": "CVE-…", "severity": "high", "summary": "…", "affected": "<= 2.2.0", "fixed": "2.2.1", "url": "https://…" } ] },
  "modules": { "installed": "0.2.12", "available": "0.2.12", "url": "https://github.com/…/release_0_2_12.zip", "...": "like driver" },
  "parts": { "asked": 1798000000, "driver": "2.2.0", "modules": "0.2.12", "complete": true },
  "released": { "app": { "version": "0.1.0", "date": "2026-03-15T18:20:00Z" }, "driver": { "...": "same" }, "modules": { "...": "same" } },
  "wait": { "api.github.com": 1798000900 },
  "paused": false,
  "notified": { "app": "0.2.0", "driver": "2.2.1", "modules": "" }
}
```
`installed` empty = not set up; driver and modules are then not reported. `available` = newest stable version, even if
it equals the installed one. `security` only contains vulnerabilities that affect the **installed** version, even without an available update.
`app.beta` = true: the available version is a beta; `app.stable` is the newest finished version. If the installed one is newer than that, it is a beta itself.
`released` = when the **installed** versions came out, shown on the “Updates” page. Usually the answers above contain it already; for an older version
the list `releases?per_page=100` of the project is fetched once and searched on the PC. Missing = unknown, then the page shows no date.
`paused` = true: a vulnerability is known and `pauseOnVulnerability` is on; the core then does not query the CPU temperature.

Sources: GitHub API `repos/namazso/PawnIO.Setup/releases/latest` and `PawnIO.Modules/releases/latest` (sha256 = `assets[].digest`),
`security-advisories` of PawnIO, PawnIO.Setup and PawnIO.Modules, plus NVD (`keywordSearch=PawnIO`, only entries with a matching
CPE statement and version range). If the change list of a newer version mentions “CVE-” or “vulnerab”, it also counts as a
security update. User agent `update-check`, no other data.
Installed versions: driver = file version from `ImagePath` of the `PawnIO` service; modules = `HKLM\SOFTWARE\WrenClip Sensor`,
value `ModulesVersion` (if it is missing while the `WrenClipSensor` service is set up: `0.2.12`). Without the `WrenClipSensor` service, both are empty.

## Source for WrenClip itself
Address of the update description: `latest.json` of the newest release on GitHub (constant `kAppFeed` in `src/app/Updates.cpp`;
empty would mean no source, `hasSource: false`). For testing, the environment variable
`WRENCLIP_UPDATE_FEED` (URL or file path) replaces it. Contents: `{ "version", "security", "url", "size", "sha256", "signature", "notes", "page", "published" }` (UTC time, added by `tools/Publish-Release.ps1`),
`url` may be a local path if the description is local.
**Beta updates:** whoever turns on “Get beta updates” (`updates.beta`) is also asked the file `latest.json` in the branch `beta` (`kBetaFeed`, for testing
`WRENCLIP_UPDATE_FEED_BETA`). The newer of the two versions counts. A beta is a pre-release on GitHub; the address of the finished version (`releases/latest`)
leaves those out, so nobody else gets one. After switching it off, an installed beta stays until a newer finished version is out.
**Security update:** `security` names the newest version that closes a vulnerability (in WrenClip or something built in such as FFmpeg). Anyone who has an
older one gets the update as a security update, even if a normal version has appeared since. To do this, write the
version into the file `SECURITY_UPDATE` before building and leave it there; empty = none yet.
Signature: ECDSA P-256, SHA-256, IEEE P1363 format, Base64, over the UTF-8 text `WrenClip\n<version>\n<size>\n<sha256 lowercase>`.
The UI contains the public key (`UpdateKey.cs`). Without a valid signature nothing is started.

## Publishing a release
1. Raise the number in `VERSION`, describe it in `CHANGES.json` (German and English), run `node tools/badges.mjs`.
2. Commit, run `Build WrenClip.cmd` (needs Inno Setup and the secret signing key), push.
3. Run `tools/Publish-Release.ps1`. It checks that build, version, signature and source belong together, collects the source
   code of FFmpeg, x264 and the other libraries that are built in, and publishes everything with the
   [GitHub CLI](https://cli.github.com). `-PrepareOnly` stops before publishing.

**Beta first:** the same steps, but without `node tools/badges.mjs` (the README keeps naming the finished version) and with
`tools/Publish-Release.ps1 -Beta`. If it proves itself, `tools/Publish-Release.ps1 -Promote` turns exactly this release into the finished version for
everybody, nothing is built again; then run `node tools/badges.mjs`, commit and push. If it does not, raise the number and publish the next beta.
Every release, beta or not, also updates the branch `beta`, which only holds `latest.json`.

The release must contain `WrenClip-Setup-<version>.exe`, `WrenClip-Update.exe` and `latest.json` under exactly these names. As soon
as it is published, every installed WrenClip finds it, and the download links in the README (`tools/badges.mjs`) work.

`WrenClip-Update.exe` is the same file as the setup. Only the updater fetches it (address in `latest.json`), so that updates
do not count as downloads. The badge in the README adds up the setup and the ZIP without installer over all releases;
`.github/workflows/downloads.yml` redraws it every three hours in the branch `badges`. Up to 0.6.16, the updater still
fetched the setup, which was still called `WrenClip-Setup.exe`. To check a published file, compare the `digest` in the GitHub API instead of downloading it.

## Installation
- **WrenClip:** the UI downloads to `%LOCALAPPDATA%\WrenClip\updates`, checks size, SHA-256 and signature, holds the file open against
  replacement, starts it with `--update --lang de|en` and exits. The setup closes WrenClip cleanly and restarts it.
  Nothing is installed during a recording.
- **PawnIO:** check SHA-256, then run `<program>\sensor\wrenclip-sensor.exe --update-driver "<PawnIO_setup.exe>"` with admin rights.
  The helper program copies into its protected folder and checks signature, publisher and version there itself.
- **Modules:** check the ZIP, extract `AMDFamily17.bin` and `IntelMSR.bin` into an empty folder, then
  `wrenclip-sensor.exe --update-modules "<folder>" <version>`. If the service then delivers no values, the old modules are restored.
- Exit codes as during setup (0 ok, 3010 restart required, 10–14), plus 15 = invalid signature, 16 = not newer.

## When an installation or update fails

Everything is in `%LOCALAPPDATA%\WrenClip\logs`, always in English and without the Windows user name. The error page has a
“Show log” button. If that folder is not writable, the logs are in `%TEMP%\WrenClip-Setup-Logs`.

| File | Contents |
|---|---|
| `updates.log` | search for updates (recorder) |
| `update-install.log` | download, checksum, signature, start of the setup, driver and module updates (UI, also with the debug log switched off) |
| `setup_<date>.log` | one installation or update: system, choices, closing WrenClip, file list before and after, shortcuts and services, exit codes, exceptions, programs that lock files, plus the complete log of the invisible Inno installer (`INNO`) |
| `uninstall_<date>.log` | the same for uninstalling; the files stay after uninstalling |

The last ten `setup` and `uninstall` logs are kept. An entry “Setup started” in `update-install.log` without a matching
`setup_<date>.log` means that Windows or an antivirus stopped the setup before its first line.

Before changing anything, the setup checks whether all files can be replaced, and copies the installed version to
`<program>.setup-backup`. If copying the new files fails, it puts the previous version back and starts it again.
