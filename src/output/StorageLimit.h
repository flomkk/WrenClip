// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <cstdint>
#include <filesystem>
#include <functional>
#include <memory>
#include <mutex>
#include <optional>
#include <string>
#include <vector>

#include "util/Database.h"

namespace wrenclip {

// "Limit storage space" (output.limitStorage): keeps the clips in the target folder below a maximum size and for that permanently
// deletes the oldest ones. When in doubt nothing is deleted.
//
// Only clips that have a save time in the database (table contents) are counted and deleted: the core registers it
// for every saved clip, even with the limit turned off. Recordings, exports from the editor, copies, other videos and subfolders
// stay untouched. A clip is recognized by file ID and size, so it survives being renamed.
//
// Never deleted: favorites, open uploads, clips with an edit in progress, files in post-processing (busy) and everything that
// another program currently has open (player, editor).
//
// Planning and deleting run under a named mutex: --storage-adopt changes the list too.
class StorageLimit {
 public:
  struct Clip {
    std::filesystem::path file;
    uint64_t size = 0;
    int64_t saved = 0;  // save time (FILETIME, UTC), it decides which is "the oldest"
  };
  struct Plan {
    std::vector<Clip> remove;   // to delete, oldest first
    uint64_t used = 0;          // all counted clips, including protected ones
    bool reachable = true;      // false: too much even without all deletable clips → nothing is deleted
    bool safe = true;           // false: database not readable → nothing is deleted
    uint64_t RemoveBytes() const;
  };
  struct Result {
    int deleted = 0;
    uint64_t bytes = 0;
    bool withinLimit = true;
  };
  using BusyFn = std::function<std::vector<std::filesystem::path>()>;

  // database: %APPDATA%\WrenClip\wrenclip.db, a separate one in tests. It is only opened when needed.
  explicit StorageLimit(std::filesystem::path database) : database_(std::move(database)) {}

  // register a finished saved clip
  void Register(const std::filesystem::path& clip);
  // For replacing a file (AV1 conversion): Take removes the clip from the count and returns the save time, Put
  // registers the new file with it again; name, tags and favorite stay. If it wasn't counted, Take returns nothing.
  std::optional<int64_t> Take(const std::filesystem::path& clip);
  void Put(const std::filesystem::path& clip, int64_t saved);

  // Existing clips not yet in the index, recognized by the file name (patterns: output.fileNamePattern).
  // A pattern without {type} and without date and time doesn't distinguish clips reliably and doesn't count.
  std::vector<Clip> FindUnknown(const std::filesystem::path& folder, const std::vector<std::wstring>& patterns) const;
  void Adopt(const std::vector<Clip>& clips);

  // What would be deleted so that with needed additional bytes at most limit is used. Deletes nothing.
  // extra: clips that are treated as if they were already in the index
  Plan MakePlan(const std::filesystem::path& folder, uint64_t limit, uint64_t needed, const std::vector<std::filesystem::path>& busy,
                const std::vector<Clip>& extra = {}) const;
  // Carries out the plan. If a file can't be deleted, the next one is up.
  Result Enforce(const std::filesystem::path& folder, uint64_t limit, uint64_t needed, const std::vector<std::filesystem::path>& busy);

 private:
  db::Database& Db() const;
  void Enter(const std::filesystem::path& clip, int64_t saved, bool replaced);

  std::filesystem::path database_;
  mutable std::mutex open_;
  mutable std::unique_ptr<db::Database> db_;
};

} // namespace wrenclip
