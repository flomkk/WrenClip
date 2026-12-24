<#
.SYNOPSIS
    Publishes the finished build as a release on GitHub, see docs\UPDATES.md.
.PARAMETER PrepareOnly
    Only puts the files together and checks them, publishes nothing.
.PARAMETER Beta
    Publishes it as a pre-release: only those get it who turned on "Get beta updates".
.PARAMETER Promote
    Turns the published beta of this version into the finished version for everybody. Nothing is built or uploaded again.
#>
param(
    [string]$BuildRoot = 'C:\wrenclip-build',
    [string]$VcpkgCache = "$env:LOCALAPPDATA\vcpkg",
    [string]$NotesFile = '',
    [switch]$PrepareOnly,
    [switch]$Beta,
    [switch]$Promote
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$version = (Get-Content (Join-Path $root 'VERSION') -TotalCount 1).Trim()
$tag = "v$version"

if ($Promote) {
    $repository = ((git -C $root remote get-url origin) -replace '\.git$', '' -split '/')[-2..-1] -join '/'
    if ((gh release view $tag --repo $repository --json isPrerelease --jq .isPrerelease) -ne 'true') { throw "$tag is not a published beta." }
    gh release edit $tag --repo $repository --prerelease=false --latest
    if ($LASTEXITCODE -ne 0) { throw 'The beta could not be released for everybody.' }
    Write-Host "WrenClip $version is now the finished version. Next: node tools/badges.mjs, commit, push." -ForegroundColor Green
    return
}

# 1) Source, build and update description must belong together
if (git -C $root status --porcelain) { throw 'There are changes that are not committed.' }
$setup = Join-Path $BuildRoot "installer\WrenClip-Setup-$version.exe"
$feedFile = Join-Path $BuildRoot 'installer\latest.json'
$zip = Join-Path $BuildRoot 'WrenClip-win-x64.zip'
$feed = Get-Content $feedFile -Raw -Encoding utf8 | ConvertFrom-Json
if ($feed.version -ne $version) { throw "The build is version $($feed.version), the source is $version." }
if ($feed.sha256 -ne (Get-FileHash $setup -Algorithm SHA256).Hash) { throw 'latest.json does not belong to the installer.' }
if ($feed.url -notlike "https://github.com/*/releases/download/$tag/WrenClip-Update.exe") { throw "Wrong address in latest.json: $($feed.url)" }
foreach ($file in git -C $root ls-files) {
    $built = Join-Path "$BuildRoot\src" $file
    if (-not (Test-Path -LiteralPath $built) -or (Get-FileHash -LiteralPath $built).Hash -ne (Get-FileHash -LiteralPath (Join-Path $root $file)).Hash) { throw "Not built from this source: $file" }
}

# 2) Put the files together
$out = Join-Path $BuildRoot "release\$tag"
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
New-Item -ItemType Directory $out | Out-Null
Copy-Item $setup $out
$feed | Add-Member published ([DateTime]::UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'")) -Force  # shown on the updates page
[IO.File]::WriteAllText((Join-Path $out 'latest.json'), ($feed | ConvertTo-Json -Depth 5), (New-Object Text.UTF8Encoding $false))
Copy-Item $setup (Join-Path $out 'WrenClip-Update.exe')  # for the updater, so that updates do not count as downloads (tools\badges.mjs)
Copy-Item $zip (Join-Path $out "WrenClip-$version-win-x64.zip")
git -C $root archive --format=zip "--prefix=WrenClip-$version/" -o (Join-Path $out "WrenClip-$version-Source.zip") HEAD
if ($LASTEXITCODE -ne 0) { throw 'git archive failed.' }

# Source code of the libraries built into the recorder (FFmpeg and x264 are GPL): the archives vcpkg downloaded and its build recipes
$third = Join-Path $BuildRoot 'release\third-party'
if (Test-Path $third) { Remove-Item $third -Recurse -Force }
New-Item -ItemType Directory "$third\ports" -Force | Out-Null
$status = (Get-Content "$BuildRoot\src\vcpkg_installed\vcpkg\status" -Raw) -replace "`r", ''
$archives = [ordered]@{
    'ffmpeg' = 'ffmpeg-ffmpeg-n{0}.tar.gz'; 'x264' = 'videolan-x264-*.tar.gz'; 'svt-av1' = 'AOMediaCodec-SVT-AV1-v{0}.tar.gz'
    'libvpl' = 'intel-libvpl-v{0}.tar.gz'; 'ffnvcodec' = 'FFmpeg-nv-codec-headers-n{0}.tar.gz'; 'nlohmann-json' = 'nlohmann-json-v{0}.tar.gz'; 'amd-amf' = 'AMF-headers-v{0}.tar.gz'
}
foreach ($port in $archives.Keys) {
    if ($status -notmatch "(?m)^Package: $port\n(?:(?!Package:|\n).*\n)*?Version: (\S+)") { throw "Not part of the build: $port" }
    $have = $Matches[1]
    $archive = @(Get-ChildItem "$VcpkgCache\downloads" -Filter ($archives[$port] -f $have))
    if ($archive.Count -ne 1) { throw "Source archive of $port $have not found ($($archive.Count) matches)." }
    Copy-Item $archive[0].FullName $third
    $recipe = if (Test-Path "$root\ports\$port") { "$root\ports\$port" } else {
        Get-ChildItem "$VcpkgCache\registries\git-trees" -Directory | Where-Object {
            $manifest = Join-Path $_.FullName 'vcpkg.json'
            (Test-Path $manifest) -and ($json = Get-Content $manifest -Raw | ConvertFrom-Json).name -eq $port -and
                (@($json.version, $json.'version-semver', $json.'version-string', $json.'version-date') -contains $have)
        } | Select-Object -First 1 -ExpandProperty FullName
    }
    if (-not $recipe) { throw "Build recipe of $port $have not found." }
    Copy-Item $recipe "$third\ports\$port" -Recurse
}
Get-ChildItem "$VcpkgCache\downloads" -Filter 'edrosten-fast-C-src-*.tar.gz' | Copy-Item -Destination $third  # part of SVT-AV1
"Source code of the libraries built into WrenClip $version.`r`nports: how vcpkg builds them, including patches. Options: vcpkg.json in the source of WrenClip." | Set-Content "$third\README.txt" -Encoding ascii
Compress-Archive "$third\*" (Join-Path $out "WrenClip-$version-Third-Party-Source.zip")
Remove-Item $third -Recurse -Force

$sums = Get-ChildItem $out -File | ForEach-Object { '{0}  {1}' -f (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant(), $_.Name }
[IO.File]::WriteAllText((Join-Path $out 'SHA256SUMS.txt'), ($sums -join "`n") + "`n")  # LF, otherwise sha256sum -c fails

# 3) Text of the release page
if (-not $NotesFile) {
    $NotesFile = Join-Path $BuildRoot 'release\notes.md'
    [IO.File]::WriteAllLines($NotesFile, @($feed.notes.en | ForEach-Object { "- $_" }))
}
Get-ChildItem $out | Format-Table Name, Length -AutoSize | Out-Host
if ($PrepareOnly) { Write-Host "Ready in $out, nothing published." -ForegroundColor Yellow; return }

# 4) Publish. GitHub only shows the release once every file is uploaded
$repository = ([uri]$feed.url).AbsolutePath.Split('/')[1..2] -join '/'
$head = git -C $root rev-parse HEAD
if ((gh api "repos/$repository/commits/$head" --jq .sha) -ne $head) { throw 'The source has not been pushed yet.' }
$kind = if ($Beta) { '--prerelease' } else { '--latest' }
$title = "WrenClip $version" + $(if ($Beta) { ' Beta' })
gh release create $tag --repo $repository --target $head $kind --title $title --notes-file $NotesFile (Get-ChildItem $out -File).FullName
if ($LASTEXITCODE -ne 0) { throw 'The release could not be published.' }

# 5) Branch "beta": holds only latest.json, asked by everybody who takes beta updates (kBetaFeed in src\app\Updates.cpp).
#    Put together beside the working folder, so neither its files nor its branch change
$env:GIT_INDEX_FILE = Join-Path $BuildRoot 'release\beta.index'
try {
    if (Test-Path $env:GIT_INDEX_FILE) { Remove-Item $env:GIT_INDEX_FILE }
    $blob = git -C $root hash-object -w --no-filters (Join-Path $out 'latest.json')
    git -C $root update-index --add --cacheinfo "100644,$blob,latest.json"
    $tree = git -C $root write-tree
} finally {
    Remove-Item $env:GIT_INDEX_FILE -ErrorAction SilentlyContinue
    Remove-Item Env:GIT_INDEX_FILE
}
$before = (git -C $root ls-remote origin refs/heads/beta) -split '\s' | Select-Object -First 1
$parent = @()
if ($before) { git -C $root fetch -q origin refs/heads/beta; $parent = '-p', $before }
$commit = git -C $root commit-tree $tree @parent -m "WrenClip $version"
if (-not $commit) { throw 'The branch beta could not be put together.' }
git -C $root push -q origin "${commit}:refs/heads/beta"
if ($LASTEXITCODE -ne 0) { throw 'The release is published, but the branch beta could not be updated.' }
Write-Host "Published: https://github.com/$repository/releases/tag/$tag" -ForegroundColor Green
