// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <string>

namespace wrenclip {

// Helper commands for the settings GUI (own short-lived processes, no tray):
//   WrenClipEncoder.exe --youtube-login    browser sign-in, stores the refresh token in the Credential Manager
//   WrenClipEncoder.exe --youtube-logout   revoke and delete the token
//   WrenClipEncoder.exe --list-devices     JSON on stdout: monitors, windows, audio devices, programs with audio, encoders, YouTube status
//   WrenClipEncoder.exe --trim <in> <out> <start> <end>
//                                  cuts [start, end] (seconds, dot as decimal separator) without re-encoding
//                                  from <in> into the new file <out>; JSON on stdout: {"ok":true,...} / {"ok":false,"error":...}
//   WrenClipEncoder.exe --filmstrip <in> <out.bmp> <count> <width> <height> [<early.bmp>]   (reports "EARLY" once early.bmp is there)
//                                  thumbnail strip for the editor's timeline (BMP); JSON on stdout
//   WrenClipEncoder.exe --scrub <in> <width> <height>
//                                  single frames while dragging on the timeline (protocol see output/FrameServer.h)
//   WrenClipEncoder.exe --storage-preview <folder> <GB>
//                                  limit storage space: what would be deleted right away when turning it on (deletes nothing); JSON on stdout:
//                                  {"ok":true,"used":Bytes,"count":n,"bytes":Bytes,"adopt":n,"adoptBytes":Bytes,"reachable":bool}
//   WrenClipEncoder.exe --storage-adopt <folder>
//                                  registers existing clips in the database (deletes nothing); {"ok":true,"adopt":n}
int RunStoragePreview(const std::wstring& folder, int gigabytes);
int RunStorageAdopt(const std::wstring& folder);
int RunYouTubeLogin();
int RunYouTubeLogout();
int RunListDevices();
//   WrenClipEncoder.exe --default-config   default settings as JSON
int RunDefaultConfig();
//   WrenClipEncoder.exe --test-config      checks PipelineKey, reading of faulty values and file names (one line per case)
int RunConfigSelfTest();
//   WrenClipEncoder.exe --test-audio       checks the audio processing with synthetic samples (without devices)
int RunAudioSelfTest();
//   WrenClipEncoder.exe --audio-test <audio.json> <out.wav> <seconds>
//                                  records with the same processing as the recording and writes the first track
//                                  (mix or lowest number) as WAV 48 kHz stereo 16 bit. Errors: text on stderr
int RunAudioTest(const std::wstring& configFile, const std::wstring& wavFile, int seconds);
int RunTrim(const std::wstring& inFile, const std::wstring& outFile, double startSec, double endSec);
// Edit program: spec = JSON file with segments, audio and video (see settings/EditProject.cs). Outputs lines "P 0.42" as
// progress and finally the result as JSON.
int RunEdit(const std::wstring& inFile, const std::wstring& outFile, const std::wstring& specFile);
// A picture of the edit view with all picture effects as BMP (preview): --edit-still <in> <out.bmp> <spec.json> <seconds> <maxWidth>
int RunEditStill(const std::wstring& inFile, const std::wstring& outFile, const std::wstring& specFile, double sequenceSec, int maxWidth);
// peak values of the audio tracks and key data of the video as JSON
int RunWaveform(const std::wstring& inFile, int buckets);
int RunFilmStrip(const std::wstring& inFile, const std::wstring& outFile, int count, int thumbWidth, int thumbHeight, const std::wstring& earlyFile);
// runs until the end of stdin; stdout carries only picture data, errors go to stderr
int RunScrub(const std::wstring& inFile, int width, int height);
int RunEditAudio(const std::wstring& inFile);  // --edit-audio <file>: all audio tracks for the editor (protocol see output/AudioServer.h)

} // namespace wrenclip
