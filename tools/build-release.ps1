# Builds the LiveAI release packages into dist\:
#   LiveAI-v<ver>-setup.exe   full installer (Inno Setup)
#   LiveAI-v<ver>-update.7z   only the files that changed since the previous release (needs -BaseManifest)
#   LiveAI-v<ver>-full.7z     the whole app; the updater's fallback and a portable copy
#   LiveAI-v<ver>-files.json  file list with hashes; the next release diffs against it
#   SHA256SUMS.txt
# Usage:  powershell -ExecutionPolicy Bypass -File tools\build-release.ps1 [-Version 1.2.3]
#           [-BaseManifest prev-files.json] [-SkipSetup] [-SkipTests]
param(
    [string]$Version,
    # app-files.json of the previous release (its LiveAI-v<prev>-files.json asset).
    # Without it there is nothing to diff against, so no update package is built.
    [string]$BaseManifest,
    [string]$OutputDir,
    [switch]$SkipSetup,
    [switch]$SkipTests
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
if (-not $OutputDir) { $OutputDir = Join-Path $repo 'dist' }

if (-not $Version) {
    [xml]$props = Get-Content -Raw -Encoding UTF8 (Join-Path $repo 'Directory.Build.props')
    $Version = @($props.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ })[0]
}
$Version = $Version.Trim().TrimStart('v', 'V')
if ($Version -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$') {
    throw "Invalid version '$Version'. Expected X.Y.Z or X.Y.Z-suffix."
}
$tag = "v$Version"
Write-Host "Building LiveAI $tag" -ForegroundColor Cyan

function Invoke-Checked([string]$exe, [string[]]$arguments) {
    & $exe @arguments
    if ($LASTEXITCODE -ne 0) { throw "$exe $($arguments -join ' ') failed with exit code $LASTEXITCODE" }
}

$publishDir = Join-Path $OutputDir 'publish'
if (Test-Path $OutputDir) { Remove-Item -Recurse -Force $OutputDir }
New-Item -ItemType Directory -Force $publishDir | Out-Null

if (-not $SkipTests) {
    Invoke-Checked 'dotnet' @('test', (Join-Path $repo 'tests\LiveAI.Tests\LiveAI.Tests.csproj'), '-c', 'Release', '-nologo', '-v', 'minimal')
}

# Self-contained, so a new install needs no .NET runtime; win-x64 keeps only the native libraries of
# sherpa-onnx and Skia that Windows uses. ReadyToRun precompiles the app and Avalonia, so the first
# window does not wait for the JIT.
Invoke-Checked 'dotnet' @('publish', (Join-Path $repo 'src\LiveAI.App\LiveAI.App.csproj'),
    '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true', "-p:Version=$Version",
    '-p:PublishReadyToRun=true', '-p:DebugType=none', '-o', $publishDir, '-nologo', '-v', 'minimal')

# SkiaSharp and HarfBuzzSharp ship ~170 MB of native .pdb files that a user never needs.
Get-ChildItem -Path $publishDir -Recurse -File -Filter '*.pdb' | Remove-Item -Force

Copy-Item (Join-Path $repo 'CHANGELOG.md') $publishDir

