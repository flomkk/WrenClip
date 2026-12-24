// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <cstdint>
#include <filesystem>
#include <memory>
#include <mutex>
#include <optional>
#include <stdexcept>
#include <string>
#include <string_view>

struct sqlite3;
struct sqlite3_stmt;

// Thin layer over the SQLite that Windows ships with (winsqlite3.dll). Only use simple statements: on Windows 10 1903
// it is much older than on Windows 11 (no UPSERT, no JSON functions).
namespace wrenclip::db {

struct Error : std::runtime_error {
  Error(int c, const std::string& message) : std::runtime_error(message), code(c) {}
  int code;                      // SQLITE_…
  bool Damaged() const noexcept;  // the file itself is broken, not just busy or unreadable
};

class Statement {
 public:
  Statement(sqlite3* db, std::string_view sql);
  ~Statement();
  Statement(const Statement&) = delete;
  Statement& operator=(const Statement&) = delete;

  // in order, starting at 1
  Statement& Bind(int64_t value);
  Statement& Bind(std::string_view value);
  Statement& BindNull();
  Statement& BindTextOrNull(std::string_view value) { return value.empty() ? BindNull() : Bind(value); }

  bool Step();  // true: there is a row
  void Run();   // without a result; reusable afterwards
  std::string Text(int column) const;
  int64_t Int(int column) const;
  bool Null(int column) const;

 private:
  sqlite3* db_;
  sqlite3_stmt* stmt_ = nullptr;
  int next_ = 1;
};

// A connection, usable from any thread. Whoever keeps several statements together takes a Transaction: it also
// locks out other threads of this connection. Other processes wait up to five seconds.
class Database {
 public:
  enum class Mode { Existing, Create };
  explicit Database(const std::filesystem::path& file, Mode mode = Mode::Existing);
  ~Database();
  Database(const Database&) = delete;
  Database& operator=(const Database&) = delete;

  void Exec(const char* sql);
  int64_t Number(const char* sql);  // first column of the first row, otherwise 0
  sqlite3* Raw() const { return db_; }
  std::recursive_mutex& Mutex() { return mutex_; }

  // table key_values
  std::optional<std::string> Get(std::string_view key);
  void Set(std::string_view key, std::string_view value);  // only writes if something changes
  void Remove(std::string_view key);

  bool Healthy() noexcept;  // PRAGMA quick_check
  // Complete copy, even while others are writing. Replaces target only once the copy has been checked. Throws.
  void BackupTo(const std::filesystem::path& target);

 private:
  sqlite3* db_ = nullptr;
  std::recursive_mutex mutex_;
};

class Transaction {
 public:
  explicit Transaction(Database& db);  // locks for writing right away
  ~Transaction();                      // without Commit: everything is rolled back
  void Commit();
  Transaction(const Transaction&) = delete;
  Transaction& operator=(const Transaction&) = delete;

 private:
  Database& db_;
  std::unique_lock<std::recursive_mutex> lock_;
  bool nested_, done_ = false;
};

// The user's database (paths::DatabaseFile), opened once per process. Creates nothing: datastore::Prepare does that.
// Throws db::Error as long as it can't be opened.
Database& Shared();
std::shared_ptr<Database> TryShared() noexcept;

} // namespace wrenclip::db
