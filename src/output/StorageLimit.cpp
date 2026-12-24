// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "output/StorageLimit.h"

#include <windows.h>

#include <algorithm>
#include <cwctype>
#include <format>
#include <nlohmann/json.hpp>
#include <optional>
#include <regex>
#include <set>
#include <stdexcept>

#include "util/DataStore.h"
#include "util/FileIdentity.h"
#include "util/Log.h"
#include "util/Strings.h"

namespace wrenclip {

namespace fs = std::filesystem;
using nlohmann::json;

namespace {

using Identity = FileIdentity;

struct Entry {
  std::string key;  // local_content_id
  std::string id;
  std::wstring file;
  uint64_t size = 0;
  int64_t modified = 0, saved = 0;
};

struct Handle {
  HANDLE h;
  explicit Handle(HANDLE handle) : h(handle) {}
  ~Handle() {
    if (*this) CloseHandle(h);
  }
  Handle(const Handle&) = delete;
  Handle& operator=(const Handle&) = delete;
  explicit operator bool() const { return h && h != INVALID_HANDLE_VALUE; }
};

// for deleting, exclusive: only succeeds if nobody else has the file open
HANDLE OpenForDelete(const fs::path& file) {
  return CreateFileW(file.c_str(), DELETE | FILE_READ_ATTRIBUTES, 0, nullptr, OPEN_EXISTING, FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
}

// The size must always match: a file edited afterwards is no longer the clip that WrenClip saved.
bool Matches(const Entry& e, const Identity& file, const std::wstring& name) {
  if (e.size != file.size) return false;
  if (!e.id.empty() || !file.id.empty()) return e.id == file.id;
  return e.modified == file.modified && LowerText(fs::path(e.file).filename().wstring()) == LowerText(name);
}

Entry MakeEntry(const fs::path& file, const Identity& id, int64_t saved) {
  return {{}, id.id, file.wstring(), id.size, id.modified, saved};
}

// across processes: the core and --storage-adopt change the same list
class ListLock {
 public:
  ListLock() : mutex_(CreateMutexW(nullptr, FALSE, L"Local\\WrenClip.ClipList")) {
    const DWORD r = mutex_ ? WaitForSingleObject(mutex_.h, 20'000) : WAIT_FAILED;
    if (r != WAIT_OBJECT_0 && r != WAIT_ABANDONED) throw std::runtime_error("clip list is locked");
  }
  ~ListLock() { ReleaseMutex(mutex_.h); }

 private:
  Handle mutex_;
};

// clips that count toward the limit
std::vector<Entry> LoadList(db::Database& db) {
  std::vector<Entry> list;
  std::lock_guard lock(db.Mutex());
  db::Statement s(db.Raw(), "SELECT local_content_id, file_id, path, size, modified, saved FROM contents WHERE saved IS NOT NULL");
  while (s.Step())
    list.push_back({s.Text(0), s.Text(1), Utf8ToWide(s.Text(2)), static_cast<uint64_t>(s.Int(3)), s.Int(4), s.Int(5)});
  return list;
}

int64_t UnixMs(int64_t fileTime) { return (fileTime - 116444736000000000) / 10000; }

// Registers the file. If it is already there (same file ID), it only gets the save time. replaced: it replaced another one
// at the same location and takes over its name, tags and favorite.
void Store(db::Database& db, const fs::path& file, const Identity& id, int64_t saved, bool replaced) {
  db::Transaction t(db);
  const std::wstring key = PathKey(file);
  std::string same, before;
  {
    db::Statement s(db.Raw(), "SELECT local_content_id, file_id, path FROM contents");
    while (s.Step()) {
      const std::string other = s.Text(1);
      if (!id.id.empty() && other == id.id) same = s.Text(0);
      else if (PathKey(Utf8ToWide(s.Text(2))) == key) (id.id.empty() || other.empty() ? same : before) = s.Text(0);
    }
  }
  if (same.empty() && replaced) std::swap(same, before);
  if (!before.empty()) db::Statement(db.Raw(), "DELETE FROM contents WHERE local_content_id = ?").Bind(before).Run();  // the file doesn't exist anymore
  const std::string path = WideToUtf8(file.wstring()), name = WideToUtf8(file.filename().wstring());
  if (same.empty())
    db::Statement(db.Raw(), "INSERT INTO contents(local_content_id, created_at, path, file_name, file_id, size, modified, saved) VALUES(?, ?, ?, ?, ?, ?, ?, ?)")
        .Bind(NewGuid()).Bind(UnixMs(saved)).Bind(path).Bind(name).BindTextOrNull(id.id).Bind(static_cast<int64_t>(id.size)).Bind(id.modified).Bind(saved).Run();
  else
    db::Statement(db.Raw(), "UPDATE contents SET path = ?, file_name = ?, file_id = ?, size = ?, modified = ?, saved = ? WHERE local_content_id = ?")
        .Bind(path).Bind(name).BindTextOrNull(id.id).Bind(static_cast<int64_t>(id.size)).Bind(id.modified).Bind(saved).Bind(same).Run();
  t.Commit();
}

void Insert(std::vector<Entry>& list, Entry entry) {
  // the same file is in it only once; an old entry under the same path no longer applies
  const std::wstring key = PathKey(entry.file);
  std::erase_if(list, [&](const Entry& e) { return (!entry.id.empty() && e.id == entry.id) || PathKey(e.file) == key; });
  list.push_back(std::move(entry));
}

struct Protected {
  std::set<std::wstring> names, paths;
  std::set<std::string> ids;
  void AddPath(const fs::path& p) {
    paths.insert(PathKey(p));
    if (const auto id = IdentityOf(p); id && !id->id.empty()) ids.insert(id->id);
  }
};

// Favorites and open uploads. Throws if any of it can't be read
Protected LoadProtected(db::Database& db) {
  Protected out;
  std::lock_guard lock(db.Mutex());
  db::Statement s(db.Raw(), "SELECT file_id, path, file_name FROM contents WHERE is_favorite <> 0");
  while (s.Step()) {
    if (!s.Null(0)) out.ids.insert(s.Text(0));
    out.paths.insert(PathKey(Utf8ToWide(s.Text(1))));
    out.names.insert(LowerText(Utf8ToWide(s.Text(2))));  // a copy in another place stays too
  }
  if (const auto uploads = db.Get("uploads"))
    for (const json& j : json::parse(*uploads))
      if (j.at("state").get<std::string>() != "done") out.AddPath(Utf8ToWide(j.at("file").get<std::string>()));
  return out;
}

bool IsVideo(const fs::path& p) {
  const std::wstring marker = LowerText(p.stem().extension().wstring());
  if (marker == L".clip-tmp" || marker == L".av1-tmp") return false;  // is being written
  const std::wstring ext = LowerText(p.extension().wstring());
  return ext == L".mp4" || ext == L".mkv";
}

std::vector<fs::path> Videos(const fs::path& folder) {
  std::vector<fs::path> out;
  std::error_code ec;
  for (fs::directory_iterator it(folder, fs::directory_options::skip_permission_denied, ec), end; !ec && it != end; it.increment(ec))
    if (IsVideo(it->path())) out.push_back(it->path());
  return out;
}

struct Pattern {
  std::wregex regex;
  int date = 0, time = 0;  // numbers of the parentheses
};

std::optional<Pattern> Compile(const std::wstring& pattern) {
  Pattern out;
  bool type = false;
  int groups = 0;
  std::wstring rx, lastKey;
  for (size_t i = 0; i < pattern.size();) {
    if (const size_t close = pattern[i] == L'{' ? pattern.find(L'}', i) : std::wstring::npos; close != std::wstring::npos) {
      const std::wstring key = LowerText(pattern.substr(i + 1, close - i - 1));
      std::wstring part;
      if (key == L"date") part = L"(\\d{4}-\\d{2}-\\d{2})", out.date = out.date ? out.date : groups + 1, ++groups;
      else if (key == L"time") part = L"(\\d{2}-\\d{2}-\\d{2})", out.time = out.time ? out.time : groups + 1, ++groups;
      else if (key == L"type") part = L"Clip", type = true;
      else if (key == L"programm" || key == L"program" || key == L"source") part = L".*";
      if (!part.empty()) {
        rx += part;
        lastKey = key;
        i = close + 1;
        if (i == pattern.size() && part == L".*") return {};  // behind that "… (edited)" could no longer be told apart
        continue;
      }
    }
    const wchar_t c = pattern[i++];
    if (c < 32 || wcschr(L"<>:\"/\\|?*", c)) rx += L'_';  // as when creating the name
    else if (wcschr(L"^$.+()[]{}", c)) (rx += L'\\') += c;
    else rx += c;
  }
  if (!type || !out.date || !out.time) return {};
  out.regex = std::wregex(rx + L"( \\(\\d+\\))?", std::regex::ECMAScript | std::regex::icase | std::regex::optimize);
  return out;
}

// "2026-12-21" and "14-35-19" (local time) → FILETIME in UTC, 0 for an impossible date
int64_t ParseTime(const std::wstring& date, const std::wstring& time) {
  SYSTEMTIME local = {}, utc;
  FILETIME ft;
  if (swscanf_s(date.c_str(), L"%hu-%hu-%hu", &local.wYear, &local.wMonth, &local.wDay) != 3 ||
      swscanf_s(time.c_str(), L"%hu-%hu-%hu", &local.wHour, &local.wMinute, &local.wSecond) != 3)
    return 0;
  if (!TzSpecificLocalTimeToSystemTime(nullptr, &local, &utc) || !SystemTimeToFileTime(&utc, &ft)) return 0;
  return Ticks(ft);
}

struct Counted {
  StorageLimit::Clip clip;
  Identity id;
  fs::path listed;  // path at save time: favorites and uploads only know names, renaming in Explorer doesn't carry them along
};

// Is anything really set in the edit draft? The editor creates it on the very first click. When in doubt, yes.
bool DraftHasChanges(const std::string& draft) {
  const json p = json::parse(draft, nullptr, /*allow_exceptions=*/false);
  if (!p.is_object()) return true;
  try {
    const auto active = [&](const char* part) { return p.contains(part) && p[part].at("Active").get<bool>(); };
    const auto filled = [&](const char* list) { return p.contains(list) && !p[list].empty(); };
    const auto set = [&](const char* point) { return p.contains(point) && !p[point].is_null(); };
    if (p.at("Segments").size() != 1 || active("Color") || active("Audio") || filled("Titles") || filled("Marks") || set("InPoint") || set("OutPoint") ||
        p.value("FxNeedsEncode", false) || p.at("CropW").get<double>() < 0.999 || p.at("CropH").get<double>() < 0.999 || p.value("MaxHeight", 0) != 0)
      return true;
    const json& s = p["Segments"][0];
    if (s.at("HasEffects").get<bool>() || s.value("HasFx", false) || s.value("HasMotion", false) || s.value("HasTransition", false) ||
        s.value("Deleted", false) || (s.contains("Keys") && !s["Keys"].empty()) || s.at("Start").get<double>() > 0.01 ||
        s.at("End").get<double>() < p.at("Duration").get<double>() - 0.5)
      return true;
    for (const json& t : p.at("Tracks"))
      if (t.value("Gain", 0.0) != 0 || t.value("Mute", false) || t.value("Solo", false) || !t.value("Channels", std::string()).empty()) return true;
    return false;
  } catch (const std::exception&) {
    return true;
  }
}

bool HasDraft(db::Database& db, const Identity& id) {
  std::lock_guard lock(db.Mutex());
  db::Statement s(db.Raw(), "SELECT data FROM edits WHERE size = ? AND modified = ?");
  s.Bind(static_cast<int64_t>(id.size)).Bind(id.modified);
  return s.Step() && DraftHasChanges(s.Text(0));
}

// clips of the list that (still) exist in the folder
std::vector<Counted> Count(const fs::path& folder, const std::vector<Entry>& list) {
  std::vector<Counted> out;
  for (const fs::path& file : Videos(folder)) {
    const auto id = IdentityOf(file);
    if (!id) continue;
    const auto e = std::find_if(list.begin(), list.end(), [&](const Entry& x) { return Matches(x, *id, file.filename().wstring()); });
    if (e != list.end()) out.push_back({{file, id->size, e->saved}, *id, e->file});
  }
  std::stable_sort(out.begin(), out.end(), [](const Counted& a, const Counted& b) { return a.clip.saved < b.clip.saved; });
  return out;
}

}  // namespace

uint64_t StorageLimit::Plan::RemoveBytes() const {
  uint64_t sum = 0;
  for (const Clip& c : remove) sum += c.size;
  return sum;
}

db::Database& StorageLimit::Db() const {
  std::lock_guard lock(open_);
  if (!db_) db_ = std::make_unique<db::Database>(database_);
  return *db_;
}

void StorageLimit::Enter(const fs::path& clip, int64_t saved, bool replaced) {
  try {
    const auto id = IdentityOf(clip);
    if (!id) throw std::runtime_error("file not readable");
    ListLock lock;
    Store(Db(), clip, *id, saved, replaced);
  } catch (const std::exception& e) {
    log::Warn("Storage limit: clip not listed ({}), it will never be deleted automatically: {}", e.what(), WideToUtf8(clip.filename().wstring()));
  }
}

void StorageLimit::Register(const fs::path& clip) { Enter(clip, NowTicks(), /*replaced=*/false); }
void StorageLimit::Put(const fs::path& clip, int64_t saved) { Enter(clip, saved, /*replaced=*/true); }

std::optional<int64_t> StorageLimit::Take(const fs::path& clip) {
  try {
    const auto id = IdentityOf(clip);
    if (!id) return {};
    ListLock lock;
    const auto list = LoadList(Db());
    const auto e = std::find_if(list.begin(), list.end(), [&](const Entry& x) { return Matches(x, *id, clip.filename().wstring()); });
    if (e == list.end()) return {};
    std::lock_guard db(Db().Mutex());
    db::Statement(Db().Raw(), "UPDATE contents SET saved = NULL WHERE local_content_id = ?").Bind(e->key).Run();
    return e->saved;
  } catch (const std::exception& e) {
    log::Warn("Storage limit: {}", e.what());
    return {};
  }
}

std::vector<StorageLimit::Clip> StorageLimit::FindUnknown(const fs::path& folder, const std::vector<std::wstring>& patterns) const {
  std::vector<Pattern> compiled;
  for (const auto& p : patterns)
    if (auto c = Compile(p)) compiled.push_back(std::move(*c));
  std::vector<Clip> out;
  if (compiled.empty()) return out;
  const auto list = LoadList(Db());
  for (const fs::path& file : Videos(folder)) {
    const std::wstring stem = file.stem().wstring();
    for (const Pattern& p : compiled) {
      std::wsmatch m;
      if (!std::regex_match(stem, m, p.regex)) continue;
      const auto id = IdentityOf(file);
      if (!id || std::any_of(list.begin(), list.end(), [&](const Entry& e) { return Matches(e, *id, file.filename().wstring()); })) break;
      const int64_t named = ParseTime(m[static_cast<size_t>(p.date)].str(), m[static_cast<size_t>(p.time)].str());
      out.push_back({file, id->size, named ? named : std::min(id->created, id->modified)});
      break;
    }
  }
  return out;
}

void StorageLimit::Adopt(const std::vector<Clip>& clips) {
  if (clips.empty()) return;
  ListLock lock;
  db::Transaction t(Db());  // all or none
  for (const Clip& c : clips)
    if (const auto id = IdentityOf(c.file); id && id->size == c.size) Store(Db(), c.file, *id, c.saved, /*replaced=*/false);
  t.Commit();
}

StorageLimit::Plan StorageLimit::MakePlan(const fs::path& folder, uint64_t limit, uint64_t needed, const std::vector<fs::path>& busy,
                                          const std::vector<Clip>& extra) const {
  Plan plan;
  try {
    auto list = LoadList(Db());
    for (const Clip& c : extra)
      if (const auto id = IdentityOf(c.file)) Insert(list, MakeEntry(c.file, *id, c.saved));

    const std::vector<Counted> clips = Count(folder, list);
    for (const Counted& c : clips) plan.used += c.clip.size;
    if (plan.used + needed <= limit) return plan;

    Protected keep = LoadProtected(Db());
    for (const fs::path& p : busy) keep.AddPath(p);

    uint64_t rest = plan.used + needed;
    for (size_t i = 0; i < clips.size() && rest > limit; ++i) {
      const Counted& c = clips[i];
      if (needed == 0 && i + 1 == clips.size()) break;  // the newest clip stays
      const auto kept = [&](const fs::path& p) { return keep.names.contains(LowerText(p.filename().wstring())) || keep.paths.contains(PathKey(p)); };
      if (kept(c.clip.file) || kept(c.listed) || keep.ids.contains(c.id.id)) continue;
      if (c.id.attributes & FILE_ATTRIBUTE_READONLY) continue;
      if (HasDraft(Db(), c.id)) continue;  // edit in progress
      if (!Handle(OpenForDelete(c.clip.file))) continue;
      plan.remove.push_back(c.clip);
      rest -= c.clip.size;
    }
    if (rest > limit) {
      plan.reachable = false;
      plan.remove.clear();
    }
  } catch (const std::exception& e) {
    log::Warn("Storage limit: {}", e.what());
    plan.safe = false;
    plan.remove.clear();
  }
  return plan;
}

StorageLimit::Result StorageLimit::Enforce(const fs::path& folder, uint64_t limit, uint64_t needed, const std::vector<fs::path>& busy) {
  Result result;
  try {
    ListLock lock;
    std::vector<fs::path> skip = busy;
    for (bool again = true; again;) {
      again = false;
      const Plan plan = MakePlan(folder, limit, needed, skip);
      if (!plan.safe) {
        log::Warn("Storage limit: database unreadable, nothing deleted");
        result.withinLimit = false;
        return result;
      }
      if (!plan.reachable) {
        log::Warn("Storage limit: cannot be reached, clips use {:.2f} GB and too few of them may be deleted", plan.used / 1073741824.0);
        result.withinLimit = false;
        return result;
      }
      const auto list = LoadList(Db());
      for (const Clip& c : plan.remove) {
        const std::string name = WideToUtf8(c.file.filename().wstring());
        bool gone = false;
        std::string key;
        {
          Handle h(OpenForDelete(c.file));
          const auto id = h ? IdentityOf(h.h) : std::nullopt;
          const auto e = id ? std::find_if(list.begin(), list.end(), [&](const Entry& x) { return Matches(x, *id, c.file.filename().wstring()); })
                            : list.end();
          FILE_DISPOSITION_INFO info = {TRUE};
          if (e != list.end() && SetFileInformationByHandle(h.h, FileDispositionInfo, &info, sizeof(info))) {
            gone = true;
            key = e->key;
          }
        }
        if (!gone) {
          // opened or changed since the plan: plan again, so that no more than necessary gets deleted
          log::Info("Storage limit: \"{}\" skipped, in use or changed", name);
          skip.push_back(c.file);
          again = true;
          break;
        }
        ++result.deleted;
        result.bytes += c.size;
        {
          std::lock_guard db(Db().Mutex());
          db::Statement(Db().Raw(), "DELETE FROM contents WHERE local_content_id = ?").Bind(key).Run();
        }
        log::Info("Storage limit: deleted \"{}\" ({:.2f} GB)", name, c.size / 1073741824.0);
      }
    }
  } catch (const std::exception& e) {
    log::Warn("Storage limit: {}", e.what());
    result.withinLimit = false;
  }
  return result;
}

} // namespace wrenclip
