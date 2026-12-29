// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
// WrenClip's sensor service: reads the processor temperature and provides it to WrenClip. Standalone program without a
// connection to the rest of the WrenClip code, because only this part needs elevated rights.
//
//   wrenclip-sensor.exe --install   (as administrator) copies itself to Program Files, sets up PawnIO and the service
//   wrenclip-sensor.exe --remove    (as administrator) removes both again
//   wrenclip-sensor.exe --update-driver <PawnIO_setup.exe>       (as administrator) newer PawnIO version, only with a valid signature
//   wrenclip-sensor.exe --update-modules <folder> <version>       (as administrator) newer modules, on failure back to the old ones
//   wrenclip-sensor.exe --service   is only called by Windows
//
// Access to the processor is handled by the PawnIO kernel driver. Only the temperature is read; the
// write functions of the PawnIO modules don't appear here. The service accepts no input from outside.

#include <windows.h>
#include <bcrypt.h>
#include <intrin.h>
#include <sddl.h>
#include <shellapi.h>
#include <shlobj.h>
#include <softpub.h>
#include <wintrust.h>
#include <winioctl.h>

#include <algorithm>
#include <array>
#include <cstdint>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <iterator>
#include <string>
#include <utility>
#include <vector>

#include "sensor/SensorShare.h"

namespace fs = std::filesystem;
using namespace wrenclip::sensor;

namespace {

enum ExitCode { kOk = 0, kUnsupportedCpu = 10, kDriverFailed = 11, kServiceFailed = 12, kFileInvalid = 13, kNoReading = 14,
                kNotTrusted = 15, kNotNewer = 16 };

constexpr wchar_t kExe[] = L"wrenclip-sensor.exe";
constexpr wchar_t kSettings[] = L"SOFTWARE\\WrenClip Sensor";  // HKLM, only changeable by administrators
constexpr wchar_t kOwnsDriver[] = L"InstalledPawnIO";  // 1 = the driver came with WrenClip and may leave with it
constexpr wchar_t kModulesVersion[] = L"ModulesVersion";
constexpr wchar_t kPublisher[] = L"namazso";         // publisher in the signature of PawnIO_setup.exe

struct File {
  const wchar_t* name;
  const char* sha256;
  const wchar_t* updated;  // value under kSettings with the checksum of a version installed later
};
// unchanged from the releases PawnIO.Setup 2.2.0 and PawnIO.Modules 0.2.12
constexpr File kSetup = {L"PawnIO_setup.exe", "1f519a22e47187f70a1379a48ca604981c4fcf694f4e65b734aaa74a9fba3032", nullptr};
constexpr File kAmd = {L"AMDFamily17.bin", "dae74615761b78bdf064dfb3e136252ddcc6fc727d88f14738d0e5800d427a91", L"AmdSha256"};
constexpr File kIntel = {L"IntelMSR.bin", "30a5a302283de1e080dfee99e686eca91d7e53e911095cb91a320fb961f1ce12", L"IntelSha256"};
constexpr wchar_t kBuiltInModules[] = L"0.2.12";

struct Handle {
  HANDLE h = nullptr;
  explicit Handle(HANDLE handle = nullptr) : h(handle == INVALID_HANDLE_VALUE ? nullptr : handle) {}
  ~Handle() { if (h) CloseHandle(h); }
  Handle(const Handle&) = delete;
  Handle& operator=(const Handle&) = delete;
  explicit operator bool() const { return h != nullptr; }
};

struct ScHandle {
  SC_HANDLE h = nullptr;
  explicit ScHandle(SC_HANDLE handle) : h(handle) {}
  ~ScHandle() { if (h) CloseServiceHandle(h); }
  ScHandle(const ScHandle&) = delete;
  ScHandle& operator=(const ScHandle&) = delete;
  explicit operator bool() const { return h != nullptr; }
};

// access rights from SDDL, for objects that WrenClip may also open without admin rights
struct Security {
  PSECURITY_DESCRIPTOR descriptor = nullptr;
  SECURITY_ATTRIBUTES attributes{sizeof(SECURITY_ATTRIBUTES), nullptr, FALSE};
  explicit Security(const wchar_t* sddl) {
    ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, SDDL_REVISION_1, &descriptor, nullptr);
    attributes.lpSecurityDescriptor = descriptor;
  }
  ~Security() { LocalFree(descriptor); }
  Security(const Security&) = delete;
  Security& operator=(const Security&) = delete;
  explicit operator bool() const { return descriptor != nullptr; }  // without a description the wrong rights would apply
};

