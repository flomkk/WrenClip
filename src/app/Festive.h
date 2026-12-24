// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <windows.h>

#include <atomic>

// Festive decoration of the notifications around the turn of the year (general.festive, general.festiveMotion). Only the
// notifications: neither the overlay nor the game picture changes. Same dates as in the window (settings/Festive.cs).
namespace wrenclip::festive {

enum class Season { None, Christmas, NewYear };

inline std::atomic<bool> g_on{false}, g_moves{false};

inline void Set(bool on, bool moves) {
  g_on.store(on, std::memory_order_relaxed);
  g_moves.store(moves, std::memory_order_relaxed);
}

constexpr Season ByDate(int month, int day) {
  if (month == 12) return day <= 26 ? Season::Christmas : Season::NewYear;
  return month == 1 && day == 1 ? Season::NewYear : Season::None;
}

inline Season Now() {
  if (!g_on.load(std::memory_order_relaxed)) return Season::None;
  SYSTEMTIME t;
  GetLocalTime(&t);
  return ByDate(t.wMonth, t.wDay);
}

inline bool Moves() { return g_moves.load(std::memory_order_relaxed); }

} // namespace wrenclip::festive
