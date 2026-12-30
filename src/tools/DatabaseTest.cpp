// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
// Self-test for the database (util/DataStore.h), only in its own folder under %TEMP%.
#include <windows.h>

#include <atomic>
#include <format>
#include <fstream>
#include <functional>
#include <nlohmann/json.hpp>
#include <string>
#include <thread>

#include "config/Config.h"
#include "tools/SelfTest.h"
#include "util/DataStore.h"
#include "util/FileIdentity.h"
#include "util/Strings.h"

namespace wrenclip {

namespace {

namespace fs = std::filesystem;
using datastore::Places;
using datastore::Result;
using nlohmann::json;

void Print(const std::string& s) {
  const std::string line = s + "\n";
  DWORD written = 0;
  const HANDLE h = GetStdHandle(STD_OUTPUT_HANDLE);
  if (h && h != INVALID_HANDLE_VALUE) WriteFile(h, line.data(), static_cast<DWORD>(line.size()), &written, nullptr);
}

void Put(const fs::path& file, const std::string& text) {
  fs::create_directories(file.parent_path());
  std::ofstream(file, std::ios::binary | std::ios::trunc) << text;
}

std::string Get(const fs::path& file) {
  std::ifstream in(file, std::ios::binary);
  return {std::istreambuf_iterator<char>(in), {}};
}

void Check(bool ok, const char* what) {
  if (!ok) throw std::runtime_error(what);
}

void Ready(const Places& p, Result expected = Result::Ok) {
  std::vector<std::string> notes;
  if (datastore::Prepare(p, notes) == expected) return;
  std::string text = "Prepare: different result";
  for (const std::string& n : notes) text += " | " + n;
  throw std::runtime_error(text);
}

int64_t Count(const Places& p, const char* sql) { return db::Database(p.database).Number(sql); }

// everything that 0.5.5 stores
void OldData(const Places& p) {
  const fs::path clips = p.videos;
  Put(clips / L"eins ü.mkv", "11111");
  Put(clips / L"zwei.mp4", "2222");
  Put(clips / L"vorher.mkv", "333333");
  const auto id = IdentityOf(clips / L"vorher.mkv");
  fs::rename(clips / L"vorher.mkv", clips / L"nachher.mkv");  // renamed in Explorer, clips.json only knows the old name
  Put(p.roaming / L"config.json", R"({"version":1,"general":{"language":"de","autostart":true},"output":{"minFreeSpaceMB":777},"audio":{"sources":[{"kind":"output","track":1}]},"fremd":{"x":[1,2]}} // Kommentar)");
  Put(p.roaming / L"uploaders.json", R"({"geheim":"abc"})");
  Put(p.local / L"player.json", R"({"volume":0.5})");
  Put(p.local / L"uploads.json", R"([{"file":"C:\\x.mkv","state":"pending"}])");
  Put(p.local / L"clips.json", json{{"version", 1}, {"clips", {{{"id", id->id}, {"file", WideToUtf8((clips / L"vorher.mkv").wstring())}, {"size", 6}, {"modified", id->modified}, {"saved", 133000000000000000}}}}}.dump());
  Put(p.local / L"favorites.json", R"(["eins ü.mkv","nachher.mkv","weg.mkv"])");
  Put(p.local / L"tags.json", R"({"tags":[{"id":"t1","name":"Ace","color":"#FF0000"},{"id":"t2","name":"Fail","color":"#00FF00"}],"files":{"eins ü.mkv":["t1","t2","t9"],"zwei.mp4":["t2"]},"deleted":[{"name":"alt.mkv","size":9,"modified":"2026-12-20T10:00:00.5Z","deleted":"2026-12-21T10:00:00Z","tags":["t1"]}]})");
  Put(p.local / L"names.json", R"({"files":{"eins ü.mkv":"Triple \"Kill\"","zwei.mp4":"Zwei"},"deleted":[{"name":"alt.mkv","size":9,"modified":"2026-12-20T10:00:00.5Z","deleted":"2026-12-21T10:00:00Z","title":"Alter Name"}]})");
  Put(p.local / L"edits/5-638000000000000000.json", R"({"Segments":[1]})");
  Put(p.local / L"edits/export-1.json", "{}");
}

void CheckImported(const Places& p) {
  db::Database d(p.database);
  const auto n = [&](const char* sql) { return d.Number(sql); };
  Check(n("PRAGMA user_version") == datastore::kVersion, "version");
  Check(!d.Get(datastore::kSetup), "no setup after an update");
  Check(n("SELECT count(*) FROM contents") == 4, "four clips");
  Check(n("SELECT count(*) FROM contents WHERE title = 'Triple \"Kill\"' AND is_favorite = 1 AND file_name = 'eins ü.mkv' AND file_id IS NOT NULL AND size = 5") == 1, "name and favorite");
  Check(n("SELECT count(*) FROM contents WHERE file_name = 'nachher.mkv' AND is_favorite = 1 AND saved = 133000000000000000") == 1, "renamed clip");
  Check(n("SELECT count(*) FROM contents WHERE file_name = 'weg.mkv' AND is_favorite = 1") == 1, "favorite without a file stays");
  Check(n("SELECT count(*) FROM content_tags") == 3 && n("SELECT count(*) FROM tags") == 2, "tags");
  Check(n("SELECT count(*) FROM deleted_contents WHERE data LIKE '%Alter Name%' AND data LIKE '%t1%' AND modified % 10000000 = 5000000") == 1, "deleted clip");
  Check(n("SELECT count(*) FROM edits WHERE size = 5") == 1 && n("SELECT count(*) FROM edits") == 1, "draft");
  Check(d.Get("player") == "{\"volume\":0.5}" && d.Get("uploaders") == "{\"geheim\":\"abc\"}" && d.Get("uploads").has_value(), "single values");
  const json settings = datastore::ReadSettings(d);
  Check(settings["fremd"]["x"] == json({1, 2}) && settings["version"] == 1, "unknown settings");
  const Config cfg = Config::Load(d);
  Check(cfg.general.autostart && cfg.general.language == "de" && cfg.output.minFreeSpaceMB == 777 && cfg.audio.sources.size() == 1, "settings");
  Check(!fs::exists(p.roaming / L"config.json") && !fs::exists(p.local / L"favorites.json"), "old files moved away");
  Check(fs::exists(p.local / L"before-database/config.json") && fs::exists(p.local / L"before-database/edits/5-638000000000000000.json"), "old files kept");
}

// write into the middle of the file, as after a disk error
void Damage(const fs::path& file) {
  const uint64_t size = fs::file_size(file);
  std::fstream f(file, std::ios::binary | std::ios::in | std::ios::out);
  for (uint64_t at = 4096; at + 2048 < size; at += 4096) f.seekp(static_cast<std::streamoff>(at)) << std::string(2048, '\xEE');
}

void SetTitle(const Places& p, const char* title) {
  db::Database(p.database).Exec(std::format("UPDATE contents SET title = '{}' WHERE file_name = 'zwei.mp4'", title).c_str());
}

int64_t Titled(const Places& p, const char* title) { return Count(p, std::format("SELECT count(*) FROM contents WHERE title = '{}'", title).c_str()); }

} // namespace

