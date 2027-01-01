// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <algorithm>
#include <thread>
#include <vector>

namespace wrenclip {

// Distributes rows 0 … rows-1 over all cores but one (the rest of the program needs compute time too). fn(from, to) per block.
template <class F>
void ParallelRows(int rows, F fn) {
  const unsigned cores = std::max(1u, std::thread::hardware_concurrency());
  const int parts = static_cast<int>(std::min<unsigned>(std::max(1u, cores - 1), static_cast<unsigned>(std::max(1, rows / 16))));
  if (parts <= 1) {
    fn(0, rows);
    return;
  }
  std::vector<std::thread> pool;
  pool.reserve(static_cast<size_t>(parts - 1));
  for (int i = 1; i < parts; ++i) pool.emplace_back([&fn, i, parts, rows] { fn(rows * i / parts, rows * (i + 1) / parts); });
  fn(0, rows / parts);
  for (std::thread& t : pool) t.join();
}

} // namespace wrenclip
