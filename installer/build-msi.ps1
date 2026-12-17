#Requires -Version 5.1
<#
.SYNOPSIS
    发布 Steam Controller 桌面鼠并生成 WiX 5 MSI 安装包。

.DESCRIPTION
    依次执行：
      1. 调用 scripts\ensure-sdl3.ps1，确保 native\win-x64\SDL3.dll 就位；
      2. 默认调用 scripts\build.ps1（编译全部 7 个项目并运行三套离线测试），
         可用 -SkipTests 跳过这一步；
      3. 清空 publish\ 并发布 DeskMouse.App（Release / win-x64 / 框架依赖），
         校验 DeskMouse.exe、DeskMouse.pri、App.xbf、MainWindow.xbf、SDL3.dll；
      4. 把 DeskMouse.Cli 发布到同一个 publish\ 目录，确认两份 .deps.json /
         .runtimeconfig.json 与 WinUI 资源互不破坏，并运行 schema --json 自检；
      5. 准备 WiX 5.0.2（installer\.tools\wix.exe）
         与 WixToolset.Util.wixext 扩展（WixQuietExec 静默执行自定义动作所需）；
    6. 构建 installer\out\SteamControllerDesk-1.4.0.msi，并打印路径与大小。

    本脚本只构建安装包，不会安装 MSI，也不会写真实的 Steam 目录或计划任务。
