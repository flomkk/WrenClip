// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#include "output/ScreenFreeze.h"

#include <nlohmann/json.hpp>

#include <fstream>
#include <thread>

#include "capture/CaptureTarget.h"
#include "util/Lang.h"
#include "util/Log.h"
#include "util/Strings.h"

namespace wrenclip {

namespace fs = std::filesystem;

namespace {

// fallback without the graphics card: copies the area from the desktop
BgraImage GrabWithGdi(const RECT& rect) {
  BgraImage image;
  const int w = rect.right - rect.left, h = rect.bottom - rect.top;
  if (w <= 0 || h <= 0) return image;
  BITMAPINFO info = {};
  info.bmiHeader = {sizeof(BITMAPINFOHEADER), w, -h, 1, 32, BI_RGB};
  const HDC screen = GetDC(nullptr);
  const HDC memory = CreateCompatibleDC(screen);
  void* bits = nullptr;
  const HBITMAP bitmap = CreateDIBSection(screen, &info, DIB_RGB_COLORS, &bits, nullptr, 0);
  if (memory && bitmap && bits) {
    const HGDIOBJ old = SelectObject(memory, bitmap);
    if (BitBlt(memory, 0, 0, w, h, screen, rect.left, rect.top, SRCCOPY | CAPTUREBLT)) {
      GdiFlush();
      const auto* first = static_cast<const uint8_t*>(bits);
      image.pixels.assign(first, first + static_cast<size_t>(w) * h * 4);
      for (size_t i = 3; i < image.pixels.size(); i += 4) image.pixels[i] = 255;
      image.width = static_cast<UINT>(w);
      image.height = static_cast<UINT>(h);
    }
    SelectObject(memory, old);
  }
  if (bitmap) DeleteObject(bitmap);
  if (memory) DeleteDC(memory);
  ReleaseDC(nullptr, screen);
  return image;
}

} // namespace

std::vector<FrozenScreen> FreezeScreens(bool captureCursor) {
  const std::vector<MonitorInfo> monitors = EnumerateMonitors();
  std::vector<FrozenScreen> screens(monitors.size());
  {
    std::vector<std::jthread> workers;
    for (size_t i = 0; i < monitors.size(); ++i) {
      workers.emplace_back([&, i] {
        const MonitorInfo& monitor = monitors[i];
        FrozenScreen& screen = screens[i];
        screen.rect = monitor.rect;
        screen.primary = monitor.primary;
        std::string reason;
        try {
          winrt::init_apartment(winrt::apartment_type::multi_threaded);
          CaptureTarget target;
          target.monitor = monitor.handle;
          target.name = monitor.deviceName;
          target.hdr = monitor.hdr;
          screen.image = GrabOnce(target, captureCursor, nullptr);
        } catch (const winrt::hresult_error& e) {
          reason = NoteSystemText(WideToUtf8(e.message()), static_cast<DWORD>(e.code()));
        } catch (const std::exception& e) {
          reason = e.what();
        }
        if (reason.empty() && screen.image.width) return;
        log::Warn("Region capture: monitor {} gave no picture ({}), copying the desktop instead", i + 1, lang::ToEnglish(reason));
        try {
          screen.image = GrabWithGdi(monitor.rect);
        } catch (const std::exception&) {
          screen.image = {};
        }
      });
    }
  }
  std::erase_if(screens, [](const FrozenScreen& s) { return !s.image.width || !s.image.height; });
  if (screens.empty()) throw std::runtime_error(Tr("Kein Bild vom Bildschirm erhalten"));
  return screens;
}

fs::path WriteShotRequest(const fs::path& dir, const ShotRequest& request, const std::vector<FrozenScreen>& screens) {
  fs::create_directories(dir);
  const std::wstring base = L"shot-" + std::to_wstring(GetCurrentProcessId()) + L"-" + std::to_wstring(GetTickCount64());
  std::vector<fs::path> written;
  try {
    nlohmann::json root = {{"mode", request.mode}, {"source", WideToUtf8(request.source)}, {"screens", nlohmann::json::array()}};
    if (request.window.right > request.window.left && request.window.bottom > request.window.top)
      root["window"] = {request.window.left, request.window.top, request.window.right - request.window.left, request.window.bottom - request.window.top};
    for (size_t i = 0; i < screens.size(); ++i) {
      const FrozenScreen& screen = screens[i];
      const fs::path file = dir / (base + L"-" + std::to_wstring(i) + L".bgra");
      written.push_back(file);
      // TEMPORARY: stays in memory if possible, the UI reads it right away and deletes it
      const HANDLE handle = CreateFileW(file.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_TEMPORARY, nullptr);
      if (handle == INVALID_HANDLE_VALUE) throw std::runtime_error(LastErrorMessage(GetLastError()));
      DWORD done = 0;
      const DWORD size = static_cast<DWORD>(screen.image.pixels.size());
      const bool ok = WriteFile(handle, screen.image.pixels.data(), size, &done, nullptr) && done == size;
      const DWORD error = GetLastError();
      CloseHandle(handle);
      if (!ok) throw std::runtime_error(LastErrorMessage(error));
      root["screens"].push_back({{"file", WideToUtf8(file.filename().wstring())},
                                 {"x", screen.rect.left},
                                 {"y", screen.rect.top},
                                 {"width", screen.image.width},
                                 {"height", screen.image.height},
                                 {"primary", screen.primary}});
    }
    const fs::path manifest = dir / (base + L".json");
    written.push_back(manifest);
    std::ofstream out(manifest, std::ios::binary | std::ios::trunc);
    out << root.dump();
    out.close();
    if (!out) throw std::runtime_error(LastErrorMessage(ERROR_WRITE_FAULT));
    return manifest;
  } catch (...) {
    std::error_code ec;
    for (const fs::path& file : written) fs::remove(file, ec);
    throw;
  }
}

} // namespace wrenclip
