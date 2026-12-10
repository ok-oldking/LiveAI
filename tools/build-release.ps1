# Builds the LiveAI release packages into dist\:
#   LiveAI-v<ver>-setup.exe   full installer (Inno Setup)
#   LiveAI-v<ver>-full.zip    the whole app, and what an update reads from with range requests
#   LiveAI-v<ver>-files.json  every file with its hash; the updater diffs against it
#   SHA256SUMS.txt
# There is no separate update package: the updater reads the changed files out of the full zip, so
# any installed version can update from the newest release alone.
# Usage:  powershell -ExecutionPolicy Bypass -File tools\build-release.ps1 [-Version 1.2.3]
#           [-SkipSetup] [-SkipTests]
param(
    [string]$Version,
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

# Full package: the whole app as a zip, which is also the only thing an update downloads from.
# Each entry is compressed on its own, so the updater can fetch just the files that changed with
# HTTP range requests; a solid archive would force it to pull the whole stream. Already-compressed
# files are stored as they are, which costs nothing and zips many times faster.
#
# app-files.json goes in last, right before the central directory, so one range request at the end
# of the file gets the updater both the file list and the index.
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$storedExtensions = @('.onnx', '.webp', '.png', '.ico', '.zip', '.7z', '.gz', '.xz', '.woff', '.woff2', '.jpg', '.jpeg')
$zipPath = Join-Path $OutputDir "LiveAI-$tag-full.zip"
$manifestRelative = 'app-files.json'
$entries = @(@($files | ForEach-Object { $_.path }) | Where-Object { $_ -ne $manifestRelative }) + $manifestRelative

$zipStream = [System.IO.File]::Open($zipPath, [System.IO.FileMode]::Create)
try {
    $zip = New-Object System.IO.Compression.ZipArchive($zipStream, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($relative in $entries) {
            $source = Join-Path $publishDir ($relative -replace '/', '\')
            $level = if ($storedExtensions -contains [System.IO.Path]::GetExtension($source).ToLowerInvariant()) {
                [System.IO.Compression.CompressionLevel]::NoCompression
            } else {
                [System.IO.Compression.CompressionLevel]::Optimal
            }
            $entry = $zip.CreateEntry($relative, $level)
            $entryStream = $entry.Open()
            try {
                $sourceStream = [System.IO.File]::OpenRead($source)
                try { $sourceStream.CopyTo($entryStream) } finally { $sourceStream.Dispose() }
            } finally { $entryStream.Dispose() }
        }
    } finally { $zip.Dispose() }
} finally { $zipStream.Dispose() }

$zipMb = [math]::Round((Get-Item $zipPath).Length / 1MB, 1)
Write-Host "Full package: $zipPath ($($entries.Count) entries, $zipMb MB)" -ForegroundColor Green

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
