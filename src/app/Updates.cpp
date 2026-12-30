// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "app/Updates.h"

#include <windows.h>

#include <algorithm>
#include <atomic>
#include <chrono>
#include <condition_variable>
#include <ctime>
#include <fstream>
#include <mutex>
#include <nlohmann/json.hpp>
#include <optional>

#include "app/Games.h"
#include "upload/Http.h"
#include "util/Database.h"
#include "util/Lang.h"
#include "util/Log.h"
#include "util/Paths.h"
#include "util/Strings.h"
#include "util/Version.h"

namespace wrenclip {

namespace {

using nlohmann::json;
namespace fs = std::filesystem;

// WrenClip's own update description: a file of the newest release on GitHub (made by installer/Build-Installer.ps1).
// The address also stands there.
constexpr char kAppFeed[] = "https://github.com/flomkk/WrenClip/releases/latest/download/latest.json";
// The newest version for everybody who takes beta updates: the same file of the newest pre-release, in the branch "beta"
// (tools/Publish-Release.ps1). GitHub leaves pre-releases out of "latest", so nobody else ever sees them.
constexpr char kBetaFeed[] = "https://raw.githubusercontent.com/flomkk/WrenClip/beta/latest.json";
// own game list, always the newest one
constexpr char kGamesFeed[] = "https://raw.githubusercontent.com/flomkk/WrenClip/main/games/games.txt";
constexpr auto kFirstCheck = std::chrono::minutes(2);
constexpr auto kInterval = std::chrono::hours(24);
constexpr int64_t kPartsPause = 10 * 60, kPartsRetry = 3 * 60;  // s, see PartsDue
constexpr size_t kMaxBody = 4 * 1024 * 1024;
constexpr size_t kMaxNotes = 8000, kMaxSummary = 600, kMaxUrl = 500;
constexpr size_t kMaxRedirect = 4000;  // GitHub redirects downloads to signed addresses of about 1000 characters
constexpr size_t kMaxSecurity = 20;
constexpr char kOwner[] = "https://github.com/namazso/";

std::string Env(const wchar_t* name) {
  wchar_t value[2048];
  const DWORD length = GetEnvironmentVariableW(name, value, static_cast<DWORD>(std::size(value)));
  return length && length < std::size(value) ? WideToUtf8(std::wstring_view(value, length)) : std::string();
}

// --- Careful access to foreign JSON: wrong type = not present -----------------------

const json& At(const json& j, const char* key) {
  static const json none;
  if (!j.is_object()) return none;
  const auto it = j.find(key);
  return it == j.end() ? none : *it;
}

// at most max bytes, never in the middle of a UTF-8 character
std::string Cut(std::string s, size_t max) {
  if (s.size() <= max) return s;
  while (max > 0 && (static_cast<unsigned char>(s[max]) & 0xC0) == 0x80) --max;
  s.resize(max);
  return s;
}

std::string Str(const json& j, const char* key, size_t max = 200) {
  const json& v = At(j, key);
  return v.is_string() ? Cut(v.get<std::string>(), max) : std::string();
}

uint64_t Num(const json& j, const char* key) {
  const json& v = At(j, key);
  return v.is_number_unsigned() ? v.get<uint64_t>() : 0;
}

const json& Items(const json& j) {
  static const json empty = json::array();
  return j.is_array() ? j : empty;
}

std::string HexDigest(std::string s) {
  if (s.starts_with("sha256:")) s.erase(0, 7);
  s = ToLower(s);
  return s.size() == 64 && s.find_first_not_of("0123456789abcdef") == std::string::npos ? s : std::string();
}

bool IsHttps(const std::string& url, size_t max = kMaxUrl) {
  return url.size() <= max && ToLower(url.substr(0, 8)) == "https://" && url.find_first_of("\" \r\n\t\\") == std::string::npos;
}

// downloads and pages of driver and modules only from the vendor on GitHub
std::string VendorUrl(const std::string& url) {
  const bool ok = IsHttps(url) && url.starts_with(kOwner) && url.find("..") == std::string::npos && ToLower(url).find("%2e") == std::string::npos;
  return ok ? url : std::string();
}

// --- Fetching ----------------------------------------------------------------------------------------

std::string ReadFileLimited(const fs::path& file) {
  std::ifstream in(file, std::ios::binary);
  if (!in) throw NetworkError(Tr("Update-Datei kann nicht gelesen werden"));
  std::string body(kMaxBody + 1, '\0');
  in.read(body.data(), static_cast<std::streamsize>(body.size()));
  body.resize(static_cast<size_t>(in.gcount()));
  if (body.size() > kMaxBody) throw std::runtime_error(Tr("Antwort ist zu groß"));
  return body;
}

// For tests only: WRENCLIP_UPDATE_MOCK=<folder> replaces GitHub, NVD and the installed versions with files.
// Harmless: the contents go through the same checks, and whoever can set the variable can also write the database.
std::string MockName(const std::string& url) {
  if (url.find("/releases?") != std::string::npos) return url.find("Modules") != std::string::npos ? "list-modules.json" : url.find("PawnIO") != std::string::npos ? "list-driver.json" : "list-app.json";
  for (const char* repo : {"PawnIO.Setup", "PawnIO.Modules", "PawnIO"}) {
    const std::string base = std::string("https://api.github.com/repos/namazso/") + repo + "/";
    if (url == base + "releases/latest") return std::string(repo) == "PawnIO.Setup" ? "driver.json" : "modules.json";
    if (url.starts_with(base + "security-advisories")) return std::string("adv-") + repo + ".json";
  }
  return "nvd.json";
}

// "Too many requests": the server is left alone until then (Unix time)
class RateLimited : public std::runtime_error {
 public:
  RateLimited(std::string server, int status, int64_t end)
      : std::runtime_error(TrFormat("Server meldet Fehler {}", status)), host(std::move(server)), until(end) {}
  std::string host;
  int64_t until;
};

std::string HostOf(const std::string& url) {
  const size_t start = url.find("://");
  if (start == std::string::npos) return {};
  return ToLower(url.substr(start + 3, url.find_first_of("/?#", start + 3) - start - 3));
}

// Until when a server wants no further requests, 0 = no limit. retryAfter in seconds, reset as Unix time, both from the reply, 0 = missing.
// Between one minute and one hour: a wrong value must not switch the update check off for long.
int64_t WaitUntil(int status, int64_t retryAfter, bool usedUp, int64_t reset, int64_t now) {
  if (status != 429 && !(status == 403 && (retryAfter > 0 || usedUp))) return 0;
  const int64_t wanted = retryAfter > 0 ? now + std::min<int64_t>(retryAfter, 86400) : reset > now ? reset : now + 15 * 60;
  return std::clamp<int64_t>(wanted, now + 60, now + 3600);
}

void ThrowIfLimited(const std::string& url, const HttpResponse& response) {
  const auto number = [&](const wchar_t* name) { return static_cast<int64_t>(_wtoi64(response.Header(name).c_str())); };
  const int64_t until = WaitUntil(response.status, number(L"retry-after"), response.Header(L"x-ratelimit-remaining") == L"0",
                                  number(L"x-ratelimit-reset"), static_cast<int64_t>(std::time(nullptr)));
  if (until) throw RateLimited(HostOf(url), response.status, until);
}

bool Waiting(const json& state, const std::string& host, int64_t now) {
  const int64_t until = static_cast<int64_t>(Num(At(state, "wait"), host.c_str()));
  return until > now && until <= now + 3600;  // further away: the clock was changed
}

std::string Download(Http& http, std::string url) {
  if (const std::string mock = Env(L"WRENCLIP_UPDATE_MOCK"); !mock.empty() &&
      (url.starts_with("https://api.github.com/") || url.starts_with("https://services.nvd.nist.gov/"))) {
    const std::string body = ReadFileLimited(fs::path(Utf8ToWide(mock)) / MockName(url));
    if (body.starts_with("HTTP 429")) throw RateLimited(HostOf(url), 429, static_cast<int64_t>(std::time(nullptr)) + 600);
    if (body.starts_with("HTTP ")) throw std::runtime_error(TrFormat("Server meldet Fehler {}", std::atoi(body.c_str() + 5)));
    return body;
  }
  for (int hop = 0; hop < 4; ++hop) {
    if (!IsHttps(url, hop ? kMaxRedirect : kMaxUrl)) throw std::runtime_error(Tr("Adresse ist nicht erlaubt (nur https)"));
    const HttpResponse response = http.Send(L"GET", Utf8ToWide(url), {});
    if (response.status == 200) return response.body;
    if (response.status >= 301 && response.status <= 308 && !response.Header(L"location").empty()) {
      url = WideToUtf8(response.Header(L"location"));
      continue;
    }
    ThrowIfLimited(url, response);
    throw std::runtime_error(TrFormat("Server meldet Fehler {}", response.status));
  }
  throw std::runtime_error(Tr("Unerwartete Antwort vom Server"));
}

json Parse(const std::string& body) {
  json j = json::parse(body, nullptr, /*allow_exceptions=*/false);
  if (j.is_discarded()) throw std::runtime_error(Tr("Unerwartete Antwort vom Server"));
  return j;
}

// --- Installed versions -----------------------------------------------------------------------

struct Installed {
  std::string driver, modules;  // empty = not set up
};

// Driver and modules need up to six requests, and GitHub's API allows 60 per hour. "Check now" therefore asks for them again only after
// a while (kPartsPause, after an error kPartsRetry), or if something else has been installed. WrenClip itself is asked for every time.
bool PartsDue(const json& state, const Installed& installed, int64_t now) {
  const json& last = At(state, "parts");
  const int64_t age = now - static_cast<int64_t>(Num(last, "asked"));
  return !last.is_object() || Str(last, "driver") != installed.driver || Str(last, "modules") != installed.modules || age < 0 ||
         age >= (At(last, "complete") == json(true) ? kPartsPause : kPartsRetry);
}

Installed ReadInstalled() {
  Installed out;
  if (const std::string mock = Env(L"WRENCLIP_UPDATE_MOCK"); !mock.empty()) {
    try {
      const json j = Parse(ReadFileLimited(fs::path(Utf8ToWide(mock)) / L"installed.json"));
      out.driver = version::Clean(Str(j, "driver"));
      out.modules = version::Clean(Str(j, "modules"));
      return out;
    } catch (const std::exception&) {
    }
  }
  HKEY service = nullptr;
  if (RegOpenKeyExW(HKEY_LOCAL_MACHINE, L"SYSTEM\\CurrentControlSet\\Services\\WrenClipSensor", 0, KEY_QUERY_VALUE, &service) != ERROR_SUCCESS)
    return out;
  RegCloseKey(service);
  out.driver = version::PawnIoDriver();
  wchar_t modules[64] = {};
  DWORD size = sizeof(modules) - sizeof(wchar_t);
  if (RegGetValueW(HKEY_LOCAL_MACHINE, L"SOFTWARE\\WrenClip Sensor", L"ModulesVersion", RRF_RT_REG_SZ, nullptr, modules, &size) == ERROR_SUCCESS)
    out.modules = version::Clean(WideToUtf8(modules));
  if (out.modules.empty()) out.modules = "0.2.12";
  return out;
}

// --- Security vulnerabilities ----------------------------------------------------------------------------

// Conditions like ">= 1.0, < 2.0". Empty if the text is not built that way
std::optional<bool> InRange(const std::string& v, const std::string& range) {
  bool any = false, inside = true;
  for (size_t start = 0; start < range.size();) {
    size_t end = range.find(',', start);
    if (end == std::string::npos) end = range.size();
    std::string term = range.substr(start, end - start);
    start = end + 1;
    term.erase(0, term.find_first_not_of(' '));
    const size_t op = term.find_first_not_of("<>=");
    if (op == 0 || op == std::string::npos) return std::nullopt;
    const std::string sign = term.substr(0, op), number = term.substr(op);
    if (version::Parts(number).empty()) return std::nullopt;
    const int c = version::Compare(v, number);
    if (sign == "<") inside = inside && c < 0;
    else if (sign == "<=") inside = inside && c <= 0;
    else if (sign == ">") inside = inside && c > 0;
    else if (sign == ">=") inside = inside && c >= 0;
    else if (sign == "=") inside = inside && c == 0;
    else return std::nullopt;
    any = true;
  }
  return any ? std::optional<bool>(inside) : std::nullopt;
}

// Does the gap affect this version? Without any version information: yes (rather once too careful)
bool Affects(const json& entry, const std::string& v) {
  const std::string fixed = Str(entry, "fixed");
  if (!fixed.empty() && version::Compare(v, fixed) >= 0) return false;
  if (const auto inside = InRange(v, Str(entry, "affected"))) return *inside;
  return true;
}

json Entry(const std::string& id, const std::string& severity, const std::string& summary, const std::string& affected,
           const std::string& fixed, const std::string& url) {
  return {{"id", Cut(id, 60)}, {"severity", severity.empty() ? "unknown" : ToLower(Cut(severity, 20))}, {"summary", Cut(summary, kMaxSummary)},
          {"affected", Cut(affected, 100)}, {"fixed", fixed}, {"url", url}};
}

void Add(json& list, json entry) {
  if (list.size() >= kMaxSecurity) return;
  for (const json& e : list)
    if (Str(e, "id") == Str(entry, "id")) return;
  list.push_back(std::move(entry));
}

// response of GitHub …/security-advisories
void Advisories(const json& j, const std::string& installed, json& out) {
  if (!j.is_array()) throw std::runtime_error(Tr("Unerwartete Antwort vom Server"));
  for (const json& a : j) {
    if (const std::string state = Str(a, "state"); !state.empty() && state != "published") continue;
    if (!At(a, "withdrawn_at").is_null()) continue;
    std::string id = Str(a, "cve_id");
    if (id.empty()) id = Str(a, "ghsa_id");
    if (id.empty()) continue;
    const json& list = Items(At(a, "vulnerabilities"));
    const json unknown = json::array({json::object()});
    for (const json& v : list.empty() ? unknown : list) {
      const json entry = Entry(id, Str(a, "severity"), Str(a, "summary", 4000), Str(v, "vulnerable_version_range"),
                               version::Clean(Str(v, "patched_versions")), VendorUrl(Str(a, "html_url", kMaxUrl)));
      if (Affects(entry, installed)) Add(out, entry);
    }
  }
}

// NVD: only entries whose CPE statement names PawnIO and has a version range
void Nvd(const json& j, const Installed& installed, json& driver, json& modules) {
  if (!At(j, "vulnerabilities").is_array()) throw std::runtime_error(Tr("Unerwartete Antwort vom Server"));
  for (const json& item : At(j, "vulnerabilities")) {
    const json& cve = At(item, "cve");
    const std::string id = Str(cve, "id", 40);
    if (!id.starts_with("CVE-") || id.find_first_not_of("CVE-0123456789") != std::string::npos || Str(cve, "vulnStatus") == "Rejected") continue;
    std::string summary, severity;
    for (const json& d : Items(At(cve, "descriptions")))
      if (Str(d, "lang") == "en") summary = Str(d, "value", 4000);
    for (const char* metric : {"cvssMetricV40", "cvssMetricV31", "cvssMetricV30"})
      for (const json& m : Items(At(At(cve, "metrics"), metric)))
        if (severity.empty()) severity = Str(At(m, "cvssData"), "baseSeverity");
    for (const json& config : Items(At(cve, "configurations")))
      for (const json& node : Items(At(config, "nodes")))
        for (const json& match : Items(At(node, "cpeMatch"))) {
          // cpe:2.3:<part>:<vendor>:<product>:<version>:…
          const std::string cpe = ToLower(Str(match, "criteria", 300));
          std::vector<std::string> field;
          for (size_t start = 0; field.size() < 6 && start <= cpe.size();) {
            size_t end = cpe.find(':', start);
            if (end == std::string::npos) end = cpe.size();
            field.push_back(cpe.substr(start, end - start));
            start = end + 1;
          }
          const json& vulnerable = At(match, "vulnerable");
          if (field.size() < 6 || !vulnerable.is_boolean() || !vulnerable.get<bool>() || field[4].find("pawnio") == std::string::npos) continue;
          std::string range, fixed;
          const auto bound = [&](const char* key, const char* sign) {
            const std::string v = version::Clean(Str(match, key));
            if (!v.empty()) range += (range.empty() ? "" : ", ") + std::string(sign) + " " + v;
          };
          bound("versionStartIncluding", ">=");
          bound("versionStartExcluding", ">");
          bound("versionEndIncluding", "<=");
          bound("versionEndExcluding", "<");
          fixed = version::Clean(Str(match, "versionEndExcluding"));
          if (range.empty() && !version::Parts(field[5]).empty()) range = "= " + version::Clean(field[5]);
          if (range.empty()) continue;
          const bool isModules = field[4].find("module") != std::string::npos;
          const std::string& have = isModules ? installed.modules : installed.driver;
          if (have.empty()) continue;
          const json entry = Entry(id, severity, summary, range, fixed, "https://nvd.nist.gov/vuln/detail/" + id);
          if (Affects(entry, have)) Add(isModules ? modules : driver, entry);
        }
  }
}

// newest stable version of a package from GitHub …/releases/latest
json Release(const json& j, bool isDriver) {
  const std::string available = version::Clean(Str(j, "tag_name"));
  if (available.empty()) throw std::runtime_error(Tr("Unerwartete Antwort vom Server"));
  json out{{"available", available}, {"url", ""}, {"size", 0}, {"sha256", ""},
           {"notes", Str(j, "body", kMaxNotes)}, {"published", Str(j, "published_at", 20)}, {"page", VendorUrl(Str(j, "html_url", kMaxUrl))}};
  for (const json& asset : Items(At(j, "assets"))) {
    const std::string name = ToLower(Str(asset, "name"));
    if (isDriver ? name != "pawnio_setup.exe" : !(name.starts_with("release_") && name.ends_with(".zip"))) continue;
    const std::string url = VendorUrl(Str(asset, "browser_download_url", kMaxUrl));
    if (url.empty()) continue;
    out["url"] = url;
    out["size"] = Num(asset, "size");
    out["sha256"] = HexDigest(Str(asset, "digest"));
    break;
  }
  return out;
}

// When the installed version came out: {"version", "date"}. From what is known already, otherwise from one of the answers,
// if that is the installed version. null = has to be asked for
json ReleasedOf(const json& known, const std::string& installed, std::initializer_list<const json*> answers) {
  if (installed.empty()) return nullptr;
  if (Str(known, "version") == installed && !Str(known, "date").empty()) return known;
  for (const json* answer : answers)
    if (answer && Str(*answer, "available") == installed && !Str(*answer, "published").empty())
      return {{"version", installed}, {"date", Str(*answer, "published", 20)}};
  return nullptr;
}

// The same from the list of all releases. The whole list is fetched, so that the installed version is not told to anybody
json ReleasedIn(const json& list, const std::string& installed) {
  for (const json& release : Items(list))
    if (const std::string date = Str(release, "published_at", 20); !date.empty() && version::Clean(Str(release, "tag_name")) == installed)
      return {{"version", installed}, {"date", date}};
  return nullptr;
}

// If the changelog of a newer version speaks of a gap, it counts as a security update
void FromNotes(const json& release, const std::string& installed, json& out) {
  const std::string available = Str(release, "available"), notes = Str(release, "notes", kMaxNotes), lower = ToLower(notes);
  if (available.empty() || version::Compare(available, installed) <= 0) return;
  const size_t at = (std::min)(lower.find("cve-"), lower.find("vulnerab"));
  if (at == std::string::npos) return;
  const size_t start = notes.rfind('\n', at) == std::string::npos ? 0 : notes.rfind('\n', at) + 1;
  std::string line = notes.substr(start, notes.find('\n', at) - start);
  std::erase(line, '\r');
  std::string id = "release-" + available;
  if (const size_t cve = lower.find("cve-"); cve != std::string::npos) {
    const size_t end = lower.find_first_not_of("0123456789-", cve + 4);
    const std::string number = lower.substr(cve + 4, end == std::string::npos ? end : end - cve - 4);
    if (number.size() >= 6) id = "CVE-" + number;
  }
  Add(out, Entry(id, "", line, "< " + available, available, Str(release, "page", kMaxUrl)));
}

// --- WrenClip itself -------------------------------------------------------------------------------

json AppFeed(Http& http, const std::string& source) {
  const bool web = source.find("://") != std::string::npos;
  const json j = Parse(web ? Download(http, source) : ReadFileLimited(fs::path(Utf8ToWide(source))));
  const std::string available = version::Clean(Str(j, "version"));
  if (available.empty()) throw std::runtime_error(Tr("Unerwartete Antwort vom Server"));
  json notes = json::object();
  for (const char* language : {"de", "en"}) {
    json list = json::array();
    size_t total = 0;
    for (const json& line : Items(At(At(j, "notes"), language))) {
      if (!line.is_string() || total >= kMaxNotes) continue;
      const std::string text = Cut(line.get<std::string>(), kMaxNotes - total);
      total += text.size();
      list.push_back(text);
    }
    notes[language] = std::move(list);
  }
  std::string url = Str(j, "url", kMaxUrl), page = Str(j, "page", kMaxUrl);
  // from the network only https; only a local description may point to a local file
  if (!IsHttps(url) && (web || url.find("://") != std::string::npos)) url.clear();
  if (!IsHttps(page)) page.clear();
  // "security": the newest version that closes a gap. Whoever has an older one gets the update as a security update, even
  // if a normal version has appeared again since then
  return {{"available", available}, {"security", version::Clean(Str(j, "security"))}, {"url", url}, {"size", Num(j, "size")}, {"sha256", HexDigest(Str(j, "sha256"))},
          {"signature", Str(j, "signature")}, {"notes", notes}, {"published", Str(j, "published", 20)}, {"page", page}};
}

// --- State (key_values "updates") ---------------------------------------------------------------------------------

constexpr char kState[] = "updates";

// core and --check-updates must not overtake each other during read-modify-write
class StateLock {
 public:
  StateLock() : mutex_(CreateMutexW(nullptr, FALSE, L"Local\\WrenClip.Updates")) {
    if (mutex_) WaitForSingleObject(mutex_, 5000);
  }
  ~StateLock() {
    if (mutex_) {
      ReleaseMutex(mutex_);
      CloseHandle(mutex_);
    }
  }
  StateLock(const StateLock&) = delete;
  StateLock& operator=(const StateLock&) = delete;

