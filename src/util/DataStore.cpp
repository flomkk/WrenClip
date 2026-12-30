// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "util/DataStore.h"

#include <windows.h>

#include <algorithm>
#include <ctime>
#include <format>
#include <fstream>
#include <map>
#include <nlohmann/json.hpp>
#include <optional>
#include <regex>

#include "config/Config.h"
#include "util/FileIdentity.h"
#include "util/Log.h"
#include "util/Paths.h"
#include "util/Strings.h"

namespace wrenclip::datastore {

namespace fs = std::filesystem;
using nlohmann::json;

namespace {

constexpr char kSettings[] = "settings.";

// Step 1. Times: created_at and deleted_at in Unix milliseconds, modified and saved as FILETIME (UTC).
constexpr char kSchema1[] = R"(
CREATE TABLE key_values(
  key   TEXT NOT NULL PRIMARY KEY,
  value TEXT NOT NULL
);
CREATE TABLE contents(
  local_content_id TEXT NOT NULL PRIMARY KEY,
  created_at       INTEGER NOT NULL,
  path             TEXT NOT NULL,
  file_name        TEXT NOT NULL,
  file_id          TEXT,
  size             INTEGER NOT NULL DEFAULT 0,
  modified         INTEGER NOT NULL DEFAULT 0,
  saved            INTEGER,
  title            TEXT,
  is_favorite      INTEGER NOT NULL DEFAULT 0
);
CREATE INDEX content_created_at ON contents(created_at);
CREATE INDEX content_file_id ON contents(file_id);
CREATE INDEX content_favorites ON contents(is_favorite) WHERE is_favorite = 1;
CREATE TABLE tags(
  tag_id TEXT NOT NULL PRIMARY KEY,
  name   TEXT NOT NULL,
  color  TEXT NOT NULL
);
CREATE TABLE content_tags(
  local_content_id TEXT NOT NULL REFERENCES contents(local_content_id) ON DELETE CASCADE,
  tag_id           TEXT NOT NULL REFERENCES tags(tag_id) ON DELETE CASCADE,
  PRIMARY KEY(local_content_id, tag_id)
);
CREATE INDEX content_tags_tag ON content_tags(tag_id);
CREATE TABLE edits(
  size       INTEGER NOT NULL,
  modified   INTEGER NOT NULL,
  changed_at INTEGER NOT NULL,
  data       TEXT NOT NULL,
  PRIMARY KEY(size, modified)
);
CREATE TABLE deleted_contents(
  local_content_id TEXT NOT NULL PRIMARY KEY,
  deleted_at       INTEGER NOT NULL,
  file_name        TEXT NOT NULL,
  size             INTEGER NOT NULL,
  modified         INTEGER NOT NULL,
  data             TEXT NOT NULL
);
CREATE INDEX deleted_contents_deleted_at ON deleted_contents(deleted_at);
)";

// Step 3. contents.game_id: NULL = never looked, empty = no game. source: list, steam, launcher, detected or user.
// icon is a PNG in Base64. game_programs: "folder/game.exe" and the game chosen by the user, empty = not a game.
constexpr char kSchema3[] = R"(
ALTER TABLE contents ADD COLUMN game_id TEXT;
ALTER TABLE contents ADD COLUMN game_program TEXT;
ALTER TABLE contents ADD COLUMN game_fixed INTEGER NOT NULL DEFAULT 0;
CREATE INDEX content_game ON contents(game_id);
CREATE TABLE games(
  game_id     TEXT NOT NULL PRIMARY KEY,
  name        TEXT NOT NULL,
  program     TEXT,
  icon        TEXT,
  first_seen  INTEGER NOT NULL
);
CREATE TABLE game_programs(
  program TEXT NOT NULL PRIMARY KEY,
  game_id TEXT NOT NULL
);
)";

int64_t UnixMs(int64_t fileTime) { return (fileTime - 116444736000000000) / 10000; }

bool Exists(const fs::path& p) noexcept {
  std::error_code ec;
  return !p.empty() && fs::exists(p, ec);
}

