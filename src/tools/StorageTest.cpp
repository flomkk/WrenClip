// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
// Self-test for "Limit storage space" (output/StorageLimit.h).
// Works exclusively in its own freshly created folder under %TEMP% and only cleans up that one again.
// Never use the real data, video or config paths: StorageLimit deletes permanently.

#include <windows.h>
#include <winioctl.h>

#include <algorithm>
#include <atomic>
#include <cwctype>
#include <filesystem>
#include <format>
#include <fstream>
#include <initializer_list>
#include <optional>
#include <string>
#include <thread>
#include <vector>

#include <nlohmann/json.hpp>

#include "output/StorageKeeper.h"
#include "output/StorageLimit.h"
#include "util/DataStore.h"
#include "util/Log.h"
#include "util/Strings.h"

namespace wrenclip {

namespace {

namespace fs = std::filesystem;
using nlohmann::json;

constexpr uint64_t kSize = 1000;                        // default size of a test file
constexpr uint64_t kHuge = 1'000'000'000;               // limit that never applies
constexpr int64_t kBase = 133'000'000'000'000'000;      // fixed save time (FILETIME, 2022)
constexpr int64_t kSecond = 10'000'000;                 // FILETIME units per second

int64_t T(int n) { return kBase + n * kSecond; }

void Out(const std::string& s) {
  std::string line = s + "\n";
  DWORD written;
  HANDLE h = GetStdHandle(STD_OUTPUT_HANDLE);
  if (h && h != INVALID_HANDLE_VALUE)
    WriteFile(h, line.data(), static_cast<DWORD>(line.size()), &written, nullptr);
  log::Info("{}", s);
}

std::string Utf8(const fs::path& p) { return WideToUtf8(p.wstring()); }

std::wstring Upper(std::wstring s) {
  for (wchar_t& c : s) c = static_cast<wchar_t>(std::towupper(c));
  return s;
}

void WriteText(const fs::path& file, const std::string& text) {
  std::ofstream f(file, std::ios::binary | std::ios::trunc);
  f << text;
  if (!f) throw std::runtime_error("test file not writable: " + Utf8(file));
}

std::string ReadText(const fs::path& file) {
  std::ifstream f(file, std::ios::binary);
  return std::string(std::istreambuf_iterator<char>(f), std::istreambuf_iterator<char>());
}

fs::path MakeFile(const fs::path& file, uint64_t size = kSize) {
  WriteText(file, std::string(static_cast<size_t>(size), 'x'));
  return file;
}

FILETIME ToFileTime(int64_t t) {
  return {static_cast<DWORD>(t & 0xFFFFFFFF), static_cast<DWORD>(static_cast<uint64_t>(t) >> 32)};
}

void SetWriteTime(const fs::path& file, int64_t t) {
  HANDLE h = CreateFileW(file.c_str(), FILE_WRITE_ATTRIBUTES, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                         nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
  if (h == INVALID_HANDLE_VALUE) throw std::runtime_error("cannot set the time: " + Utf8(file));
  const FILETIME ft = ToFileTime(t);
  const BOOL ok = SetFileTime(h, nullptr, nullptr, &ft);
  CloseHandle(h);
  if (!ok) throw std::runtime_error("SetFileTime failed: " + Utf8(file));
}

int64_t WriteTime(const fs::path& file) {
  WIN32_FILE_ATTRIBUTE_DATA d{};
  if (!GetFileAttributesExW(file.c_str(), GetFileExInfoStandard, &d))
    throw std::runtime_error("cannot read the time: " + Utf8(file));
  return static_cast<int64_t>((static_cast<uint64_t>(d.ftLastWriteTime.dwHighDateTime) << 32) |
                              d.ftLastWriteTime.dwLowDateTime);
}

bool Exists(const fs::path& p) {
  std::error_code ec;
  return fs::exists(p, ec);
}

// A test case with fresh folders. The first deviation is remembered.
struct Case {
  std::string name;
  fs::path root, data, clips;
  std::string failure;

  void Check(bool ok, const std::string& expected, const std::string& got) {
    if (!ok && failure.empty()) failure = "expected " + expected + " got " + got;
  }

  fs::path Database() const { return data / L"wrenclip.db"; }
  StorageLimit Limit() const { return StorageLimit(Database()); }

  void Favorite(const std::wstring& file) const {
    db::Database db(Database());
    db::Statement(db.Raw(), "UPDATE contents SET is_favorite = 1 WHERE file_name = ?").Bind(WideToUtf8(file)).Run();
  }
  void Uploads(const std::string& text) const { db::Database(Database()).Set("uploads", text); }
  void Draft(const fs::path& clip, const std::string& text) const {
    db::Database db(Database());
    db::Statement(db.Raw(), "INSERT OR REPLACE INTO edits(size, modified, changed_at, data) VALUES(?, ?, 0, ?)")
        .Bind(static_cast<int64_t>(fs::file_size(clip))).Bind(WriteTime(clip)).Bind(text).Run();
  }

  // create a file and register it with its own save time
  fs::path Add(const std::wstring& file, int time, uint64_t size = kSize) const {
    const fs::path p = MakeFile(clips / file, size);
    Limit().Put(p, T(time));
    return p;
  }

  StorageLimit::Plan PlanFor(uint64_t limit, uint64_t needed = 0, const std::vector<fs::path>& busy = {}) const {
    return Limit().MakePlan(clips, limit, needed, busy);
  }

  uint64_t Used() const { return PlanFor(kHuge).used; }

  void CheckUsed(uint64_t expected) {
    const uint64_t used = Used();
    Check(used == expected, std::format("used={}", expected), std::format("used={}", used));
  }

  // runs Enforce and checks that of "all" exactly "gone" has disappeared
  StorageLimit::Result Enforce(uint64_t limit, const std::vector<fs::path>& all, const std::vector<fs::path>& gone,
                               uint64_t needed = 0, const std::vector<fs::path>& busy = {}) {
    const StorageLimit::Result r = Limit().Enforce(clips, limit, needed, busy);
    CheckFiles(all, gone);
    Check(r.deleted == static_cast<int>(gone.size()), std::format("deleted={}", gone.size()),
          std::format("deleted={}", r.deleted));
    return r;
  }

  void CheckFiles(const std::vector<fs::path>& all, const std::vector<fs::path>& gone) {
    for (const auto& p : all) {
      const bool shouldBeGone = std::find(gone.begin(), gone.end(), p) != gone.end();
      const std::string n = Utf8(p.filename());
      Check(Exists(p) != shouldBeGone, n + (shouldBeGone ? " deleted" : " present"),
            n + (shouldBeGone ? " still present" : " deleted"));
    }
  }
};

// 1
void TestThreshold(Case& c) {
  const auto a = c.Add(L"a.mkv", 1), b = c.Add(L"b.mkv", 2), n = c.Add(L"c.mkv", 3);
  c.CheckUsed(3 * kSize);
  const auto plan = c.PlanFor(5 * kSize);
  c.Check(plan.safe && plan.reachable, "safe and reachable (missing files are fine)",
          std::format("safe={} reachable={}", plan.safe, plan.reachable));
  c.Enforce(3 * kSize + 1, {a, b, n}, {});
  c.Enforce(3 * kSize, {a, b, n}, {});
  const auto r = c.Enforce(3 * kSize - 1, {a, b, n}, {a});
  c.Check(r.bytes == kSize && r.withinLimit, "bytes=1000, withinLimit",
          std::format("bytes={} withinLimit={}", r.bytes, r.withinLimit));
}

// 2
void TestSavedTimeOrder(Case& c) {
  const auto a = c.Add(L"z_alt.mkv", 1), b = c.Add(L"a_mittel.mkv", 2), n = c.Add(L"m_neu.mkv", 3);
  // modification times exactly the other way around
  SetWriteTime(a, T(3000));
  SetWriteTime(b, T(2000));
  SetWriteTime(n, T(1000));
  const auto plan = c.PlanFor(2 * kSize);
  c.Check(plan.remove.size() == 1 && plan.remove[0].file.filename() == a.filename() && plan.remove[0].saved == T(1),
          "plan: z_alt.mkv with its own save time",
          plan.remove.empty() ? std::string("an empty plan")
                              : std::format("{} saved={}", Utf8(plan.remove[0].file.filename()), plan.remove[0].saved));
  c.Enforce(2 * kSize, {a, b, n}, {a});
}

// 3
void TestNeeded(Case& c) {
  const auto a = c.Add(L"a.mkv", 1), b = c.Add(L"b.mkv", 2), n = c.Add(L"c.mkv", 3);
  c.Enforce(4 * kSize, {a, b, n}, {}, kSize);
  c.Enforce(4 * kSize, {a, b, n}, {a}, kSize + 1);
  c.Enforce(4 * kSize, {b, n}, {b}, 3 * kSize);
}

// 4
void TestOnlyRegistered(Case& c) {
  const auto a = c.Add(L"a.mkv", 1), b = c.Add(L"b.mkv", 2);
  const auto foreign = MakeFile(c.clips / L"urlaub.mp4");
  const auto recording = MakeFile(c.clips / L"WrenClip_Aufnahme_2020-01-01_10-00-00.mkv");
  const auto copy = c.clips / L"a - Kopie.mkv";
  fs::copy_file(a, copy);
  fs::create_directory(c.clips / L"Unterordner");
  const auto sub = MakeFile(c.clips / L"Unterordner" / L"alt.mkv");
  const auto subRegistered = c.Add(L"Unterordner\\eingetragen.mkv", 0);  // older than all others
  const std::vector<fs::path> all{a, b, foreign, recording, copy, sub, subRegistered};
  for (const auto& p : all)
    if (p != subRegistered) SetWriteTime(p, T(0));
  c.CheckUsed(2 * kSize);
  c.Enforce(2 * kSize - 1, all, {a});
  // even with limit 0 all files that aren't ours stay (b is the newest)
  c.Enforce(0, {b, foreign, recording, copy, sub, subRegistered}, {});
}

// 5
void TestRenamed(Case& c) {
  const auto a = c.Add(L"a.mkv", 1), b = c.Add(L"b.mkv", 2);
  const auto renamed = c.clips / L"Mein bester Moment ü.mkv";
  fs::rename(a, renamed);
  c.CheckUsed(2 * kSize);
  c.Enforce(2 * kSize - 1, {renamed, b}, {renamed});
}

// 6
void TestSizeChanged(Case& c) {
  const auto a = c.Add(L"a.mkv", 1), b = c.Add(L"b.mkv", 2), n = c.Add(L"c.mkv", 3);
  {
    std::ofstream f(a, std::ios::binary | std::ios::app);  // same file ID, different size
    f << "mehr";
  }
  c.Enforce(2 * kSize - 1, {a, b, n}, {b});
}

// 7
void TestFavoritesAndUploads(Case& c) {
  const auto fav = c.Add(L"Favorit.mkv", 1);
  const auto pend = c.Add(L"pending ü.mkv", 2);
  const auto upl = c.Add(L"uploading.mkv", 3);
  const auto fail = c.Add(L"failed.mkv", 4);
  const auto done = c.Add(L"done.mkv", 5);
  const auto n = c.Add(L"neu.mkv", 6);
  c.Favorite(L"Favorit.mkv");
  json uploads = json::array();
  uploads.push_back({{"file", Utf8(pend)}, {"state", "pending"}});
  uploads.push_back({{"file", Utf8(upl)}, {"state", "uploading"}});
  uploads.push_back({{"file", Utf8(fail)}, {"state", "failed"}});
  uploads.push_back({{"file", Utf8(done)}, {"state", "done"}});
  c.Uploads(uploads.dump());
  c.CheckUsed(6 * kSize);  // protected ones count too
  c.Enforce(6 * kSize - 1, {fav, pend, upl, fail, done, n}, {done});
}

// 8
void TestDraft(Case& c) {
  const auto a = c.Add(L"a.mkv", 1), b = c.Add(L"b.mkv", 2), n = c.Add(L"c.mkv", 3);
  SetWriteTime(a, T(500));  // otherwise a and b can have the same time and thus the same draft
  c.Draft(a, "{}");
  c.Enforce(3 * kSize - 1, {a, b, n}, {b});
}

// 8: drafts without a change don't protect, every real change does
void TestDraftChanges(Case& c) {
  const json plain = {{"Duration", 60}, {"Segments", {{{"Start", 0}, {"End", 60}, {"HasEffects", false}, {"HasFx", false}, {"Keys", json::array()}, {"Deleted", false}}}},
                      {"Marks", json::array()}, {"Titles", json::array()}, {"Tracks", {{{"Channels", ""}, {"Gain", 0}, {"Mute", false}, {"Solo", false}}}},
                      {"Color", {{"Active", false}}}, {"Audio", {{"Active", false}}}, {"FxNeedsEncode", false}, {"InPoint", nullptr}, {"OutPoint", nullptr},
                      {"CropW", 1}, {"CropH", 1}, {"MaxHeight", 0}};
  const auto a = c.Add(L"a.mkv", 1), n = c.Add(L"b.mkv", 2);
  SetWriteTime(a, T(500));
  const std::vector<std::pair<const char*, json>> changes = {
      {"/Segments/0/End", 40}, {"/Segments/0/Start", 5}, {"/Segments/0/HasEffects", true}, {"/Segments/0/HasFx", true}, {"/Segments/1", plain["Segments"][0]},
      {"/Marks/0", {{"Time", 1}}}, {"/Titles/0", {{"Text", "x"}}}, {"/Tracks/0/Mute", true}, {"/Tracks/0/Gain", -3.5}, {"/Color/Active", true},
      {"/Audio/Active", true}, {"/InPoint", 3}, {"/OutPoint", 9}, {"/CropW", 0.5}, {"/MaxHeight", 720}, {"/Duration", "kaputt"}};
  for (const auto& [where, value] : changes) {
    json changed = plain;
    changed[json::json_pointer(where)] = value;
    c.Draft(a, changed.dump());
    c.Check(c.PlanFor(2 * kSize - 1).remove.empty(), std::string("protected by ") + where, "would be deleted");
  }
  c.Draft(a, "{kaputt");
  c.Check(c.PlanFor(2 * kSize - 1).remove.empty(), "protected by a broken draft", "would be deleted");
  c.Draft(a, plain.dump());
  c.Enforce(2 * kSize - 1, {a, n}, {a});
}

// 7: renamed in Explorer, the database only knows the old name
void TestRenamedFavorite(Case& c) {
  const auto a = c.Add(L"a.mkv", 1), b = c.Add(L"b.mkv", 2), n = c.Add(L"c.mkv", 3);
  c.Favorite(L"a.mkv");
  const auto renamed = c.clips / L"umbenannt.mkv";
  fs::rename(a, renamed);
  c.Enforce(3 * kSize - 1, {renamed, b, n}, {b});
}

// 9
void TestBusy(Case& c) {
  const auto a = c.Add(L"a.mkv", 1), b = c.Add(L"b.mkv", 2), d = c.Add(L"c.mkv", 3), n = c.Add(L"d.mkv", 4);
  std::wstring other = Upper((c.clips / L"." / L"a.mkv").wstring());
  std::replace(other.begin(), other.end(), L'\\', L'/');
  c.Enforce(4 * kSize - 1, {a, b, d, n}, {b}, 0, {fs::path(other)});
  c.Enforce(3 * kSize - 1, {a, d, n}, {d}, 0, {a});
}

// 10
void TestOpenFile(Case& c) {
  const auto a = c.Add(L"a.mkv", 1), b = c.Add(L"b.mkv", 2), n = c.Add(L"c.mkv", 3);
  HANDLE h = CreateFileW(a.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr,
                         OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
  c.Check(h != INVALID_HANDLE_VALUE, "open test file", "error while opening");
  if (h == INVALID_HANDLE_VALUE) return;
  c.Enforce(3 * kSize - 1, {a, b, n}, {b});
  CloseHandle(h);
}

// 11
void TestReadOnly(Case& c) {
  const auto a = c.Add(L"a.mkv", 1), b = c.Add(L"b.mkv", 2), n = c.Add(L"c.mkv", 3);
  SetFileAttributesW(a.c_str(), FILE_ATTRIBUTE_READONLY);
  c.Enforce(3 * kSize - 1, {a, b, n}, {b});
  SetFileAttributesW(a.c_str(), FILE_ATTRIBUTE_NORMAL);
}

// 12
void CheckUntouched(Case& c, const std::vector<fs::path>& files) {
  const auto plan = c.PlanFor(kSize);
  c.Check(!plan.safe && plan.remove.empty(), "safe=false, empty plan", std::format("safe={} remove={}", plan.safe, plan.remove.size()));
  c.Enforce(kSize, files, {});
}

void TestBrokenUploads(Case& c) {
  const auto a = c.Add(L"a.mkv", 1), b = c.Add(L"b.mkv", 2), n = c.Add(L"c.mkv", 3);
  c.Uploads("{kaputt");
  CheckUntouched(c, {a, b, n});
}

void TestBrokenDatabase(Case& c) {
  const auto a = c.Add(L"a.mkv", 1), b = c.Add(L"b.mkv", 2), n = c.Add(L"c.mkv", 3);
  WriteText(c.Database(), std::string(8192, 'x'));
  CheckUntouched(c, {a, b, n});
  c.Limit().Register(n);  // doesn't throw
  c.Check(ReadText(c.Database()) == std::string(8192, 'x'), "broken file unchanged", "overwritten");
}

void TestLockedDatabase(Case& c) {
  const auto a = c.Add(L"a.mkv", 1), b = c.Add(L"b.mkv", 2);
  const HANDLE h = CreateFileW(c.Database().c_str(), GENERIC_READ | GENERIC_WRITE, 0, nullptr, OPEN_EXISTING, 0, nullptr);
  c.Check(h != INVALID_HANDLE_VALUE, "database locked", "not lockable");
  CheckUntouched(c, {a, b});
  if (h != INVALID_HANDLE_VALUE) CloseHandle(h);
  c.Enforce(2 * kSize - 1, {a, b}, {a});
}

// 13
void TestUnreachableFavorites(Case& c) {
  const auto a = c.Add(L"a.mkv", 1), b = c.Add(L"b.mkv", 2), n = c.Add(L"c.mkv", 3);
  for (const wchar_t* name : {L"a.mkv", L"b.mkv", L"c.mkv"}) c.Favorite(name);
  const auto plan = c.PlanFor(kSize);
  c.Check(!plan.reachable && plan.remove.empty(), "reachable=false, empty plan",
          std::format("reachable={} remove={}", plan.reachable, plan.remove.size()));
  const auto r = c.Enforce(kSize, {a, b, n}, {});
  c.Check(!r.withinLimit, "withinLimit=false", "true");
}

void TestUnreachableOneHuge(Case& c) {
  const auto a = c.Add(L"a.mkv", 1), big = c.Add(L"gross.mkv", 2, 5 * kSize);
  const auto plan = c.PlanFor(2 * kSize);
  c.Check(!plan.reachable && plan.remove.empty(), "reachable=false, empty plan",
          std::format("reachable={} remove={}", plan.reachable, plan.remove.size()));
  const auto r = c.Enforce(2 * kSize, {a, big}, {});
  c.Check(!r.withinLimit, "withinLimit=false", "true");
  // needed alone above the limit deletes nothing either
  c.Enforce(10 * kSize, {a, big}, {}, 11 * kSize);
}

void TestNewestKept(Case& c) {
  const auto only = c.Add(L"a.mkv", 1, 5 * kSize);
  const auto r = c.Enforce(kSize, {only}, {});
  c.Check(!r.withinLimit, "withinLimit=false", "true");
}

// 14
void TestTakePut(Case& c) {
  const auto a = c.Add(L"a.mkv", 1), b = c.Add(L"b.mkv", 2), n = c.Add(L"c.mkv", 3);
  const auto unknown = MakeFile(c.clips / L"unbekannt.mkv");
  c.Check(!c.Limit().Take(unknown).has_value(), "Take without an entry = nullopt", "a value");
  db::Database db(c.Database());
  db.Exec("UPDATE contents SET title = 'Ass' WHERE file_name = 'a.mkv'");
  const std::optional<int64_t> saved = c.Limit().Take(a);
  c.Check(saved.has_value() && *saved == T(1), std::format("Take={}", T(1)),
          saved ? std::to_string(*saved) : std::string("nullopt"));
  c.CheckUsed(2 * kSize);
  // replace as in the AV1 conversion: new file, different size, same name
  const auto temp = MakeFile(c.clips / L"a.tmp", kSize / 2);
  fs::remove(a);
  fs::rename(temp, a);
  c.Limit().Put(a, saved.value_or(T(1)));
  c.Check(db.Number("SELECT count(*) FROM contents WHERE file_name = 'a.mkv' AND title = 'Ass'") == 1 && db.Number("SELECT count(*) FROM contents") == 3, "name stays with the clip",
          "name lost or duplicate entry");
  const auto plan = c.PlanFor(2 * kSize);
  c.Check(plan.remove.size() == 1 && plan.remove[0].saved == T(1) && plan.remove[0].size == kSize / 2,
          "plan: a.mkv with its old save time",
          plan.remove.empty() ? std::string("an empty plan") : Utf8(plan.remove[0].file.filename()));
  c.Enforce(2 * kSize, {a, b, n, unknown}, {a});
}

// 15
const std::vector<std::wstring> kPatterns{L"WrenClip_{type}_{programm}_{date}_{time}", L"WrenClip_{type}_{date}_{time}"};

void TestFindUnknown(Case& c) {
  // sorted differently alphabetically and by modification time than by the time in the name
  const auto oldest = MakeFile(c.clips / L"WrenClip_Clip_zzz_2026-12-20_10-00-00.mkv");
  const auto middle = MakeFile(c.clips / L"WrenClip_Clip_2026-12-21_10-00-00.mkv");
  const auto later = MakeFile(c.clips / L"WrenClip_Clip_cod_2026-12-21_14-35-19.mkv");
  const auto dup = MakeFile(c.clips / L"WrenClip_Clip_cod_2026-12-21_14-35-19 (2).mkv");
  SetWriteTime(oldest, T(4000));
  SetWriteTime(middle, T(3000));
  SetWriteTime(later, T(2000));
  SetWriteTime(dup, T(1000));
  const std::vector<fs::path> others{
      MakeFile(c.clips / L"WrenClip_Aufnahme_cod_2026-12-19_14-35-19.mkv"),
      MakeFile(c.clips / L"WrenClip_Recording_cod_2026-12-19_14-35-19.mkv"),
      MakeFile(c.clips / L"WrenClip_Aufnahme_2026-12-19_14-35-19.mkv"),
      MakeFile(c.clips / L"urlaub.mp4"),
      MakeFile(c.clips / L"WrenClip_Clip_cod_2026-12-21_14-35-19_Schnitt.mp4"),
      c.Add(L"WrenClip_Clip_cod_2026-12-18_14-35-19.mkv", 1),  // already registered
  };

  const auto found = c.Limit().FindUnknown(c.clips, kPatterns);
  auto savedOf = [&](const fs::path& p) -> std::optional<int64_t> {
    for (const auto& clip : found)
      if (clip.file.filename() == p.filename()) return clip.saved;
    return std::nullopt;
  };
  std::string names;
  for (const auto& clip : found) names += "[" + Utf8(clip.file.filename()) + "]";
  const auto o = savedOf(oldest), m = savedOf(middle), l = savedOf(later), d = savedOf(dup);
  c.Check(found.size() == 4 && o && m && l && d, "exactly the four clips",
          std::format("{} matches: {}", found.size(), names));
  if (o && m && l && d) {
    c.Check(*o < *m && *m < *l && *l <= *d + kSecond && *d <= *l + kSecond, "order by the time in the name",
            std::format("{} {} {} {}", *o, *m, *l, *d));
    // 2026-12-20 10:00 to 2026-12-21 10:00 = one day (not a clock change day)
    c.Check(*m - *o == 86400 * kSecond, "one day apart", std::to_string(*m - *o));
  }

  for (const wchar_t* bad : {L"WrenClip_{date}_{time}", L"WrenClip_{programm}_{date}_{time}", L"WrenClip_{type}_{programm}"}) {
    const auto none = c.Limit().FindUnknown(c.clips, {bad});
    c.Check(none.empty(), "nothing for pattern " + WideToUtf8(bad), std::format("{} matches", none.size()));
  }

  // taken over: the oldest by the time in its name goes first (after the one already registered)
  c.Limit().Adopt(found);
  std::vector<fs::path> all{oldest, middle, later, dup};
  all.insert(all.end(), others.begin(), others.end());
  c.CheckUsed(5 * kSize);
  const fs::path registered = others.back();
  // the clip registered beforehand with T(1) (2022) is the oldest
  c.Enforce(3 * kSize, all, {registered, oldest});
}

// 16
void TestPlanExtra(Case& c) {
  const auto known = c.Add(L"bekannt.mkv", 1);
  const auto u1 = MakeFile(c.clips / L"WrenClip_Clip_cod_2020-01-01_10-00-00.mkv");
  const auto u2 = MakeFile(c.clips / L"WrenClip_Clip_cod_2020-01-02_10-00-00.mkv");
  const auto u3 = MakeFile(c.clips / L"WrenClip_Clip_cod_2020-01-03_10-00-00.mkv");
  const std::vector<fs::path> all{known, u1, u2, u3};

  const auto found = c.Limit().FindUnknown(c.clips, kPatterns);
  const auto plan = c.Limit().MakePlan(c.clips, 2 * kSize, 0, {}, found);
  c.CheckFiles(all, {});
  c.CheckUsed(kSize);  // MakePlan registers nothing
  c.Check(plan.used == 4 * kSize && plan.remove.size() == 2 && plan.RemoveBytes() == 2 * kSize,
          "used=4000, 2 to delete",
          std::format("used={} remove={} bytes={}", plan.used, plan.remove.size(), plan.RemoveBytes()));
  std::vector<fs::path> predicted;
  for (const auto& clip : plan.remove)
    for (const auto& p : all)
      if (p.filename() == clip.file.filename()) predicted.push_back(p);
  c.Check(predicted == std::vector<fs::path>{u1, u2}, "prediction: the two from 2020, oldest first",
          "different files or order");

  c.Limit().Adopt(found);
  c.Enforce(2 * kSize, all, predicted);
}

// 17
void TestTwoFolders(Case& c) {
  const fs::path second = c.root / L"clips2";
  fs::create_directory(second);
  const auto otherOld = MakeFile(second / L"alt.mkv");
  c.Limit().Put(otherOld, T(0));
  // the same start of a folder name must not count as the same folder ("clips" / "clips2")
  const auto a = c.Add(L"a.mkv", 1), b = c.Add(L"b.mkv", 2);
  c.CheckUsed(2 * kSize);
  c.Enforce(2 * kSize - 1, {a, b, otherOld}, {a});
  c.Enforce(0, {b, otherOld}, {});
}

// 18
void TestMissingFolder(Case& c) {
  const fs::path gone = c.root / L"gibtesnicht";
  const auto a = c.Add(L"a.mkv", 1);
  const auto plan = c.Limit().MakePlan(gone, 0, kSize, {});
  c.Check(plan.remove.empty(), "empty plan", std::to_string(plan.remove.size()));
  const auto r = c.Limit().Enforce(gone, 0, kSize, {});
  c.Check(r.deleted == 0, "deleted=0", std::to_string(r.deleted));
  const auto found = c.Limit().FindUnknown(gone, kPatterns);
  c.Check(found.empty(), "nothing found", std::to_string(found.size()));
  c.Limit().Register(gone / L"x.mkv");
  c.Limit().Put(gone / L"y.mkv", T(1));
  c.Limit().Take(gone / L"z.mkv");
  c.CheckFiles({a}, {});
}

// 20: the path in the running core: register with the limit off, turn it on, make room for the next clip
void TestKeeper(Case& c) {
  constexpr uint64_t kMB = 1ull << 20;
  const auto big = [&](const wchar_t* name) {  // file without content, takes no space
    const fs::path p = c.clips / name;
    HANDLE h = CreateFileW(p.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_NEW, 0, nullptr);
    DWORD done;
    LARGE_INTEGER size;
    size.QuadPart = 400 * kMB;
    const bool ok = h != INVALID_HANDLE_VALUE && DeviceIoControl(h, FSCTL_SET_SPARSE, nullptr, 0, nullptr, 0, &done, nullptr) &&
                    SetFilePointerEx(h, size, nullptr, FILE_BEGIN) && SetEndOfFile(h);
    if (h != INVALID_HANDLE_VALUE) CloseHandle(h);
    if (!ok) throw std::runtime_error("cannot create the large test file");
    return p;
  };
  Config cfg;
  cfg.output.folder = Utf8(c.clips);
  cfg.output.maxStorageGB = 1;
  StorageKeeper keeper(c.Database());
  std::atomic<int> background{0};
  keeper.Start([] { return std::vector<fs::path>{}; }, [&](int n) { background += n; });
  keeper.UpdateConfig(cfg);
  std::vector<fs::path> f;
  for (const wchar_t* name : {L"a.mkv", L"b.mkv", L"c.mkv"}) {
    f.push_back(big(name));
    keeper.ClipSaved(f.back());
    Sleep(20);
  }
  keeper.MakeRoom(400 * kMB);
  c.CheckFiles(f, {});  // turned off: nothing deleted
  cfg.output.limitStorage = true;
  keeper.UpdateConfig(cfg);
  for (int i = 0; i < 200 && background == 0; ++i) Sleep(25);
  c.Check(background == 1, "1 deleted in the background", std::to_string(background));
  c.CheckFiles(f, {f[0]});
  const auto room = keeper.MakeRoom(400 * kMB);
  c.Check(room.deleted == 1, "1 deleted before the clip", std::to_string(room.deleted));
  f.push_back(big(L"d.mkv"));
  const auto saved = keeper.ClipSaved(f.back());
  c.Check(saved.deleted == 0 && saved.withinLimit, "nothing more after that", std::to_string(saved.deleted));
  c.CheckFiles(f, {f[0], f[1]});
  keeper.Stop();
}

// 19
void TestParallelRegister(Case& c) {
  std::vector<fs::path> files;
  for (int i = 0; i < 10; ++i) files.push_back(MakeFile(c.clips / std::format(L"p{}.mkv", i)));
  HANDLE start = CreateEventW(nullptr, TRUE, FALSE, nullptr);
  std::vector<std::thread> threads;
  for (const auto& file : files)
    threads.emplace_back([&c, &file, start] {
      WaitForSingleObject(start, INFINITE);
      try {
        c.Limit().Register(file);
      } catch (...) {
        // missing entry shows up below
      }
    });
  SetEvent(start);
  for (auto& t : threads) t.join();
  CloseHandle(start);
  c.CheckUsed(10 * kSize);
}

} // namespace

int RunStorageSelfTest() {
  if (AttachConsole(ATTACH_PARENT_PROCESS) == FALSE) AllocConsole();
  SetConsoleOutputCP(CP_UTF8);

  // only a folder newly created by ourselves is used and deleted at the end
  fs::path root;
  try {
    const fs::path base = fs::temp_directory_path();
    for (int i = 0; i < 100 && root.empty(); ++i) {
      std::wstring name = std::format(L"wrenclip-storage-test-{}", GetCurrentProcessId());
      if (i > 0) name += std::format(L"-{}", i);
      if (fs::create_directory(base / name)) root = base / name;
    }
  } catch (const std::exception& e) {
    Out(std::string("ERROR: ") + e.what());
    return 1;
  }
  if (root.empty()) {
    Out("ERROR: no fresh test folder");
    return 1;
  }

  int number = 0, failed = 0;
  auto run = [&](const std::string& name, auto&& test) {
    Case c;
    c.name = name;
    try {
      c.root = root / std::to_wstring(++number);
      c.data = c.root / L"data";
      c.clips = c.root / L"clips";
      fs::create_directories(c.data);
      fs::create_directories(c.clips);
      std::vector<std::string> notes;
      if (datastore::Prepare({c.Database(), c.data, c.data, c.clips}, notes) != datastore::Result::Ok) throw std::runtime_error("no test database");
      test(c);
    } catch (const std::exception& e) {
      c.Check(false, "no exception", e.what());
    } catch (...) {
      c.Check(false, "no exception", "unknown exception");
    }
    if (c.failure.empty()) {
      Out("ok   " + c.name);
    } else {
      Out("FAIL " + c.name + ": " + c.failure);
      ++failed;
    }
  };

  run("1 limit: below, exact, one byte above", TestThreshold);
  run("2 oldest by save time", TestSavedTimeOrder);
  run("3 needed is counted", TestNeeded);
  run("4 only registered clips", TestOnlyRegistered);
  run("5 renamed clip", TestRenamed);
  run("6 changed size", TestSizeChanged);
  run("7 favorites and uploads", TestFavoritesAndUploads);
  run("8 edit draft", TestDraft);
  run("8 draft without changes", TestDraftChanges);
  run("7 renamed favorite", TestRenamedFavorite);
  run("9 busy", TestBusy);
  run("10 open file", TestOpenFile);
  run("11 read-only", TestReadOnly);
  run("12 broken upload list", TestBrokenUploads);
  run("12 broken database", TestBrokenDatabase);
  run("12 locked database", TestLockedDatabase);
  run("13 unreachable: all favorites", TestUnreachableFavorites);
  run("13 unreachable: one clip too large", TestUnreachableOneHuge);
  run("13 newest clip stays", TestNewestKept);
  run("14 Take/Put", TestTakePut);
  run("15 FindUnknown", TestFindUnknown);
  run("16 MakePlan with extra", TestPlanExtra);
  run("17 two folders", TestTwoFolders);
  run("18 missing folder", TestMissingFolder);
  run("19 ten threads", TestParallelRegister);
  run("20 in the running core", TestKeeper);

  std::error_code ec;
  fs::remove_all(root, ec);
  if (ec) Out("test folder not fully deleted: " + Utf8(root));

  Out(failed == 0 ? std::format("Storage test: all {} cases ok", number)
                  : std::format("Storage test: {} of {} cases FAILED", failed, number));
  return failed == 0 ? 0 : 1;
}

} // namespace wrenclip
