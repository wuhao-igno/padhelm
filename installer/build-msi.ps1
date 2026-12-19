#Requires -Version 5.1
<#
.SYNOPSIS
    发布 Steam Controller 桌面鼠 v2.4.1 并生成 WiX 5 MSI 安装包。

.DESCRIPTION
    依次执行：
      1. 调用 scripts\ensure-sdl3.ps1，确保 native\win-x64\SDL3.dll 就位；
      2. 默认调用 scripts\build.ps1（Rust clippy/测试/Release 编译 + .NET 8 编译 + 三套 C# 离线测试）；
         若指定 -SkipTests，则仅确保 core-rs\target\release\desk-daemon.exe 已存在
         （不存在时自动执行 cargo build --release -p desk-daemon）；
      3. 清空 publish\ 并发布 DeskMouse.App（Release / win-x64 / --self-contained false），
         确保 core-rs\target\release\desk-daemon.exe 已复制到 publish\desk-daemon.exe
         （不再将旧版 DeskMouse.Cli 合并进 publish\）；
      4. 校验 publish\ 必备文件与无旧核残留（不存在 DeskMouse.Core.dll / DeskMouse.SteamSync.dll /
         DeskMouse.Cli.exe），并运行 publish\desk-daemon.exe schema --json 自检（v2.4.1）；
      5. 准备 WiX 5.0.2（installer\.tools\wix.exe）
         与 WixToolset.Util.wixext 扩展（WixQuietExec 静默执行自定义动作所需）；
      6. 构建 installer\out\SteamControllerDesk-2.4.1.msi，并打印路径与大小。

    本脚本只构建安装包，不会安装 MSI，也不会写真实的 Steam 目录或计划任务。
