#Requires -Version 5.1
<#
.SYNOPSIS
    Steam Controller 桌面鼠 v2.0.0 一键双栈构建：SDL3 → Rust 核心检查与编译 → .NET 8 编译 → Rust + C# 联合测试。

.DESCRIPTION
    1. [1/5] 调用同目录的 ensure-sdl3.ps1，确保 native\win-x64\SDL3.dll 就位。
    2. [2/5] 自动探测 cargo.exe（优先 %USERPROFILE%\.cargo\bin\cargo.exe，缺失回退 PATH），
       在 core-rs 目录依次执行：
       - cargo clippy --workspace --all-targets -- -D warnings
       - cargo test --workspace
       - cargo build --release -p desk-daemon
    3. [3/5] 使用本机用户目录的 .NET 8 SDK（%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe，
       缺失时回退 PATH 中的 dotnet.exe），以 Release / x64 / -warnaserror 编译
       SteamControllerDesk.sln（DeskMouse.App 会自动复制新鲜编出的 desk-daemon.exe）。
    4. [4/5] 依次运行三套 C# 离线基线测试（DeskMouse.Tests、DeskMouse.SteamSync.Tests、DeskMouse.Cli.Tests）。
    5. [5/5] 汇总并打印 Rust + C# 双栈联合测试结果。

    只使用 Windows PowerShell 5.1 与 PowerShell 7 都支持的语法。
