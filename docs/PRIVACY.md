---
title: Privacy Policy
---

# Privacy policy for WrenClip

Last updated: December 30, 2026

WrenClip is an open-source program for Windows that runs entirely on your PC. This
policy describes which data WrenClip processes, where it is stored and when it leaves
your PC.

## In short

- WrenClip collects no data about you and sends nothing to the developer. There are no
  analytics, advertising or telemetry features.
- Recordings, screenshots, settings and logs stay on your PC unless you upload something yourself.
- WrenClip only goes online in three cases, always directly from your PC:
  - **Update check:** once a day it asks GitHub about new versions of WrenClip. If you have set up the CPU
    temperature, it also asks GitHub and the vulnerability database NVD about its driver. You can turn it off.
  - **YouTube upload:** only if you set it up, through your own Google Cloud project.
  - **Your own uploaders:** only if you add one, and only to the address you entered.
- If Discord is running on your PC, WrenClip tells it which game you are clipping, and Discord shows that in your profile. You can turn it off.

## Data on your PC

WrenClip captures screen and audio (system audio, optionally microphone) while a recording
or Replay is running. This and other data is stored only locally:

| Data | Location |
|---|---|
| Recordings and clips | `Videos\WrenClip` (can be changed in the settings) |
| Screenshots and GIFs | `Pictures\WrenClip` |
| Settings, clip names, tags, favorites, edit drafts, upload queue | `%APPDATA%\WrenClip\wrenclip.db`, backups in `%LOCALAPPDATA%\WrenClip\backup` and in the clip folder under `Databases` |
| Logs, including those of the installer and uninstaller (they stay after uninstalling) | `%LOCALAPPDATA%\WrenClip\logs` |
| Performance recording, only if you start one: load, hardware and a few settings, no names of clips, folders or programs | your Downloads folder |
| Replay file | `%LOCALAPPDATA%\WrenClip\replay` (deleted on exit) |
| YouTube credentials (refresh token, client secret) | Windows Credential Manager, encrypted with your Windows account |
| Your own uploaders | in `wrenclip.db`: the name in plain text, everything else (address, keys) encrypted with your Windows account |
| The last 200 uploads through your own uploaders (file name, uploader, link, deletion link) | in `wrenclip.db` |

## Update check

WrenClip checks two minutes after startup and then once a day whether there is a new version of WrenClip. If the
service for the CPU temperature is set up, it also checks for new versions and known vulnerabilities of its driver (PawnIO).

- **Connections:** `github.com` and the download servers of GitHub (`*.githubusercontent.com`) for WrenClip. For the
  driver also `api.github.com` and `services.nvd.nist.gov` (National Vulnerability Database of the US agency NIST);
  without the service for the CPU temperature, these two are not contacted. One exception: if your version of WrenClip
  is not the newest one, the public list of all versions is fetched once from `api.github.com`, to show when yours came out.
- **Data transmitted:** only the query itself, with the fixed identifier `update-check`. Your installed
  versions are compared on your PC and not sent. As with any internet connection, the servers see
  your IP address.
- **Downloads:** an update is only downloaded from GitHub after you click it.
- **Turning it off:** under Settings → Updates, separately for normal updates and for security updates.

What GitHub does with these requests is governed by the
[GitHub Privacy Statement](https://docs.github.com/site-policy/privacy-policies/github-privacy-statement).

## Discord status

If the Discord program is running on the same PC, WrenClip hands it a short status over a local connection. WrenClip
itself does not contact a server for this. Discord then shows the status to the people who can see your profile.

- **When:** only while Replay or a recording is running and captures a game from WrenClip's own game list or a whole
  screen. While it waits for a game, WrenClip shows nothing there.
- **Data handed over:** the name of the game or "Screen recording" for a screen without one, whether it is being clipped or recorded, the time since when, the process
  number, the address of the game's picture on Discord's own server (Discord loads it, WrenClip does not), and a button
  that leads to the WrenClip page on GitHub. Never the name of another program, a window, a file or a clip.
- **Data received:** Discord answers with your Discord name. WrenClip neither uses, stores nor logs it.
- **Turning it off:** under Settings → App behavior → “Show what you are clipping in your profile”.

What Discord does with the status is governed by the [Discord Privacy Policy](https://discord.com/privacy).

## Your own uploaders

You can add your own upload services for screenshots and other files, or import them from ShareX.
WrenClip then sends the file, its name and the details you entered (for example a key) to the
address you entered, either when you upload something or automatically after a screenshot if you turned that on.
What happens to the files there is up to the operator of that service.

## Google and YouTube data

These sections only concern you if you set up YouTube upload.

- **Permission:** Through Google OAuth 2.0, WrenClip requests only the permission
  `https://www.googleapis.com/auth/youtube.upload` and uses it only to upload your recordings to
  your YouTube channel. WrenClip does not read, change or delete any videos, channel or
  account data.
- **Data transmitted:** the video file and the details from your settings (title,
  description, tags, visibility, category).
- **Connections:** only to Google – `accounts.google.com` (sign-in in the browser),
  `oauth2.googleapis.com` (sign-in and revocation) and `www.googleapis.com` (upload).
- **Sign-in:** You sign in to Google directly in your browser; WrenClip never receives your
  Google password. Access tokens are only held in memory (valid for about one hour), the
  refresh token encrypted in Windows Credential Manager.
- **No sharing:** This data is neither sent to the developer or third parties,
  sold nor used for advertising. WrenClip's use of data it receives through Google APIs
  adheres to the [Google API Services User Data Policy](https://developers.google.com/terms/api-services-user-data-policy),
  including the Limited Use requirements.

WrenClip uses YouTube API Services. By uploading, the
[YouTube Terms of Service](https://www.youtube.com/t/terms) and the
[Google Privacy Policy](https://policies.google.com/privacy) apply. What Google does with
uploaded videos and details is governed by these terms; WrenClip has
no influence on it.

## Revoking access and deleting data

- **Revoke YouTube access:** in WrenClip under Settings → YouTube → **Disconnect** (revokes
  the token at Google and deletes it locally) or at any time at
  <https://myaccount.google.com/permissions>.
- **Delete local data:** quit WrenClip and delete the folders listed above as well as the entries
  `WrenClip/YouTube/…` in Windows Credential Manager. To remove the
  program, first turn off “Start with Windows” and then delete the program folder.

## Contact

WrenClip is made by flomkk. For questions about this policy, please [open an issue](https://github.com/flomkk/WrenClip/issues). Issues are
public, so please don't write anything personal there.

## Changes

Changes to this policy are published on this page; the date given
above is authoritative.