// Content of an old file. nullopt: doesn't exist. Locked: wait briefly, then throw (the next start tries again).
std::optional<std::string> ReadOld(const fs::path& file) {
  for (int attempt = 0;; ++attempt) {
    if (!Exists(file)) return {};
    std::ifstream in(file, std::ios::binary);
    std::string text((std::istreambuf_iterator<char>(in)), {});
    if (in.is_open() && !in.bad()) {
      if (text.starts_with("\xEF\xBB\xBF")) text.erase(0, 3);
      return text;
    }
    if (attempt == 20) throw std::runtime_error(WideToUtf8(file.filename().wstring()) + " could not be read");
    Sleep(100);
  }
}

// --- takeover of the JSON files ----------------------------------------------------------------------

class Import {
 public:
  Import(db::Database& db, const Places& places, std::vector<std::string>& notes) : db_(db), places_(places), notes_(notes) {}

  // Returns the files taken over; the unreadable ones too, they are kept as a backup
  std::vector<fs::path> Run() {
    if (const auto j = Read(places_.roaming / L"config.json"); j && j->is_object()) {
      WriteSettings(db_, *j);
      try {
        if (const Config cfg = Config::Parse(j->dump()); !cfg.output.folder.empty()) folder_ = cfg.OutputFolder();
      } catch (const std::exception&) {
      }
    }
    if (folder_.empty()) folder_ = places_.videos;
    Value(places_.roaming / L"uploaders.json", "uploaders");
    Value(places_.local / L"player.json", "player");
    Value(places_.local / L"annotation.json", "annotation");
    Value(places_.local / L"last-region.json", "lastRegion");
    Value(places_.local / L"updates.json", "updates");
    Value(places_.local / L"uploads.json", "uploads");
    Value(places_.local / L"uploads-custom.json", "uploadHistory");
    Value(places_.local / L"postprocess.json", "postprocess");
    Clips();
    Favorites();
    Tags();
    Names();
    WriteContents();
    Edits();
    return files_;
  }

 private:
  struct Content {
    fs::path path;
    std::string id;
    uint64_t size = 0;
    int64_t modified = 0, saved = 0;
    std::string title;
    bool favorite = false;
    std::vector<std::string> tags;
  };
  struct Deleted {
    std::string name;
    int64_t size = 0, modified = 0, deleted = 0;
    json data;
  };

  std::optional<json> Read(const fs::path& file) {
    const auto text = ReadOld(file);
    if (!text) return {};
    files_.push_back(file);
    json j = json::parse(*text, nullptr, /*allow_exceptions=*/false, /*ignore_comments=*/true);
    if (!j.is_discarded()) return j;
    notes_.push_back(std::format("Database: {} is damaged and was not taken over, the file is kept", WideToUtf8(file.filename().wstring())));
    return {};
  }

  void Value(const fs::path& file, const char* key) {
    if (const auto j = Read(file)) db_.Set(key, j->dump(-1, ' ', false, json::error_handler_t::replace));
  }

  // Until now a name belonged to every file called that. It is searched in the clip folder, then in the default folder.
  Content& ByName(const std::string& name) {
    const std::wstring wide = Utf8ToWide(name);
    const std::wstring key = LowerText(wide);
    if (const auto it = byName_.find(key); it != byName_.end()) return contents_[it->second];
    Content c;
    c.path = folder_ / wide;
    if (!Exists(c.path) && Exists(places_.videos / wide)) c.path = places_.videos / wide;
    return Add(key, std::move(c));
  }

  Content& Add(const std::wstring& key, Content c) {
    if (const auto id = IdentityOf(c.path)) {
      if (c.id.empty()) c.id = id->id;
      if (!c.size) c.size = id->size, c.modified = id->modified;
    }
    contents_.push_back(std::move(c));
    byName_[key] = contents_.size() - 1;
    return contents_.back();
  }