#>
[CmdletBinding()]
param(
    [string]$DotnetPath = (Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'),
    [string]$CargoPath = (Join-Path $env:USERPROFILE '.cargo\bin\cargo.exe'),
    [string]$WixVersion = '5.0.2',
    [switch]$SkipTests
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
$scriptsDir = Join-Path $root 'scripts'
$ensureSdl = Join-Path $scriptsDir 'ensure-sdl3.ps1'
$buildScript = Join-Path $scriptsDir 'build.ps1'
$publishDir = Join-Path $root 'publish'
$toolsDir = Join-Path $PSScriptRoot '.tools'
$outDir = Join-Path $PSScriptRoot 'out'
$appProject = Join-Path $root 'src\DeskMouse.App\DeskMouse.App.csproj'
$daemonReleaseExe = Join-Path $coreRsDir 'target\release\desk-daemon.exe'
$wix = Join-Path $toolsDir 'wix.exe'
$msi = Join-Path $outDir 'SteamControllerDesk-2.4.1.msi'

if ([string]::IsNullOrWhiteSpace($DotnetPath) -or -not (Test-Path -LiteralPath $DotnetPath)) {
    $dotnetCommand = Get-Command dotnet.exe -ErrorAction SilentlyContinue
    if ($null -eq $dotnetCommand -or [string]::IsNullOrWhiteSpace($dotnetCommand.Source)) {
        throw '找不到 dotnet.exe。请安装 .NET 8 SDK，或用 -DotnetPath 指定可执行文件路径。'
    }

    $DotnetPath = $dotnetCommand.Source
}
$DotnetPath = (Resolve-Path -LiteralPath $DotnetPath).Path

$resolvedCargoPath = $null
if (-not [string]::IsNullOrWhiteSpace($CargoPath) -and (Test-Path -LiteralPath $CargoPath)) {
    $resolvedCargoPath = (Resolve-Path -LiteralPath $CargoPath).Path
}
else {
    $cargoCommand = Get-Command cargo.exe -ErrorAction SilentlyContinue
    if ($null -ne $cargoCommand -and -not [string]::IsNullOrWhiteSpace($cargoCommand.Source)) {
        $resolvedCargoPath = (Resolve-Path -LiteralPath $cargoCommand.Source).Path
    }
}

foreach ($requiredPath in @($coreRsDir, $ensureSdl, $buildScript, $appProject)) {
    if (-not (Test-Path -LiteralPath $requiredPath)) {
        throw "缺少构建输入：$requiredPath"
    }
}

# 发布目录必须包含的 WinUI 3 薄原生壳、SDL3 与 Rust 原生核心文件。
$requiredPublishFiles = @(
    'DeskMouse.exe',
    'DeskMouse.dll',
    'DeskMouse.deps.json',
    'DeskMouse.runtimeconfig.json',
    'DeskMouse.pri',
    'App.xbf',
    'MainWindow.xbf',
    'SDL3.dll',
    'Assets\DeskMouse.ico',
    'desk-daemon.exe'
)

# 严禁在 v2.4.1 发布包中出现的旧版 .NET 核心与旧 CLI 残留。
$forbiddenLegacyFiles = @(
    'DeskMouse.Core.dll',
    'DeskMouse.SteamSync.dll',
    'DeskMouse.Cli.exe'
)

Write-Host ''
Write-Host '================ [1/6] 确保 SDL3.dll 就位 ================' -ForegroundColor Cyan
& $ensureSdl
if ($LASTEXITCODE -ne 0) {
    throw "ensure-sdl3.ps1 失败（退出码 $LASTEXITCODE）。"
}

if (-not $SkipTests) {
    Write-Host ''
    Write-Host '================ [2/6] 运行双栈构建与联合测试（Rust + .NET 8） ================' -ForegroundColor Cyan
    if ([string]::IsNullOrWhiteSpace($resolvedCargoPath)) {
        & $buildScript -DotnetPath $DotnetPath
    }
    else {
        & $buildScript -DotnetPath $DotnetPath -CargoPath $resolvedCargoPath
    }
    if ($LASTEXITCODE -ne 0) {
        throw "scripts\build.ps1 失败（退出码 $LASTEXITCODE），已中止 MSI 打包。"
    }
}
else {
    Write-Host ''
    Write-Host '================ [2/6] 已指定 -SkipTests，跳过测试并校验 desk-daemon.exe ================' -ForegroundColor Yellow
    if (-not (Test-Path -LiteralPath $daemonReleaseExe -PathType Leaf)) {
        if ([string]::IsNullOrWhiteSpace($resolvedCargoPath)) {
            throw "找不到 $daemonReleaseExe，且无法定位 cargo.exe 进行编译。"
        }

        Write-Host "未找到 $daemonReleaseExe，正在执行 cargo build --release -p desk-daemon ..."
        Push-Location $coreRsDir
        try {
            & $resolvedCargoPath build --release -p desk-daemon
            if ($LASTEXITCODE -ne 0) {
                throw "cargo build --release -p desk-daemon 失败（退出码 $LASTEXITCODE）。"
            }
        }
        finally {
            Pop-Location
        }
    }
    else {
        Write-Host "已存在 Rust Release 产物：$daemonReleaseExe"
    }
}

if (-not (Test-Path -LiteralPath $daemonReleaseExe -PathType Leaf)) {
    throw "缺少 Rust Release 产物：$daemonReleaseExe"
}

Write-Host ''
Write-Host "================ [3/6] 清空并发布 DeskMouse.App -> $publishDir ================" -ForegroundColor Cyan
if (Test-Path -LiteralPath $publishDir) {
    Remove-Item -LiteralPath $publishDir -Recurse -Force
}
New-Item -ItemType Directory -Path $publishDir -Force | Out-Null

& $DotnetPath publish $appProject -c Release -r win-x64 --self-contained false -p:Platform=x64 -o $publishDir --nologo
if ($LASTEXITCODE -ne 0) {
    throw "DeskMouse.App 发布失败（退出码 $LASTEXITCODE）。"
}

$daemonPublishExe = Join-Path $publishDir 'desk-daemon.exe'
Copy-Item -LiteralPath $daemonReleaseExe -Destination $daemonPublishExe -Force
Write-Host "已同步最新 desk-daemon.exe -> $daemonPublishExe"

Write-Host ''
Write-Host '================ [4/6] 校验 publish 清单、无旧核残留并自检 desk-daemon.exe ================' -ForegroundColor Cyan
foreach ($file in $requiredPublishFiles) {
    if (-not (Test-Path -LiteralPath (Join-Path $publishDir $file) -PathType Leaf)) {
        throw "发布目录缺少必需文件：$file（WinUI 3 非打包应用缺 PRI/XBF 会无法启动；缺 SDL3.dll 或 desk-daemon.exe 会导致原生引擎无法工作）。"
    }
}

foreach ($legacyFile in $forbiddenLegacyFiles) {
    if (Test-Path -LiteralPath (Join-Path $publishDir $legacyFile)) {
        throw "发布目录存在禁用的旧核/旧 CLI 残留文件：$legacyFile（v2.4.1 必须保持薄壳零旧核）。"
    }
}
Write-Host ("发布清单校验通过：{0}" -f ($requiredPublishFiles -join '、'))
Write-Host ("无旧核残留校验通过：未包含 {0}" -f ($forbiddenLegacyFiles -join '、'))

$previousErrorAction = $ErrorActionPreference
$ErrorActionPreference = 'Continue'
try {
    $schemaText = (& $daemonPublishExe schema --json 2>&1 | Out-String)
    $schemaExit = $LASTEXITCODE
}
finally {
    $ErrorActionPreference = $previousErrorAction
}
if ($schemaExit -ne 0) {
    throw "发布目录中的 desk-daemon.exe schema --json 失败（退出码 $schemaExit）。"
}

try {
    $schema = $schemaText | ConvertFrom-Json
}
catch {
    throw "desk-daemon.exe schema --json 的输出不是合法 JSON：$($_.Exception.Message)"
}

if ($schema.tool -ne 'desk-daemon' -or $schema.version -ne '2.4.1') {
    throw "desk-daemon.exe schema --json 返回了非预期内容（tool=$($schema.tool)，version=$($schema.version)）。"
}

$commandCount = @($schema.commands).Count
Write-Host "原生二进制自检通过：desk-daemon.exe schema --json（tool=$($schema.tool)，version=$($schema.version)，commands=$commandCount）。"

Write-Host ''
Write-Host "================ [5/6] 准备 WiX $WixVersion 与 Util 扩展 ================" -ForegroundColor Cyan
if (-not (Test-Path -LiteralPath $wix)) {
    Write-Host "安装 WiX $WixVersion 到 $toolsDir ..."
    New-Item -ItemType Directory -Path $toolsDir -Force | Out-Null
    & $DotnetPath tool install --tool-path $toolsDir wix --version $WixVersion
    if ($LASTEXITCODE -ne 0) {
        throw "WiX 安装失败（退出码 $LASTEXITCODE）。"
    }

    if (-not (Test-Path -LiteralPath $wix)) {
        throw "WiX 安装后找不到 $wix。"
    }
}
else {
    Write-Host "使用已有 WiX：$wix"
}

# WixQuietExec 位于 WixToolset.Util.wixext；未缓存时从 NuGet 拉取 5.0.2（需要网络）。
$extensionList = ''
try {
    # 注意：不带 -g 的 extension list 只列当前目录的本地缓存（仓库根 .wix），
    # 必须用 -g 才能看到当前用户全局缓存里的扩展。
    $extensionList = (& $wix extension list -g 2>&1 | Out-String)
}
catch {
    $extensionList = ''
}

if ($extensionList -notmatch ("WixToolset\.Util\.wixext\s+" + [regex]::Escape($WixVersion))) {
    Write-Host "缓存 WiX Util 扩展：WixToolset.Util.wixext/$WixVersion ..."
    & $wix extension add -g "WixToolset.Util.wixext/$WixVersion"
    if ($LASTEXITCODE -ne 0) {
        throw "WiX Util 扩展安装失败（退出码 $LASTEXITCODE）；WixQuietExec 需要 WixToolset.Util.wixext。"
    }
}
else {
    Write-Host 'WiX Util 扩展已在当前用户缓存中：WixToolset.Util.wixext。'
}

Write-Host ''
Write-Host "================ [6/6] 构建 MSI -> $msi ================" -ForegroundColor Cyan
New-Item -ItemType Directory -Path $outDir -Force | Out-Null
if (Test-Path -LiteralPath $msi) {
    Remove-Item -LiteralPath $msi -Force
}

# WiX Util 在本机系统 TEMP 解包 wix-ir 会被拒绝。沿用安装输出盘暂存，
# 每次构建独占一个目录，避免清理其他构建的文件。
$tempBase = (Get-Item -LiteralPath $outDir).FullName
$tempName = 'desk-wix-' + [guid]::NewGuid().ToString('N')
$wixTempRoot = (New-Item -ItemType Directory -Path (Join-Path $tempBase $tempName)).FullName
$previousTemp = $env:TEMP
$previousTmp = $env:TMP

Push-Location $PSScriptRoot
try {
    $env:TEMP = $wixTempRoot
    $env:TMP = $wixTempRoot
    & $wix build (Join-Path $PSScriptRoot 'Package.wxs') -arch x64 -ext WixToolset.Util.wixext -intermediatefolder (Join-Path $wixTempRoot 'obj') -o $msi
    $wixExit = $LASTEXITCODE
}
finally {
    $env:TEMP = $previousTemp
    $env:TMP = $previousTmp
    Pop-Location
    $work = Get-Item -LiteralPath $wixTempRoot
    if ($work.FullName -eq (Join-Path $tempBase $tempName) -and -not ($work.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $work.FullName -Recurse -Force
    }
}

if ($wixExit -ne 0) {
    throw "WiX 构建失败（退出码 $wixExit）。"
}

if (-not (Test-Path -LiteralPath $msi) -or -not (Test-Path -LiteralPath $msi -PathType Leaf)) {
    throw "没有生成 MSI：$msi"
}

$msiInfo = Get-Item -LiteralPath $msi
$sizeMb = $msiInfo.Length / 1MB
$publishFileCount = @(Get-ChildItem -LiteralPath $publishDir -Recurse -File).Count

Write-Host ''
Write-Host '================ MSI 打包完成 ================' -ForegroundColor Green
Write-Host "MSI 路径：$($msiInfo.FullName)"
Write-Host ("MSI 大小：{0:N2} MB（{1:N0} 字节）" -f $sizeMb, $msiInfo.Length)
Write-Host "发布目录：$publishDir（$publishFileCount 个文件）"
Write-Host '提示：本脚本不会安装 MSI，也不会改动真实 Steam 目录或计划任务。'
exit 0
