<#
.SYNOPSIS
    使用本机 WSL Ubuntu 编译 Linux x86_64 原生 desk-daemon 并部署到 Steam Deck。
.DESCRIPTION
    1. 在 WSL 中执行 Linux clippy (-D warnings)、全量离线测试与 Release 编译；
    2. 通过 SSH/SCP 把单文件二进制部署到 Steam Deck 的 ~/.local/bin/desk-daemon；
    3. 按需刷新 Steam Deck 桌面清零模板（blank-deck）并重启 desk-mouse.service。
#>
param(
    [string]$WslDistro = 'Ubuntu-20.04',
    [string]$SshHost = 'steamdeck',
    [switch]$SkipTests,
    [switch]$SyncSteamTemplate,
    [switch]$RestartService
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$RepoRoot = Split-Path -Parent $PSScriptRoot
$CoreRsWin = Join-Path $RepoRoot 'core-rs'
$DriveLetter = $CoreRsWin.Substring(0, 1).ToLowerInvariant()
$CoreRsWsl = "/mnt/$DriveLetter" + ($CoreRsWin.Substring(2) -replace '\\', '/')
$LinuxTargetDir = '/tmp/desk-mouse-linux-target'
$LinuxBinary = "$LinuxTargetDir/release/desk-daemon"

Write-Host "================ [1/3] WSL ($WslDistro) 编译 Linux desk-daemon ================" -ForegroundColor Cyan
$buildCmd = if ($SkipTests) {
    "export PATH=`"`$HOME/.cargo/bin:/usr/local/bin:/usr/bin:/bin`"; cd '$CoreRsWsl' && cargo build --release -p desk-daemon --target-dir '$LinuxTargetDir' && ls -lh '$LinuxBinary'"
} else {
    "export PATH=`"`$HOME/.cargo/bin:/usr/local/bin:/usr/bin:/bin`"; cd '$CoreRsWsl' && cargo clippy -p desk-core -p desk-steamsync -p desk-platform-linux -p desk-daemon --all-targets --target-dir '$LinuxTargetDir' -- -D warnings && cargo test -p desk-core -p desk-steamsync -p desk-platform-linux -p desk-daemon --target-dir '$LinuxTargetDir' && cargo build --release -p desk-daemon --target-dir '$LinuxTargetDir' && ls -lh '$LinuxBinary'"
}

wsl -d $WslDistro -- /bin/bash -c $buildCmd
if ($LASTEXITCODE -ne 0) {
    throw "WSL 编译或测试失败（退出码 $LASTEXITCODE）。"
}

Write-Host "================ [2/3] 部署二进制到 $SshHost`:~/.local/bin/desk-daemon ================" -ForegroundColor Cyan
$stagingWin = Join-Path $env:TEMP "desk-daemon-linux-$PID"
try {
    wsl -d $WslDistro -- /bin/bash -c "cat '$LinuxBinary'" | Out-Null
    $stagingWsl = "/mnt/c" + ($stagingWin.Substring(2) -replace '\\', '/')
    wsl -d $WslDistro -- /bin/bash -c "cp '$LinuxBinary' '$stagingWsl'"
    if ($LASTEXITCODE -ne 0) {
        throw "从 WSL 导出二进制失败。"
    }

    ssh -o ConnectTimeout=5 -o BatchMode=yes $SshHost "mkdir -p ~/.local/bin && systemctl --user stop desk-mouse.service 2>/dev/null || true"
    if ($LASTEXITCODE -ne 0) {
        throw "SSH 连接 $SshHost 失败。"
    }

    scp -o ConnectTimeout=5 -o BatchMode=yes $stagingWin "${SshHost}:~/.local/bin/desk-daemon.new"
    if ($LASTEXITCODE -ne 0) {
        throw "SCP 上传二进制失败。"
    }

    ssh -o ConnectTimeout=5 -o BatchMode=yes $SshHost "chmod +x ~/.local/bin/desk-daemon.new && mv -f ~/.local/bin/desk-daemon.new ~/.local/bin/desk-daemon && ~/.local/bin/desk-daemon --version"
    if ($LASTEXITCODE -ne 0) {
        throw "Steam Deck 替换并校验 desk-daemon 失败。"
    }
} finally {
    if (Test-Path $stagingWin) {
        Remove-Item -Force $stagingWin -ErrorAction SilentlyContinue
    }
}

Write-Host "================ [3/3] 可选同步模板与重启服务 ================" -ForegroundColor Cyan
if ($SyncSteamTemplate) {
    ssh -o ConnectTimeout=5 -o BatchMode=yes $SshHost "~/.local/bin/desk-daemon sync-steam --mode blank-deck --apply --json"
    if ($LASTEXITCODE -ne 0) {
        throw "同步 Steam Deck 清零模板失败。"
    }
}

if ($RestartService) {
    ssh -o ConnectTimeout=5 -o BatchMode=yes $SshHost "systemctl --user daemon-reload && systemctl --user enable desk-mouse.service && systemctl --user restart desk-mouse.service && systemctl --user is-active desk-mouse.service"
    if ($LASTEXITCODE -ne 0) {
        throw "重启 desk-mouse.service 失败。"
    }
}

Write-Host "Steam Deck 部署完成。" -ForegroundColor Green
