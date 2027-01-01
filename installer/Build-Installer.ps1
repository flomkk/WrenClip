<#
.SYNOPSIS
    Builds the installer WrenClip-Setup-<version>.exe and the signed update description from the finished package (Build-WrenClip.ps1).
.PARAMETER Package
    Folder with the finished package.
.PARAMETER Inno
    Folder with Inno Setup 7 (ISCC.exe), https://jrsoftware.org/isdl.php
.PARAMETER KeyFile
    Secret key for updates (PKCS#8, Base64). Without it only the installer is built.
.PARAMETER Url
    Address where the installer will be available. Written to latest.json.
#>
param(
    [string]$Package = 'C:\wrenclip-build\WrenClip-win-x64',
    [string]$OutDir = 'C:\wrenclip-build\installer',
    [string]$Inno = 'C:\wrenclip-build\inno',
    [string]$KeyFile = '',
    # Where the installer and the release page will be, default: the release of this version on GitHub.
    # The address of the update description itself is in src\app\Updates.cpp (kAppFeed)
    [string]$Repository = 'https://github.com/flomkk/WrenClip',
    [string]$Url = '',
    [string]$Version = '',
    # Test version: its own name, its own folder, closes nothing
    [switch]$Test
)
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
if (-not $Version) { $Version = (Get-Content (Join-Path $here '..\VERSION') -TotalCount 1).Trim() }
if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "Invalid version: $Version" }
if (-not (Test-Path (Join-Path $Package 'settings\wrenclip.exe'))) { throw "No finished package: $Package" }
$iscc = Join-Path $Inno 'ISCC.exe'
if (-not (Test-Path $iscc)) { throw "Inno Setup is missing: $iscc" }
New-Item -ItemType Directory -Path $OutDir -Force | Out-Null

$name = if ($Test) { 'WrenClip Test' } else { 'WrenClip' }
$id = 'A2D4F0C1-7E35-4B8A-93C6-5F1E0B7D284' + $(if ($Test) { '2' } else { '1' })
$bytes = (Get-ChildItem $Package -Recurse -File | Measure-Object Length -Sum).Sum
$info = Join-Path $OutDir 'Build.cs'
"namespace WrenClip.Setup { internal static class Build { public const string Version = `"$Version`"; public const string Name = `"$name`"; public const string Id = `"$id`"; public static readonly bool Test = $($Test.ToString().ToLower()); public const long InstalledBytes = ${bytes}L; } }" |
    Set-Content $info -Encoding utf8

# Windows for the .NET Framework that is part of Windows
$sdk = (& dotnet --list-sdks | Select-Object -Last 1) -replace '^(\S+) \[(.+)\]$', '$2\$1'
$fx = Join-Path $env:windir 'Microsoft.NET\Framework64\v4.0.30319'
$refs = 'mscorlib', 'System', 'System.Core', 'System.Xaml', 'System.Xml', 'WPF\WindowsBase', 'WPF\PresentationCore', 'WPF\PresentationFramework', 'WPF\UIAutomationTypes', 'WPF\UIAutomationProvider', 'System.Management' |
    ForEach-Object { '/r:' + (Join-Path $fx "$_.dll") }
# WrenClip's font as WPF resources: WPF looks for them under <assembly name>.g.resources
function Write-Fonts([string]$Assembly) {
    $file = Join-Path $OutDir "$Assembly.g.resources"
    $writer = New-Object Resources.ResourceWriter $file
    foreach ($weight in 'Regular', 'Medium', 'SemiBold', 'Bold') {
        $bytes = [IO.File]::ReadAllBytes((Join-Path $here "..\settings\Fonts\Onest-$weight.ttf"))
        $writer.AddResource("fonts/onest-$($weight.ToLowerInvariant()).ttf", [IO.Stream](New-Object IO.MemoryStream (, $bytes)))
    }
    $writer.Close()
    return $file
}
function Build-Window([string]$Source, [string]$Out, [string[]]$More) {
    $fonts = Write-Fonts ([IO.Path]::GetFileNameWithoutExtension($Out))
    & dotnet (Join-Path $sdk 'Roslyn\bincore\csc.dll') /noconfig /nostdlib+ /nologo /target:winexe /platform:x64 /optimize+ /langversion:latest /warnaserror+ /nowarn:CS8019 /deterministic+ `
        "/pathmap:$here=installer" "/out:$Out" "/win32manifest:$(Join-Path $here 'setup.manifest')" "/win32icon:$(Join-Path $here 'setup.ico')" `
        "/resource:$(Join-Path $here 'Setup.xaml'),Setup.xaml" "/resource:$fonts,$([IO.Path]::GetFileName($fonts))" $More $refs (Join-Path $here 'Wizard.cs') (Join-Path $here 'Log.cs') (Join-Path $here 'Backup.cs') (Join-Path $here $Source) $info
    if ($LASTEXITCODE -ne 0) { throw "$Source could not be built." }
    Remove-Item $fonts
}