  void Clips() {
    const auto j = Read(places_.local / L"clips.json");
    if (!j || !j->is_object() || !j->contains("clips") || !(*j)["clips"].is_array()) return;
    for (const json& e : (*j)["clips"]) {
      try {
        Content c;
        c.id = e.at("id").get<std::string>();
        c.path = Utf8ToWide(e.at("file").get<std::string>());
        c.size = e.at("size").get<uint64_t>();
        c.modified = e.at("modified").get<int64_t>();
        c.saved = e.at("saved").get<int64_t>();
        // Renamed in Explorer: the file ID tells what the clip is called now, because favorite and tags are stored under this name
        if (!Exists(c.path)) c.path = Renamed(c).value_or(c.path);
        const std::wstring key = LowerText(c.path.filename().wstring());
        if (byName_.contains(key)) contents_.push_back(std::move(c));
        else Add(key, std::move(c));
      } catch (const json::exception&) {
        notes_.push_back("Database: one damaged entry in clips.json skipped");
      }
    }
  }

  std::optional<fs::path> Renamed(const Content& c) {
    if (c.id.empty()) return {};
    if (!scanned_) {
      scanned_ = true;
      std::error_code ec;
      for (fs::directory_iterator it(folder_, fs::directory_options::skip_permission_denied, ec), end; !ec && it != end; it.increment(ec))
        if (const auto id = IdentityOf(it->path()); id && !id->id.empty()) ids_[id->id] = {it->path(), id->size};
    }
    const auto it = ids_.find(c.id);
    if (it == ids_.end() || it->second.second != c.size) return {};
    return it->second.first;
  }