fs::path OwnFolder() {
  std::wstring path(32768, L'\0');
  path.resize(GetModuleFileNameW(nullptr, path.data(), static_cast<DWORD>(path.size())));
  return fs::path(path).parent_path();
}

// Only administrators may write here. That is why the service runs from here and not from WrenClip's folder,
// which belongs to the user.
fs::path InstallFolder() {
  PWSTR programs = nullptr;
  fs::path result;
  if (SUCCEEDED(SHGetKnownFolderPath(FOLDERID_ProgramFiles, 0, nullptr, &programs))) result = fs::path(programs) / L"WrenClip Sensor";
  CoTaskMemFree(programs);
  return result;
}

std::vector<uint8_t> ReadFile(const fs::path& path) {
  std::ifstream in(path, std::ios::binary);
  return {std::istreambuf_iterator<char>(in), std::istreambuf_iterator<char>()};
}

std::string Sha256(const std::vector<uint8_t>& data) {
  uint8_t hash[32] = {};
  if (data.empty() || BCryptHash(BCRYPT_SHA256_ALG_HANDLE, nullptr, 0, const_cast<PUCHAR>(data.data()),
                                 static_cast<ULONG>(data.size()), hash, sizeof(hash)) != 0) return {};
  static constexpr char digits[] = "0123456789abcdef";
  std::string text;
  for (uint8_t b : hash) text += {digits[b >> 4], digits[b & 15]};
  return text;
}

bool Matches(const std::vector<uint8_t>& data, const char* sha256) { return Sha256(data) == sha256; }

std::wstring Setting(const wchar_t* name) {
  wchar_t value[128] = {};
  DWORD size = sizeof(value) - sizeof(wchar_t);
  return RegGetValueW(HKEY_LOCAL_MACHINE, kSettings, name, RRF_RT_REG_SZ | RRF_SUBKEY_WOW6464KEY, nullptr, value, &size) == ERROR_SUCCESS ? value : L"";
}

bool SetSetting(const wchar_t* name, const std::wstring& value) {
  return RegSetKeyValueW(HKEY_LOCAL_MACHINE, kSettings, name, REG_SZ, value.c_str(), static_cast<DWORD>((value.size() + 1) * sizeof(wchar_t))) == ERROR_SUCCESS;
}

// the bundled version or one whose checksum an administrator entered during the update
bool KnownModule(const std::vector<uint8_t>& data, const File& file) {
  const std::string hash = Sha256(data);
  const std::wstring updated = Setting(file.updated);
  return !hash.empty() && (hash == file.sha256 || std::wstring(hash.begin(), hash.end()) == updated);
}

using Version = std::array<uint32_t, 4>;

