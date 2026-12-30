// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "app/Games.h"

#include <algorithm>
#include <charconv>
#include <cwctype>
#include <format>
#include <fstream>
#include <nlohmann/json.hpp>
#include <map>
#include <memory>
#include <mutex>
#include <set>

#include "util/FileIdentity.h"
#include "util/Log.h"
#include "util/Paths.h"
#include "util/Strings.h"

namespace wrenclip {

namespace fs = std::filesystem;
using nlohmann::json;

namespace {

std::string_view Trim(std::string_view s) {
  const size_t from = s.find_first_not_of(" \t\r");
  return from == std::string_view::npos ? std::string_view{} : s.substr(from, s.find_last_not_of(" \t\r") - from + 1);
}

std::vector<std::string_view> Split(std::string_view s, char by) {
  std::vector<std::string_view> out;
  for (size_t at = 0;;) {
    const size_t end = s.find(by, at);
    out.push_back(Trim(s.substr(at, end == std::string_view::npos ? end : end - at)));
    if (end == std::string_view::npos) return out;
    at = end + 1;
  }
}

// at most 1 MB, empty on error
std::string ReadSmall(const fs::path& file) {
  std::error_code ec;
  const auto size = fs::file_size(file, ec);
  if (ec || size > (1u << 20)) return {};
  std::ifstream in(file, std::ios::binary);
  return {std::istreambuf_iterator<char>(in), {}};
}

std::vector<std::wstring> Folders(const std::wstring& path) {
  std::vector<std::wstring> out;
  for (const fs::path& part : fs::path(path).parent_path().relative_path()) out.push_back(part.wstring());
  return out;
}

// "Tom's Game 2" -> "tom-s-game-2"; without any Latin letter a number made of the name
std::string Slug(const std::string& name) {
  std::string out;
  for (const char c : name) {
    if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9')) out += c;
    else if (c >= 'A' && c <= 'Z') out += static_cast<char>(c + 32);
    else if (!out.empty() && out.back() != '-') out += '-';
  }
  while (!out.empty() && out.back() == '-') out.pop_back();
  if (!out.empty()) return out.substr(0, 60);
  uint64_t hash = 14695981039346656037ull;
  for (const char c : name) hash = (hash ^ static_cast<unsigned char>(c)) * 1099511628211ull;
  return std::format("{:016x}", hash);
}

// --- launchers: only their files on the disk ----------------------------------------------------------

std::string VdfValue(const std::string& text, const std::string& key) {
  size_t at = text.find('"' + key + '"');
  if (at == std::string::npos) return {};
  at = text.find('"', at + key.size() + 2);
  if (at == std::string::npos) return {};
  const size_t end = text.find('"', at + 1);
  return end == std::string::npos ? std::string{} : text.substr(at + 1, end - at - 1);
}

struct SteamApp {
  std::string number, name;
};

// ...\steamapps\common\<folder>\...: the note next to it says which game lives in this folder
std::optional<SteamApp> SteamOf(const std::wstring& path) {
  const std::wstring low = LowerText(path);
  constexpr std::wstring_view kCommon = L"\\steamapps\\common\\";
  const size_t at = low.find(kCommon);
  if (at == std::wstring::npos) return {};
  const size_t from = at + kCommon.size(), end = low.find(L'\\', from);
  if (end == std::wstring::npos) return {};
  const std::wstring folder = low.substr(from, end - from);
  std::error_code ec;
  for (fs::directory_iterator it(path.substr(0, at) + L"\\steamapps", ec), last; !ec && it != last; it.increment(ec)) {
    const std::wstring file = LowerText(it->path().filename().wstring());
    if (!file.starts_with(L"appmanifest_") || !file.ends_with(L".acf")) continue;
    const std::string text = ReadSmall(it->path());
    if (LowerText(Utf8ToWide(VdfValue(text, "installdir"))) != folder) continue;
    SteamApp app{VdfValue(text, "appid"), VdfValue(text, "name")};
    if (!app.number.empty() && !app.name.empty()) return app;
  }
  return {};
}

std::string EpicName(const std::wstring& path) {
  wchar_t data[MAX_PATH];
  if (!GetEnvironmentVariableW(L"ProgramData", data, MAX_PATH)) return {};
  const std::wstring low = LowerText(path);
  std::error_code ec;
  for (fs::directory_iterator it(fs::path(data) / L"Epic/EpicGamesLauncher/Data/Manifests", ec), last; !ec && it != last; it.increment(ec)) {
    if (it->path().extension() != L".item") continue;
    const json j = json::parse(ReadSmall(it->path()), nullptr, false);
    if (!j.is_object()) continue;
    try {
      std::wstring folder = LowerText(Utf8ToWide(j.value("InstallLocation", "")));
      std::replace(folder.begin(), folder.end(), L'/', L'\\');
      while (!folder.empty() && folder.back() == L'\\') folder.pop_back();
      if (folder.empty() || !low.starts_with(folder + L"\\")) continue;
      const json categories = j.value("AppCategories", json::array());
      if (std::find(categories.begin(), categories.end(), json("games")) == categories.end()) return {};  // engine or tool
      return j.value("DisplayName", "");
    } catch (const json::exception&) {
    }
  }
  return {};
}

std::string GogName(const std::wstring& path) {
  fs::path folder = fs::path(path).parent_path();
  for (int up = 0; up < 5 && folder.has_relative_path(); ++up, folder = folder.parent_path()) {
    std::error_code ec;
    for (fs::directory_iterator it(folder, ec), last; !ec && it != last; it.increment(ec)) {
      const std::wstring file = LowerText(it->path().filename().wstring());
      if (!file.starts_with(L"goggame-") || !file.ends_with(L".info")) continue;
      const json j = json::parse(ReadSmall(it->path()), nullptr, false);
      if (j.is_object() && j.contains("name") && j["name"].is_string()) return j["name"].get<std::string>();
    }
  }
  return {};
}

// Launchers that put every game into its own folder
std::string FolderName(const std::wstring& path) {
  static const std::set<std::wstring> kParents = {L"xboxgames", L"ea games", L"origin games", L"rockstar games", L"riot games"};
  static const std::set<std::wstring> kNoGames = {L"launcher", L"social club", L"riot client", L"ea desktop", L"gamesave", L"content"};
  const auto folders = Folders(path);
  for (size_t i = 0; i + 1 < folders.size(); ++i) {
    const std::wstring low = LowerText(folders[i]);
    const bool ubisoft = low == L"games" && i > 0 && LowerText(folders[i - 1]) == L"ubisoft game launcher";
    if (!ubisoft && !kParents.contains(low)) continue;
    return kNoGames.contains(LowerText(folders[i + 1])) ? std::string{} : WideToUtf8(folders[i + 1]);
  }
  return {};
}

struct Installed {
  std::string name;
  bool game = false;  // installed by a game launcher
};

std::wstring RegistryText(HKEY key, const wchar_t* value) {
  wchar_t text[1024];
  DWORD bytes = sizeof(text);
  return RegGetValueW(key, nullptr, value, RRF_RT_REG_SZ, nullptr, text, &bytes) == ERROR_SUCCESS ? std::wstring(text) : std::wstring{};
}

// Windows' list of installed programs. Battle.net, Rockstar, EA and Ubisoft install into any folder, but how a game is uninstalled
// tells which launcher it came from.
Installed InstalledAs(const std::wstring& path) {
  const std::wstring low = LowerText(path);
  Installed best;
  size_t length = 0;
  for (const auto& [root, view] : {std::pair{HKEY_LOCAL_MACHINE, KEY_WOW64_64KEY}, {HKEY_LOCAL_MACHINE, KEY_WOW64_32KEY}, {HKEY_CURRENT_USER, KEY_WOW64_64KEY}}) {
    HKEY list = nullptr;
    if (RegOpenKeyExW(root, L"SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall", 0, KEY_READ | static_cast<REGSAM>(view), &list) != ERROR_SUCCESS) continue;
    for (DWORD i = 0;; ++i) {
      wchar_t name[256];
      DWORD size = 256;
      const LSTATUS result = RegEnumKeyExW(list, i, name, &size, nullptr, nullptr, nullptr, nullptr);
      if (result == ERROR_NO_MORE_ITEMS) break;
      HKEY entry = nullptr;
      if (result != ERROR_SUCCESS || RegOpenKeyExW(list, name, 0, KEY_READ | static_cast<REGSAM>(view), &entry) != ERROR_SUCCESS) continue;
      std::wstring folder = LowerText(RegistryText(entry, L"InstallLocation"));
      const std::string title = WideToUtf8(RegistryText(entry, L"DisplayName"));
      const std::wstring remove = LowerText(RegistryText(entry, L"UninstallString"));
      RegCloseKey(entry);
      std::erase(folder, L'"');
      std::replace(folder.begin(), folder.end(), L'/', L'\\');
      while (!folder.empty() && folder.back() == L'\\') folder.pop_back();
      // "C:\Games" would fit everything in it
      if (title.empty() || std::count(folder.begin(), folder.end(), L'\\') < 1 || folder.size() <= length || !low.starts_with(folder + L"\\")) continue;
      bool game = false;
      for (const std::wstring_view sign : {L"blizzard uninstaller", L"-uninstall=", L"uplay://uninstall", L"upc.exe", L"eainstaller", L"steam://uninstall"})
        game |= remove.find(sign) != std::wstring::npos;
      best = {title, game};
      length = folder.size();
    }
    RegCloseKey(list);
  }
  return best;
}

std::string LauncherName(const std::wstring& path) {
  const Installed installed = InstalledAs(path);
  const std::string low = ToLower(installed.name);
  const bool launcher = low == "battle.net" || low.find("launcher") != std::string::npos || low.find("connect") != std::string::npos;
  return installed.game && !launcher ? installed.name : std::string{};
}

// "MyLauncher.exe", "Setup.exe": the window before the game, also of launchers nobody knows
bool LooksLikeLauncher(const std::wstring& path) {
  const std::wstring file = LowerText(fs::path(path).stem().wstring());
  for (const std::wstring_view part : {L"launcher", L"updater", L"installer", L"setup", L"patcher", L"uninstall", L"crashreport", L"crashhandler"})
    if (file.find(part) != std::wstring::npos) return true;
  return false;
}

std::string WithoutMarks(std::string name) {
  for (const std::string_view mark : {"\xE2\x84\xA2", "\xC2\xAE", "\xC2\xA9"})  // (TM), (R), (C)
    for (size_t at; (at = name.find(mark)) != std::string::npos;) name.erase(at, mark.size());
  return std::string(Trim(name));
}

// "folder/game.exe": what the user has decided for a program is stored under this name
std::string RuleKey(const std::wstring& path) {
  const fs::path p(LowerText(path));
  return WideToUtf8(p.parent_path().filename().wstring() + L"/" + p.filename().wstring());
}

} // namespace

// --- list -----------------------------------------------------------------------------------------------

std::optional<GameList> GameList::Parse(std::string_view text) {
  if (text.size() > (1u << 20)) return {};
  GameList list;
  std::set<std::string> keys;
  for (const std::string_view line : Split(text, '\n')) {
    if (line.empty() || line.front() == '#') continue;
    if (line.starts_with("version ")) {
      const std::string_view number = Trim(line.substr(8));
      std::from_chars(number.data(), number.data() + number.size(), list.version_);
      continue;
    }
    const auto columns = Split(line, '|');
    if (columns.size() < 3 || columns[0].empty() || columns[1].empty() || columns[1].size() > 200) continue;  // newer format: skip what is not understood
    int game = -1;
    if (columns[0] != "-") {
      if (!keys.insert(std::string(columns[0])).second) continue;
      game = static_cast<int>(list.games_.size());
      list.games_.push_back({std::string(columns[0]), std::string(columns[1])});
    }
    for (const std::string_view program : Split(columns[2], ',')) {
      if (program.empty()) continue;
      const size_t slash = program.find('/');
      const std::string_view folder = slash == std::string_view::npos ? std::string_view{} : program.substr(0, slash);
      const std::string_view file = slash == std::string_view::npos ? program : program.substr(slash + 1);
      list.programs_.emplace(LowerText(Utf8ToWide(std::string(file))), Program{LowerText(Utf8ToWide(std::string(folder))), game});
    }
    if (columns.size() > 3)
      for (const std::string_view number : Split(columns[3], ','))
        if (!number.empty()) list.steam_.emplace(std::string(number), game);
  }
  if (list.version_ <= 0 || list.games_.empty()) return {};
  return list;
}

GameList GameList::Load(db::Database* db) {
  GameList list;
  const HMODULE self = GetModuleHandleW(nullptr);
  if (const HRSRC found = FindResourceW(self, L"WRENCLIP_GAMES", RT_RCDATA))
    if (const HGLOBAL loaded = LoadResource(self, found))
      if (auto own = Parse({static_cast<const char*>(LockResource(loaded)), SizeofResource(self, found)})) list = std::move(*own);
  if (!db) return list;
  try {
    const json stored = json::parse(db->Get("gameList").value_or("null"), nullptr, false);
    if (stored.is_object() && stored.contains("text") && stored["text"].is_string())
      if (auto newer = Parse(stored["text"].get<std::string>()); newer && newer->version_ > list.version_) list = std::move(*newer);
  } catch (const std::exception& e) {
    log::Debug("Game list: stored one not readable: {}", e.what());
  }
  return list;
}

GameList::Hit GameList::ByProgram(const std::wstring& path) const {
  const std::wstring file = LowerText(fs::path(path).filename().wstring());
  std::vector<std::wstring> folders = Folders(path);
  for (auto& f : folders) f = LowerText(f);
  const Program* best = nullptr;
  const auto [from, to] = programs_.equal_range(file);
  for (auto it = from; it != to; ++it) {
    const Program& p = it->second;
    if (p.folder.empty() ? best == nullptr : std::find(folders.begin(), folders.end(), p.folder) != folders.end()) best = &p;
  }
  if (!best) return {};
  return best->game < 0 ? Hit{Kind::NoGame, {}} : Hit{Kind::Game, games_[static_cast<size_t>(best->game)]};
}

GameList::Hit GameList::BySteam(const std::string& number) const {
  const auto it = steam_.find(number);
  if (it == steam_.end()) return {};
  return it->second < 0 ? Hit{Kind::NoGame, {}} : Hit{Kind::Game, games_[static_cast<size_t>(it->second)]};
}

GameList::Hit GameList::ByFileName(const std::wstring& clip) const {
  // the program name stands somewhere before the date: "WrenClip_Clip_cod_2026-12-24_20-15-00.mkv", depending on the chosen pattern
  const std::wstring low = LowerText(clip);
  const auto divides = [&](size_t at) { return low[at] == L' ' || low[at] == L'_' || low[at] == L'-'; };
  for (size_t end = 1; end + 1 < low.size(); ++end) {
    if (!divides(end) || !std::iswdigit(low[end + 1])) continue;
    for (size_t from = 0; from < end; ++from) {  // longest name first
      if (from > 0 && !divides(from - 1)) continue;
      const auto [first, last] = programs_.equal_range(low.substr(from, end - from) + L".exe");
      for (auto it = first; it != last; ++it)
        if (it->second.folder.empty() && it->second.game >= 0) return {Kind::Game, games_[static_cast<size_t>(it->second.game)]};
    }
  }
  return {};
}

GameList::Hit GameList::ByName(const std::string& name) const {
  const std::string slug = Slug(name);
  for (const Game& g : games_)
    if (g.key == slug || Slug(g.name) == slug) return {Kind::Game, g};
  return {};
}

const Game* GameList::ByKey(const std::string& key) const {
  const auto it = std::find_if(games_.begin(), games_.end(), [&](const Game& g) { return g.key == key; });
  return it == games_.end() ? nullptr : &*it;
}

// --- recognition ------------------------------------------------------------------------------------------

GameList::Hit IdentifyGame(const GameList& list, const std::wstring& path) {
  using Kind = GameList::Kind;
  const GameList::Hit program = list.ByProgram(path);
  if (program.kind == Kind::NoGame) return program;
  if (program.kind == Kind::Unknown && LooksLikeLauncher(path)) return {Kind::NoGame, {}};
  // Steam knows for certain which game is in which folder; the file name alone may belong to several games
  if (const auto app = SteamOf(path)) {
    const GameList::Hit hit = list.BySteam(app->number);
    return hit.kind != Kind::Unknown ? hit : list.ByName(WithoutMarks(app->name));
  }
  if (program.kind == Kind::Game) return program;
  for (const auto& source : {EpicName, GogName, LauncherName, FolderName})
    if (const std::string name = WithoutMarks(source(path)); !name.empty()) return list.ByName(name);
  return {};
}

GameList::Hit Games::Recognize(db::Database& db, const GameList& list, const std::wstring& path) {
  if (path.empty()) return {};
  {
    std::lock_guard lock(db.Mutex());
    db::Statement rule(db.Raw(), "SELECT game_id FROM game_programs WHERE program = ?");
    rule.Bind(RuleKey(path));
    if (rule.Step()) {
      if (rule.Text(0).empty()) return {};  // the user says: not a game
      if (const Game* known = list.ByKey(rule.Text(0))) return {GameList::Kind::Game, *known};
    }
  }
  return IdentifyGame(list, path);
}

namespace {

void AddGame(db::Database& db, const Game& game) {
  db::Statement(db.Raw(), "INSERT OR IGNORE INTO games(game_id, name, first_seen) VALUES(?, ?, CAST(strftime('%s', 'now') AS INTEGER) * 1000)").Bind(game.key).Bind(game.name).Run();
}

} // namespace

void Games::Assign(db::Database& db, const fs::path& file, const Game& game, const std::wstring& program) {
  const auto id = IdentityOf(file);
  if (!id) return;  // already gone
  db::Transaction t(db);
  if (!game.key.empty()) {
    AddGame(db, game);
    if (!program.empty()) db::Statement(db.Raw(), "UPDATE games SET program = ? WHERE game_id = ?").Bind(WideToUtf8(program)).Bind(game.key).Run();
  }
  std::string clip;
  {
    db::Statement s(db.Raw(), "SELECT local_content_id, file_id, path FROM contents");
    const std::wstring key = PathKey(file);
    while (s.Step()) {
      const bool same = !id->id.empty() && s.Text(1) == id->id;
      if (same || (clip.empty() && PathKey(Utf8ToWide(s.Text(2))) == key)) clip = s.Text(0);
      if (same) break;
    }
  }
  if (clip.empty())  // a recording: only the UI registers it otherwise, "saved" stays empty (does not count toward the storage limit)
    db::Statement(db.Raw(), "INSERT INTO contents(local_content_id, created_at, path, file_name, file_id, size, modified, game_id, game_program) VALUES(?, ?, ?, ?, ?, ?, ?, ?, ?)")
        .Bind(NewGuid()).Bind((id->modified - 116444736000000000) / 10000).Bind(WideToUtf8(file.wstring())).Bind(WideToUtf8(file.filename().wstring()))
        .BindTextOrNull(id->id).Bind(static_cast<int64_t>(id->size)).Bind(id->modified).Bind(game.key).Bind(WideToUtf8(program)).Run();
  else
    db::Statement(db.Raw(), "UPDATE contents SET game_id = ?, game_program = ? WHERE local_content_id = ? AND game_fixed = 0").Bind(game.key).Bind(WideToUtf8(program)).Bind(clip).Run();
  t.Commit();
}

void Games::Refresh(db::Database& db, const GameList& list) {
  struct Clip {
    std::string id, file;
    std::wstring program;
  };
  std::vector<std::pair<std::string, std::string>> names;
  std::vector<Clip> open;
  {
    std::lock_guard lock(db.Mutex());
    db::Statement games(db.Raw(), "SELECT game_id, name FROM games");
    while (games.Step()) names.emplace_back(games.Text(0), games.Text(1));
    // no game so far: the program may be in the list by now. NULL: a clip from before the detection, only its name can tell
    db::Statement clips(db.Raw(), "SELECT local_content_id, CASE WHEN game_id IS NULL THEN file_name END, game_program FROM contents WHERE game_fixed = 0 AND (game_id IS NULL OR game_id = '' AND game_program <> '')");
    while (clips.Step()) open.push_back({clips.Text(0), clips.Text(1), Utf8ToWide(clips.Text(2))});
  }
  std::map<std::wstring, GameList::Hit> programs;
  std::vector<std::pair<std::string, Game>> found;
  for (const Clip& clip : open) {
    GameList::Hit hit;
    if (clip.program.empty()) hit = list.ByFileName(Utf8ToWide(clip.file));
    else if (const auto known = programs.find(clip.program); known != programs.end()) hit = known->second;
    else hit = programs[clip.program] = Recognize(db, list, clip.program);
    if (hit.kind == GameList::Kind::Game) found.emplace_back(clip.id, hit.game);
  }
  db::Transaction t(db);
  for (const auto& [key, name] : names)
    if (const Game* now = list.ByKey(key); now && now->name != name) db::Statement(db.Raw(), "UPDATE games SET name = ? WHERE game_id = ?").Bind(now->name).Bind(key).Run();
  for (const auto& [clip, game] : found) {
    AddGame(db, game);
    db::Statement(db.Raw(), "UPDATE contents SET game_id = ? WHERE local_content_id = ? AND game_fixed = 0").Bind(game.key).Bind(clip).Run();
  }
  t.Commit();
  if (!found.empty()) log::Info("Game list {}: {} older clips assigned to a game", list.Version(), found.size());
}

// --- background -------------------------------------------------------------------------------------------

namespace {

struct KnownPrograms {
  std::mutex mutex;
  std::optional<GameList> list;
  std::unique_ptr<db::Database> db;
  std::map<std::wstring, std::pair<std::string, ULONGLONG>> seen;  // path → name of the game (empty: none), when it was looked up
};
KnownPrograms g_known;

}  // namespace

bool IsGameProgram(const std::wstring& path) { return !GameNameOfProgram(path).empty(); }

std::string GameNameOfProgram(const std::wstring& path) {
  // "no" only holds for a while: the user may assign the program to a game in the meantime
  constexpr ULONGLONG kAskAgain = 5 * 60'000;
  if (path.empty()) return {};
  std::lock_guard lock(g_known.mutex);
  const ULONGLONG now = GetTickCount64();
  if (const auto it = g_known.seen.find(path); it != g_known.seen.end() && (!it->second.first.empty() || now - it->second.second < kAskAgain)) return it->second.first;
  std::string game;
  try {
    if (!g_known.db) {
      try {
        g_known.db = std::make_unique<db::Database>(paths::DatabaseFile());
      } catch (const std::exception& e) {
        log::Debug("Game check without the database: {}", e.what());
      }
    }
    if (!g_known.list) g_known.list = GameList::Load(g_known.db.get());
    const GameList::Hit hit = g_known.db ? Games::Recognize(*g_known.db, *g_known.list, path) : IdentifyGame(*g_known.list, path);
    if (hit.kind == GameList::Kind::Game) game = hit.game.name;
  } catch (const std::exception& e) {
    log::Debug("Game check: {}", e.what());
    g_known.db.reset();
  }
  g_known.seen[path] = {game, now};
  return game;
}

void ForgetGamePrograms() {
  std::lock_guard lock(g_known.mutex);
  g_known.list.reset();
  g_known.seen.clear();
}

void Games::Start() {
  if (thread_.joinable()) return;
  stop_ = false;
  thread_ = std::thread([this] { Run(); });
}

void Games::Stop() {
  {
    std::lock_guard lock(mutex_);
    stop_ = true;
  }
  changed_.notify_all();
  if (thread_.joinable()) thread_.join();
}

void Games::Submit(fs::path file, std::vector<std::wstring> seen) {
  {
    std::lock_guard lock(mutex_);
    jobs_.push_back({std::move(file), std::move(seen)});
  }
  changed_.notify_all();
}

void Games::Run() {
  SetThreadPriority(GetCurrentThread(), THREAD_MODE_BACKGROUND_BEGIN);
  int refreshed = 0;
  std::unique_ptr<db::Database> db;
  // Now and then also without a clip: a new list may have arrived
  constexpr auto kLook = std::chrono::minutes(30);
  for (;;) {
    try {
      if (!db) db = std::make_unique<db::Database>(database_);
      const GameList list = GameList::Load(db.get());
      if (list.Version() != refreshed) {
        Refresh(*db, list);
        refreshed = list.Version();
        ForgetGamePrograms();
        log::Debug("Game list {}: {} games", list.Version(), list.Size());
      }
      for (;;) {
        Job job;
        {
          std::lock_guard lock(mutex_);
          if (jobs_.empty()) break;
          job = jobs_.front();
        }
        Game game;
        std::wstring program;
        for (const std::wstring& path : job.seen) {
          const GameList::Hit hit = Recognize(*db, list, path);
          if (hit.kind == GameList::Kind::NoGame) continue;
          if (hit.kind == GameList::Kind::Game || program.empty()) program = path;  // unknown: noted, so that a newer list or the user can still assign it
          if (hit.kind != GameList::Kind::Game) continue;
          game = hit.game;
          break;
        }
        Assign(*db, job.file, game, program);
        if (game.key.empty()) log::Info("Game detection: no game");
        else log::Info("Game detection: {} ({})", game.name, game.key);
        std::lock_guard lock(mutex_);
        jobs_.pop_front();
      }
    } catch (const std::exception& e) {
      log::Warn("Game detection: {}", e.what());
      db.reset();
      std::unique_lock lock(mutex_);
      if (stop_) return;  // the clip itself is safe, only its game is missing
      changed_.wait_for(lock, std::chrono::seconds(5), [this] { return stop_; });
      if (!stop_) continue;
    }
    std::unique_lock lock(mutex_);
    changed_.wait_for(lock, kLook, [this] { return stop_ || !jobs_.empty(); });
    if (stop_ && jobs_.empty()) return;
  }
}

} // namespace wrenclip