# 1) Uninstaller, installed along with WrenClip
$uninstall = Join-Path $OutDir 'WrenClip-Uninstall.exe'
Build-Window 'Uninstall.cs' $uninstall @()

# 2) Invisible part: files, shortcuts, uninstallation
$define = if ($Test) { '/DTest' } else { '/DRelease' }
& $iscc /Qp $define "/DAppVersion=$Version" "/DPackage=$Package" "/DOutDir=$OutDir" (Join-Path $here 'WrenClip.iss')
if ($LASTEXITCODE -ne 0) { throw 'Inno Setup failed.' }
$payload = Join-Path $OutDir 'payload.exe'

# 3) Installer with the invisible part embedded
$setup = Join-Path $OutDir "WrenClip-Setup-$Version.exe"
Get-ChildItem $OutDir -Filter 'WrenClip-Setup*.exe' | Remove-Item  # only the newest one stays here
Build-Window 'Setup.cs' $setup @("/resource:$payload,payload.exe")
Remove-Item $payload, $info, $uninstall

# 4) Update description, see docs\UPDATES.md
if ($KeyFile) {
    $size = (Get-Item $setup).Length
    $sha = (Get-FileHash $setup -Algorithm SHA256).Hash.ToLowerInvariant()
    $key = [Security.Cryptography.CngKey]::Import([Convert]::FromBase64String((Get-Content $KeyFile -Raw).Trim()), [Security.Cryptography.CngKeyBlobFormat]::Pkcs8PrivateBlob)
    $signer = New-Object Security.Cryptography.ECDsaCng $key
    $signature = $signer.SignData([Text.Encoding]::UTF8.GetBytes("WrenClip`n$Version`n$size`n$sha"), [Security.Cryptography.HashAlgorithmName]::SHA256)
    $notesFile = Join-Path $here '..\CHANGES.json'
    $notes = if (Test-Path $notesFile) { Get-Content $notesFile -Raw -Encoding utf8 | ConvertFrom-Json } else { @{ de = @(); en = @() } }
    if (-not $Url) { $Url = "$Repository/releases/download/v$Version/WrenClip-Update.exe" }  # same file as the setup, see Publish-Release.ps1
    # Newest version that closes a security hole (file SECURITY_UPDATE, empty = none). Gets through even while updates are paused
    $securityFile = Join-Path $here '..\SECURITY_UPDATE'
    $security = if (Test-Path $securityFile) { "$(Get-Content $securityFile -TotalCount 1)".Trim() } else { '' }
    if ($security -and ($security -notmatch '^\d+\.\d+\.\d+$' -or [version]$security -gt [version]$Version)) { throw "Invalid value in SECURITY_UPDATE: $security" }
    $json = [ordered]@{ version = $Version; security = $security; url = $Url; size = $size; sha256 = $sha; signature = [Convert]::ToBase64String($signature); notes = $notes; page = "$Repository/releases/tag/v$Version" } | ConvertTo-Json -Depth 5
    [IO.File]::WriteAllText((Join-Path $OutDir 'latest.json'), $json, (New-Object Text.UTF8Encoding $false))
}
Write-Host "Installer created: $setup ($([math]::Round((Get-Item $setup).Length / 1MB)) MB)" -ForegroundColor Green
