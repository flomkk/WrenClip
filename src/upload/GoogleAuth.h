// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <chrono>
#include <stdexcept>
#include <string>

#include "upload/Http.h"

namespace wrenclip {

// Sign-in has to happen (again): no/expired/revoked refresh token, wrong secret.
class AuthError : public std::runtime_error {
 public:
  using std::runtime_error::runtime_error;
};

// OAuth 2.0 for desktop apps (Google "installed app" flow):
//  - the browser opens the Google sign-in, redirect to http://127.0.0.1:<random port>
//  - PKCE (S256) protects the code against interception
//  - the refresh token ends up in the Windows Credential Manager; access tokens only in RAM
class GoogleAuth {
 public:
  static constexpr char kScope[] = "https://www.googleapis.com/auth/youtube.upload";

  explicit GoogleAuth(std::string clientId) : clientId_(std::move(clientId)) {}

  // Interactive sign-in (blocks for up to 5 minutes). Throws on errors.
  void Login(Http& http);
  // Signs out: revoke the token at Google and delete it locally.
  static void Logout(Http& http);
  static bool IsConnected();

  // Valid access token (renews it if needed). Throws AuthError / NetworkError.
  std::string AccessToken(Http& http);
  void Invalidate() { access_.clear(); }

 private:
  std::string ClientSecret() const;

  std::string clientId_;
  std::string access_;
  std::chrono::steady_clock::time_point expires_{};
};

} // namespace wrenclip