int RunDatabaseSelfTest() {
  const fs::path root = fs::temp_directory_path() / std::format(L"WrenClip-Database-{}", GetCurrentProcessId());
  int number = 0, failed = 0;
  const auto run = [&](const char* name, const std::function<void(const Places&)>& test) {
    const fs::path r = root / std::to_wstring(++number);
    const Places p{r / L"roaming/wrenclip.db", r / L"roaming", r / L"local", r / L"videos"};
    try {
      fs::create_directories(p.local);
      fs::create_directories(p.videos);
      test(p);
      Print(std::format("ok      {}", name));
    } catch (const std::exception& e) {
      ++failed;
      Print(std::format("FEHLER  {}: {}", name, e.what()));
    }
  };

  run("fresh installation", [](const Places& p) {
    Ready(p);
    db::Database d(p.database);
    Check(datastore::ReadSettings(d).empty() && Config::Load(d).output.minFreeSpaceMB == Config{}.output.minFreeSpaceMB, "defaults");
    Check(d.Get("databaseId").has_value(), "ID");
    Check(d.Get(datastore::kSetup).has_value(), "setup is open");
  });

  run("fresh installation, installer noted the autostart", [](const Places& p) {
    Put(p.roaming / L"config.json", "{\n  \"general\": { \"autostart\": true }\n}\n");
    Ready(p);
    db::Database d(p.database);
    Check(Config::Load(d).general.autostart && d.Get(datastore::kSetup).has_value(), "autostart taken over, setup is open");
  });

  run("migration from 0.5.5", [](const Places& p) {
    OldData(p);
    Ready(p);
    CheckImported(p);
    Ready(p);  // second start
    CheckImported(p);
  });

  run("settings: only changes, unknown values stay", [](const Places& p) {
    OldData(p);
    Ready(p);
    db::Database d(p.database);
    Config cfg = Config::Load(d);
    cfg.general.language = "en";
    cfg.output.folder = "C:\\Clips ü \"x\"";
    cfg.Save(d);
    const int64_t before = d.Number("SELECT total_changes()");
    cfg.Save(d);
    Check(d.Number("SELECT total_changes()") == before, "second save writes nothing");
    const Config again = Config::Load(d);
    Check(again.ToJson() == cfg.ToJson() && again.output.folder == cfg.output.folder, "same values");
    Check(datastore::ReadSettings(d)["fremd"]["x"].size() == 2, "unknown values");
  });

  run("wrong value in the settings", [](const Places& p) {
    Ready(p);
    db::Database d(p.database);
    d.Set("settings.video.fps", "{kaputt");
    d.Set("settings.general.language", "\"en\"");
    d.Set("settings.audio", "7");
    const Config cfg = Config::Load(d);
    Check(cfg.video.fps == Config{}.video.fps && cfg.general.language == "en" && !cfg.loadWarnings.empty(), "only this value is the default");
  });

  run("broken old files", [](const Places& p) {
    OldData(p);
    Put(p.local / L"names.json", "{kaputt");
    Put(p.local / L"favorites.json", R"(["eins ü.mkv","zwei.mp4", kaputt)");
    Put(p.roaming / L"config.json", "{kaputt");
    Ready(p);
    Check(Count(p, "SELECT count(*) FROM contents WHERE is_favorite = 1") == 2, "favorites rescued");
    Check(Count(p, "SELECT count(*) FROM content_tags") == 3, "tags carried over");
    Check(Get(p.local / L"before-database/names.json") == "{kaputt", "broken file kept");
  });

  run("locked old file: nothing half carried over", [](const Places& p) {
    OldData(p);
    const HANDLE h = CreateFileW((p.local / L"names.json").c_str(), GENERIC_READ, 0, nullptr, OPEN_EXISTING, 0, nullptr);
    Ready(p, Result::Failed);
    const bool intact = fs::exists(p.roaming / L"config.json") && fs::exists(p.local / L"tags.json");
    CloseHandle(h);
    Check(intact, "old files untouched");
    Ready(p);
    CheckImported(p);
  });

  run("crash after the migration, before the cleanup", [](const Places& p) {
    OldData(p);
    Ready(p);
    SetTitle(p, "Neu");
    fs::rename(p.local / L"before-database/config.json", p.roaming / L"config.json");
    fs::rename(p.local / L"before-database/names.json", p.local / L"names.json");
    Ready(p);
    Check(Titled(p, "Neu") == 1 && Count(p, "SELECT count(*) FROM contents") == 4, "not carried over again");
    Check(!fs::exists(p.roaming / L"config.json"), "cleaned up");
  });

  run("empty file after a crash", [](const Places& p) {
    OldData(p);
    Put(p.database, "");
    Ready(p);
    CheckImported(p);
  });

  const auto withBackup = [](const Places& p) {
    OldData(p);
    Ready(p);
    SetTitle(p, "Gesichert");
    {
      db::Database d(p.database);
      datastore::Backup(d, p, p.videos);
    }
    Check(fs::exists(p.LocalBackup()) && fs::exists(p.videos / L"Databases/wrenclip.db"), "two backups");
    Check(!fs::exists(p.videos / L"Databases/wrenclip.db-wal"), "a single file");
  };

  run("damaged database: backup", [&](const Places& p) {
    withBackup(p);
    Damage(p.database);
    Ready(p);
    Check(Titled(p, "Gesichert") == 1, "state of the backup");
    bool kept = false;
    for (const auto& e : fs::directory_iterator(p.roaming)) kept |= e.path().filename().wstring().starts_with(L"wrenclip.damaged-");
    Check(kept, "damaged file kept");
  });

  run("damaged, and the backup next to it too", [&](const Places& p) {
    withBackup(p);
    Put(p.database, std::string(9000, 'x'));
    Damage(p.LocalBackup());
    Ready(p);
    Check(Titled(p, "Gesichert") == 1, "copy next to the clips");
  });

  run("damaged without a backup", [](const Places& p) {
    OldData(p);
    Ready(p);
    Put(p.database, std::string(9000, 'x'));
    Ready(p);
    Check(Count(p, "SELECT count(*) FROM key_values WHERE key = 'databaseId'") == 1, "empty but usable");
  });

  run("database deleted", [&](const Places& p) {
    withBackup(p);
    fs::remove(p.database);
    fs::remove(p.LocalBackup());
    Ready(p);
    Check(Titled(p, "Gesichert") == 1, "from the copy next to the clips");
  });

  run("reinstallation: config.json from the installer, copy next to the clips", [&](const Places& p) {
    withBackup(p);
    fs::remove(p.database);
    fs::remove_all(p.local);
    Put(p.roaming / L"config.json", "{\"general\":{\"autostart\":true}}");
    Ready(p);
    Check(Titled(p, "Gesichert") == 1 && !fs::exists(p.roaming / L"config.json"), "from the copy next to the clips");
  });

  run("a damaged database does not replace a backup", [&](const Places& p) {
    withBackup(p);
    const std::string before = Get(p.LocalBackup());
    Damage(p.database);
    try {
      db::Database d(p.database);
      datastore::Backup(d, p, p.videos);
    } catch (const db::Error&) {
    }
    Check(Get(p.LocalBackup()) == before, "backup unchanged");
  });

  run("copy of another database in the clip folder", [](const Places& p) {
    Places other = p;
    other.roaming = p.roaming / L"b", other.local = p.local / L"b", other.database = other.roaming / L"wrenclip.db", other.videos = p.videos / L"b";
    Ready(p);
    Ready(other);
    { db::Database d(p.database); datastore::Backup(d, p, p.videos); }
    { db::Database d(other.database); datastore::Backup(d, other, p.videos); }
    int copies = 0;
    for (const auto& e : fs::directory_iterator(p.videos / L"Databases")) copies += e.path().extension() == L".db";
    Check(copies == 2, "both present");
  });

  run("locked database is not replaced", [&](const Places& p) {
    withBackup(p);
    SetTitle(p, "Aktuell");
    const HANDLE h = CreateFileW(p.database.c_str(), GENERIC_READ | GENERIC_WRITE, 0, nullptr, OPEN_EXISTING, 0, nullptr);
    Check(h != INVALID_HANDLE_VALUE, "lockable");
    Ready(p, Result::Failed);
    CloseHandle(h);
    Ready(p);
    Check(Titled(p, "Aktuell") == 1, "current state");
  });

  run("version 1 (0.6.0) is upgraded", [&](const Places& p) {
    withBackup(p);
    db::Database(p.database).Exec("DROP TABLE games; DROP TABLE game_programs; DROP INDEX content_game; ALTER TABLE contents DROP COLUMN game_id; ALTER TABLE contents DROP COLUMN game_program; ALTER TABLE contents DROP COLUMN game_fixed");
    db::Database(p.database).Exec("ALTER TABLE contents DROP COLUMN edited_at");
    db::Database(p.database).Exec("PRAGMA user_version = 1");
    SetTitle(p, "Aktuell");
    Ready(p);
    Check(Count(p, "PRAGMA user_version") == datastore::kVersion, "version");
    Check(Count(p, "SELECT count(*) FROM contents WHERE edited_at IS NULL") == Count(p, "SELECT count(*) FROM contents"), "new column empty");
    Check(Count(p, "SELECT count(*) FROM contents WHERE game_id IS NULL") == Count(p, "SELECT count(*) FROM contents") && Count(p, "SELECT count(*) FROM games") == 0, "games prepared");
    Check(Titled(p, "Aktuell") == 1, "names stay");
  });

  run("newer database stays as it is", [](const Places& p) {
    Ready(p);
    db::Database(p.database).Exec("PRAGMA user_version = 99");
    Ready(p);
    Check(Count(p, "PRAGMA user_version") == 99, "version unchanged");
  });

  run("four processes at once", [](const Places& p) {
    OldData(p);
    wchar_t exe[MAX_PATH];
    GetModuleFileNameW(nullptr, exe, MAX_PATH);
    HANDLE processes[4];
    for (HANDLE& h : processes) {
      std::wstring cmd = std::format(L"\"{}\" --prepare-database \"{}\" \"{}\" \"{}\"", exe, p.roaming.wstring(), p.local.wstring(), p.videos.wstring());
      STARTUPINFOW si{sizeof(si)};
      PROCESS_INFORMATION pi{};
      Check(CreateProcessW(nullptr, cmd.data(), nullptr, nullptr, FALSE, CREATE_NO_WINDOW, nullptr, nullptr, &si, &pi), "process started");
      CloseHandle(pi.hThread);
      h = pi.hProcess;
    }
    WaitForMultipleObjects(4, processes, TRUE, 60'000);
    bool ok = true;
    for (HANDLE h : processes) {
      DWORD code = 1;
      GetExitCodeProcess(h, &code);
      CloseHandle(h);
      ok &= code == 0;
    }
    Check(ok, "all successful");
    CheckImported(p);
  });

  run("backup while others are writing", [](const Places& p) {
    Ready(p);
    std::atomic<bool> stop = false;
    std::atomic<int> errors = 0;
    std::vector<std::thread> writers;
    for (int i = 0; i < 3; ++i)
      writers.emplace_back([&, i] {
        try {
          db::Database d(p.database);
          for (int n = 0; !stop; ++n) d.Set(std::format("test{}", i), std::to_string(n));
        } catch (const std::exception&) {
          ++errors;
        }
      });
    try {
      db::Database d(p.database);
      for (int i = 0; i < 5; ++i) d.BackupTo(p.LocalBackup());
    } catch (const std::exception&) {
      ++errors;
    }
    stop = true;
    for (auto& t : writers) t.join();
    Check(errors == 0, "no errors");
    db::Database copy(p.LocalBackup());
    Check(copy.Healthy() && copy.Get("databaseId").has_value(), "copy intact");
  });

  std::error_code ec;
  fs::remove_all(root, ec);
  Print(failed ? std::format("Database test: {} of {} cases FAILED", failed, number) : std::format("Database test: all {} cases ok", number));
  return failed ? 1 : 0;
}

} // namespace wrenclip
