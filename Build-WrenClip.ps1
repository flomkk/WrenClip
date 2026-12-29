<#
.SYNOPSIS
    Builds WrenClip (C++ core + WPF user interface) and creates a ready-to-run package.

.DESCRIPTION
    Automates the steps described in the README:
      1. Check the requirements (Visual Studio 2022 with the C++ workload, .NET 9 SDK, Git)
      2. Copy the source to a folder OUTSIDE the user profile
         (otherwise local paths including the user name end up in the exe)
      3. Load the MSVC environment (vcvars64.bat), build the core with CMake/vcpkg
      4. Publish the user interface with its own .NET (self-contained) to .\settings
      5. Put the VC++ runtime DLLs next to wrenclip.exe and create a ZIP
      6. Optional: "install" to %LOCALAPPDATA%\Programs\WrenClip + Start menu shortcut

.PARAMETER SourceDir
    Folder with the source (contains CMakeLists.txt). Default: the folder of this script.

.PARAMETER BuildRoot
    Work folder for the build. Default: C:\wrenclip-build.

.PARAMETER Install
    Also copies the finished package to %LOCALAPPDATA%\Programs\WrenClip and creates a Start menu shortcut.
    A running WrenClip is closed cleanly for this and started again afterwards.

.PARAMETER InstallOnly
    Installs the last built package without building again.

.EXAMPLE
    .\Build-WrenClip.ps1 -Install
#>
[CmdletBinding()]
param(
    [string]$SourceDir = $PSScriptRoot,
    [string]$BuildRoot = 'C:\wrenclip-build',
    [switch]$Install,
    [switch]$InstallOnly
)

# Stop at every unhandled error instead of continuing in a broken state.
$ErrorActionPreference = 'Stop'

# ---------------------------------------------------------------------------
# Helper: run an external program and check its exit code.
# PowerShell does NOT throw for native programs by itself, so $LASTEXITCODE has to be checked.
# ---------------------------------------------------------------------------
function Invoke-Native {
    param([string]$Description, [scriptblock]$Command)
    Write-Host "==> $Description" -ForegroundColor Cyan
    & $Command
    if ($LASTEXITCODE -ne 0) {
        throw "Step failed: $Description (exit code $LASTEXITCODE)"
    }
}

