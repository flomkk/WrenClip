// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
// Self-test for the game detection (app/Games.h), only in its own folder under %TEMP%.
#include <windows.h>

#include <format>
#include <fstream>
#include <functional>
#include <string>

#include "app/Games.h"
#include "util/DataStore.h"
#include "util/Strings.h"

namespace wrenclip {

namespace {

namespace fs = std::filesystem;
using Kind = GameList::Kind;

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

void Check(bool ok, const std::string& what) {
  if (!ok) throw std::runtime_error(what);
}

void Is(const GameList& list, const std::wstring& path, const std::string& key) {
  const auto hit = IdentifyGame(list, path);
  const std::string got = hit.kind == Kind::Game ? hit.game.key : hit.kind == Kind::NoGame ? "-" : "?";
  Check(got == key, std::format("{}: {} instead of {}", WideToUtf8(path), got, key));
}

} // namespace

int RunGamesSelfTest() {
  const fs::path root = fs::temp_directory_path() / std::format(L"WrenClip-Games-{}", GetCurrentProcessId());
  int failed = 0, number = 0;
  const auto run = [&](const char* name, const std::function<void(const fs::path&)>& test) {
    const fs::path folder = root / std::to_wstring(++number);
    try {
      fs::create_directories(folder);
      test(folder);
      Print(std::format("ok      {}", name));
    } catch (const std::exception& e) {
      ++failed;
      Print(std::format("FAILED  {}: {}", name, e.what()));
    }
  };
  const GameList list = GameList::Load(nullptr);

  run("built-in list", [&](const fs::path&) { Check(list.Version() > 0 && list.Size() > 200, std::format("{} games", list.Size())); });

  run("every launcher, any folder", [&](const fs::path&) {
    Is(list, L"D:\\Zeug\\GTAV\\GTA5.exe", "gta5");
    Is(list, L"C:\\Program Files\\Rockstar Games\\Grand Theft Auto V Enhanced\\GTA5_Enhanced.exe", "gta5");
    Is(list, L"C:\\Users\\x\\AppData\\Local\\FiveM\\FiveM.app\\data\\cache\\subprocess\\FiveM_GTAProcess.exe", "fivem");
    Is(list, L"E:\\Call of Duty\\_retail_\\cod.exe", "call-of-duty");
    Is(list, L"E:\\Overwatch\\_retail_\\Overwatch.exe", "overwatch-2");
    Is(list, L"C:\\Riot Games\\VALORANT\\live\\ShooterGame\\Binaries\\Win64\\VALORANT-Win64-Shipping.exe", "valorant");
    Is(list, L"D:\\XboxGames\\Some New Game\\Content\\Game.exe", "?");
    Is(list, L"D:\\EA Games\\Battlefield V\\other.exe", "battlefield-5");
    Is(list, L"D:\\EA Games\\Another One\\another.exe", "?");
    Is(list, L"C:\\Program Files (x86)\\Ubisoft\\Ubisoft Game Launcher\\games\\Third One\\third.exe", "?");
  });

  run("launcher windows and programs are no games", [&](const fs::path&) {
    Is(list, L"C:\\Program Files (x86)\\Battle.net\\Battle.net.exe", "-");
    Is(list, L"C:\\Program Files\\Rockstar Games\\Launcher\\Launcher.exe", "-");
    Is(list, L"C:\\Riot Games\\Riot Client\\RiotClientServices.exe", "-");
    Is(list, L"D:\\Mods\\MyOwnLauncher.exe", "-");
    Is(list, L"C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe", "-");
    Is(list, L"C:\\Program Files\\VideoLAN\\VLC\\vlc.exe", "-");
  });

  run("same file name, different games", [&](const fs::path&) {
    Is(list, L"D:\\SteamLibrary\\x\\Half-Life 2\\hl2.exe", "half-life-2");
    Is(list, L"D:\\SteamLibrary\\x\\GarrysMod\\hl2.exe", "garrys-mod");
    Is(list, L"D:\\Mods\\Unknown Mod\\hl2.exe", "?");
    Is(list, L"C:\\Users\\x\\AppData\\Roaming\\.minecraft\\runtime\\java-runtime-delta\\bin\\javaw.exe", "minecraft");
    Is(list, L"C:\\Program Files\\Java\\bin\\javaw.exe", "?");
  });

  run("Steam knows the folder", [&](const fs::path& folder) {
    Put(folder / L"steamapps/appmanifest_437220.acf", "\"AppState\"\n{\n\t\"appid\"\t\t\"437220\"\n\t\"name\"\t\t\"The Culling\xE2\x84\xA2\"\n\t\"installdir\"\t\t\"TheCulling\"\n}\n");
    Put(folder / L"steamapps/appmanifest_730.acf", "\"AppState\"\n{\n\t\"appid\"\t\t\"730\"\n\t\"name\"\t\t\"Counter-Strike 2\"\n\t\"installdir\"\t\t\"Counter-Strike Global Offensive\"\n}\n");
    Put(folder / L"steamapps/appmanifest_431960.acf", "\"AppState\"\n{\n\t\"appid\"\t\t\"431960\"\n\t\"name\"\t\t\"Wallpaper Engine\"\n\t\"installdir\"\t\t\"wallpaper_engine\"\n}\n");
    const std::wstring common = (folder / L"steamapps\\common\\").wstring();
    Is(list, common + L"TheCulling\\Victory\\Binaries\\Win64\\Victory.exe", "?");
    Is(list, common + L"Counter-Strike Global Offensive\\game\\bin\\win64\\cs2.exe", "cs2");
    Is(list, common + L"wallpaper_engine\\other.exe", "-");
    Is(list, L"D:\\Other\\Victory.exe", "?");
  });

  run("GOG note in the game folder", [&](const fs::path& folder) {
    Put(folder / L"Spiel/goggame-123.info", R"({"gameId":"123","name":"Stardew Valley"})");
    Is(list, (folder / L"Spiel\\bin\\x64\\old.exe").wstring(), "stardew-valley");
  });

  run("older clips by their file name", [&](const fs::path&) {
    const auto key = [&](const wchar_t* name) { return list.ByFileName(name).game.key; };
    Check(key(L"WrenClip_Clip_cod_2026-12-24_20-15-00.mp4") == "call-of-duty", "in the middle");
    Check(key(L"Stardew Valley 2026-12-24 20-15.mkv") == "stardew-valley", "in front, two words");
    Check(key(L"VALORANT-Win64-Shipping_2026-12-24.mkv") == "valorant", "with dashes");
    Check(key(L"WrenClip_Clip_2026-12-24_20-15-00 - Edit.mp4").empty() && key(L"WrenClip_Clip_chrome_2026-12-24.mp4").empty() && key(L"code 5.mp4").empty() && key(L"").empty(), "no game");
  });

  run("damaged lists are refused", [&](const fs::path&) {
    Check(!GameList::Parse(""), "empty");
    Check(!GameList::Parse("<html>404</html>"), "page");
    Check(!GameList::Parse("a | b | c.exe |"), "without a version");
    Check(!GameList::Parse(std::string(2u << 20, 'x')), "too large");
    const auto odd = GameList::Parse("version 7\r\nx | X | x.exe | 1 | new column\r\nbroken\r\ny||y.exe|");
    Check(odd && odd->Version() == 7 && odd->Size() == 1, "newer format");
  });

  run("clips, decisions and a new list", [&](const fs::path& folder) {
    const datastore::Places p{folder / L"roaming/wrenclip.db", folder / L"roaming", folder / L"local", folder / L"videos"};
    fs::create_directories(p.local);
    std::vector<std::string> notes;
    Check(datastore::Prepare(p, notes) == datastore::Result::Ok, "database");
    db::Database d(p.database);
    const fs::path clip = p.videos / L"a.mkv", old = p.videos / L"cod 2026-12-24_20-15-00.mkv";
    Put(clip, "1");
    Put(old, "22");
    const std::wstring program = L"D:\\x\\newgame.exe";
    const auto of = [&](const char* game) { return d.Number(std::format("SELECT count(*) FROM contents WHERE game_id = '{}'", game).c_str()); };
    Games::Assign(d, clip, {}, program);
    Check(d.Number("SELECT count(*) FROM contents WHERE game_id = '' AND game_program <> '' AND saved IS NULL") == 1, "recording registered without a game");
    Games::Assign(d, clip, {}, program);
    Check(d.Number("SELECT count(*) FROM contents") == 1, "only once");
    Games::Assign(d, old, {}, L"");
    d.Exec("UPDATE contents SET game_id = NULL WHERE game_program = ''");
    Games::Refresh(d, list);
    Check(of("call-of-duty") == 1 && of("") == 1, "older clip by its name");
    const auto next = GameList::Parse("version 99\nnew-game | New Game | newgame.exe |");
    Games::Refresh(d, *next);
    Check(of("new-game") == 1 && d.Number("SELECT count(*) FROM games WHERE game_id = 'new-game'") == 1, "in the new list");
    Check(Games::Recognize(d, *next, program).game.key == "new-game", "recognized");
    d.Exec("INSERT INTO game_programs VALUES('x/newgame.exe', '')");
    Check(Games::Recognize(d, *next, program).kind == Kind::Unknown, "the user's decision counts");
    d.Exec("UPDATE contents SET game_id = '', game_fixed = 1");
    Games::Assign(d, clip, {"new-game", "New Game"}, program);
    d.Exec("DELETE FROM game_programs");
    Games::Refresh(d, *next);
    Check(of("") == 2, "the user's choice stays");
  });

  std::error_code ec;
  fs::remove_all(root, ec);
  Print(failed ? std::format("{} FAILED", failed) : std::format("all {} passed", number));
  return failed ? 1 : 0;
}

int RunIdentify(const std::wstring& path) {
  const GameList::Hit hit = IdentifyGame(GameList::Load(nullptr), path);
  Print(hit.kind == Kind::Game ? std::format("{} | {}", hit.game.key, hit.game.name) : hit.kind == Kind::NoGame ? "not a game" : "unknown, no game");
  return 0;
}

} // namespace wrenclip
