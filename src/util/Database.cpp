// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "util/Database.h"

#include <windows.h>
#include <winsqlite/winsqlite3.h>

#include <format>

#include "util/Paths.h"
#include "util/Strings.h"

namespace wrenclip::db {

namespace fs = std::filesystem;

namespace {

[[noreturn]] void Throw(sqlite3* db, int code, const char* what) {
  const char* text = db ? sqlite3_errmsg(db) : sqlite3_errstr(code);
  throw Error(code, std::format("{}: {} ({})", what, text ? text : "unknown error", code));
}

} // namespace

bool Error::Damaged() const noexcept {
  const int primary = code & 0xFF;
  return primary == SQLITE_CORRUPT || primary == SQLITE_NOTADB;
}

// --- Statement -------------------------------------------------------------------------------------

Statement::Statement(sqlite3* db, std::string_view sql) : db_(db) {
  const int rc = sqlite3_prepare_v2(db, sql.data(), static_cast<int>(sql.size()), &stmt_, nullptr);
  if (rc != SQLITE_OK) Throw(db, rc, "database query");
}

Statement::~Statement() { sqlite3_finalize(stmt_); }

Statement& Statement::Bind(int64_t value) {
  if (const int rc = sqlite3_bind_int64(stmt_, next_++, value); rc != SQLITE_OK) Throw(db_, rc, "database value");
  return *this;
}

Statement& Statement::Bind(std::string_view value) {
  const char* data = value.data() ? value.data() : "";  // otherwise empty text would become NULL
  if (const int rc = sqlite3_bind_text(stmt_, next_++, data, static_cast<int>(value.size()), SQLITE_TRANSIENT); rc != SQLITE_OK)
    Throw(db_, rc, "database value");
  return *this;
}

Statement& Statement::BindNull() {
  if (const int rc = sqlite3_bind_null(stmt_, next_++); rc != SQLITE_OK) Throw(db_, rc, "database value");
  return *this;
}

bool Statement::Step() {
  const int rc = sqlite3_step(stmt_);
  if (rc == SQLITE_ROW) return true;
  if (rc == SQLITE_DONE) return false;
  Throw(db_, rc, "database");
}

void Statement::Run() {
  while (Step()) {
  }
  sqlite3_reset(stmt_);
  sqlite3_clear_bindings(stmt_);
  next_ = 1;
}

std::string Statement::Text(int column) const {
  const auto* text = reinterpret_cast<const char*>(sqlite3_column_text(stmt_, column));
  return text ? std::string(text, static_cast<size_t>(sqlite3_column_bytes(stmt_, column))) : std::string();
}

int64_t Statement::Int(int column) const { return sqlite3_column_int64(stmt_, column); }
bool Statement::Null(int column) const { return sqlite3_column_type(stmt_, column) == SQLITE_NULL; }

// --- Database --------------------------------------------------------------------------------------

Database::Database(const fs::path& file, Mode mode) {
  const std::string name = WideToUtf8(file.wstring());
  const int flags = SQLITE_OPEN_READWRITE | SQLITE_OPEN_FULLMUTEX | (mode == Mode::Create ? SQLITE_OPEN_CREATE : 0);
  int rc = sqlite3_open_v2(name.c_str(), &db_, flags, nullptr);
  if (rc == SQLITE_OK) {
    sqlite3_busy_timeout(db_, 5000);
    // WAL as in other large programs: reading and writing don't get in each other's way. That doesn't work on a network drive,
    // then SQLite stays with the classic method on its own. FULL: what is saved survives even a power failure.
    rc = sqlite3_exec(db_, "PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON;", nullptr, nullptr, nullptr);
  }
  if (rc != SQLITE_OK) {
    const std::string text = db_ ? sqlite3_errmsg(db_) : "out of memory";
    sqlite3_close_v2(db_);
    throw Error(rc, std::format("database cannot be opened: {} ({})", text, rc));
  }
}

Database::~Database() { sqlite3_close_v2(db_); }

void Database::Exec(const char* sql) {
  std::lock_guard lock(mutex_);
  if (const int rc = sqlite3_exec(db_, sql, nullptr, nullptr, nullptr); rc != SQLITE_OK) Throw(db_, rc, "database");
}

int64_t Database::Number(const char* sql) {
  std::lock_guard lock(mutex_);
  Statement s(db_, sql);
  return s.Step() ? s.Int(0) : 0;
}

std::optional<std::string> Database::Get(std::string_view key) {
  std::lock_guard lock(mutex_);
  Statement s(db_, "SELECT value FROM key_values WHERE key = ?");
  s.Bind(key);
  if (!s.Step()) return {};
  return s.Text(0);
}

void Database::Set(std::string_view key, std::string_view value) {
  std::lock_guard lock(mutex_);
  if (const auto old = Get(key); old && *old == value) return;
  Statement(db_, "INSERT OR REPLACE INTO key_values(key, value) VALUES(?, ?)").Bind(key).Bind(value).Run();
}

void Database::Remove(std::string_view key) {
  std::lock_guard lock(mutex_);
  Statement(db_, "DELETE FROM key_values WHERE key = ?").Bind(key).Run();
}

bool Database::Healthy() noexcept {
  try {
    std::lock_guard lock(mutex_);
    Statement s(db_, "PRAGMA quick_check(1)");
    return s.Step() && s.Text(0) == "ok";
  } catch (const std::exception&) {
    return false;
  }
}

void Database::BackupTo(const fs::path& target) {
  fs::create_directories(target.parent_path());
  fs::path part = target;
  part += std::format(L".{}.tmp", GetCurrentProcessId());
  std::error_code ec;
  fs::remove(part, ec);
  try {
    sqlite3* copy = nullptr;
    int rc = sqlite3_open_v2(WideToUtf8(part.wstring()).c_str(), &copy, SQLITE_OPEN_READWRITE | SQLITE_OPEN_CREATE | SQLITE_OPEN_FULLMUTEX, nullptr);
    if (rc == SQLITE_OK) {
      if (sqlite3_backup* backup = sqlite3_backup_init(copy, "main", db_, "main")) {
        for (int i = 0; i < 50; ++i) {
          rc = sqlite3_backup_step(backup, -1);
          if (rc != SQLITE_BUSY && rc != SQLITE_LOCKED) break;
          Sleep(100);
        }
        const int finished = sqlite3_backup_finish(backup);
        rc = rc == SQLITE_DONE ? finished : rc;
      } else {
        rc = sqlite3_errcode(copy);
      }
      // a single file without side files
      if (rc == SQLITE_OK) rc = sqlite3_exec(copy, "PRAGMA journal_mode=DELETE", nullptr, nullptr, nullptr);
      if (rc == SQLITE_OK) {
        Statement check(copy, "PRAGMA quick_check(1)");
        if (!check.Step() || check.Text(0) != "ok") rc = SQLITE_CORRUPT;
      }
    }
    sqlite3_close_v2(copy);
    if (rc != SQLITE_OK) throw Error(rc, std::format("backup failed: {}", sqlite3_errstr(rc)));
    if (!MoveFileExW(part.c_str(), target.c_str(), MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH))
      throw std::runtime_error("backup cannot be put in place: " + LastErrorMessage());
  } catch (...) {
    fs::remove(part, ec);
    throw;
  }
}

// --- Transaction -----------------------------------------------------------------------------------

Transaction::Transaction(Database& db) : db_(db), lock_(db.Mutex()), nested_(sqlite3_get_autocommit(db.Raw()) == 0) {
  if (!nested_) db_.Exec("BEGIN IMMEDIATE");
}

Transaction::~Transaction() {
  if (!done_ && !nested_) sqlite3_exec(db_.Raw(), "ROLLBACK", nullptr, nullptr, nullptr);
}

void Transaction::Commit() {
  if (!nested_) db_.Exec("COMMIT");
  done_ = true;
}

// --- Shared ----------------------------------------------------------------------------------------

namespace {
std::mutex g_mutex;
std::shared_ptr<Database> g_shared;

std::shared_ptr<Database> Open() {
  std::lock_guard lock(g_mutex);
  if (!g_shared) g_shared = std::make_shared<Database>(paths::DatabaseFile());
  return g_shared;
}
} // namespace

Database& Shared() { return *Open(); }

std::shared_ptr<Database> TryShared() noexcept {
  try {
    return Open();
  } catch (...) {
    return nullptr;
  }
}

} // namespace wrenclip::db
