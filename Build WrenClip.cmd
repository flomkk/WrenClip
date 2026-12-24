@echo off
rem Double-click is enough: builds WrenClip completely and then offers to install and start it.
chcp 65001 >nul
title Build WrenClip
setlocal
set "SRC=%~dp0."
set "SCRIPT=%~dp0Build-WrenClip.ps1"
if not exist "%SCRIPT%" set "SCRIPT=%~dp0..\Build-WrenClip.ps1"
if not exist "%SCRIPT%" (
  echo Build-WrenClip.ps1 is missing. It belongs in this folder or in the folder above it.
  pause
  exit /b 1
)

echo Building WrenClip. This takes a few minutes, the very first time 20 to 40.
echo.
powershell -NoProfile -ExecutionPolicy Bypass -File "%SCRIPT%" -SourceDir "%SRC%"
if not "%errorlevel%"=="0" (
  echo.
  echo The build failed. The reason is shown above.
  pause
  exit /b 1
)

echo.
echo Build finished: C:\wrenclip-build\WrenClip-win-x64
echo Installing restarts WrenClip. The current Replay buffer is lost,
echo a running recording is stopped and saved first.
choice /c YN /n /m "Install and start now? [Y/N] "
if errorlevel 2 exit /b 0
powershell -NoProfile -ExecutionPolicy Bypass -File "%SCRIPT%" -InstallOnly
if not "%errorlevel%"=="0" pause
