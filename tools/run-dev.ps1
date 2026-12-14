# Builds LiveAI (Debug) and then starts it elevated (UAC).
# Used by the "LiveAI (Dev)" desktop shortcut:
#   powershell.exe -NoProfile -ExecutionPolicy Bypass -File <repo>\tools\run-dev.ps1
# -NoStart builds without launching (for checking the script).
param([switch]$NoStart)

$repo = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $repo 'src\LiveAI.App\bin\Debug\net10.0-windows10.0.19041.0\LiveAI.exe'
$Host.UI.RawUI.WindowTitle = 'LiveAI - 编译中'

function Wait-AndExit([int]$code) {
    Read-Host '按回车键关闭此窗口'
    exit $code
}

# A running instance locks its DLLs, so the build would fail.
if (Get-Process -Name 'LiveAI' -ErrorAction SilentlyContinue) {
    Write-Host 'LiveAI 正在运行。请先从托盘菜单退出它，再从快捷方式启动以重新编译。' -ForegroundColor Yellow
    Wait-AndExit 1
}

Write-Host "正在编译 $repo ..." -ForegroundColor Cyan
& dotnet build (Join-Path $repo 'LiveAI.slnx') -c Debug -nologo -v minimal
if ($LASTEXITCODE -ne 0) {
    Write-Host ''
    Write-Host '编译失败，未启动 LiveAI。请查看上面的错误信息。' -ForegroundColor Red
    Wait-AndExit $LASTEXITCODE
}

if ($NoStart) {
    Write-Host '编译成功（-NoStart，未启动）。' -ForegroundColor Green
    exit 0
}

Start-Process -FilePath $exe -WorkingDirectory (Split-Path -Parent $exe) -Verb RunAs