 private:
  HANDLE mutex_;
};

json ParseState(const std::optional<std::string>& text) {
  json j = text ? json::parse(*text, nullptr, /*allow_exceptions=*/false) : json();
  return j.is_object() ? j : json::object();
}

json ReadState() { return ParseState(db::Shared().Get(kState)); }

bool WriteState(const json& state) {
  try {
    db::Shared().Set(kState, state.dump(-1, ' ', false, json::error_handler_t::replace));
    return true;
  } catch (const std::exception&) {
    return false;
  }
}

// the saved gaps that still affect the installed version (fewer after a manual update)
json Current(const json& component, const std::string& installed) {
  json list = json::array();
  if (!installed.empty())
    for (const json& entry : Items(At(component, "security")))
      if (entry.is_object() && Affects(entry, installed)) list.push_back(entry);
  return list;
}

bool Paused(const json& state, const Installed& installed, bool pauseOnVulnerability) {
  return pauseOnVulnerability &&
         (!Current(At(state, "driver"), installed.driver).empty() || !Current(At(state, "modules"), installed.modules).empty());
}

// Apply news about WrenClip. securityOnly: only if the update closes a gap in the running version
bool ClosesAppGap(const json& app) {
  const std::string fixed = version::Clean(Str(app, "security")), available = version::Clean(Str(app, "available"));
  return !fixed.empty() && version::Compare(fixed, WRENCLIP_VERSION) > 0 && version::Compare(available, fixed) >= 0;
}

// Finished version or beta: the newer one counts. If a source did not answer, never go back behind what is already known.
std::optional<json> PickApp(const std::optional<json>& ready, const std::optional<json>& beta, const json& before, bool takesBeta) {
  const auto number = [](const json& app) { return version::Clean(Str(app, "available")); };
  const std::string stable = ready ? number(*ready) : Str(before, "stable");
  const bool newer = takesBeta && beta && (stable.empty() || version::Compare(number(*beta), stable) > 0);
  if (!newer && !ready) return std::nullopt;
  json best = newer ? *beta : *ready;
  best["beta"] = newer;
  best["stable"] = stable;
  const bool complete = ready && (!takesBeta || beta), hidden = !takesBeta && At(before, "beta") == json(true);
  const std::string known = number(before);
  if (!complete && !hidden && !known.empty() && version::Compare(known, number(best)) > 0) return std::nullopt;
  return best;
}

void TakeApp(json& state, const std::optional<json>& found, bool hasSource, bool securityOnly) {
  json a = hasSource && At(state, "app").is_object() ? At(state, "app") : json::object();
  if (found && (!securityOnly || ClosesAppGap(*found))) a.update(*found);
  a["installed"] = WRENCLIP_VERSION;
  a["hasSource"] = hasSource;
  state["app"] = a;
}

// The same for driver and modules. complete = false: a source is missing, keep what is known
void TakePart(json& state, const char* key, const std::string& have, const std::optional<json>& release, json security, bool complete,
              bool securityOnly) {
  const json before = At(state, key).is_object() ? At(state, key) : json::object();
  json c = before;
  if (release) c.update(*release);
  if (!complete)
    for (const json& entry : Current(c, have)) Add(security, entry);
  if (!have.empty()) FromNotes(c, have, security);
  if (have.empty()) security = json::array();
  if (securityOnly && security.empty()) c = before;  // a normal new version stays unmentioned
  c["installed"] = have;
  c["security"] = security;
  state[key] = c;
}

// --- Check --------------------------------------------------------------------------------------

// The game list (docs/GAMES.md) comes on its own, without a program update. If it does not arrive, that is no error for the window.
void FetchGameList(Http& http) {
  try {
    std::string feed = Env(L"WRENCLIP_GAMES_FEED");
    if (feed.empty() && !Env(L"WRENCLIP_UPDATE_FEED").empty()) return;  // tests do not go online
    if (feed.empty()) feed = kGamesFeed;
    const std::string text = IsHttps(feed) ? Download(http, feed) : ReadFileLimited(Utf8ToWide(feed));
    const auto list = GameList::Parse(text);
    if (!list) throw std::runtime_error("not a game list");
    const int have = GameList::Load(&db::Shared()).Version();
    if (list->Version() <= have) return;
    db::Shared().Set("gameList", json{{"version", list->Version()}, {"text", text}}.dump());
    log::Info("Game list {} loaded: {} games (before: {})", list->Version(), list->Size(), have);
  } catch (const std::exception& e) {
    log::Info("Game list not loaded: {}", e.what());
  }
}

// Queries all sources and saves the state. Never throws. false = no source reachable.
// securityOnly: only security updates and gaps go into the state
bool Check(const std::atomic<bool>* stop, bool securityOnly) noexcept {
  try {
    const Installed installed = ReadInstalled();
    std::string error;
    int asked = 0, answered = 0;
    std::optional<Http> http;
    const json before = ReadState();
    const auto now = static_cast<int64_t>(std::time(nullptr));
    json wait = json::object();
    for (const char* host : {"github.com", "raw.githubusercontent.com", "api.github.com", "services.nvd.nist.gov"})
      if (Waiting(before, host, now)) wait[host] = At(before, "wait")[host];
    const auto source = [&](const char* name, const char* host, auto&& fetch) {
      if (stop && *stop) return false;
      if (wait.contains(host)) {
        log::Info("Updates: {}: not asked, {} wants a pause", name, host);
        ++asked;  // nothing learned: must not count as a successful check
        return false;
      }
      ++asked;
      try {
        if (!http) {
          http.emplace(L"update-check");
          http->SetLimits(10'000, 15'000, 60'000, kMaxBody);
        }
        fetch();
        ++answered;
        return true;
      } catch (const RateLimited& e) {
        log::Warn("Updates: {}: too many requests, {} is left alone for {} s", name, e.host, e.until - now);
        wait[e.host] = e.until;  // a pause, not an error: the window says until when
        return false;
      } catch (const std::exception& e) {
        log::Warn("Updates: {}: {}", name, e.what());
        if (error.empty()) error = Cut(e.what(), 300);
        return false;
      }
    };

    Config config;
    try {
      config = Config::Load();
    } catch (const std::exception&) {
    }

    std::string feed = Env(L"WRENCLIP_UPDATE_FEED"), betaFeed = Env(L"WRENCLIP_UPDATE_FEED_BETA");
    if (feed.empty()) {
      feed = kAppFeed;
      if (betaFeed.empty()) betaFeed = kBetaFeed;
    }
    const bool takesBeta = config.updates.beta && !betaFeed.empty();
    std::optional<json> ready, beta;
    if (!feed.empty()) source("WrenClip", "github.com", [&] { ready = AppFeed(*http, feed); });
    if (takesBeta) source("WrenClip beta", "raw.githubusercontent.com", [&] { beta = AppFeed(*http, betaFeed); });

    if (http && !securityOnly && !wait.contains("raw.githubusercontent.com") && !(stop && *stop)) FetchGameList(*http);

    // without an installed sensor service driver and modules are not queried at all, and not on every click (PartsDue)
    const bool parts = (!installed.driver.empty() || !installed.modules.empty()) && (stop || PartsDue(before, installed, now));
    std::optional<json> driver, modules;
    json driverSecurity = json::array(), modulesSecurity = json::array();
    bool driverComplete = true, modulesComplete = true;
    const auto advisories = [&](const char* repo, const std::string& have, json& out) {
      return source(repo, "api.github.com", [&] {
        Advisories(Parse(Download(*http, std::string("https://api.github.com/repos/namazso/") + repo + "/security-advisories?per_page=100")), have, out);
      });
    };
    if (parts && !installed.driver.empty()) {
      source("PawnIO release", "api.github.com", [&] {
        driver = Release(Parse(Download(*http, "https://api.github.com/repos/namazso/PawnIO.Setup/releases/latest")), true);
      });
      driverComplete &= advisories("PawnIO", installed.driver, driverSecurity);
      driverComplete &= advisories("PawnIO.Setup", installed.driver, driverSecurity);
    }
    if (parts && !installed.modules.empty()) {
      source("PawnIO.Modules release", "api.github.com", [&] {
        modules = Release(Parse(Download(*http, "https://api.github.com/repos/namazso/PawnIO.Modules/releases/latest")), false);
      });
      modulesComplete &= advisories("PawnIO.Modules", installed.modules, modulesSecurity);
    }
    if (parts) {
      const bool ok = source("NVD", "services.nvd.nist.gov", [&] {
        Nvd(Parse(Download(*http, "https://services.nvd.nist.gov/rest/json/cves/2.0?keywordSearch=PawnIO")), installed, driverSecurity, modulesSecurity);
      });
      driverComplete &= ok;
      modulesComplete &= ok;
    }
    if (!parts) driverComplete = modulesComplete = false;  // keep what is known
    // When the installed versions came out. An older one is asked for once; without an answer the window just shows no date
    json released = json::object();
    const auto cameOut = [&](const char* key, const std::string& have, std::initializer_list<const json*> answers, const std::string& repo) {
      json found = ReleasedOf(At(At(before, "released"), key), have, answers);
      if (found.is_null() && !have.empty() && http && answered > 0 && !wait.contains("api.github.com") && !(stop && *stop)) {
        try {
          found = ReleasedIn(Parse(Download(*http, "https://api.github.com/repos/" + repo + "/releases?per_page=100")), have);
        } catch (const RateLimited& e) {
          wait[e.host] = e.until;
        } catch (const std::exception& e) {
          log::Info("Updates: release date of {} {} is not known: {}", key, have, e.what());
        }
      }
      if (!found.is_null()) released[key] = std::move(found);
    };
    const auto answer = [](const std::optional<json>& j) { return j ? &*j : nullptr; };
    cameOut("app", WRENCLIP_VERSION, {answer(ready), answer(beta)}, "flomkk/WrenClip");
    cameOut("driver", installed.driver, {answer(driver)}, "namazso/PawnIO.Setup");
    cameOut("modules", installed.modules, {answer(modules)}, "namazso/PawnIO.Modules");
    if (stop && *stop) return false;

    const StateLock lock;
    json state = ReadState();
    state["released"] = std::move(released);
    const bool reached = answered > 0 || asked == 0;
    if (reached) state["checked"] = static_cast<int64_t>(std::time(nullptr));
    else if (!state.contains("checked")) state["checked"] = 0;
    if (error.empty() && wait.empty() && !parts && At(At(state, "parts"), "complete") == json(false)) error = Str(state, "error");  // not asked again yet
    state["error"] = error;
    state["wait"] = wait;
    if (parts) state["parts"] = {{"asked", now}, {"driver", installed.driver}, {"modules", installed.modules}, {"complete", driver.has_value() == !installed.driver.empty() && modules.has_value() == !installed.modules.empty() && driverComplete && modulesComplete}};

    TakeApp(state, PickApp(ready, beta, At(state, "app"), takesBeta), !feed.empty(), securityOnly);
    TakePart(state, "driver", installed.driver, driver, driverSecurity, driverComplete, securityOnly);
    TakePart(state, "modules", installed.modules, modules, modulesSecurity, modulesComplete, securityOnly);
    state["paused"] = Paused(state, installed, config.updates.pauseOnVulnerability);
    if (!At(state, "notified").is_object()) state["notified"] = {{"app", ""}, {"driver", ""}, {"modules", ""}};

    if (!WriteState(state)) {
      log::Warn("Updates: result could not be saved");
      return false;
    }
    log::Info("Updates checked{}: app {}{}, PawnIO {} -> {} ({} security), modules {} -> {} ({} security), paused {}", securityOnly ? " (security only)" : "", Str(At(state, "app"), "available"), At(At(state, "app"), "beta") == json(true) ? " (beta)" : "",
              installed.driver, Str(At(state, "driver"), "available"), At(At(state, "driver"), "security").size(), installed.modules,
              Str(At(state, "modules"), "available"), At(At(state, "modules"), "security").size(), At(state, "paused").dump());
    return reached;
  } catch (const std::exception& e) {
    log::Warn("Updates: check failed: {}", e.what());
  } catch (...) {
    log::Warn("Updates: check failed");
  }
  return false;
}

// --- Notifications --------------------------------------------------------------------------------

UpdateNotice AppNotice(const std::string& available, bool beta = false) {
  const std::wstring v = Utf8ToWide(available);
  return {ToastKind::Update, beta ? TrFormat(L"WrenClip {} (Beta) ist da", v) : TrFormat(L"WrenClip {} ist da", v),
          beta ? Tr(L"Vorabversion, klicken zum Ansehen") : Tr(L"Klicken, um das Update anzusehen"), {{"app", available}}};
}

UpdateNotice AppSecurityNotice(const std::string& available, const std::string& fixed, bool beta = false) {
  const std::wstring v = Utf8ToWide(available);
  return {ToastKind::SecurityUpdate, Tr(L"Sicherheitsupdate für WrenClip"),
          beta ? TrFormat(L"Version {} (Beta) schließt eine Sicherheitslücke", v) : TrFormat(L"Version {} schließt eine Sicherheitslücke", v),
          {{"appSecurity", fixed}, {"app", available}}};
}

UpdateNotice UpdateOnly(const char* key, const std::string& available) {
  const std::wstring v = Utf8ToWide(available);
  return {ToastKind::Update, std::string_view(key) == "driver" ? TrFormat(L"PawnIO {} ist da", v) : TrFormat(L"PawnIO-Module {} sind da", v),
          Tr(L"Klicken, um das Update anzusehen"), {{key, available}}};
}

UpdateNotice SecurityNotice(bool fixAvailable, bool paused) {
  if (!fixAvailable) return {ToastKind::SecurityUpdate, Tr(L"Sicherheitslücke in PawnIO"), Tr(L"Noch kein Update verfügbar"), {}};
  return {ToastKind::SecurityUpdate, Tr(L"Sicherheitsupdate für PawnIO"),
          paused ? Tr(L"CPU-Temperatur pausiert bis zum Update") : Tr(L"Klicken für Details"), {}};
}

// What still has to be reported. Security vulnerabilities depend only on config.security, everything else on notify and paused
std::vector<UpdateNotice> Notices(const json& state, const Installed& installed, const UpdatesConfig& config, bool paused) {
  std::vector<UpdateNotice> list;
  const bool normal = config.notify && !config.paused;
  const json& notified = At(state, "notified");
  const bool beta = At(At(state, "app"), "beta") == json(true), wanted = !beta || config.beta;  // signed off: not a word about the beta anymore
  const std::string app = version::Clean(Str(At(state, "app"), "available"));
  const std::string fixed = version::Clean(Str(At(state, "app"), "security"));
  if (wanted && config.security && ClosesAppGap(At(state, "app"))) {
    if (Str(notified, "appSecurity") != fixed) list.push_back(AppSecurityNotice(app, fixed, beta));
  } else if (wanted && normal && !app.empty() && version::Compare(app, WRENCLIP_VERSION) > 0 && Str(notified, "app") != app) {
    list.push_back(AppNotice(app, beta));
  }

  bool securityShown = false;  // driver and modules do not report the same gap twice
  for (const char* key : {"driver", "modules"}) {
    const std::string& have = std::string_view(key) == "driver" ? installed.driver : installed.modules;
    if (have.empty()) continue;
    const json& component = At(state, key);
    const std::string available = version::Clean(Str(component, "available"));
    const bool newer = !available.empty() && version::Compare(available, have) > 0;
    const json security = Current(component, have);
    if (config.security && !security.empty()) {
      const bool fix = newer && std::any_of(security.begin(), security.end(), [&](const json& e) { return !Affects(e, available); });
      std::string mark = fix ? available : "";
      for (const json& e : security) mark += " " + Str(e, "id");
      const std::string markKey = std::string(key) + "Security";
      if (Str(notified, markKey.c_str(), 2000) == mark) continue;
      UpdateNotice notice = SecurityNotice(fix, paused);
      notice.notified = {{markKey, mark}};
      if (newer) notice.notified.emplace_back(key, available);
      if (securityShown && !list.empty()) {
        auto& marks = list.back().notified;
        marks.insert(marks.end(), notice.notified.begin(), notice.notified.end());
        continue;
      }
      securityShown = true;
      list.push_back(std::move(notice));
    } else if (normal && newer && Str(notified, key) != available) {
      list.push_back(UpdateOnly(key, available));
    }
  }
  return list;
}

} // namespace

// --- Updates (thread and UI) ----------------------------------------------------------------------

struct Updates::Shared {
  std::mutex mutex;
  std::condition_variable changed;
  std::atomic<bool> stop{false};
  bool normal = true;    // look for everything
  bool security = true;  // otherwise at least for security updates
  bool done = false;
};

void Updates::Start(const UpdatesConfig& config) {
  if (shared_) return;
  config_ = config;
  shared_ = std::make_shared<Shared>();
  shared_->normal = config.check && !config.paused;
  shared_->security = config.security;
  // The thread keeps Shared alive itself: if a request is still pending on exit, it is left behind
  thread_ = std::thread([shared = shared_] {
    // two clocks: whoever ends the pause does not wait for the next round of the security check
    auto nextFull = std::chrono::steady_clock::now() + kFirstCheck, nextAny = nextFull;
    std::unique_lock lock(shared->mutex);
    while (!shared->stop) {
      const bool full = shared->normal;
      if (!full && !shared->security) {
        shared->changed.wait(lock);
        continue;
      }
      const auto next = full ? nextFull : nextAny;
      if (std::chrono::steady_clock::now() < next) {
        shared->changed.wait_until(lock, next);
        continue;
      }
      lock.unlock();
      Check(&shared->stop, !full);
      lock.lock();
      nextAny = std::chrono::steady_clock::now() + kInterval;
      if (full) nextFull = nextAny;
    }
    shared->done = true;
    shared->changed.notify_all();
  });
}

void Updates::UpdateConfig(const UpdatesConfig& config) {
  if (config.pauseOnVulnerability != config_.pauseOnVulnerability || config.notify != config_.notify || config.paused != config_.paused ||
      config.beta != config_.beta || config.security != config_.security)
    stale_ = true;
  config_ = config;
  if (!shared_) return;
  {
    std::lock_guard lock(shared_->mutex);
    shared_->normal = config.check && !config.paused;
    shared_->security = config.security;
  }
  shared_->changed.notify_all();
}

void Updates::Stop() {
  if (!shared_) return;
  bool done = false;
  {
    std::unique_lock lock(shared_->mutex);
    shared_->stop = true;
    shared_->changed.notify_all();
    done = shared_->changed.wait_for(lock, std::chrono::seconds(2), [this] { return shared_->done; });
  }
  if (done) thread_.join();
  else thread_.detach();
  shared_.reset();
}

void Updates::Poll() {
  try {
    const auto text = db::Shared().Get(kState);
    if (!text) {
      paused_ = false;
      pending_.clear();
      return;
    }
    if (!stale_ && *text == read_) return;

    const Installed installed = ReadInstalled();
    json state;
    {
      const StateLock lock;
      state = ReadState();
      if (state.empty()) return;  // unreadable: again next time, the previous state stays
      const bool paused = Paused(state, installed, config_.pauseOnVulnerability);
      const json& stored = At(state, "paused");
      if (!stored.is_boolean() || stored.get<bool>() != paused) {
        state["paused"] = paused;
        WriteState(state);
      }
      paused_ = paused;
    }
    read_ = db::Shared().Get(kState).value_or("");
    stale_ = false;

    pending_ = Notices(state, installed, config_, paused_);
  } catch (const std::exception& e) {
    log::Warn("Updates: stored result could not be processed: {}", e.what());
  }
}

void Updates::MarkNotified(const UpdateNotice& notice) {
  const auto marks = notice.notified;  // notice usually comes from pending_
  try {
    const StateLock lock;
    json state = ReadState();
    if (!At(state, "notified").is_object()) state["notified"] = json::object();
    for (const auto& [key, value] : marks) state["notified"][key] = value;
    if (!state.empty() && WriteState(state)) stale_ = true;
  } catch (const std::exception& e) {
    log::Warn("Updates: could not remember the notification: {}", e.what());
  }
  log::Info("Updates: notification shown ({} {})", marks.empty() ? "" : marks.front().first, marks.empty() ? "" : marks.front().second);
  std::erase_if(pending_, [&](const UpdateNotice& n) { return n.notified == marks; });
}

int RunCheckUpdates(bool securityOnly) { return Check(nullptr, securityOnly) ? 0 : 1; }

// All kinds of notifications in one image, with the real texts
// example of a newer version: 0.6.4 -> 0.7.0, as on the "Testing" page
std::string NextVersion() {
  int major = 0, minor = 0;
  sscanf_s(WRENCLIP_VERSION, "%d.%d", &major, &minor);
  return std::to_string(major) + "." + std::to_string(minor + 1) + ".0";
}

std::vector<Toast::Card> SampleNotices() {
  const std::wstring length = L"1:24", longLength = L"12:07", recordKey = L"Strg+Alt+F9", clipKey = L"Alt+F12";
  std::vector<Toast::Card> cards = {
      {ToastKind::ClipSaving, Tr(L"Clip wird gespeichert"), TrFormat(L"{} Minuten", length), {}, 0.6},
      {ToastKind::ClipSaved, Tr(L"Clip gespeichert"), TrFormat(L"{} Minuten", length) + L", " + TrFormat(L"{:.0f} MB", 268.0), {}, 1},
      {ToastKind::Recording, Tr(L"Aufnahme läuft"), TrFormat(L"{} beendet sie.", recordKey), {}, 1},
      {ToastKind::Saved, Tr(L"Aufnahme gespeichert"), TrFormat(L"{} Minuten", longLength) + L", " + TrFormat(L"{:.1Lf} GB", 2.3), {}, 1},
      {ToastKind::Error, Tr(L"Clip nicht gespeichert"), Tr(L"Die Replay-Datei wurde während des Speicherns überschrieben"), {}, 0.6},
      {ToastKind::ReplayOn, Tr(L"Replay läuft"), TrFormat(L"{} speichert einen Clip.", clipKey), L"10:00"},
      {ToastKind::ReplayOff, Tr(L"Replay ist aus"), Tr(L"Es wird nichts mehr mitgeschnitten."), {}},
      {ToastKind::Error, Tr(L"Zu wenig Speicherplatz"), TrFormat(L"Der Clip braucht {:.1Lf} GB, frei sind {:.1Lf} GB.", 4.2, 1.1), {}},
      {ToastKind::Error, Tr(L"Recorder neu gestartet"), Tr(L"Er ist unerwartet ausgefallen. Das Replay läuft wieder und füllt sich neu."), {}},
      {ToastKind::Info, Tr(L"YouTube-Upload gestartet"), TrFormat(L"Sichtbarkeit: {}", Tr(L"privat")), {}},
  };
  const std::string next = NextVersion();
  for (const UpdateNotice& n : {AppNotice(next), AppSecurityNotice(next, next), SecurityNotice(true, true)}) cards.push_back({n.kind, n.title, n.text, {}});
  return cards;
}

Toast::Card BetaSample() {
  const UpdateNotice n = AppNotice(NextVersion(), true);
  return {n.kind, n.title, n.text, {}};
}

int RunToastStill(const std::wstring& outFile, const std::wstring& picture, const std::wstring& season) {
  std::vector<Toast::Card> cards = SampleNotices();
  const std::string next = NextVersion();
  for (const UpdateNotice& n : {AppNotice(next, true), AppSecurityNotice(next, next, true)}) cards.push_back({n.kind, n.title, n.text, {}});
  return Toast::Still(outFile, cards, picture,
                      season == L"christmas" ? festive::Season::Christmas : season == L"newyear" ? festive::Season::NewYear : festive::Season::None);
}


// pause and security updates in all combinations, in memory only
int RunUpdatesSelfTest() {
  int passed = 0, total = 0;
  const auto test = [&](const char* what, bool ok) {
    ++total;
    passed += ok;
    const std::string line = std::string(ok ? "OK    " : "FAIL  ") + what + "\n";
    DWORD written;
    WriteFile(GetStdHandle(STD_OUTPUT_HANDLE), line.data(), static_cast<DWORD>(line.size()), &written, nullptr);
  };
  const Installed have{"2.2.0", "0.2.12"};
  const json gap = {{"id", "CVE-1"}, {"severity", "high"}, {"summary", "x"}, {"affected", "<= 2.2.0"}, {"fixed", "2.3.0"}, {"url", ""}};
  const auto app = [](const char* available, const char* security) { return json{{"available", available}, {"security", security}}; };
  const json driver = {{"available", "2.3.0"}, {"notes", ""}};
  const auto make = [&](const json& a, bool withGap, bool securityOnly) {
    json state = json::object();
    TakeApp(state, std::make_optional<json>(a), true, securityOnly);
    TakePart(state, "driver", have.driver, std::make_optional<json>(driver), withGap ? json::array({gap}) : json::array(), true, securityOnly);
    TakePart(state, "modules", have.modules, std::nullopt, json::array(), true, securityOnly);
    return state;
  };
  UpdatesConfig on, paused, silent, noSecurity, quiet;
  paused.paused = true;
  silent.paused = true, silent.security = false;
  noSecurity.security = false;
  quiet.notify = false;
  const auto kinds = [&](const json& state, const UpdatesConfig& c) {
    std::string s;
    for (const UpdateNotice& n : Notices(state, have, c, false)) s += n.kind == ToastKind::SecurityUpdate ? 'S' : 'u';
    return s;
  };
  const json normal = make(app("99.1.0", ""), false, false), secure = make(app("99.1.0", "99.1.0"), true, false);
  const int64_t now = 1'800'000'000;
  test("limit: a normal reply is none", WaitUntil(200, 0, true, now + 900, now) == 0 && WaitUntil(404, 0, false, 0, now) == 0);
  test("limit: refused for another reason", WaitUntil(403, 0, false, now + 900, now) == 0);
  test("limit: until the time GitHub names", WaitUntil(403, 0, true, now + 900, now) == now + 900);
  test("limit: Retry-After comes first", WaitUntil(429, 120, true, now + 900, now) == now + 120);
  test("limit: without a time 15 minutes", WaitUntil(429, 0, false, 0, now) == now + 900);
  test("limit: never longer than an hour, never shorter than a minute", WaitUntil(429, 999'999, false, 0, now) == now + 3600 && WaitUntil(429, 1, false, 0, now) == now + 60);
  const auto asked = [&](int64_t ago, bool complete) {
    return json{{"parts", {{"asked", static_cast<uint64_t>(now - ago)}, {"driver", have.driver}, {"modules", have.modules}, {"complete", complete}}}};
  };
  test("driver: asked for the first time", PartsDue(json::object(), have, now));
  test("driver: not on every click", !PartsDue(asked(5, true), have, now) && !PartsDue(asked(599, true), have, now) && PartsDue(asked(600, true), have, now));
  test("driver: sooner after an error", !PartsDue(asked(179, false), have, now) && PartsDue(asked(180, false), have, now));
  test("driver: at once after an installation", PartsDue(asked(5, true), Installed{"2.3.0", have.modules}, now));
  test("driver: clock set back", PartsDue(asked(-500, true), have, now));
  const auto waits = [&](const char* host, int64_t until) { return json{{"wait", {{host, static_cast<uint64_t>(until)}}}}; };
  test("limit: only the server that asked for it", Waiting(waits("api.github.com", now + 60), "api.github.com", now) && !Waiting(waits("api.github.com", now + 60), "github.com", now));
  test("limit: over, or the clock was changed", !Waiting(waits("github.com", now), "github.com", now) && !Waiting(waits("github.com", now + 9999), "github.com", now));
  test("normal updates: reported", kinds(normal, on) == "uu");
  test("normal updates: silent while paused", kinds(normal, paused).empty());
  test("normal updates: silent without notifications", kinds(normal, quiet).empty());
  test("security: reported", kinds(secure, on) == "SS");
  test("security: reported while paused", kinds(secure, paused) == "SS");
  test("security: reported without update notifications", kinds(secure, quiet) == "SS");
  test("security: everything silent when both are off", kinds(secure, silent).empty());
  test("security warnings off: still a normal update", kinds(secure, noSecurity) == "uu");
  test("fix came earlier: a later normal version still counts", kinds(make(app("99.2.0", "99.1.0"), false, false), paused) == "S");
  test("fix already installed: a normal update", kinds(make(app("99.2.0", "0.0.1"), false, false), paused).empty());
  const json out{{"available", "2.2.0"}, {"published", "2026-03-15T15:49:08Z"}}, kept{{"version", "2.1.0"}, {"date", "2026-02-12T23:09:15Z"}};
  test("release date: from the answer, if it is the installed version", Str(ReleasedOf({}, "2.2.0", {nullptr, &out}), "date") == "2026-03-15T15:49:08Z");
  test("release date: an older version keeps what is known", ReleasedOf(kept, "2.1.0", {&out}) == kept);
  test("release date: never the one of another version", ReleasedOf(kept, "2.0.1", {&out}).is_null() && ReleasedOf(kept, "", {&out}).is_null());
  const json list = json::array({{{"tag_name", "v2.2.0"}, {"published_at", "2026-03-15T15:49:08Z"}}, {{"tag_name", "v2.1.0"}, {"published_at", "2026-02-12T23:09:15Z"}}});
  test("release date: found in the list of releases", ReleasedIn(list, "2.1.0") == kept && ReleasedIn(list, "2.0.0").is_null() && ReleasedIn({}, "2.1.0").is_null());
  test("address: a long signed redirect is allowed", IsHttps("https://x/" + std::string(1200, 'a'), kMaxRedirect) && !IsHttps("https://x/" + std::string(1200, 'a')));
  test("address: only https after a redirect", !IsHttps("http://x/", kMaxRedirect) && !IsHttps("file:///c:/x", kMaxRedirect));
  test("fix newer than the offered version: not a security update", !ClosesAppGap(app("99.1.0", "99.2.0")));
  test("broken version numbers: ignored", !ClosesAppGap(app("99.1.0", "abc")) && !ClosesAppGap(json::object()));
  const json only = make(app("99.1.0", ""), false, true);
  test("security check: normal versions are not stored", Str(At(only, "app"), "available").empty() && Str(At(only, "driver"), "available").empty());
  test("security check: installed versions are stored", Str(At(only, "driver"), "installed") == "2.2.0");
  const json onlySecure = make(app("99.1.0", "99.1.0"), true, true);
  test("security check: fixes are stored", Str(At(onlySecure, "app"), "available") == "99.1.0" && Str(At(onlySecure, "driver"), "available") == "2.3.0");
  json told = secure;
  told["notified"] = json::object();
  for (const UpdateNotice& n : Notices(secure, have, paused, false))
    for (const auto& [key, value] : n.notified) told["notified"][key] = value;
  test("security: reported once", kinds(told, paused).empty() && kinds(told, on).empty());
  json later = told;
  later["app"]["available"] = later["app"]["security"] = "99.3.0";
  test("security: the next fix is reported again", kinds(later, paused) == "S");
  json seen = normal;
  seen["notified"] = {{"app", "99.1.0"}, {"driver", "2.3.0"}};
  seen["app"]["security"] = "99.1.0";
  test("security: reported even if the version was seen as normal", kinds(seen, on) == "S");
  const auto pick = [&](const char* ready, const char* beta, const json& before, bool takes) {
    const auto some = [&](const char* v) { return *v ? std::make_optional<json>(app(v, "")) : std::nullopt; };
    const auto best = PickApp(some(ready), some(beta), before, takes);
    return best ? Str(*best, "available") + (At(*best, "beta") == json(true) ? " beta" : "") : std::string("keep");
  };
  const json none = json::object(), knowsBeta = {{"available", "99.2.0"}, {"beta", true}, {"stable", "99.1.0"}};
  test("beta: only for those who signed up", pick("99.1.0", "99.2.0", none, false) == "99.1.0" && pick("99.1.0", "99.2.0", none, true) == "99.2.0 beta");
  test("beta: the finished version counts once it is as new", pick("99.2.0", "99.2.0", none, true) == "99.2.0" && pick("99.3.0", "99.2.0", none, true) == "99.3.0");
  test("beta: signed off, back to the finished version", pick("99.1.0", "", knowsBeta, false) == "99.1.0");
  test("beta: withdrawn", pick("99.1.0", "99.1.0", knowsBeta, true) == "99.1.0");
  test("beta: no answer keeps what is known", pick("99.1.0", "", knowsBeta, true) == "keep" && pick("", "", knowsBeta, true) == "keep");
  test("beta: found although the finished version did not answer", pick("", "99.3.0", knowsBeta, true) == "99.3.0 beta");
  test("beta: an old beta never replaces a newer finished version", pick("", "99.1.0", json{{"available", "99.2.0"}, {"stable", "99.2.0"}}, true) == "keep");
  UpdatesConfig takes;
  takes.beta = true;
  json testing = json::object();
  testing["app"] = knowsBeta;
  test("beta: reported only to those who signed up", kinds(testing, takes) == "u" && kinds(testing, on).empty());
  const auto saysBeta = [](const UpdateNotice& n) { return (n.title + n.text).find(L"Beta") != std::wstring::npos || (n.title + n.text).find(L"beta") != std::wstring::npos; };
  test("beta: the notification says so", saysBeta(AppNotice("99.2.0", true)) && saysBeta(AppSecurityNotice("99.2.0", "99.2.0", true)) &&
                                             !saysBeta(AppNotice("99.2.0")) && !saysBeta(AppSecurityNotice("99.2.0", "99.2.0")));
  const std::string sum = std::to_string(passed) + " of " + std::to_string(total) + " passed\n";
  DWORD written;
  WriteFile(GetStdHandle(STD_OUTPUT_HANDLE), sum.data(), static_cast<DWORD>(sum.size()), &written, nullptr);
  return passed == total ? 0 : 1;
}

} // namespace wrenclip
