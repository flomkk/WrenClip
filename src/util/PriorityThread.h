// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once
#include <windows.h>

#include <avrt.h>

namespace wrenclip {

// Windows' multimedia scheduling for the current thread, as long as the object lives. A game often uses all cores with raised
// priority. A normal thread then stands still for seconds, and with it everything that waits for its locks or its file.
// Only for short work or work that mostly waits.
class PriorityThread {
 public:
  PriorityThread() {
    SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_HIGHEST);  // in case the service is off
    DWORD index = 0;
    handle_ = AvSetMmThreadCharacteristicsW(L"Capture", &index);
    if (handle_) AvSetMmThreadPriority(handle_, AVRT_PRIORITY_LOW);  // behind the frame clock and the audio
  }
  ~PriorityThread() {
    if (handle_) AvRevertMmThreadCharacteristics(handle_);
    SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_NORMAL);
  }
  PriorityThread(const PriorityThread&) = delete;
  PriorityThread& operator=(const PriorityThread&) = delete;

 private:
  HANDLE handle_ = nullptr;
};

} // namespace wrenclip
