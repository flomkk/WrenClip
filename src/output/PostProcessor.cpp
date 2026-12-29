// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "output/PostProcessor.h"

#include <shellapi.h>

#include <format>
#include <fstream>
#include <nlohmann/json.hpp>

#include "util/Database.h"
#include "util/Lang.h"
#include "util/Log.h"
#include "util/Paths.h"
#include "util/Strings.h"

namespace wrenclip {

namespace fs = std::filesystem;
using nlohmann::json;

static constexpr char kPending[] = "postprocess";  // in key_values

bool FullscreenAppRunning() {
  QUERY_USER_NOTIFICATION_STATE s;
  if (FAILED(SHQueryUserNotificationState(&s))) return false;
  return s == QUNS_BUSY || s == QUNS_RUNNING_D3D_FULL_SCREEN || s == QUNS_PRESENTATION_MODE;
}

void PostProcessor::Start(YouTubeUploader& uploader, StorageKeeper& storage, NoticeFn onNotice) {
  Stop();
  storage_ = &storage;
  uploader_ = &uploader;
  onNotice_ = std::move(onNotice);
  stop_ = false;
  LoadPending();
  thread_ = std::thread([this] { Run(); });
}

void PostProcessor::Stop() {
  {
    std::lock_guard lock(mutex_);
    stop_ = true;
  }
  cv_.notify_all();
  if (!thread_.joinable()) return;
  thread_.join();
  std::lock_guard lock(mutex_);
  SavePendingLocked();
  if (!jobs_.empty()) log::Info("{} file(s) will be post-processed at the next start", jobs_.size());
  jobs_.clear();
}

void PostProcessor::LoadPending() {
  try {
    const auto pending = db::Shared().Get(kPending);
    if (!pending) return;
    const json list = json::parse(*pending);
    std::lock_guard lock(mutex_);
    for (const json& j : list) {
      const fs::path file = Utf8ToWide(j.at("file").get<std::string>());
      std::error_code ec;
      if (!fs::is_regular_file(file, ec)) continue;  // deleted or moved in the meantime
      const NameContext name{Utf8ToWide(j.value("source", "")), Utf8ToWide(j.value("program", "")),
                             Utf8ToWide(j.value("type", ""))};
      const int tries = j.value("tries", 0);
      if (tries >= 2) {  // crashed twice doing it: not again
        log::Error("Post-processing skipped after repeated crashes: {}", WideToUtf8(file.filename().wstring()));
        continue;
      }
      jobs_.push_back({file, name, j.value("av1", false), tries});
      log::Info("Post-processing resumes: {}", WideToUtf8(file.filename().wstring()));
    }
  } catch (const std::exception& e) {
    log::Warn("Pending post-processing unreadable: {}", e.what());
  }
}

void PostProcessor::SavePendingLocked() {
  try {
    if (jobs_.empty() && !current_) {
      db::Shared().Remove(kPending);
      return;
    }
    json list = json::array();
    std::vector<Job> open(jobs_.begin(), jobs_.end());
    if (current_) open.insert(open.begin(), *current_);
    for (const Job& j : open)
      list.push_back({{"file", WideToUtf8(j.file.wstring())},
                      {"source", WideToUtf8(j.name.source)},
                      {"program", WideToUtf8(j.name.program)},
                      {"type", WideToUtf8(j.name.type)},
                      {"av1", j.av1},
                      {"tries", j.tries}});
    db::Shared().Set(kPending, list.dump(-1, ' ', false, json::error_handler_t::replace));
  } catch (const std::exception& e) {
    log::Error("Pending post-processing cannot be saved: {}", e.what());
  }
}

void PostProcessor::UpdateConfig(const Config& cfg) {
  std::lock_guard lock(mutex_);
  cfg_ = cfg;
}

void PostProcessor::Submit(const fs::path& file, const NameContext& name, bool av1) {
  {
    std::lock_guard lock(mutex_);
    jobs_.push_back({file, name, av1});
    SavePendingLocked();
  }
  cv_.notify_all();
}

std::vector<fs::path> PostProcessor::BusyFiles() const {
  std::lock_guard lock(mutex_);
  std::vector<fs::path> files;
  for (const Job& j : jobs_) files.push_back(j.file);
  if (current_) files.push_back(current_->file);
  return files;
}

std::wstring PostProcessor::StatusText() const {
  std::lock_guard lock(mutex_);
  if (transcoding_) return Tr(L"AV1-Umwandlung läuft");
  if (!jobs_.empty()) return TrFormat(L"{} Datei(en) in Nachbearbeitung", jobs_.size());
  return {};
}

bool PostProcessor::StopRequested() const {
  std::lock_guard lock(mutex_);
  return stop_;
}

void PostProcessor::Run() {
  for (;;) {
    Job job;
    Config cfg;
    {
      std::unique_lock lock(mutex_);
      cv_.wait(lock, [this] { return stop_ || !jobs_.empty(); });
      if (stop_) return;
      job = jobs_.front();
      jobs_.pop_front();
      ++job.tries;
      current_ = job;
      SavePendingLocked();  // still with this job
      cfg = cfg_;
    }

    try {
      if (job.av1 && TranscodeAv1(job.file)) job.av1 = false;
    } catch (const std::exception& e) {
      log::Error("AV1 conversion failed: {}", e.what());  // the original stays
    }
    if (StopRequested()) {
      std::lock_guard lock(mutex_);
      current_.reset();
      job.tries = 0;  // ended properly, not crashed
      jobs_.push_front(job);  // the next start takes over the rest
      return;
    }

    const std::string& mode = cfg.output.mode;
    if (mode == "youtube" || mode == "both") {
      // YouTube only: the local file is just a staging copy → gone after upload
      bool deleteAfter = mode == "youtube" || cfg.output.deleteAfterUpload;
      try {
        uploader_->Enqueue(job.file, job.name, deleteAfter);
      } catch (const std::exception& e) {
        log::Error("Upload cannot be queued: {}", e.what());
      }
    }
    {
      std::lock_guard lock(mutex_);
      current_.reset();
      SavePendingLocked();
    }
    storage_->Check();  // the file is free now and may have a new size
  }
}

bool PostProcessor::TranscodeAv1(const fs::path& file) {
  bool onlyWhenIdle;
  {
    std::lock_guard lock(mutex_);
    onlyWhenIdle = cfg_.video.av1TranscodeOnlyWhenIdle;
  }
  fs::path tmp = file;
  tmp.replace_extension(L".av1-tmp" + file.extension().wstring());
  const auto exe = paths::OwnExe();
  std::error_code ec;
  const auto sizeBefore = fs::file_size(file, ec);

  for (int attempt = 0; attempt < 50; ++attempt) {
    // wait while a game is running in fullscreen
    while (onlyWhenIdle && FullscreenAppRunning()) {
      std::unique_lock lock(mutex_);
      if (cv_.wait_for(lock, std::chrono::seconds(15), [this] { return stop_; })) return false;
    }

    std::wstring cmd = L"\"" + exe.wstring() + L"\" --transcode-av1 \"" + file.wstring() +
                       L"\" \"" + tmp.wstring() + L"\"";
    STARTUPINFOW si = {sizeof(si)};
    PROCESS_INFORMATION pi = {};
    // If this process dies, the helper ends too: otherwise it would keep writing next to the restarted recorder
    static const HANDLE group = [] {
      const HANDLE job = CreateJobObjectW(nullptr, nullptr);
      JOBOBJECT_EXTENDED_LIMIT_INFORMATION limit = {};
      limit.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
      if (job) SetInformationJobObject(job, JobObjectExtendedLimitInformation, &limit, sizeof(limit));
      return job;
    }();
    if (!CreateProcessW(nullptr, cmd.data(), nullptr, nullptr, FALSE,
                        CREATE_NO_WINDOW | IDLE_PRIORITY_CLASS, nullptr, nullptr, &si, &pi)) {
      log::Error("AV1 conversion cannot be started: {}", LastErrorMessage());
      return false;
    }
    {
      std::lock_guard lock(mutex_);
      transcoding_ = true;
    }
    if (group) AssignProcessToJobObject(group, pi.hProcess);
    log::Info("AV1 conversion started: {}", WideToUtf8(file.filename().wstring()));

    bool aborted = false, paused = false;
    for (;;) {
      if (WaitForSingleObject(pi.hProcess, 5000) == WAIT_OBJECT_0) break;
      if (StopRequested()) aborted = true;
      else if (onlyWhenIdle && FullscreenAppRunning()) paused = true;
      if (aborted || paused) {
        TerminateProcess(pi.hProcess, 2);
        WaitForSingleObject(pi.hProcess, 5000);
        break;
      }
    }
    DWORD exitCode = 1;
    GetExitCodeProcess(pi.hProcess, &exitCode);
    CloseHandle(pi.hThread);
    CloseHandle(pi.hProcess);
    {
      std::lock_guard lock(mutex_);
      transcoding_ = false;
    }

    if (aborted || paused) {
      fs::remove(tmp, ec);
      if (aborted) return false;
      log::Info("AV1 conversion paused (fullscreen program), will restart later");
      continue;
    }
    if (exitCode != 0 || !fs::exists(tmp, ec)) {
      fs::remove(tmp, ec);
      log::Error("AV1 conversion failed (code {}) - {} stays in the original format", exitCode,
                 WideToUtf8(file.filename().wstring()));
      onNotice_({Tr(L"AV1-Umwandlung fehlgeschlagen"),
                 Tr(L"Die Datei bleibt im Originalformat (Details im Log)."), true});
      return false;
    }
    const auto sizeAfter = fs::file_size(tmp, ec);
    const auto saved = storage_->List().Take(file);  // the new file gets a new file ID
    if (!MoveFileExW(tmp.c_str(), file.c_str(), MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH)) {
      log::Error("AV1 file cannot be adopted: {}", LastErrorMessage());
      if (saved) storage_->List().Put(file, *saved);
      fs::remove(tmp, ec);
      return false;
    }
    if (saved) storage_->List().Put(file, *saved);
    log::Info("AV1 conversion done: {} ({:.1f} MB -> {:.1f} MB)", WideToUtf8(file.filename().wstring()),
              sizeBefore / 1048576.0, sizeAfter / 1048576.0);
    onNotice_({Tr(L"AV1-Umwandlung fertig"),
               std::format(L"{:.0f} MB → {:.0f} MB", sizeBefore / 1048576.0, sizeAfter / 1048576.0),
               false});
    return true;
  }
  return false;
}

} // namespace wrenclip