# This version's file list. The installed copy of it tells the updater which files a newer version
# dropped, and which ones it can leave alone because their hash already matches.
$files = Get-ChildItem -Path $publishDir -Recurse -File | Sort-Object FullName | ForEach-Object {
    [ordered]@{
        path   = $_.FullName.Substring($publishDir.Length + 1).Replace('\', '/')
        size   = $_.Length
        sha256 = (Get-FileHash -Algorithm SHA256 $_.FullName).Hash.ToLowerInvariant()
    }
}
$manifest = [ordered]@{ version = $Version; files = @($files) }
$utf8 = New-Object System.Text.UTF8Encoding $false
[System.IO.File]::WriteAllText((Join-Path $publishDir 'app-files.json'), ($manifest | ConvertTo-Json -Depth 4), $utf8)

# The same list is a release asset, so the next release can diff against it without unpacking anything.
Copy-Item (Join-Path $publishDir 'app-files.json') (Join-Path $OutputDir "LiveAI-$tag-files.json")

$sevenZip = (Get-Command '7z.exe' -ErrorAction SilentlyContinue).Source
if (-not $sevenZip) {
    $sevenZip = @("$env:ProgramFiles\7-Zip\7z.exe", "${env:ProgramFiles(x86)}\7-Zip\7z.exe") |
        Where-Object { Test-Path $_ } | Select-Object -First 1
}
if (-not $sevenZip) { throw '7-Zip (7z.exe) not found.' }

function New-Package([string]$archive, [string]$sourceDir) {
    # Solid LZMA2, the same compression as the installer.
    Push-Location $sourceDir
    try { Invoke-Checked $sevenZip @('a', '-t7z', '-m0=lzma2', '-mx=9', '-ms=on', '-mmt=on', '-bso0', '-bsp0', $archive, '*') }
    finally { Pop-Location }
}

# Full package: the whole app. The updater falls back to it when the update package is not enough
# (the user skipped a release that changed other files); it is also a portable copy.
$fullPackage = Join-Path $OutputDir "LiveAI-$tag-full.7z"
New-Package $fullPackage $publishDir
Write-Host "Full package: $fullPackage" -ForegroundColor Green

# Update package: the files that differ from the previous release, plus the complete file list.
# The .NET runtime, Playwright and sherpa-onnx are identical between releases unless they are
# upgraded, so a typical update is a few hundred KB instead of the whole app.
if ($BaseManifest -and (Test-Path $BaseManifest)) {
    $base = @{}
    (Get-Content -Raw -Encoding UTF8 $BaseManifest | ConvertFrom-Json).files | ForEach-Object { $base[$_.path] = $_.sha256 }
    $deltaDir = Join-Path $OutputDir 'delta'
    New-Item -ItemType Directory -Force $deltaDir | Out-Null
    $changed = @($files | Where-Object { $base[$_.path] -ne $_.sha256 })
    foreach ($file in $changed) {
        $dest = Join-Path $deltaDir $file.path
        New-Item -ItemType Directory -Force (Split-Path -Parent $dest) | Out-Null
        Copy-Item (Join-Path $publishDir $file.path) $dest
    }
    Copy-Item (Join-Path $publishDir 'app-files.json') $deltaDir
    $updatePackage = Join-Path $OutputDir "LiveAI-$tag-update.7z"
    New-Package $updatePackage $deltaDir
    Remove-Item -Recurse -Force $deltaDir
    $changedMb = [math]::Round((($changed | ForEach-Object { $_.size }) | Measure-Object -Sum).Sum / 1MB, 2)
    Write-Host "Update package: $updatePackage ($($changed.Count) of $($files.Count) files changed, $changedMb MB)" -ForegroundColor Green
} else {
    Write-Host 'No previous file list (-BaseManifest): skipping the update package; updates use the full package.' -ForegroundColor Yellow
}

if (-not $SkipSetup) {
    $iscc = (Get-Command 'ISCC.exe' -ErrorAction SilentlyContinue).Source
    if (-not $iscc) {
        $iscc = @("${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
                  "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe") |
            Where-Object { Test-Path $_ } | Select-Object -First 1
    }
    if (-not $iscc) { throw 'Inno Setup 6 (ISCC.exe) not found. Install it or pass -SkipSetup.' }

    # VersionInfoVersion is numeric only, so a -suffix cannot go in it.
    $numericVersion = ($Version -split '-')[0]
    Invoke-Checked $iscc @('/Qp', "/DAppVersion=$Version", "/DAppNumericVersion=$numericVersion",
                           "/DSourceDir=$publishDir", "/DOutputDir=$OutputDir", "/DOutputBaseName=LiveAI-$tag-setup",
                           (Join-Path $repo 'installer\liveai.iss'))
    Write-Host "Installer: $(Join-Path $OutputDir "LiveAI-$tag-setup.exe")" -ForegroundColor Green
}

$sums = Get-ChildItem -Path $OutputDir -File | Where-Object { $_.Name -like 'LiveAI-*' } | ForEach-Object {
    "$((Get-FileHash -Algorithm SHA256 $_.FullName).Hash.ToLowerInvariant())  $($_.Name)"
}
[System.IO.File]::WriteAllLines((Join-Path $OutputDir 'SHA256SUMS.txt'), [string[]]$sums)
Write-Host 'Done.' -ForegroundColor Green
