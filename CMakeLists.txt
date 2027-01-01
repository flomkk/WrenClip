cmake_minimum_required(VERSION 3.25)

# The version number is only in the file VERSION (docs/UPDATES.md)
file(STRINGS "${CMAKE_CURRENT_SOURCE_DIR}/VERSION" WRENCLIP_VERSION_FILE LIMIT_COUNT 1)
string(STRIP "${WRENCLIP_VERSION_FILE}" WRENCLIP_VERSION_FILE)
set_property(DIRECTORY APPEND PROPERTY CMAKE_CONFIGURE_DEPENDS "${CMAKE_CURRENT_SOURCE_DIR}/VERSION")

project(WrenClip VERSION ${WRENCLIP_VERSION_FILE} LANGUAGES CXX)

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)

if(NOT MSVC)
  message(FATAL_ERROR "WrenClip only builds with MSVC (Visual Studio 2022).")
endif()

# Dynamic CRT (/MD) to match the triplet x64-windows-static-md (libs linked statically)
set(CMAKE_MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>DLL")

find_package(nlohmann_json CONFIG REQUIRED)
find_package(FFMPEG REQUIRED)

add_executable(wrenclip WIN32
  src/main.cpp
  src/app/App.cpp
  src/app/TrayIcon.cpp
  src/app/Hotkeys.cpp
  src/output/ScreenFreeze.cpp
  src/app/ForegroundTracker.cpp
  src/app/Games.cpp
  src/app/TrayMenuPainter.cpp
  src/app/IconFont.cpp
  src/app/Overlay.cpp
  src/app/Toast.cpp
  src/app/ToastSound.cpp
  src/app/Temperatures.cpp
  src/app/Updates.cpp
  src/app/DiscordPresence.cpp
  src/config/Config.cpp
  src/capture/GpuDevice.cpp
  src/capture/CaptureTarget.cpp
  src/capture/WgcCapture.cpp
  src/capture/ColorConverter.cpp
  src/capture/HdrToneMapper.cpp
  src/audio/AudioApps.cpp
  src/audio/AudioDevices.cpp
  src/audio/AudioPipeline.cpp
  src/audio/AudioProcessor.cpp
  src/audio/WasapiSource.cpp
  src/audio/AudioTrack.cpp
  src/encode/FFmpeg.cpp
  src/encode/EncoderInfo.cpp
  src/encode/VideoEncoder.cpp
  src/output/Muxer.cpp
  src/output/ClipTrimmer.cpp
  src/output/ClipEditor.cpp
  src/output/EditEffects.cpp
  src/output/PictureFx.cpp
  src/output/PictureLayers.cpp
  src/output/SoundLayers.cpp
  src/output/GifImage.cpp
  src/output/FileNamer.cpp
  src/output/FilmStrip.cpp
  src/output/FrameServer.cpp
  src/output/AudioServer.cpp
  src/output/Screenshot.cpp
  src/output/Transcoder.cpp
  src/output/PostProcessor.cpp
  src/output/StorageLimit.cpp
  src/output/StorageKeeper.cpp
  src/pipeline/ReplayBuffer.cpp
  src/upload/CredentialStore.cpp
  src/upload/Http.cpp
  src/upload/GoogleAuth.cpp
  src/upload/YouTubeUploader.cpp
  src/tools/AudioTest.cpp
  src/tools/Commands.cpp
  src/pipeline/CaptureSession.cpp
  src/pipeline/Recorder.cpp
  src/tools/SelfTest.cpp
  src/tools/StorageTest.cpp
  src/tools/DatabaseTest.cpp
  src/tools/GamesTest.cpp
  src/tools/DiscordTest.cpp
  src/tools/HdrTest.cpp
  src/util/Lang.cpp
  src/util/Log.cpp
  src/util/Strings.cpp
  src/util/Version.cpp
  src/util/Paths.cpp
  src/util/Database.cpp
  src/util/DataStore.cpp
  src/util/FileIdentity.cpp
  res/wrenclip.rc
)

# Without this the old icon font would stay in the exe after a change
set_source_files_properties(res/wrenclip.rc PROPERTIES OBJECT_DEPENDS "${CMAKE_CURRENT_SOURCE_DIR}/settings/WrenClipIcons.ttf;${CMAKE_CURRENT_SOURCE_DIR}/settings/Fonts/Onest-Regular.ttf;${CMAKE_CURRENT_SOURCE_DIR}/settings/Fonts/Onest-Bold.ttf;${CMAKE_CURRENT_SOURCE_DIR}/games/games.txt")

# Refresh the build date on every build; the file only changes (and triggers a compile) when the day changes
file(WRITE "${CMAKE_BINARY_DIR}/builddate.cmake" [=[
string(TIMESTAMP today "%Y-%m-%d")
file(CONFIGURE OUTPUT "${OUT}" CONTENT "#pragma once\n#define WRENCLIP_BUILD_DATE \"@today@\"\n" @ONLY)
]=])
add_custom_target(wrenclip-builddate
  COMMAND ${CMAKE_COMMAND} "-DOUT=${CMAKE_BINARY_DIR}/generated/BuildDate.h" -P "${CMAKE_BINARY_DIR}/builddate.cmake"
  BYPRODUCTS "${CMAKE_BINARY_DIR}/generated/BuildDate.h" VERBATIM)
add_dependencies(wrenclip wrenclip-builddate)

target_include_directories(wrenclip PRIVATE src "${CMAKE_BINARY_DIR}/generated" ${FFMPEG_INCLUDE_DIRS})
target_link_directories(wrenclip PRIVATE ${FFMPEG_LIBRARY_DIRS})

target_compile_definitions(wrenclip PRIVATE
  UNICODE _UNICODE
  WIN32_LEAN_AND_MEAN NOMINMAX
  _WIN32_WINNT=0x0A00   # Windows 10
  WRENCLIP_VERSION="${PROJECT_VERSION}"
  WRENCLIP_VERSION_MAJOR=${PROJECT_VERSION_MAJOR}   # for res/wrenclip.rc
  WRENCLIP_VERSION_MINOR=${PROJECT_VERSION_MINOR}
  WRENCLIP_VERSION_PATCH=${PROJECT_VERSION_PATCH}
)

target_compile_options(wrenclip PRIVATE
  /W4 /permissive- /utf-8 /Zc:__cplusplus /MP /EHsc
  $<$<CONFIG:Release>:/O2 /GL /Gy>
)
target_link_options(wrenclip PRIVATE
  /MANIFEST:NO   # the manifest comes from res/wrenclip.rc
  $<$<CONFIG:Release>:/LTCG /OPT:REF /OPT:ICF>
)

target_link_libraries(wrenclip PRIVATE
  nlohmann_json::nlohmann_json
  ${FFMPEG_LIBRARIES}
  # Windows
  d3d11 dxgi dxguid d3dcompiler windowscodecs windowsapp
  avrt mmdevapi dwmapi ole32 shell32 shlwapi user32 gdi32 gdiplus advapi32 comctl32
  mfplat mfuuid mfreadwrite strmiids pdh
  winhttp crypt32 bcrypt ws2_32 secur32 version
  winsqlite3   # SQLite from Windows
)

# The recorder is a process of its own with its own name, in the subfolder "recorder". The main process (src/launcher/main.cpp) starts it.
set_target_properties(wrenclip PROPERTIES OUTPUT_NAME WrenClipEncoder RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/$<CONFIG>/recorder")
add_executable(wrenclip-main WIN32 src/launcher/main.cpp res/main.rc)
set_target_properties(wrenclip-main PROPERTIES OUTPUT_NAME wrenclip RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/$<CONFIG>"
  MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")
target_include_directories(wrenclip-main PRIVATE src)
target_compile_definitions(wrenclip-main PRIVATE UNICODE _UNICODE WIN32_LEAN_AND_MEAN NOMINMAX _WIN32_WINNT=0x0A00
  WRENCLIP_VERSION="${PROJECT_VERSION}" WRENCLIP_VERSION_MAJOR=${PROJECT_VERSION_MAJOR}
  WRENCLIP_VERSION_MINOR=${PROJECT_VERSION_MINOR} WRENCLIP_VERSION_PATCH=${PROJECT_VERSION_PATCH})
target_compile_options(wrenclip-main PRIVATE /W4 /permissive- /utf-8 /Zc:__cplusplus /EHsc $<$<CONFIG:Release>:/O2>)
target_link_options(wrenclip-main PRIVATE /MANIFEST:NO)
target_link_libraries(wrenclip-main PRIVATE user32 shell32 ole32)

# Sensor service for the CPU temperature: standalone program without FFmpeg. Runtime linked in and imports only from
# the Windows folder, because it runs with elevated rights.
add_executable(wrenclip-sensor WIN32 src/sensor/main.cpp res/sensor.rc)
set_target_properties(wrenclip-sensor PROPERTIES MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")
target_include_directories(wrenclip-sensor PRIVATE src)
target_compile_definitions(wrenclip-sensor PRIVATE UNICODE _UNICODE WIN32_LEAN_AND_MEAN NOMINMAX _WIN32_WINNT=0x0A00
  WRENCLIP_VERSION="${PROJECT_VERSION}" WRENCLIP_VERSION_MAJOR=${PROJECT_VERSION_MAJOR}
  WRENCLIP_VERSION_MINOR=${PROJECT_VERSION_MINOR} WRENCLIP_VERSION_PATCH=${PROJECT_VERSION_PATCH})
target_compile_options(wrenclip-sensor PRIVATE /W4 /permissive- /utf-8 /Zc:__cplusplus /EHsc $<$<CONFIG:Release>:/O2>)
target_link_options(wrenclip-sensor PRIVATE /DEPENDENTLOADFLAG:0x800)
target_link_libraries(wrenclip-sensor PRIVATE advapi32 bcrypt crypt32 shell32 ole32 version wintrust)
