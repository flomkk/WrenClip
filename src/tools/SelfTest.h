// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <string>

namespace wrenclip {

// Command line tests (output to the calling console):
//   WrenClipEncoder.exe --test-capture [seconds]
// Returns the process exit code.
int RunCaptureSelfTest(int seconds);

//   WrenClipEncoder.exe --test-record [seconds] [codec] [encoder]
// Records with the saved settings (codec/encoder can be overridden) and
// checks the resulting file.
int RunRecordSelfTest(int seconds, const std::string& codec, const std::string& encoder);

//   WrenClipEncoder.exe --test-replay [bufferseconds] [runtime]
// Fills the Replay buffer, saves a clip and checks it (length ≈ buffer seconds).
int RunReplaySelfTest(int bufferSeconds, int runSeconds);

//   WrenClipEncoder.exe --test-decode <file>
// Decodes all video frames, counts decoder errors, measures brightness/contrast and saves
// the frame from the middle as BMP (for troubleshooting gray/broken videos).
int RunDecodeTest(const std::wstring& file, double snapSec = -1);
// The same with the Windows decoder (Media Foundation), as the Windows players use it.
int RunMfDecodeTest(const std::wstring& file, bool hardware);

//   WrenClipEncoder.exe --test-storage
// Limit storage space: selection, protection and deleting, only with its own files in its own temp folder.
int RunStorageSelfTest();

// Database: creation, takeover of the JSON files, backups, damage, several processes. Only in its own folders under %TEMP%.
int RunDatabaseSelfTest();

//   WrenClipEncoder.exe --test-hdr
// HDR → SDR: synthetic FP16 picture through the shader, read the result back and check it.
int RunHdrTest();

} // namespace wrenclip
