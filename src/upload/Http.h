// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <windows.h>

#include <cstdint>
#include <functional>
#include <map>
#include <stdexcept>
#include <string>
#include <utility>
#include <vector>

namespace wrenclip {

// Network errors (no connection, timeout …) – as opposed to HTTP error codes.
class NetworkError : public std::runtime_error {
 public:
  using std::runtime_error::runtime_error;
};

struct HttpResponse {
  int status = 0;
  std::string body;
  std::map<std::wstring, std::wstring> headers;  // keys in lower case
  std::wstring Header(const std::wstring& lowerName) const {
    auto it = headers.find(lowerName);
    return it == headers.end() ? L"" : it->second;
  }
};

using HttpHeaders = std::vector<std::pair<std::wstring, std::wstring>>;

// Lean synchronous HTTPS client based on WinHTTP (included in the system, uses the
// Windows proxy settings and the Windows certificate store).
class Http {
 public:
  explicit Http(const wchar_t* agent = nullptr);  // nullptr: "WrenClip/<Version>"
  ~Http();
  Http(const Http&) = delete;
  Http& operator=(const Http&) = delete;

  // tighter limits than the defaults: connect, send/receive and whole response in ms, response at most maxBody bytes
  void SetLimits(int connectMs, int ioMs, int totalMs, size_t maxBody);

  HttpResponse Send(const std::wstring& method, const std::wstring& url, const HttpHeaders& headers,
                    const std::string& body = {});

  // Sends length bytes from offset out of a file as the request body.
  // progress(bytesSentInThisRequest) → false aborts. maxKbps = 0: unlimited.
  HttpResponse SendFile(const std::wstring& method, const std::wstring& url,
                        const HttpHeaders& headers, HANDLE file, uint64_t offset, uint64_t length,
                        const std::function<bool(uint64_t)>& progress, int maxKbps);

 private:
  HttpResponse Request(const std::wstring& method, const std::wstring& url,
                       const HttpHeaders& headers, uint64_t bodyLength,
                       const std::function<void(void*)>& writeBody);  // void* = HINTERNET
  void* session_ = nullptr;
  int totalMs_ = 0;     // 0 = no limit
  size_t maxBody_ = 0;  // 0 = no limit
};

// helpers
std::string UrlEncode(const std::string& s);
std::string FormEncode(const std::vector<std::pair<std::string, std::string>>& fields);

} // namespace wrenclip