$pkg = Join-Path $BuildRoot 'WrenClip-win-x64'
if (-not $InstallOnly) {

# ---------------------------------------------------------------------------
# 1) Check the requirements
# ---------------------------------------------------------------------------
if (-not (Test-Path (Join-Path $SourceDir 'CMakeLists.txt'))) {
    throw "No CMakeLists.txt found in '$SourceDir'. Please pass -SourceDir."
}

# vswhere is part of every VS 2022 installation and returns the installation path.
# It is asked for the C++ workload (VC.Tools) explicitly, not just for any VS.
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if (-not (Test-Path $vswhere)) {
    throw ('Neither Visual Studio 2022 nor the Build Tools were found (vswhere.exe is missing). ' +
           'To install them without the IDE (as administrator): winget install Microsoft.VisualStudio.2022.BuildTools --override ' +
           '"--quiet --wait --add Microsoft.VisualStudio.Workload.VCTools --includeRecommended"')
}
$vsDir = & $vswhere -latest -products * `
    -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 `
    -property installationPath
if (-not $vsDir) {
    throw ('No C++ build tools found. To install them without the IDE (as administrator): ' +
           'winget install Microsoft.VisualStudio.2022.BuildTools --override ' +
           '"--quiet --wait --add Microsoft.VisualStudio.Workload.VCTools --includeRecommended"')
}

# vcpkg needs Git to load ports and sources.
if (-not (Get-Command git -ErrorAction SilentlyContinue)) {
    throw 'Git was not found. Please install it: https://git-scm.com/download/win'
}

# The WPF user interface needs the .NET 9 SDK.
$hasDotnet = [bool](Get-Command dotnet -ErrorAction SilentlyContinue)
$hasNet9   = $hasDotnet -and ((& dotnet --list-sdks) -match '^9\.')
if (-not $hasNet9) {
    throw 'The .NET 9 SDK was not found. Please install it: https://dotnet.microsoft.com/download/dotnet/9.0'
}

# ---------------------------------------------------------------------------
# 2) Copy the source to a path outside the user profile
# ---------------------------------------------------------------------------
$src = Join-Path $BuildRoot 'src'
if (Test-Path $src) { Remove-Item $src -Recurse -Force }   # clean state, no old artifacts
New-Item -ItemType Directory -Path $src -Force | Out-Null
# Without build leftovers: a foreign CMakeCache.txt would make CMake abort
Get-ChildItem -LiteralPath $SourceDir -Force | Where-Object { $_.Name -notin 'build', 'out', '.vs', '.git', 'vcpkg_installed' } |
    Copy-Item -Destination $src -Recurse -Force
foreach ($rest in 'settings\bin', 'settings\obj') {
    if (Test-Path (Join-Path $src $rest)) { Remove-Item (Join-Path $src $rest) -Recurse -Force }
}

# ---------------------------------------------------------------------------
# 3) Take over the MSVC environment into the running PowerShell session
#    vcvars64.bat sets PATH, INCLUDE, LIB etc. in a cmd session; the resulting
#    variables are read with "set" and copied to $env:.
# ---------------------------------------------------------------------------
$vcvars = Join-Path $vsDir 'VC\Auxiliary\Build\vcvars64.bat'
Write-Host '==> Loading the MSVC environment (vcvars64)' -ForegroundColor Cyan
cmd /c "`"$vcvars`" >nul && set" | ForEach-Object {
    # Only lines of the form NAME=VALUE
    if ($_ -match '^(?<name>[^=]+)=(?<value>.*)$') {
        Set-Item -Path "env:$($Matches['name'])" -Value $Matches['value']
    }
}

# vcpkg: use the copy bundled with Visual Studio unless VCPKG_ROOT is set.
#   The plain "Build Tools" usually do NOT contain vcpkg. In that case vcpkg is cloned
#   from GitHub to <BuildRoot>\vcpkg (full clone, because manifest mode with
#   "builtin-baseline" reads the Git history) and bootstrapped once.
if (-not $env:VCPKG_ROOT) {
    $bundledVcpkg = Join-Path $vsDir 'VC\vcpkg'
    $ownVcpkg     = Join-Path $BuildRoot 'vcpkg'
    $hasBundled   = Test-Path (Join-Path $bundledVcpkg 'scripts\buildsystems\vcpkg.cmake')
    $hasOwn       = Test-Path (Join-Path $ownVcpkg 'vcpkg.exe')

    if ($hasBundled) {
        $env:VCPKG_ROOT = $bundledVcpkg
    }
    else {
        if (-not $hasOwn) {
            Invoke-Native 'Clone vcpkg from GitHub' {
                git clone https://github.com/microsoft/vcpkg.git $ownVcpkg
            }
            Invoke-Native 'Bootstrap vcpkg (without telemetry)' {
                & (Join-Path $ownVcpkg 'bootstrap-vcpkg.bat') -disableMetrics
            }
        }
        $env:VCPKG_ROOT = $ownVcpkg
    }
}
Write-Host "==> VCPKG_ROOT = $env:VCPKG_ROOT" -ForegroundColor DarkGray

# ---------------------------------------------------------------------------
# 4) Build the C++ core (first run: vcpkg builds FFmpeg, about 20-40 minutes)
# ---------------------------------------------------------------------------
Push-Location $src
try {
    Invoke-Native 'Configure CMake (vcpkg dependencies, FFmpeg)' { cmake --preset x64 }
    Invoke-Native 'Build the WrenClip core (Release)'            { cmake --build --preset release }

    $coreExe = Join-Path $src 'build\Release\wrenclip.exe'
    if (-not (Test-Path $coreExe)) { throw "wrenclip.exe was not created: $coreExe" }

    # -----------------------------------------------------------------------
    # 5) Assemble the package folder
    # -----------------------------------------------------------------------
    if (Test-Path $pkg) { Remove-Item $pkg -Recurse -Force }
    New-Item -ItemType Directory -Path $pkg -Force | Out-Null
    Copy-Item $coreExe -Destination $pkg
    # The recorder sits in a subfolder next to it, under its own name (see src\launcher\main.cpp)
    $recorderDir = Join-Path $pkg 'recorder'
    New-Item -ItemType Directory -Path $recorderDir -Force | Out-Null
    Copy-Item (Join-Path $src 'build\Release\recorder\WrenClipEncoder.exe') -Destination $recorderDir

    # Sensor service (CPU temperature) with PawnIO; it is only set up on request from the settings
    $sensorDir = Join-Path $pkg 'sensor'
    New-Item -ItemType Directory -Path $sensorDir -Force | Out-Null
    Copy-Item (Join-Path $src 'sensor\*'), (Join-Path $src 'build\Release\wrenclip-sensor.exe') -Destination $sensorDir

    # License texts of the libraries used, available from "About WrenClip"
    Copy-Item (Join-Path $src 'licenses') -Destination $pkg -Recurse
    Copy-Item (Join-Path $src 'LICENSE') -Destination (Join-Path $pkg 'licenses\WrenClip.txt')
    Copy-Item (Join-Path $src 'ADDITIONAL-TERMS.md') -Destination (Join-Path $pkg 'licenses\WrenClip additional terms.txt')

    # User interface: self-contained, as normal files (no single file),
    # as recommended in the README (fewer false alarms from virus scanners).
    Invoke-Native 'Publish the user interface (self-contained)' {
        dotnet publish settings\WrenClipSettings.csproj -c Release -r win-x64 `
            --self-contained true -p:DebugType=none -o (Join-Path $pkg 'settings')
    }

    # Put the VC++ runtime next to the exe, so no redistributable has to be installed.
    $crtRoot = Join-Path $vsDir 'VC\Redist\MSVC'
    $crtDir  = Get-ChildItem $crtRoot -Directory |
               Where-Object { $_.Name -match '^\d' } |
               Sort-Object { [version]$_.Name } -Descending |   # at least as new as the compiler
               ForEach-Object { Get-ChildItem (Join-Path $_.FullName 'x64') -Directory -Filter 'Microsoft.VC*.CRT' -ErrorAction SilentlyContinue } |
               ForEach-Object { $_.FullName } |
               Select-Object -First 1
    if (-not $crtDir) { throw 'VC++ runtime (Microsoft.VC*.CRT) not found.' }
    foreach ($dll in 'msvcp140.dll', 'vcruntime140.dll', 'vcruntime140_1.dll') {
        Copy-Item (Join-Path $crtDir $dll) -Destination $recorderDir
    }

    # Create the ZIP (keeps the folder structure, which the user interface needs)
    $zip = Join-Path $BuildRoot 'WrenClip-win-x64.zip'
    if (Test-Path $zip) { Remove-Item $zip -Force }
    Compress-Archive -Path (Join-Path $pkg '*') -DestinationPath $zip
    Write-Host "Package created: $zip" -ForegroundColor Green
}
finally {
    Pop-Location
}