// "0.2.13" or "release_0_2_13" not: only numbers with dots. All 0 = invalid
Version ParseVersion(const std::wstring& text) {
  Version version = {};
  size_t part = 0;
  bool digit = false;
  for (wchar_t c : text) {
    if (c >= L'0' && c <= L'9') {
      version[part] = version[part] * 10 + static_cast<uint32_t>(c - L'0');
      if (version[part] > 99'999) return {};
      digit = true;
    } else if (c == L'.' && digit && part < 3) {
      ++part;
      digit = false;
    } else {
      return {};
    }
  }
  return digit ? version : Version{};
}

Version FileVersion(const fs::path& file) {
  DWORD ignored = 0;
  std::vector<uint8_t> data(GetFileVersionInfoSizeW(file.c_str(), &ignored));
  VS_FIXEDFILEINFO* info = nullptr;
  UINT size = 0;
  if (data.empty() || !GetFileVersionInfoW(file.c_str(), 0, static_cast<DWORD>(data.size()), data.data()) ||
      !VerQueryValueW(data.data(), L"\\", reinterpret_cast<void**>(&info), &size) || size < sizeof(*info)) return {};
  return {HIWORD(info->dwFileVersionMS), LOWORD(info->dwFileVersionMS), HIWORD(info->dwFileVersionLS), LOWORD(info->dwFileVersionLS)};
}

// valid signature and publisher of PawnIO. Exactly the opened file is checked
bool SignedByPublisher(const fs::path& path, HANDLE file) {
  WINTRUST_FILE_INFO info = {sizeof(info)};
  info.pcwszFilePath = path.c_str();
  info.hFile = file;
  WINTRUST_DATA data = {sizeof(data)};
  data.dwUIChoice = WTD_UI_NONE;
  data.fdwRevocationChecks = WTD_REVOKE_WHOLECHAIN;
  data.dwUnionChoice = WTD_CHOICE_FILE;
  data.pFile = &info;
  data.dwStateAction = WTD_STATEACTION_VERIFY;
  data.dwProvFlags = WTD_REVOCATION_CHECK_CHAIN_EXCLUDE_ROOT;
  GUID action = WINTRUST_ACTION_GENERIC_VERIFY_V2;
  LONG result = WinVerifyTrust(static_cast<HWND>(INVALID_HANDLE_VALUE), &action, &data);
  bool publisher = false;
  if (result == ERROR_SUCCESS) {
    CRYPT_PROVIDER_DATA* provider = WTHelperProvDataFromStateData(data.hWVTStateData);
    CRYPT_PROVIDER_SGNR* signer = provider ? WTHelperGetProvSignerFromChain(provider, 0, FALSE, 0) : nullptr;
    CRYPT_PROVIDER_CERT* cert = signer ? WTHelperGetProvCertFromChain(signer, 0) : nullptr;
    wchar_t name[128] = {};
    char organization[] = szOID_ORGANIZATION_NAME;
    publisher = cert && CertGetNameStringW(cert->pCert, CERT_NAME_ATTR_TYPE, 0, organization, name, static_cast<DWORD>(std::size(name))) > 1 &&
                std::wcscmp(name, kPublisher) == 0;
  }
  data.dwStateAction = WTD_STATEACTION_CLOSE;
  WinVerifyTrust(static_cast<HWND>(INVALID_HANDLE_VALUE), &action, &data);
  return publisher;
}

// ---------- processor ----------

struct Cpu {
  bool amd = false, intel = false;
  bool package = false;   // Intel: temperature of the whole processor available
  double offset = 0;      // AMD: offset that some models add to the reading
};

Cpu DetectCpu() {
  Cpu cpu;
  int r[4] = {};
  __cpuid(r, 0);
  const int leaves = r[0];
  char vendor[13] = {};
  std::memcpy(vendor, &r[1], 4);
  std::memcpy(vendor + 4, &r[3], 4);
  std::memcpy(vendor + 8, &r[2], 4);
  __cpuid(r, 1);
  int family = (r[0] >> 8) & 15;
  if (family == 15) family += (r[0] >> 20) & 255;
  if (std::strcmp(vendor, "AuthenticAMD") == 0) {
    cpu.amd = family >= 0x17 && family <= 0x1A;  // Ryzen, Threadripper, EPYC
    char name[49] = {};
    for (int i = 0; i < 3; ++i) {
      __cpuid(r, static_cast<int>(0x80000002u + i));
      std::memcpy(name + i * 16, r, 16);
    }
    const std::string model = name;
    auto has = [&](const char* part) { return model.find(part) != std::string::npos; };
    if (has("Ryzen 5 1600X") || has("Ryzen 7 1700X") || has("Ryzen 7 1800X")) cpu.offset = 20;
    else if (has("Ryzen 7 2700X")) cpu.offset = 10;
    else if (has("Ryzen Threadripper 19") || has("Ryzen Threadripper 29")) cpu.offset = 27;
  } else if (std::strcmp(vendor, "GenuineIntel") == 0 && leaves >= 6) {
    __cpuid(r, 6);
    cpu.intel = (r[0] & 1) != 0;      // digital temperature sensor
    cpu.package = (r[0] & 64) != 0;
  }
  return cpu;
}

// Connection to the driver. Nothing is called except the version and the two read functions.
class PawnIo {
 public:
  bool Open() {
    if (device_) CloseHandle(device_);
    device_ = CreateFileW(L"\\\\?\\GLOBALROOT\\Device\\PawnIO", GENERIC_READ | GENERIC_WRITE,
                          FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_EXISTING, 0, nullptr);
    if (device_ == INVALID_HANDLE_VALUE) device_ = nullptr;
    return device_ != nullptr;
  }
  ~PawnIo() { if (device_) CloseHandle(device_); }

  // 0x00020200 = 2.2.0; 0 = unknown
  uint32_t Version() {
    ULONG version = 0;
    DWORD bytes = 0;
    return DeviceIoControl(device_, Code(0x861), nullptr, 0, &version, sizeof(version), &bytes, nullptr) ? version : 0;
  }
  bool Load(std::vector<uint8_t> module) {
    DWORD bytes = 0;
    return DeviceIoControl(device_, Code(0x821), module.data(), static_cast<DWORD>(module.size()), nullptr, 0, &bytes, nullptr) != 0;
  }
  bool ReadSmn(uint32_t address, uint64_t& value) { return Read("ioctl_read_smn", address, value); }
  bool ReadMsr(uint32_t address, uint64_t& value) { return Read("ioctl_read_msr", address, value); }

 private:
  static constexpr DWORD Code(DWORD function) { return CTL_CODE(41394, function, METHOD_BUFFERED, FILE_ANY_ACCESS); }
  bool Read(const char* function, uint64_t address, uint64_t& value) {
    struct { char name[32]; uint64_t in; } request = {};
    static_assert(sizeof(request) == 40);
    strcpy_s(request.name, function);
    request.in = address;
    DWORD bytes = 0;
    return DeviceIoControl(device_, Code(0x841), &request, sizeof(request), &value, sizeof(value), &bytes, nullptr) &&
           bytes == sizeof(value);
  }
  HANDLE device_ = nullptr;
};

class Thermometer {
 public:
  explicit Thermometer(const Cpu& cpu)
      : cpu_(cpu), pciSecurity_(L"D:(A;;GA;;;SY)(A;;GA;;;BA)(A;;0x100001;;;WD)"),
        // agreement of all hardware programs: access this register one after another
        pci_(cpu.amd && pciSecurity_ ? CreateMutexExW(&pciSecurity_.attributes, L"Global\\Access_PCI", 0, SYNCHRONIZE | MUTEX_MODIFY_STATE) : nullptr) {}

  bool Open(const fs::path& folder) {
    const File& file = cpu_.amd ? kAmd : kIntel;
    std::vector<uint8_t> module = ReadFile(folder / file.name);
    return KnownModule(module, file) && driver_.Open() && driver_.Load(std::move(module));
  }

  // degrees Celsius, -1 = no value
  double Read() {
    const double celsius = cpu_.amd ? ReadAmd() : ReadIntel();
    return celsius > 0 && celsius < 130 ? celsius : -1;
  }

 private:
  double ReadAmd() {
    if (!pci_) return -1;
    const DWORD wait = WaitForSingleObject(pci_.h, 200);
    if (wait != WAIT_OBJECT_0 && wait != WAIT_ABANDONED) return -1;
    uint64_t raw = 0;
    const bool ok = driver_.ReadSmn(0x00059800, raw);  // THM_TCON_CUR_TMP
    ReleaseMutex(pci_.h);
    if (!ok || raw == 0 || static_cast<uint32_t>(raw) == 0xFFFFFFFF) return -1;
    double celsius = static_cast<double>((raw >> 21) & 0x7FF) * 0.125;
    // second measuring range: starts at -49 °C
    if ((raw & (1u << 19)) != 0 || ((raw >> 16) & 3) == 3) celsius -= 49;
    return celsius - cpu_.offset;
  }
  double ReadIntel() {
    uint64_t target = 0, status = 0;
    if (!driver_.ReadMsr(0x1A2, target) || !driver_.ReadMsr(cpu_.package ? 0x1B1 : 0x19C, status)) return -1;
    if (!cpu_.package && (status & (1u << 31)) == 0) return -1;
    const double limit = static_cast<double>((target >> 16) & 0xFF);  // the sensor counts down from the maximum temperature
    return limit > 0 ? limit - static_cast<double>((status >> 16) & 0x7F) : -1;
  }

  const Cpu cpu_;
  Security pciSecurity_;
  Handle pci_;
  PawnIo driver_;
};

// ---------- service ----------

SERVICE_STATUS_HANDLE g_status = nullptr;
HANDLE g_stop = nullptr;

void Report(DWORD state, DWORD error = NO_ERROR) {
  SERVICE_STATUS status = {};
  status.dwServiceType = SERVICE_WIN32_OWN_PROCESS;
  status.dwCurrentState = state;
  status.dwControlsAccepted = state == SERVICE_RUNNING ? SERVICE_ACCEPT_STOP | SERVICE_ACCEPT_SHUTDOWN : 0;
  status.dwWin32ExitCode = error;
  status.dwWaitHint = state == SERVICE_START_PENDING || state == SERVICE_STOP_PENDING ? 5000 : 0;
  SetServiceStatus(g_status, &status);
}

DWORD WINAPI OnControl(DWORD control, DWORD, void*, void*) {
  if (control == SERVICE_CONTROL_STOP || control == SERVICE_CONTROL_SHUTDOWN) {
    Report(SERVICE_STOP_PENDING);
    SetEvent(g_stop);
  }
  return control == SERVICE_CONTROL_INTERROGATE || control == SERVICE_CONTROL_STOP || control == SERVICE_CONTROL_SHUTDOWN
             ? NO_ERROR : ERROR_CALL_NOT_IMPLEMENTED;
}

DWORD Serve() {
  const Cpu cpu = DetectCpu();
  if (!cpu.amd && !cpu.intel) return ERROR_NOT_SUPPORTED;
  Thermometer thermometer(cpu);
  if (!thermometer.Open(OwnFolder())) return ERROR_DEVICE_NOT_AVAILABLE;

  // signed-in users: only read the reading, only set the event
  Security readOnly(L"D:(A;;GA;;;SY)(A;;0x4;;;IU)"), signalOnly(L"D:(A;;GA;;;SY)(A;;0x2;;;IU)");
  if (!readOnly || !signalOnly) return ERROR_INVALID_SECURITY_DESCR;
  Handle section(CreateFileMappingW(INVALID_HANDLE_VALUE, &readOnly.attributes, PAGE_READWRITE, 0, sizeof(Share), kSectionName));
  if (!section) return GetLastError();
  Handle alive(CreateEventW(&signalOnly.attributes, FALSE, FALSE, kAliveName));
  if (!alive) return GetLastError();
  auto* share = static_cast<Share*>(MapViewOfFile(section.h, FILE_MAP_WRITE, 0, 0, sizeof(Share)));
  if (!share) return GetLastError();

  auto publish = [&] {
    const double celsius = thermometer.Read();
    const int32_t value = celsius < 0 ? -1 : static_cast<int32_t>(celsius * 1000);
    InterlockedExchange64(&share->reading, static_cast<int64_t>(static_cast<uint64_t>(GetTickCount()) << 32 | static_cast<uint32_t>(value)));
  };
  publish();
  share->version = kVersion;
  share->magic = kMagic;
  Report(SERVICE_RUNNING);

  ULONGLONG lastAlive = GetTickCount64();
  while (WaitForSingleObject(g_stop, kIntervalMs) == WAIT_TIMEOUT) {
    if (WaitForSingleObject(alive.h, 0) == WAIT_OBJECT_0) lastAlive = GetTickCount64();
    if (GetTickCount64() - lastAlive > kIdleStopMs) break;  // nobody is reading along anymore
    publish();
  }
  UnmapViewOfFile(share);
  return NO_ERROR;
}

void WINAPI ServiceMain(DWORD, LPWSTR*) {
  g_stop = CreateEventW(nullptr, TRUE, FALSE, nullptr);
  g_status = RegisterServiceCtrlHandlerExW(kServiceName, OnControl, nullptr);
  if (!g_status) return;
  Report(SERVICE_START_PENDING);
  Report(SERVICE_STOPPED, g_stop ? Serve() : GetLastError());
}

// ---------- setup and removal ----------

// exit code of the program, -1 = not started or not finished after 2 minutes
int RunHidden(const fs::path& exe, const wchar_t* arguments) {
  std::wstring command = L"\"" + exe.wstring() + L"\" " + arguments;
  STARTUPINFOW startup = {sizeof(startup)};
  PROCESS_INFORMATION process = {};
  if (!CreateProcessW(exe.c_str(), command.data(), nullptr, nullptr, FALSE, CREATE_NO_WINDOW, nullptr, exe.parent_path().c_str(), &startup, &process)) return -1;
  Handle thread(process.hThread), running(process.hProcess);
  DWORD code = 0;
  if (WaitForSingleObject(running.h, 120'000) != WAIT_OBJECT_0 || !GetExitCodeProcess(running.h, &code)) return -1;
  return static_cast<int>(code);
}

bool DriverRegistered(SC_HANDLE manager) { return static_cast<bool>(ScHandle(OpenServiceW(manager, L"PawnIO", SERVICE_QUERY_STATUS))); }

bool OwnsDriver() {
  DWORD value = 0, size = sizeof(value);
  return RegGetValueW(HKEY_LOCAL_MACHINE, kSettings, kOwnsDriver, RRF_RT_REG_DWORD, nullptr, &value, &size) == ERROR_SUCCESS && value == 1;
}

void StopAndWait(SC_HANDLE service) {
  SERVICE_STATUS status = {};
  ControlService(service, SERVICE_CONTROL_STOP, &status);
  for (int i = 0; i < 100 && QueryServiceStatus(service, &status) && status.dwCurrentState != SERVICE_STOPPED; ++i) Sleep(100);
}

// starts the service and waits until it is running
bool StartAndWait(SC_HANDLE service) {
  if (!StartServiceW(service, 0, nullptr) && GetLastError() != ERROR_SERVICE_ALREADY_RUNNING) return false;
  SERVICE_STATUS status = {};
  for (int i = 0; i < 100 && QueryServiceStatus(service, &status); ++i) {
    if (status.dwCurrentState == SERVICE_RUNNING) return true;
    if (status.dwCurrentState == SERVICE_STOPPED) return false;
    Sleep(100);
  }
  return false;
}

// Make a copy and check only the copy: in the target folder nobody can swap it anymore without admin rights
bool CopyChecked(const fs::path& from, const fs::path& to, const File& file) {
  std::error_code ec;
  fs::copy_file(from / file.name, to / file.name, fs::copy_options::overwrite_existing, ec);
  return !ec && Matches(ReadFile(to / file.name), file.sha256);
}

bool Configure(SC_HANDLE service) {
  wchar_t description[] = L"Reads the CPU temperature for the WrenClip overlay. Only runs while WrenClip shows it.";
  SERVICE_DESCRIPTIONW text = {description};
  ChangeServiceConfig2W(service, SERVICE_CONFIG_DESCRIPTION, &text);
  // only the rights the service really needs
  wchar_t privileges[] = L"SeChangeNotifyPrivilege\0SeCreateGlobalPrivilege\0";
  SERVICE_REQUIRED_PRIVILEGES_INFOW required = {privileges};
  if (!ChangeServiceConfig2W(service, SERVICE_CONFIG_REQUIRED_PRIVILEGES_INFO, &required)) return false;
  // signed-in users may start, stop and query the service, but not change it
  Security security(L"D:(A;;CCLCSWRPWPDTLOCRRC;;;SY)(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;BA)(A;;CCLCSWRPWPLORC;;;IU)");
  return security && SetServiceObjectSecurity(service, DACL_SECURITY_INFORMATION, security.descriptor);
}

// starts the service and waits until a temperature really arrives
bool GivesReading(SC_HANDLE service) {
  if (!StartAndWait(service)) return false;
  Handle section(OpenFileMappingW(FILE_MAP_READ, FALSE, kSectionName));
  const auto* share = section ? static_cast<const Share*>(MapViewOfFile(section.h, FILE_MAP_READ, 0, 0, sizeof(Share))) : nullptr;
  bool valid = false;
  for (int i = 0; share && !valid && i < 30; ++i) {
    valid = static_cast<int32_t>(share->reading) > 0;
    if (!valid) Sleep(100);
  }
  if (share) UnmapViewOfFile(share);
  return valid;
}

int Install() {
  const Cpu cpu = DetectCpu();
  if (!cpu.amd && !cpu.intel) return kUnsupportedCpu;
  ScHandle manager(OpenSCManagerW(nullptr, nullptr, SC_MANAGER_CONNECT | SC_MANAGER_CREATE_SERVICE));
  const fs::path from = OwnFolder(), to = InstallFolder();
  if (!manager || to.empty()) return kServiceFailed;

  if (ScHandle old(OpenServiceW(manager.h, kServiceName, SERVICE_STOP | SERVICE_QUERY_STATUS)); old) StopAndWait(old.h);

  std::error_code ec;
  fs::create_directories(to, ec);
  // don't replace newer versions installed later with the bundled ones again
  if (FileVersion(to / kSetup.name) <= FileVersion(from / kSetup.name) && !CopyChecked(from, to, kSetup)) return kFileInvalid;
  const bool keepModules = ParseVersion(Setting(kModulesVersion)) > ParseVersion(kBuiltInModules) &&
                           KnownModule(ReadFile(to / kAmd.name), kAmd) && KnownModule(ReadFile(to / kIntel.name), kIntel);
  if (!keepModules && (!CopyChecked(from, to, kAmd) || !CopyChecked(from, to, kIntel) || !SetSetting(kModulesVersion, kBuiltInModules))) return kFileInvalid;
  fs::copy_file(from / kExe, to / kExe, fs::copy_options::overwrite_existing, ec);
  if (ec) return kFileInvalid;

  // only set up the driver if it is missing or older
  const bool registered = DriverRegistered(manager.h);
  bool restart = false;
  {
    PawnIo driver;
    if (!driver.Open() || driver.Version() < 0x00020200) {
      const int code = RunHidden(to / kSetup.name, L"-install -silent");
      restart = code == ERROR_SUCCESS_REBOOT_REQUIRED;
      if (code != 0 && !restart) return kDriverFailed;
      // Remember it right away: if something still fails afterwards, it stays known that the driver came from WrenClip
      const DWORD owns = 1;
      if (!registered) RegSetKeyValueW(HKEY_LOCAL_MACHINE, kSettings, kOwnsDriver, REG_DWORD, &owns, sizeof(owns));
    }
  }

  const std::wstring command = L"\"" + (to / kExe).wstring() + L"\" --service";
  ScHandle service(CreateServiceW(manager.h, kServiceName, L"WrenClip Sensor", SERVICE_ALL_ACCESS, SERVICE_WIN32_OWN_PROCESS,
                                  SERVICE_DEMAND_START, SERVICE_ERROR_NORMAL, command.c_str(), nullptr, nullptr, nullptr, nullptr, nullptr));
  if (!service && GetLastError() == ERROR_SERVICE_EXISTS) service.h = OpenServiceW(manager.h, kServiceName, SERVICE_ALL_ACCESS);
  if (!service || !Configure(service.h)) return kServiceFailed;
  if (restart) return ERROR_SUCCESS_REBOOT_REQUIRED;

  return GivesReading(service.h) ? kOk : kNoReading;
}

int Remove() {
  const fs::path folder = InstallFolder();
  const bool ownsDriver = OwnsDriver();
  int result = kOk;
  if (ScHandle manager(OpenSCManagerW(nullptr, nullptr, SC_MANAGER_CONNECT)); manager) {
    if (ScHandle service(OpenServiceW(manager.h, kServiceName, SERVICE_STOP | SERVICE_QUERY_STATUS | DELETE)); service) {
      StopAndWait(service.h);
      if (!DeleteService(service.h) && GetLastError() != ERROR_SERVICE_MARKED_FOR_DELETE) return kServiceFailed;
    }
  } else {
    return kServiceFailed;
  }
  // If its copy is missing, the setup next to this program does it. Not from there, though: in a folder of the user somebody could put
  // a DLL next to it, which it would load with admin rights
  std::error_code missing;
  const fs::path setupFile = folder / kSetup.name;
  if (ownsDriver && !folder.empty() && !fs::exists(setupFile, missing)) {
    fs::create_directories(folder, missing);
    CopyChecked(OwnFolder(), folder, kSetup);
  }
  Handle setup(CreateFileW(setupFile.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, 0, nullptr));
  if (ownsDriver && setup && SignedByPublisher(setupFile, setup.h)) {
    const int code = RunHidden(setupFile, L"-uninstall -silent");
    if (code == ERROR_SUCCESS_REBOOT_REQUIRED) result = code;
    else if (code != 0) return kDriverFailed;  // files and markers stay for another attempt
  }
  if (setup) CloseHandle(std::exchange(setup.h, nullptr));
  RegDeleteTreeW(HKEY_LOCAL_MACHINE, kSettings);
  // only our own files, then the folder if it is empty
  std::error_code ec;
  for (const wchar_t* name : {kSetup.name, kAmd.name, kIntel.name, kExe}) fs::remove(folder / name, ec);
  fs::remove(folder, ec);
  return result;
}

// Opens the set-up service, stops it and brings its program up to date: an older service doesn't know
// the checksums of installed modules yet
int PrepareUpdate(ScHandle& service, const fs::path& to) {
  ScHandle manager(OpenSCManagerW(nullptr, nullptr, SC_MANAGER_CONNECT));
  if (manager) service.h = OpenServiceW(manager.h, kServiceName, SERVICE_STOP | SERVICE_START | SERVICE_QUERY_STATUS);
  if (!service || to.empty()) return kServiceFailed;
  StopAndWait(service.h);
  std::error_code ec;
  if (!fs::equivalent(OwnFolder(), to, ec)) fs::copy_file(OwnFolder() / kExe, to / kExe, fs::copy_options::overwrite_existing, ec);
  return ec ? kFileInvalid : kOk;
}

int UpdateDriver(const fs::path& source) {
  const fs::path to = InstallFolder(), copy = to / L"PawnIO_update.exe";
  std::error_code ec;
  // first copy into the protected folder, then check and start exactly this copy
  if (to.empty() || !fs::exists(to, ec) || !fs::copy_file(source, copy, fs::copy_options::overwrite_existing, ec) || ec) return kFileInvalid;
  int result = kOk;
  {
    Handle pinned(CreateFileW(copy.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, 0, nullptr));
    if (!pinned || !SignedByPublisher(copy, pinned.h)) result = kNotTrusted;
    const Version offered = FileVersion(copy);
    if (result == kOk) {
      PawnIo driver;
      const uint32_t v = driver.Open() ? driver.Version() : 0;
      if (offered <= Version{v >> 16 & 0xFF, v >> 8 & 0xFF, v & 0xFF, 0xFFFF}) result = kNotNewer;
    }
    ScHandle service(nullptr);
    if (result == kOk) result = PrepareUpdate(service, to);
    if (result == kOk) {
      const int code = RunHidden(copy, L"-install -silent");
      if (code == ERROR_SUCCESS_REBOOT_REQUIRED) result = code;
      else if (code != 0) result = kDriverFailed;
      else if (!GivesReading(service.h)) result = kNoReading;
    }
  }
  // keep the new setup: only with it can the new driver be removed again later
  if (result == kOk || result == kNoReading || result == ERROR_SUCCESS_REBOOT_REQUIRED) fs::rename(copy, to / kSetup.name, ec);
  else fs::remove(copy, ec);
  return result;
}

int UpdateModules(const fs::path& source, const std::wstring& version) {
  const fs::path to = InstallFolder();
  const std::wstring before = Setting(kModulesVersion).empty() ? kBuiltInModules : Setting(kModulesVersion);
  if (ParseVersion(version) == Version{}) return kFileInvalid;
  if (ParseVersion(version) <= ParseVersion(before)) return kNotNewer;
  struct Module { const File* file; std::vector<uint8_t> fresh, old; std::wstring oldHash; };
  Module modules[] = {{&kAmd, {}, {}, {}}, {&kIntel, {}, {}, {}}};
  for (Module& m : modules) {
    std::error_code ec;
    const uintmax_t size = fs::file_size(source / m.file->name, ec);
    if (ec || size == 0 || size > 1024 * 1024) return kFileInvalid;
    m.fresh = ReadFile(source / m.file->name);
    m.old = ReadFile(to / m.file->name);
    m.oldHash = Setting(m.file->updated);
    if (m.fresh.size() != size || !KnownModule(m.old, *m.file)) return kFileInvalid;
  }
  ScHandle service(nullptr);
  if (const int code = PrepareUpdate(service, to); code != kOk) return code;
  const auto write = [&](const Module& m, const std::vector<uint8_t>& data, const std::wstring& hash) {
    std::ofstream out(to / m.file->name, std::ios::binary | std::ios::trunc);
    out.write(reinterpret_cast<const char*>(data.data()), static_cast<std::streamsize>(data.size()));
    out.close();
    return out.good() && SetSetting(m.file->updated, hash);
  };
  bool ok = true;
  for (const Module& m : modules) {
    const std::string hash = Sha256(m.fresh);
    ok = write(m, m.fresh, std::wstring(hash.begin(), hash.end())) && ok;
  }
  // PawnIO only loads modules with a valid signature of the vendor. The reading shows whether it accepted them
  if (ok && GivesReading(service.h) && SetSetting(kModulesVersion, version)) return kOk;
  StopAndWait(service.h);
  for (const Module& m : modules) write(m, m.old, m.oldHash);
  GivesReading(service.h);
  return kNoReading;
}

} // namespace

int WINAPI wWinMain(HINSTANCE, HINSTANCE, LPWSTR, int) {
  // load DLLs only from the Windows folder: the program starts with admin rights from a folder of the user
  SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32);
  int count = 0;
  LPWSTR* arguments = CommandLineToArgvW(GetCommandLineW(), &count);
  std::vector<std::wstring> args;
  for (int i = 1; arguments && i < count; ++i) args.emplace_back(arguments[i]);
  const std::wstring mode = args.size() == 1 ? args[0] : L"";
  LocalFree(arguments);
  // Hold on to our own file until the end: otherwise someone could swap it in the user's folder before it is copied to
  // Program Files and runs there as a service
  std::wstring self(32768, L'\0');
  self.resize(GetModuleFileNameW(nullptr, self.data(), static_cast<DWORD>(self.size())));
  Handle pinned(CreateFileW(self.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, 0, nullptr));
  if (!pinned) return kFileInvalid;
  if (mode == L"--install") return Install();
  if (mode == L"--remove") return Remove();
  if (args.size() == 2 && args[0] == L"--update-driver") return UpdateDriver(args[1]);
  if (args.size() == 3 && args[0] == L"--update-modules") return UpdateModules(args[1], args[2]);
  if (mode == L"--service") {
    wchar_t name[] = L"WrenClipSensor";
    SERVICE_TABLE_ENTRYW table[] = {{name, ServiceMain}, {nullptr, nullptr}};
    return StartServiceCtrlDispatcherW(table) ? 0 : static_cast<int>(GetLastError());
  }
  return 1;
}
