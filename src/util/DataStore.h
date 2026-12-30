// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <filesystem>
#include <nlohmann/json_fwd.hpp>
#include <string>
#include <vector>

#include "util/Database.h"

// Everything WrenClip remembers is in one database: %APPDATA%\WrenClip\wrenclip.db. UI and recorder use
// it together. Videos, images, film strips, waveforms, logs and the Replay buffer remain files.
//
//   key_values        settings as "settings.<section>.<name>", plus player, image editor, uploader, queues, update state.
//                     The value is always JSON.
//   contents          one entry per clip: fixed key, file including file ID, custom name, favorite
//   tags, content_tags
//   games, game_programs   recognized games, and what the user decided for a program (docs\GAMES.md)
//   edits             edit drafts by size and modification time of the file
//   deleted_contents  what belongs to a clip in the Recycle Bin, in case it comes back
//
// Layout in docs\DATABASE.md. PRAGMA user_version states the version; extensions come as a further step in Upgrade().
namespace wrenclip::datastore {

inline constexpr int kVersion = 3;

// Row in key_values while the setup of the first start is not finished; the UI removes it (MainWindow.Setup.cs)
inline constexpr char kSetup[] = "setup";

struct Places {
  std::filesystem::path database;   // …\wrenclip.db
  std::filesystem::path roaming;    // config.json and uploaders.json were here
  std::filesystem::path local;      // the rest was here
  std::filesystem::path videos;     // default folder for clips
  std::filesystem::path LocalBackup() const { return local / L"backup" / L"wrenclip.db"; }
};

Places UserPlaces();

enum class Result { Ok, Failed };

// Afterwards the database is there, undamaged and up to date. On the first run takes over the JSON files of earlier
// versions (all or nothing, may be repeated after a crash) and moves them to local\before-database.
// A damaged or vanished database is restored from the newest backup. notes: lines for the log (English).
Result Prepare(const Places& places, std::vector<std::string>& notes) noexcept;

// Copy on the system drive and one next to the clips (<clip folder>\Databases). Never throws.
void Backup(db::Database& db, const Places& places, const std::filesystem::path& clipFolder) noexcept;

// settings as one JSON object as formerly in config.json
nlohmann::json ReadSettings(db::Database& db);
// only writes changed values; what is missing in settings stays
void WriteSettings(db::Database& db, const nlohmann::json& settings);

} // namespace wrenclip::datastore