#>
[CmdletBinding()]
param(
    [string]$DotnetPath = (Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'),
    [string]$CargoPath = (Join-Path $env:USERPROFILE '.cargo\bin\cargo.exe')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

try {
    [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
}
catch {
    # 非交互宿主（没有控制台）时忽略编码设置失败。
}

$root = Split-Path -Parent $PSScriptRoot
$coreRsDir = Join-Path $root 'core-rs'
$solution = Join-Path $root 'SteamControllerDesk.sln'
$ensureSdl = Join-Path $PSScriptRoot 'ensure-sdl3.ps1'

if (-not (Test-Path -LiteralPath $coreRsDir)) {
    Write-Host "错误：找不到 Rust 工作区目录 $coreRsDir" -ForegroundColor Red
    exit 1
}

if (-not (Test-Path -LiteralPath $solution)) {
    Write-Host "错误：找不到解决方案文件 $solution" -ForegroundColor Red
    exit 1
}

if (-not (Test-Path -LiteralPath $ensureSdl)) {
    Write-Host "错误：找不到 SDL3 准备脚本 $ensureSdl" -ForegroundColor Red
    exit 1
}

# 优先 %USERPROFILE%\.cargo\bin\cargo.exe；缺失时回退 PATH。
if ([string]::IsNullOrWhiteSpace($CargoPath) -or -not (Test-Path -LiteralPath $CargoPath)) {
    $cargoCommand = Get-Command cargo.exe -ErrorAction SilentlyContinue
    if ($null -eq $cargoCommand -or [string]::IsNullOrWhiteSpace($cargoCommand.Source)) {
        Write-Host '错误：找不到 cargo.exe。请安装 Rust 工具链，或用 -CargoPath 指定路径。' -ForegroundColor Red
        exit 1
    }

    $CargoPath = $cargoCommand.Source
}
$CargoPath = (Resolve-Path -LiteralPath $CargoPath).Path

# 优先本机用户目录的 .NET 8 SDK；缺失时回退 PATH。
if ([string]::IsNullOrWhiteSpace($DotnetPath) -or -not (Test-Path -LiteralPath $DotnetPath)) {
    $dotnetCommand = Get-Command dotnet.exe -ErrorAction SilentlyContinue
    if ($null -eq $dotnetCommand -or [string]::IsNullOrWhiteSpace($dotnetCommand.Source)) {
        Write-Host '错误：找不到 dotnet.exe。请安装 .NET 8 SDK，或用 -DotnetPath 指定路径。' -ForegroundColor Red
        exit 1
    }

    $DotnetPath = $dotnetCommand.Source
}
$DotnetPath = (Resolve-Path -LiteralPath $DotnetPath).Path

Write-Host ''
Write-Host '================ [1/5] 确保 SDL3.dll 就位 ================' -ForegroundColor Cyan
& $ensureSdl
if ($LASTEXITCODE -ne 0) {
    Write-Host "错误：ensure-sdl3.ps1 失败（退出码 $LASTEXITCODE）。" -ForegroundColor Red
    exit 1
}

Write-Host ''
Write-Host '================ [2/5] Rust 核心检查、测试与 Release 编译 ================' -ForegroundColor Cyan
Write-Host "cargo：$CargoPath"
Write-Host "工作区：$coreRsDir"

$rustTotalPassed = 0
$rustTotalFailed = 0
$rustTotalIgnored = 0
$rustResultGroups = 0
$daemonExe = Join-Path $coreRsDir 'target\release\desk-daemon.exe'

Push-Location $coreRsDir
try {
    Write-Host ''
    Write-Host '---- 运行 cargo clippy --workspace --all-targets -- -D warnings ----' -ForegroundColor Cyan
    & $CargoPath clippy --workspace --all-targets -- -D warnings
    if ($LASTEXITCODE -ne 0) {
        Write-Host "错误：cargo clippy 检查失败（退出码 $LASTEXITCODE）。" -ForegroundColor Red
        exit $LASTEXITCODE
    }

    Write-Host ''
    Write-Host '---- 运行 cargo test --workspace ----' -ForegroundColor Cyan
    # Windows PowerShell 5.1 在 ErrorActionPreference=Stop 下对原生命令使用 2>&1 会把 stderr 视为终止错误。
    $previousErrorAction = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $rustTestLines = @(& $CargoPath test --workspace 2>&1 | ForEach-Object { $_.ToString() })
        $rustTestExit = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $previousErrorAction
    }
    foreach ($line in $rustTestLines) {
        Write-Host $line
        if ($line -match 'test result:\s*\S+\.\s+(\d+)\s+passed;\s+(\d+)\s+failed;\s+(\d+)\s+ignored;') {
            $rustResultGroups += 1
            $rustTotalPassed += [int]$Matches[1]
            $rustTotalFailed += [int]$Matches[2]
            $rustTotalIgnored += [int]$Matches[3]
        }
    }

    if ($rustTestExit -ne 0) {
        Write-Host "错误：cargo test --workspace 失败（退出码 $rustTestExit）。" -ForegroundColor Red
        exit $rustTestExit
    }

    if ($rustResultGroups -eq 0 -or $rustTotalFailed -ne 0) {
        Write-Host "错误：Rust 测试结果异常（分组=$rustResultGroups，通过=$rustTotalPassed，失败=$rustTotalFailed）。" -ForegroundColor Red
        exit 1
    }

    Write-Host ''
    Write-Host '---- 运行 cargo build --release -p desk-daemon ----' -ForegroundColor Cyan
    & $CargoPath build --release -p desk-daemon
    if ($LASTEXITCODE -ne 0) {
        Write-Host "错误：cargo build --release -p desk-daemon 失败（退出码 $LASTEXITCODE）。" -ForegroundColor Red
        exit $LASTEXITCODE
    }
}
finally {
    Pop-Location
}

if (-not (Test-Path -LiteralPath $daemonExe -PathType Leaf)) {
    Write-Host "错误：找不到 Release 产物 $daemonExe" -ForegroundColor Red
    exit 1
}

$daemonInfo = Get-Item -LiteralPath $daemonExe
$daemonSizeMb = $daemonInfo.Length / 1MB
Write-Host ("Rust 核心就绪：{0}（{1:N2} MB / {2:N0} 字节），测试通过 {3} 条（忽略 {4} 条）。" -f $daemonInfo.FullName, $daemonSizeMb, $daemonInfo.Length, $rustTotalPassed, $rustTotalIgnored) -ForegroundColor Green

Write-Host ''
Write-Host '================ [3/5] 编译 .NET 8 解决方案（Release / x64 / -warnaserror） ================' -ForegroundColor Cyan
Write-Host "dotnet：$DotnetPath"
& $DotnetPath build $solution -c Release -warnaserror -p:Platform=x64 --nologo
$buildExit = $LASTEXITCODE
if ($buildExit -ne 0) {
    Write-Host "错误：解决方案编译失败（退出码 $buildExit）；已开启 -warnaserror，警告也视为失败。" -ForegroundColor Red
    exit $buildExit
}

Write-Host ''
Write-Host '================ [4/5] 运行三套 C# 离线基线测试 ================' -ForegroundColor Cyan

$suites = @(
    @{ Name = 'DeskMouse.Tests'; TargetFramework = 'net8.0-windows10.0.19041.0' },
    @{ Name = 'DeskMouse.SteamSync.Tests'; TargetFramework = 'net8.0' },
    @{ Name = 'DeskMouse.Cli.Tests'; TargetFramework = 'net8.0-windows10.0.19041.0' }
)

$csharpTotalAssertions = 0
$results = @()

foreach ($suite in $suites) {
    $name = $suite.Name
    $assembly = Join-Path $root ("src\$name\bin\x64\Release\$($suite.TargetFramework)\$name.dll")

    Write-Host ''
    Write-Host "---------------- 运行 $name ----------------" -ForegroundColor Cyan

    if (-not (Test-Path -LiteralPath $assembly)) {
        Write-Host "错误：找不到测试程序集 $assembly（解决方案可能未包含该项目）。" -ForegroundColor Red
        exit 1
    }

    $previousErrorAction = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $lines = @(& $DotnetPath $assembly 2>&1 | ForEach-Object { $_.ToString() })
        $testExit = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $previousErrorAction
    }
    foreach ($line in $lines) {
        Write-Host $line
    }

    if ($testExit -ne 0) {
        Write-Host "错误：$name 失败（退出码 $testExit）。" -ForegroundColor Red
        exit $testExit
    }

    $text = $lines -join "`n"
    $passed = -1
    $detail = ''

    if ($name -eq 'DeskMouse.Tests') {
        if ($text -match '通过\s+(\d+)\s+项，失败\s+(\d+)\s+项；共执行\s+(\d+)\s+条断言') {
            $groupCount = [int]$Matches[1]
            $failureCount = [int]$Matches[2]
            $assertionCount = [int]$Matches[3]
            if ($failureCount -ne 0) {
                Write-Host "错误：$name 报告 $failureCount 项失败。" -ForegroundColor Red
                exit 1
            }

            $passed = $assertionCount
            $detail = "$groupCount 组 / $assertionCount 条断言通过"
        }
    }
    elseif ($name -eq 'DeskMouse.SteamSync.Tests') {
        if ($text -match '全部通过：\s*(\d+)\s*条断言') {
            $passed = [int]$Matches[1]
            $detail = "$passed 条断言通过"
        }
    }
    elseif ($name -eq 'DeskMouse.Cli.Tests') {
        if ($text -match '共执行\s+(\d+)\s+条断言：通过\s+(\d+)，失败\s+(\d+)') {
            $assertionCount = [int]$Matches[1]
            $passed = [int]$Matches[2]
            $failureCount = [int]$Matches[3]
            if ($failureCount -ne 0 -or $passed -ne $assertionCount) {
                Write-Host "错误：$name 报告 $failureCount 条失败，通过 $passed / $assertionCount。" -ForegroundColor Red
                exit 1
            }

            $detail = "$passed 条断言通过"
        }
    }

    if ($passed -lt 0) {
        Write-Host "错误：无法从 $name 的输出解析测试汇总行。" -ForegroundColor Red
        exit 1
    }

    $csharpTotalAssertions += $passed
    $results += [pscustomobject]@{ Name = $name; Detail = $detail; Passed = $passed }
}

Write-Host ''
Write-Host '================ [5/5] Rust + C# 联合测试汇总 ================' -ForegroundColor Green
Write-Host ("  Rust (core-rs workspace)：{0} 条测试通过，失败 0 条，忽略 {1} 条（共 {2} 个测试单元）" -f $rustTotalPassed, $rustTotalIgnored, $rustResultGroups)
Write-Host ("  Rust 原生二进制：desk-daemon.exe（{0:N2} MB / {1:N0} 字节）" -f $daemonSizeMb, $daemonInfo.Length)
foreach ($result in $results) {
    Write-Host ("  C# ({0})：{1}" -f $result.Name, $result.Detail)
}
$combinedTotal = $rustTotalPassed + $csharpTotalAssertions
Write-Host ("双栈校验全部通过：Rust {0} 条测试 + C# 三套共 {1} 条断言 = 合计 {2} 项通过，失败 0 项。" -f $rustTotalPassed, $csharpTotalAssertions, $combinedTotal) -ForegroundColor Green
Write-Host ''
exit 0
