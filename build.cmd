@echo off
rem Builds WrenClip (core + user interface). Usage: build.cmd [release^|debug]
setlocal
set CONFIG=%1
if "%CONFIG%"=="" set CONFIG=release
for /f "usebackq tokens=*" %%i in (`"%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe" -latest -property installationPath`) do set VSDIR=%%i
call "%VSDIR%\VC\Auxiliary\Build\vcvars64.bat" >nul || exit /b 1
if "%VCPKG_ROOT%"=="" set VCPKG_ROOT=%VSDIR%\VC\vcpkg
cd /d "%~dp0"

rem 1) Core (C++) - the first time vcpkg builds FFmpeg (20-40 min)
if not exist build\CMakeCache.txt (
  cmake --preset x64 || exit /b 1
)
cmake --build --preset %CONFIG% || exit /b 1

rem 1b) Compile the pixel shader of the color preview (settings\ColorGrade.hlsl) again if fxc.exe (Windows SDK) is there; otherwise the existing .ps stays
set "WINSDK=%ProgramFiles(x86)%\Windows Kits\10\bin"
set FXC=
for /f "usebackq delims=" %%f in (`dir /b /s "%WINSDK%\fxc.exe" 2^>nul ^| findstr /i "\\x64\\"`) do set "FXC=%%f"
if defined FXC (
  "%FXC%" /nologo /T ps_2_0 /E main /O3 /Fo settings\ColorGrade.ps settings\ColorGrade.hlsl || exit /b 1
  echo ColorGrade.ps compiled again
) else (
  echo Note: fxc.exe not found - using the existing settings\ColorGrade.ps
)

rem 2) User interface (.NET 9) in the subfolder "settings"; it is also called wrenclip.exe
if /i "%CONFIG%"=="debug" (set OUTDIR=build\Debug) else (set OUTDIR=build\Release)
where dotnet >nul 2>nul || (echo dotnet not found - skipping the user interface & exit /b 0)
dotnet publish settings\WrenClipSettings.csproj -c Release -r win-x64 --self-contained false ^
  -p:PublishSingleFile=true -o %OUTDIR%\settings --nologo -v quiet || exit /b 1
echo.
echo Done: %OUTDIR%\wrenclip.exe
endlocal