#>
[CmdletBinding()]
param(
    [string]$DotnetPath = (Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'),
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
$scriptsDir = Join-Path $root 'scripts'
$ensureSdl = Join-Path $scriptsDir 'ensure-sdl3.ps1'
$buildScript = Join-Path $scriptsDir 'build.ps1'
$publishDir = Join-Path $root 'publish'
$toolsDir = Join-Path $PSScriptRoot '.tools'
$outDir = Join-Path $PSScriptRoot 'out'
$appProject = Join-Path $root 'src\DeskMouse.App\DeskMouse.App.csproj'
$cliProject = Join-Path $root 'src\DeskMouse.Cli\DeskMouse.Cli.csproj'
$wix = Join-Path $toolsDir 'wix.exe'
$msi = Join-Path $outDir 'SteamControllerDesk-1.4.0.msi'

if ([string]::IsNullOrWhiteSpace($DotnetPath) -or -not (Test-Path -LiteralPath $DotnetPath)) {
    $dotnetCommand = Get-Command dotnet.exe -ErrorAction SilentlyContinue
    if ($null -eq $dotnetCommand -or [string]::IsNullOrWhiteSpace($dotnetCommand.Source)) {
        throw '找不到 dotnet.exe。请安装 .NET 8 SDK，或用 -DotnetPath 指定可执行文件路径。'
    }

    $DotnetPath = $dotnetCommand.Source
}
$DotnetPath = (Resolve-Path -LiteralPath $DotnetPath).Path

foreach ($requiredPath in @($ensureSdl, $buildScript, $appProject, $cliProject)) {
    if (-not (Test-Path -LiteralPath $requiredPath)) {
        throw "缺少构建输入：$requiredPath"
    }
}

# 发布 App 后必须存在的 WinUI / SDL3 文件；缺任何一个都说明发布不完整。
$requiredAppFiles = @(
    'DeskMouse.exe',
    'DeskMouse.pri',
    'App.xbf',
    'MainWindow.xbf',
    'SDL3.dll'
)

# App 与 CLI 合并发布到同一目录后必须同时存在的文件（含两份 .deps.json / .runtimeconfig.json）。
$requiredMergedFiles = @(
    'DeskMouse.exe',
    'DeskMouse.dll',
    'DeskMouse.deps.json',
    'DeskMouse.runtimeconfig.json',
    'DeskMouse.pri',
    'App.xbf',
    'MainWindow.xbf',
    'SDL3.dll',
    'Assets\DeskMouse.ico',
    'DeskMouse.Core.dll',
    'DeskMouse.SteamSync.dll',
    'DeskMouse.Cli.exe',
    'DeskMouse.Cli.dll',
    'DeskMouse.Cli.deps.json',
    'DeskMouse.Cli.runtimeconfig.json'
)

Write-Host ''
Write-Host '================ [1/6] 确保 SDL3.dll 就位 ================' -ForegroundColor Cyan
& $ensureSdl
if ($LASTEXITCODE -ne 0) {
    throw "ensure-sdl3.ps1 失败（退出码 $LASTEXITCODE）。"
}

if (-not $SkipTests) {
    Write-Host ''
    Write-Host '================ [2/6] 编译并运行三套离线测试 ================' -ForegroundColor Cyan
    & $buildScript -DotnetPath $DotnetPath
    if ($LASTEXITCODE -ne 0) {
        throw "scripts\build.ps1 失败（退出码 $LASTEXITCODE），已中止 MSI 打包。"
    }
}
else {
    Write-Host ''
    Write-Host '================ [2/6] 已指定 -SkipTests，跳过编译与三套离线测试 ================' -ForegroundColor Yellow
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

foreach ($file in $requiredAppFiles) {
    if (-not (Test-Path -LiteralPath (Join-Path $publishDir $file) -PathType Leaf)) {
        throw "App 发布目录缺少必需文件：$file（WinUI 3 非打包应用缺 PRI/XBF 会无法启动；缺 SDL3.dll 会无法读取手柄）。"
    }
}
Write-Host ("Desktop App 发布校验通过：{0}" -f ($requiredAppFiles -join '、'))

Write-Host ''
Write-Host '================ [4/6] 发布 DeskMouse.Cli 到同一 publish 目录并自检 ================' -ForegroundColor Cyan
& $DotnetPath publish $cliProject -c Release -r win-x64 --self-contained false -p:Platform=x64 -o $publishDir --nologo
if ($LASTEXITCODE -ne 0) {
    throw "DeskMouse.Cli 发布失败（退出码 $LASTEXITCODE）。"
}

foreach ($file in $requiredMergedFiles) {
    if (-not (Test-Path -LiteralPath (Join-Path $publishDir $file) -PathType Leaf)) {
        throw "合并发布目录缺少必需文件：$file（App 与 CLI 的 .deps.json/.runtimeconfig.json 必须各自保留）。"
    }
}
Write-Host '合并发布校验通过：App/CLI 的 exe、WinUI PRI/XBF、SDL3.dll、共享库与两份 deps/runtimeconfig 均存在。'

$cliExe = Join-Path $publishDir 'DeskMouse.Cli.exe'
$schemaText = (& $cliExe schema --json 2>&1 | Out-String)
$schemaExit = $LASTEXITCODE
if ($schemaExit -ne 0) {
    throw "合并发布目录中的 DeskMouse.Cli.exe schema --json 失败（退出码 $schemaExit）。"
}

try {
    $schema = $schemaText | ConvertFrom-Json
}
catch {
    throw "DeskMouse.Cli.exe schema --json 的输出不是合法 JSON：$($_.Exception.Message)"
}

if ($schema.tool -ne 'DeskMouse.Cli' -or $schema.version -ne '1.4.0') {
    throw "DeskMouse.Cli.exe schema --json 返回了非预期内容（tool=$($schema.tool)，version=$($schema.version)）。"
}

$commandCount = @($schema.commands).Count
Write-Host "合并发布目录自检通过：DeskMouse.Cli.exe schema --json（tool=$($schema.tool)，version=$($schema.version)，commands=$commandCount）。"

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

# 受限环境（例如 DSH 沙箱）可能拒绝在系统 %TEMP% 下创建 WiX 的随机临时子目录，
# 报错“Access to the path ... wix-ir is denied”。把 WiX 的 TEMP 与中间目录固定到
# installer\out\wix-temp（out 已被 .gitignore 忽略）即可稳定构建，不改变 MSI 内容。
$wixTempRoot = Join-Path $outDir 'wix-temp'
if (Test-Path -LiteralPath $wixTempRoot) {
    Remove-Item -LiteralPath $wixTempRoot -Recurse -Force
}
New-Item -ItemType Directory -Path $wixTempRoot -Force | Out-Null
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
