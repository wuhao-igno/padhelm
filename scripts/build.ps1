#Requires -Version 5.1
<#
.SYNOPSIS
    Steam Controller 桌面鼠一键构建：SDL3 → 编译 → 三套离线测试。

.DESCRIPTION
    1. 调用同目录的 ensure-sdl3.ps1，确保 native\win-x64\SDL3.dll 就位。
    2. 使用本机用户目录的 .NET 8 SDK（%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe，
       缺失时回退 PATH 中的 dotnet.exe），以 Release / x64 / -warnaserror 编译
       SteamControllerDesk.sln 中的全部 8 个项目（库/应用/CLI/VhfSetup/WinUI 3 与三套测试）。
    3. 依次运行 DeskMouse.Tests、DeskMouse.SteamSync.Tests、DeskMouse.Cli.Tests，
       打印三套合计的断言通过汇总。任意一步失败都会立即以非 0 退出。

    只使用 Windows PowerShell 5.1 与 PowerShell 7 都支持的语法。
#>
[CmdletBinding()]
param(
    [string]$DotnetPath = (Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe')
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
$solution = Join-Path $root 'SteamControllerDesk.sln'
$ensureSdl = Join-Path $PSScriptRoot 'ensure-sdl3.ps1'

if (-not (Test-Path -LiteralPath $solution)) {
    Write-Host "错误：找不到解决方案文件 $solution" -ForegroundColor Red
    exit 1
}

if (-not (Test-Path -LiteralPath $ensureSdl)) {
    Write-Host "错误：找不到 SDL3 准备脚本 $ensureSdl" -ForegroundColor Red
    exit 1
}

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
Write-Host '================ [1/3] 确保 SDL3.dll 就位 ================' -ForegroundColor Cyan
& $ensureSdl
if ($LASTEXITCODE -ne 0) {
    Write-Host "错误：ensure-sdl3.ps1 失败（退出码 $LASTEXITCODE）。" -ForegroundColor Red
    exit 1
}

Write-Host ''
Write-Host '================ [2/3] 编译全部 8 个项目（Release / x64 / -warnaserror） ================' -ForegroundColor Cyan
Write-Host "dotnet：$DotnetPath"
& $DotnetPath build $solution -c Release -warnaserror -p:Platform=x64 --nologo
$buildExit = $LASTEXITCODE
if ($buildExit -ne 0) {
    Write-Host "错误：解决方案编译失败（退出码 $buildExit）；已开启 -warnaserror，警告也视为失败。" -ForegroundColor Red
    exit $buildExit
}

Write-Host ''
Write-Host '================ [3/3] 运行三套离线测试 ================' -ForegroundColor Cyan

$suites = @(
    @{ Name = 'DeskMouse.Tests'; TargetFramework = 'net8.0-windows10.0.19041.0' },
    @{ Name = 'DeskMouse.SteamSync.Tests'; TargetFramework = 'net8.0' },
    @{ Name = 'DeskMouse.Cli.Tests'; TargetFramework = 'net8.0-windows10.0.19041.0' }
)

$totalAssertions = 0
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

    $lines = @(& $DotnetPath $assembly 2>&1 | ForEach-Object { $_.ToString() })
    $testExit = $LASTEXITCODE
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

    $totalAssertions += $passed
    $results += [pscustomobject]@{ Name = $name; Detail = $detail; Passed = $passed }
}

Write-Host ''
Write-Host '================ 测试汇总 ================' -ForegroundColor Green
foreach ($result in $results) {
    Write-Host ("  {0}：{1}" -f $result.Name, $result.Detail)
}
Write-Host ("三套离线测试全部通过：合计通过 {0} 条断言，失败 0 条。" -f $totalAssertions) -ForegroundColor Green
Write-Host ''
exit 0