  void Favorites() {
    const fs::path file = places_.local / L"favorites.json";
    const auto text = ReadOld(file);
    if (!text) return;
    files_.push_back(file);
    const json j = json::parse(*text, nullptr, false);
    if (j.is_array()) {
      for (const json& name : j)
        if (name.is_string()) ByName(name.get<std::string>()).favorite = true;
      return;
    }
    // what may be deleted depends on the list: better one favorite too many than one that gets deleted
    int found = 0;
    const std::regex name(R"re("((?:[^"\\]|\\.)+\.(?:mp4|mkv))")re", std::regex::icase);
    for (std::sregex_iterator it(text->begin(), text->end(), name), end; it != end; ++it)
      if (const json s = json::parse(it->str(), nullptr, false); s.is_string()) ByName(s.get<std::string>()).favorite = true, ++found;
    notes_.push_back(std::format("Database: favorites.json is damaged, {} favorites recovered", found));
  }

  void Tags() {
    const auto j = Read(places_.local / L"tags.json");
    if (!j || !j->is_object()) return;
    std::map<std::string, bool> known;
    if (j->contains("tags") && (*j)["tags"].is_array())
      for (const json& t : (*j)["tags"]) {
        if (!t.is_object()) continue;
        const std::string id = Text(t, "id"), name = Text(t, "name");
        if (id.empty() || name.empty() || known[id]) continue;
        known[id] = true;
        db::Statement(db_.Raw(), "INSERT INTO tags(tag_id, name, color) VALUES(?, ?, ?)").Bind(id).Bind(name).Bind(Text(t, "color")).Run();
      }
    const auto ids = [&](const json& list) {
      std::vector<std::string> out;
      if (list.is_array())
        for (const json& id : list)
          if (id.is_string() && known[id.get<std::string>()] && std::find(out.begin(), out.end(), id.get<std::string>()) == out.end())
            out.push_back(id.get<std::string>());
      return out;
    };
    if (j->contains("files") && (*j)["files"].is_object())
      for (const auto& [name, list] : (*j)["files"].items())
        if (auto tags = ids(list); !tags.empty()) ByName(name).tags = std::move(tags);
    ForDeleted(*j, [&](const json& e, json& data) {
      const auto tags = ids(e.value("tags", json::array()));
      if (!tags.empty()) data["tags"] = tags;
    });
  }

  void Names() {
    const auto j = Read(places_.local / L"names.json");
    if (!j || !j->is_object()) return;
    if (j->contains("files") && (*j)["files"].is_object())
      for (const auto& [name, title] : (*j)["files"].items())
        if (title.is_string() && !title.get<std::string>().empty()) ByName(name).title = title.get<std::string>();
    ForDeleted(*j, [&](const json& e, json& data) {
      if (const std::string title = Text(e, "title"); !title.empty()) data["title"] = title;
    });
  }

  static std::string Text(const json& j, const char* key) {
    const auto it = j.find(key);
    return it != j.end() && it->is_string() ? it->get<std::string>() : std::string();
  }

  // "2026-12-22T20:48:11.1234567Z" → FILETIME
  static int64_t Time(const std::string& s) {
    SYSTEMTIME t{};
    if (sscanf_s(s.c_str(), "%hu-%hu-%huT%hu:%hu:%hu", &t.wYear, &t.wMonth, &t.wDay, &t.wHour, &t.wMinute, &t.wSecond) != 6) return 0;
    FILETIME ft;
    if (!SystemTimeToFileTime(&t, &ft)) return 0;
    int64_t ticks = static_cast<int64_t>((static_cast<uint64_t>(ft.dwHighDateTime) << 32) | ft.dwLowDateTime);
    if (const size_t dot = s.find('.'); dot != std::string::npos) {
      int64_t part = 0, scale = 10'000'000;
      for (size_t i = dot + 1; i < s.size() && isdigit(static_cast<unsigned char>(s[i])) && scale > 1; ++i) scale /= 10, part += (s[i] - '0') * scale;
      ticks += part;
    }
    return ticks;
  }

  // names and tags kept separate lists about the same deleted clip
  template <class Fn>
  void ForDeleted(const json& root, Fn&& fill) {
    if (!root.contains("deleted") || !root["deleted"].is_array()) return;
    for (const json& e : root["deleted"]) {
      if (!e.is_object() || !e.contains("size") || !e["size"].is_number()) continue;
      Deleted d{Text(e, "name"), e["size"].get<int64_t>(), Time(Text(e, "modified")), Time(Text(e, "deleted")), json::object()};
      if (d.name.empty()) continue;
      auto it = std::find_if(deleted_.begin(), deleted_.end(), [&](const Deleted& x) { return x.name == d.name && x.size == d.size && x.modified == d.modified; });
      if (it == deleted_.end()) it = deleted_.insert(deleted_.end(), std::move(d));
      fill(e, it->data);
    }
  }

  void WriteContents() {
    db::Statement insert(db_.Raw(), "INSERT INTO contents(local_content_id, created_at, path, file_name, file_id, size, modified, saved, title, is_favorite) "
                                    "VALUES(?, ?, ?, ?, ?, ?, ?, ?, ?, ?)");
    db::Statement tag(db_.Raw(), "INSERT INTO content_tags(local_content_id, tag_id) VALUES(?, ?)");
    for (const Content& c : contents_) {
      const std::string key = NewGuid();
      insert.Bind(key).Bind(UnixMs(c.saved ? c.saved : c.modified ? c.modified : NowTicks())).Bind(WideToUtf8(c.path.wstring()))
          .Bind(WideToUtf8(c.path.filename().wstring())).BindTextOrNull(c.id).Bind(static_cast<int64_t>(c.size)).Bind(c.modified);
      if (c.saved) insert.Bind(c.saved);
      else insert.BindNull();
      insert.BindTextOrNull(c.title).Bind(static_cast<int64_t>(c.favorite)).Run();
      for (const std::string& id : c.tags) tag.Bind(key).Bind(id).Run();
    }
    db::Statement gone(db_.Raw(), "INSERT INTO deleted_contents(local_content_id, deleted_at, file_name, size, modified, data) VALUES(?, ?, ?, ?, ?, ?)");
    for (const Deleted& d : deleted_)
      if (!d.data.empty()) gone.Bind(NewGuid()).Bind(UnixMs(d.deleted ? d.deleted : NowTicks())).Bind(d.name).Bind(d.size).Bind(d.modified).Bind(d.data.dump()).Run();
    notes_.push_back(std::format("Database: {} clips with name, tags or favorite taken over", contents_.size()));
  }

  void Edits() {
    std::error_code ec;
    int count = 0;
    static const std::wregex name(LR"((\d+)-(\d+)\.json)");
    std::vector<fs::path> drafts;
    for (fs::directory_iterator it(places_.local / L"edits", ec), end; !ec && it != end; it.increment(ec)) drafts.push_back(it->path());
    for (const fs::path& file : drafts) {
      std::wsmatch m;
      const std::wstring text = file.filename().wstring();
      if (!std::regex_match(text, m, name) || m[1].length() > 18 || m[2].length() > 19) continue;  // e.g. working files of an export
      const auto data = ReadOld(file);
      if (!data) continue;
      files_.push_back(file);
      const auto time = IdentityOf(file);
      // Take an unreadable one along too: it keeps protecting the clip from automatic deletion
      db::Statement(db_.Raw(), "INSERT OR REPLACE INTO edits(size, modified, changed_at, data) VALUES(?, ?, ?, ?)")
          .Bind(std::stoll(m[1].str())).Bind(std::stoll(m[2].str()) - kFileTimeToNetTicks).Bind(UnixMs(time ? time->modified : NowTicks())).Bind(*data).Run();
      ++count;
    }
    if (count) notes_.push_back(std::format("Database: {} edit drafts taken over", count));
  }

  db::Database& db_;
  const Places& places_;
  std::vector<std::string>& notes_;
  std::vector<fs::path> files_;
  fs::path folder_;
  std::vector<Content> contents_;
  std::map<std::wstring, size_t> byName_;
  std::vector<Deleted> deleted_;
  bool scanned_ = false;
  std::map<std::string, std::pair<fs::path, uint64_t>> ids_;
};

// Out of the way, but not deleted. If that fails, the file doesn't get in the way anymore: it is never read again.
void PutAside(const std::vector<fs::path>& files, const Places& places, std::vector<std::string>& notes) {
  if (files.empty()) return;
  const fs::path to = places.local / L"before-database";
  std::error_code ec;
  fs::create_directories(to / L"edits", ec);
  size_t moved = 0;
  for (const fs::path& f : files) {
    const fs::path target = (f.parent_path().filename() == L"edits" ? to / L"edits" : to) / f.filename();
    if (MoveFileExW(f.c_str(), target.c_str(), MOVEFILE_REPLACE_EXISTING | MOVEFILE_COPY_ALLOWED)) ++moved;
  }
  notes.push_back(std::format("Database: {} of {} old files moved to before-database", moved, files.size()));
}

std::vector<fs::path> OldFiles(const Places& places) {
  std::vector<fs::path> out{places.roaming / L"config.json", places.roaming / L"uploaders.json"};
  for (const wchar_t* name : {L"player.json", L"annotation.json", L"last-region.json", L"updates.json", L"uploads.json", L"uploads-custom.json",
                              L"postprocess.json", L"clips.json", L"favorites.json", L"tags.json", L"names.json"})
    out.push_back(places.local / name);
  return out;
}

// taken-over files that are still in their old place
void TidyOld(const Places& places, std::vector<std::string>& notes) {
  std::vector<fs::path> left;
  for (const fs::path& f : OldFiles(places))
    if (Exists(f) && !Exists(places.local / L"before-database" / f.filename())) left.push_back(f);
  PutAside(left, places, notes);
}

// --- damaged or vanished ----------------------------------------------------------------------

struct State {
  bool exists = false, damaged = false;
  int64_t version = 0;
};

// Throws if the file is there but can't be opened right now (locked, no access): then nothing is replaced
State Look(const fs::path& file) {
  State s;
  if (!Exists(file)) return s;
  s.exists = true;
  try {
    db::Database db(file);
    s.version = db.Number("PRAGMA user_version");
    s.damaged = !db.Healthy();
  } catch (const db::Error& e) {
    if (!e.Damaged()) throw;
    s.damaged = true;
  }
  return s;
}

std::string Stamp() {
  SYSTEMTIME t;
  GetLocalTime(&t);
  return std::format("{:04}{:02}{:02}-{:02}{:02}{:02}", t.wYear, t.wMonth, t.wDay, t.wHour, t.wMinute, t.wSecond);
}

void SetAside(const fs::path& database, std::vector<std::string>& notes) {
  const std::wstring stamp = Utf8ToWide(Stamp());
  for (const wchar_t* tail : {L"", L"-wal", L"-shm"}) {
    fs::path from = database, to = database.parent_path() / (L"wrenclip.damaged-" + stamp + L".db" + tail);
    from += tail;
    if (Exists(from) && !MoveFileExW(from.c_str(), to.c_str(), MOVEFILE_WRITE_THROUGH))
      throw std::runtime_error("damaged database cannot be moved: " + LastErrorMessage());
  }
  notes.push_back("Database: damaged file kept as wrenclip.damaged-" + WideToUtf8(stamp) + ".db");
}

// identifier of a database; empty if the file is missing or unreadable
std::optional<std::string> IdOf(const fs::path& file) {
  if (!Exists(file)) return {};
  try {
    db::Database db(file);
    return db.Get("databaseId");
  } catch (const std::exception&) {
    return {};
  }
}

// the newest usable backup into the database's place
bool Restore(const Places& places, std::vector<std::string>& notes) {
  fs::path previous = places.LocalBackup();
  previous.replace_filename(L"wrenclip-previous.db");
  std::vector<fs::path> candidates{places.LocalBackup(), places.videos / L"Databases" / L"wrenclip.db", previous};
  std::erase_if(candidates, [](const fs::path& p) { return !Exists(p); });
  std::stable_sort(candidates.begin(), candidates.end(), [](const fs::path& a, const fs::path& b) {
    std::error_code ec;
    return fs::last_write_time(a, ec) > fs::last_write_time(b, ec);
  });
  for (const fs::path& from : candidates) {
    fs::path part = places.database;
    part += L".restore";
    std::error_code ec;
    if (!fs::copy_file(from, part, fs::copy_options::overwrite_existing, ec)) continue;
    bool good = false;
    try {
      const State s = Look(part);
      good = !s.damaged && s.version >= 1;
    } catch (const std::exception&) {
    }
    for (const wchar_t* tail : {L"-wal", L"-shm"}) {
      fs::path side = part;
      side += tail;
      fs::remove(side, ec);
    }
    if (good && MoveFileExW(part.c_str(), places.database.c_str(), MOVEFILE_WRITE_THROUGH)) {
      notes.push_back("Database: restored from " + WideToUtf8(from.wstring()));
      return true;
    }
    fs::remove(part, ec);
  }
  return false;
}

// Nothing from an earlier version: at most the config.json in which the installer notes "start with Windows"
bool IsNewInstallation(const Places& places) {
  const std::vector<fs::path> old = OldFiles(places);
  if (std::any_of(old.begin() + 1, old.end(), Exists)) return false;
  if (!Exists(old.front())) return true;
  const auto text = ReadOld(old.front());
  const json j = text ? json::parse(*text, nullptr, false, true) : json();
  return j.is_object() && j.size() == 1 && j.contains("general") && j["general"].is_object() && j["general"].size() == 1 && j["general"].contains("autostart");
}

void Upgrade(db::Database& db, const Places& places, std::vector<std::string>& notes) {
  std::vector<fs::path> old;
  {
    db::Transaction t(db);
    const int64_t version = db.Number("PRAGMA user_version");  // only now: another process may have been faster
    if (version >= kVersion) return;
    if (version < 1) {
      db.Exec(kSchema1);
      db.Set("databaseId", '"' + NewGuid() + '"');
      if (IsNewInstallation(places)) db.Set(kSetup, "\"open\"");
      old = Import(db, places, notes).Run();
    }
    if (version < 2) db.Exec("ALTER TABLE contents ADD COLUMN edited_at INTEGER");  // last overwritten in the editor, Unix ms
    if (version < 3) db.Exec(kSchema3);
    db.Exec(std::format("PRAGMA user_version = {}", kVersion).c_str());
    t.Commit();
  }
  PutAside(old, places, notes);
}

} // namespace

Places UserPlaces() { return {paths::DatabaseFile(), paths::AppDataDir(), paths::LocalDataDir(), paths::DefaultVideoDir()}; }

Result Prepare(const Places& places, std::vector<std::string>& notes) noexcept {
  try {
    const HANDLE mutex = CreateMutexW(nullptr, FALSE, L"Local\\WrenClip.Database");
    const DWORD wait = mutex ? WaitForSingleObject(mutex, 60'000) : WAIT_FAILED;
    Result result = Result::Failed;
    if (wait == WAIT_OBJECT_0 || wait == WAIT_ABANDONED) {
      try {
        State s = Look(places.database);
        if (s.damaged) {
          SetAside(places.database, notes);
          s = {};
        }
        if (!s.exists || s.version < 1) {
          // Vanished: if there is still data from 0.5.5, it takes precedence, otherwise the backup helps. A config.json alone may also have
          // just been created by the installer.
          const auto old = OldFiles(places);
          if (!s.exists && std::none_of(old.begin() + 1, old.end(), Exists) && Restore(places, notes)) s = Look(places.database);
          fs::create_directories(places.database.parent_path());
        }
        if (s.version >= 1) TidyOld(places, notes);  // after a crash between takeover and cleanup
        if (s.version < kVersion) {
          db::Database db(places.database, db::Database::Mode::Create);
          Upgrade(db, places, notes);
        }
        result = Result::Ok;
      } catch (const std::exception& e) {
        notes.push_back(std::format("Database: not ready: {}", e.what()));
      }
      ReleaseMutex(mutex);
    } else {
      notes.push_back("Database: another WrenClip process is still preparing it");
    }
    if (mutex) CloseHandle(mutex);
    return result;
  } catch (const std::exception&) {
    return Result::Failed;
  }
}

void Backup(db::Database& db, const Places& places, const fs::path& clipFolder) noexcept {
  try {
    if (!db.Healthy()) {
      log::Error("Database is damaged, backups are left as they are");
      return;
    }
    // yesterday's state stays alongside: for errors that are only noticed later
    const fs::path local = places.LocalBackup();
    fs::path previous = local;
    previous.replace_filename(L"wrenclip-previous.db");
    std::error_code ec;
    if (Exists(local)) {
      const auto age = fs::file_time_type::clock::now() - fs::last_write_time(Exists(previous) ? previous : local, ec);
      if (!ec && (!Exists(previous) || age > std::chrono::hours(24))) fs::copy_file(local, previous, fs::copy_options::overwrite_existing, ec);
    }
    db.BackupTo(local);
    log::Debug("Database backed up");
  } catch (const std::exception& e) {
    log::Warn("Database backup: {}", e.what());
  }
  try {
    if (!Exists(clipFolder)) return;
    const fs::path target = clipFolder / L"Databases" / L"wrenclip.db";
    if (const auto other = IdOf(target); other && other != db.Get("databaseId")) {  // e.g. after reinstalling Windows
      const fs::path keep = target.parent_path() / (L"wrenclip-" + Utf8ToWide(Stamp()) + L".db");
      if (!MoveFileExW(target.c_str(), keep.c_str(), 0)) throw std::runtime_error("the copy of another database is in the way");
      log::Info("Database: copy of another database kept as {}", WideToUtf8(keep.filename().wstring()));
    }
    db.BackupTo(target);
  } catch (const std::exception& e) {
    log::Warn("Database backup next to the clips: {}", e.what());
  }
}

// --- settings -------------------------------------------------------------------------------------

json ReadSettings(db::Database& db) {
  json out = json::object();
  std::lock_guard lock(db.Mutex());
  // "settings/" is the next character after "settings.": everything with this prefix, found via the key
  db::Statement s(db.Raw(), "SELECT key, value FROM key_values WHERE key > 'settings.' AND key < 'settings/'");
  while (s.Step()) {
    const std::string key = s.Text(0).substr(sizeof(kSettings) - 1);
    json value = json::parse(s.Text(1), nullptr, false);
    if (value.is_discarded()) value = nullptr;  // has the wrong type and is discarded individually in Config::Parse
    const size_t dot = key.find('.');
    if (dot == std::string::npos) out[key] = std::move(value);
    else if (json& section = out[key.substr(0, dot)]; section.is_object() || section.is_null()) section[key.substr(dot + 1)] = std::move(value);
  }
  return out;
}

void WriteSettings(db::Database& db, const json& settings) {
  db::Transaction t(db);
  const auto put = [&](const std::string& key, const json& value) {
    db.Set(kSettings + key, value.dump(-1, ' ', false, json::error_handler_t::replace));
  };
  for (const auto& [name, section] : settings.items()) {
    if (!section.is_object()) put(name, section);
    else
      for (const auto& [key, value] : section.items()) put(name + "." + key, value);
  }
  t.Commit();
}

} // namespace wrenclip::datastore
