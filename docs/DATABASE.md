# Database

Since 0.6.0, everything WrenClip remembers is in an SQLite database: `%APPDATA%\WrenClip\wrenclip.db`. The recorder and
the UI use it together. SQLite comes from Windows (`winsqlite3.dll`), nothing is shipped with it. Videos, images,
filmstrips, waveforms, logs and the Replay buffer remain files, and YouTube credentials are still in
Windows Credential Manager. The only exception is `debug.json` next to it: the switch for the “Debug” and “Testing” pages,
meant to be changed by hand.

## Tables (`PRAGMA user_version` = 3)

| Table | Contents |
|---|---|
| `key_values` | one value per row, always JSON. `settings.<section>.<name>` are the settings. Also `player`, `annotation` (image editor), `lastRegion`, `updates`, `uploads` (YouTube queue), `uploadHistory`, `postprocess`, `uploaders` (encrypted with DPAPI), `gameList` (the newest game list from GitHub), `databaseId`, `setup` (only after a new installation, until the setup of the first start is finished) |
| `contents` | one entry per clip: fixed key, path, file ID, size, modification time, own name, favorite. `saved` is set if the clip counts toward the storage limit, `edited_at` if it comes from the editor (newly exported or overwritten). `game_id` is the game: missing = never looked, empty = no game. `game_program` is the program it was recognized by, `game_fixed` = 1 if you chose the game yourself |
| `games` | games that occur in the clips: name, last known program file, icon (PNG as Base64). See [GAMES.md](GAMES.md) |
| `game_programs` | what you decided for a program (`folder/game.exe`): its game, empty = not a game |
| `tags`, `content_tags` | your own tags and their assignment |
| `edits` | edit drafts, keyed by size and modification time of the video file. Only for crashes: leaving the editor without exporting discards the draft. `Exported` in the draft: this state has already been exported, and the clip opens unedited again |
| `deleted_contents` | details of clips in the Recycle Bin, for 365 days. If the file comes back, it gets its name, tags and favorite again |

`created_at`, `edited_at`, `changed_at` and `deleted_at` are Unix milliseconds, `modified` and `saved` FILETIME (UTC).

## Rules
- Only the recorder creates, extends, backs up and repairs the database (`src/util/DataStore.cpp`). The UI triggers
  this with `WrenClipEncoder.exe --migrate` if it starts before the recorder. New tables or columns: increase `kVersion` and add a step
  in `Upgrade()`, never change existing steps.
- A clip is recognized by its file ID (`settings/ClipLibrary.cs`). Renaming and moving it in Explorer changes nothing
  about that; if moved to another drive, name, size and modification time count.
- Simple statements only: older Windows 10 knows neither UPSERT nor JSON functions.
- The UI reports saved settings to the recorder immediately. Both notice other changes through `PRAGMA data_version`.

## Backups
On exit and at the latest every 24 hours, two verified copies are made: `%LOCALAPPDATA%\WrenClip\backup\wrenclip.db`
(the previous state is kept as `wrenclip-previous.db`) and `<clip folder>\Databases\wrenclip.db`.

The database is checked at startup. If it is damaged, it is kept as `wrenclip.damaged-….db`, and the newest
usable copy takes its place. The same if it is missing altogether. If it is only locked, nothing is replaced: the recorder runs with
default values and tries again every five seconds.

## Migration from 0.5.5 and older
On the first start, `config.json`, `uploaders.json`, `clips.json`, `favorites.json`, `tags.json`, `names.json`, `player.json`,
`annotation.json`, `last-region.json`, `updates.json`, `uploads.json`, `uploads-custom.json`, `postprocess.json` and `edits\` move into the
database, all or nothing. Afterwards the old files are kept unchanged in `%LOCALAPPDATA%\WrenClip\before-database`.

Test: `WrenClipEncoder.exe --test-database`
