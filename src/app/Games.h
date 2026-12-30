// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <windows.h>

#include <condition_variable>
#include <deque>
#include <filesystem>
#include <map>
#include <mutex>
#include <optional>
#include <string>
#include <string_view>
#include <thread>
#include <vector>

#include "util/Database.h"

// Which game does a clip belong to? Everything here works with the path of the program (Windows tells it without a handle to the
// game) and files on the disk. The game itself is never touched. Only games from the own list count. Details in docs/GAMES.md
namespace wrenclip {

struct Game {
  std::string key;  // from the list
  std::string name;
};

// The own list (games/games.txt): built in, a newer one comes from GitHub without a program update
class GameList {
 public:
  enum class Kind { Unknown, Game, NoGame };
  struct Hit {
    Kind kind = Kind::Unknown;
    Game game;
  };

  static std::optional<GameList> Parse(std::string_view text);  // nullopt: not a usable list
  static GameList Load(db::Database* db);                       // the newer of the built-in and the downloaded one

  int Version() const { return version_; }
  size_t Size() const { return games_.size(); }
  Hit ByProgram(const std::wstring& path) const;
  Hit BySteam(const std::string& number) const;
  Hit ByFileName(const std::wstring& clip) const;  // clips from before the detection: "cod 2026-12-24 ..."
  Hit ByName(const std::string& name) const;       // as the launcher calls it
  const Game* ByKey(const std::string& key) const;

 private:
  struct Program {
    std::wstring folder;  // empty: the file name is enough
    int game;             // -1: never a game
  };
  int version_ = 0;
  std::vector<Game> games_;
  std::multimap<std::wstring, Program> programs_;
  std::map<std::string, int> steam_;
};

// The list first, then the data of the launchers on the disk: they know the name under which the list has the game
GameList::Hit IdentifyGame(const GameList& list, const std::wstring& path);

// For the source "game": whether this program is a game from the list or one the user has assigned to a game. Remembers
// the answers, so it can be asked again and again. From any thread.
bool IsGameProgram(const std::wstring& path);
std::string GameNameOfProgram(const std::wstring& path);  // UTF-8, empty = no game
void ForgetGamePrograms();  // there is a new list

// Recognizes in the background and notes the game with the clip.
class Games {
 public:
  explicit Games(std::filesystem::path database) : database_(std::move(database)) {}
  ~Games() { Stop(); }
  Games(const Games&) = delete;
  Games& operator=(const Games&) = delete;

  void Start();
  void Stop();  // finishes what is waiting
  // seen: paths of the programs, most likely first. From any thread.
  void Submit(std::filesystem::path file, std::vector<std::wstring> seen);

  // Takes over a new list: clips whose program was unknown get their game, as do clips from before the detection by their file name.
  static void Refresh(db::Database& db, const GameList& list);
  // empty key: looked, but no game. What the user has chosen stays.
  static void Assign(db::Database& db, const std::filesystem::path& file, const Game& game, const std::wstring& program);
  static GameList::Hit Recognize(db::Database& db, const GameList& list, const std::wstring& path);

 private:
  struct Job {
    std::filesystem::path file;
    std::vector<std::wstring> seen;
  };
  void Run();

  std::filesystem::path database_;
  std::mutex mutex_;
  std::condition_variable changed_;
  std::deque<Job> jobs_;
  bool stop_ = false;
  std::thread thread_;
};

// WrenClipEncoder.exe --test-games, --identify <exe>
int RunGamesSelfTest();
int RunIdentify(const std::wstring& path);

} // namespace wrenclip