# ---------------------------------------------------------------------------
# Build the installer if Inno Setup is present (portable in <BuildRoot>\inno, https://jrsoftware.org/isdl.php).
# The secret key is not part of the source; without it the installer is built without an update description.
# ---------------------------------------------------------------------------
if (Test-Path (Join-Path $BuildRoot 'inno\ISCC.exe')) {
    # Kept outside the repository, one folder above it
    $keyFile = Join-Path (Split-Path $PSScriptRoot) 'Update-Schlüssel (geheim)\update-key.txt'
    if (-not (Test-Path $keyFile)) { $keyFile = Join-Path $PSScriptRoot 'Update-Schlüssel (geheim)\update-key.txt' }
    if (-not (Test-Path $keyFile)) { $keyFile = '' }
    Write-Host '==> Build the installer' -ForegroundColor Cyan
    & (Join-Path $src 'installer\Build-Installer.ps1') -Package $pkg -OutDir (Join-Path $BuildRoot 'installer') -Inno (Join-Path $BuildRoot 'inno') -KeyFile $keyFile
}
else { Write-Host 'No installer built: Inno Setup is missing.' -ForegroundColor Yellow }

}  # end of: if (-not $InstallOnly)

# ---------------------------------------------------------------------------
# 6) Optional: "installation" (portable copy + Start menu shortcut)
# ---------------------------------------------------------------------------
if ($Install -or $InstallOnly) {
    if (-not (Test-Path (Join-Path $pkg 'wrenclip.exe')) -or -not (Test-Path (Join-Path $pkg 'settings\wrenclip.exe'))) { throw "No finished package found: $pkg" }
    # Preferably with the installer: only then is WrenClip listed in the Windows settings and can be removed there
    $setup = Get-ChildItem (Join-Path $BuildRoot 'installer') -Filter 'WrenClip-Setup-*.exe' -ErrorAction SilentlyContinue | Sort-Object LastWriteTime | Select-Object -Last 1 -ExpandProperty FullName
    if ($setup -and (Get-Item $setup).LastWriteTime -ge (Get-Item (Join-Path $pkg 'wrenclip.exe')).LastWriteTime) {
        Write-Host '==> Installing' -ForegroundColor Cyan
        Start-Process $setup -ArgumentList '--update' -Wait
        return
    }
    $target = Join-Path $env:LOCALAPPDATA 'Programs\WrenClip'
    # A running instance blocks overwriting. It is asked to close (not killed),
    # so that a running recording and a clip being saved are still written completely.
    Add-Type -Namespace WrenClipBuild -Name Native -MemberDefinition @"
[DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindowW(string className, string title);
[DllImport("user32.dll")] public static extern bool PostMessageW(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
"@
    Write-Host "==> Closing WrenClip" -ForegroundColor Cyan
    $core = [WrenClipBuild.Native]::FindWindowW("WrenClipCoreWindow", [NullString]::Value)
    if ($core -ne [IntPtr]::Zero) { [void][WrenClipBuild.Native]::PostMessageW($core, 0x10, [IntPtr]::Zero, [IntPtr]::Zero) }
    for ($i = 0; $i -lt 120 -and (Get-Process wrenclip, WrenClipEncoder, wrenclip-settings -ErrorAction SilentlyContinue); $i++) {
        # Repeated, because the topmost window of the user interface may be the debug window
        if ($i % 4 -eq 0) { Get-Process wrenclip, WrenClipEncoder, wrenclip-settings -ErrorAction SilentlyContinue | Where-Object { $_.Path -like '*\settings\*' } | ForEach-Object { [void]$_.CloseMainWindow() } }
        Start-Sleep -Milliseconds 500
    }
    if (Get-Process wrenclip, WrenClipEncoder, wrenclip-settings -ErrorAction SilentlyContinue) {
        throw "WrenClip is still running. Please exit it from the tray icon and try again."
    }
    New-Item -ItemType Directory -Path $target -Force | Out-Null
    Copy-Item (Join-Path $pkg '*') -Destination $target -Recurse -Force

    # Start menu shortcut (current user only, no administrator rights needed)
    $lnkPath = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\WrenClip.lnk'
    $shell   = New-Object -ComObject WScript.Shell
    $lnk     = $shell.CreateShortcut($lnkPath)
    $lnk.TargetPath       = Join-Path $target 'wrenclip.exe'
    $lnk.WorkingDirectory = $target
    $lnk.Save()
    Write-Host "Installed to: $target (Start menu entry 'WrenClip')" -ForegroundColor Green
    Start-Process (Join-Path $target 'wrenclip.exe')
}
