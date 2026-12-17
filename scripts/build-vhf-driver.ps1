#Requires -Version 5.1
<#
.SYNOPSIS
    本地编译 DeskMouse UMDF2 + VHF 复合虚拟 HID 驱动并生成 Catalog (.cat)。

.DESCRIPTION
    1. 定位 VS 2022 BuildTools（vcvars64.bat）与 Windows 11 SDK 10.0.26100.0。
    2. 如 native\.wdk\ 下尚未缓存官方 NuGet 包 Microsoft.Windows.WDK.x64，自动下载并解压到
       native\.wdk\（该目录已被 .gitignore 忽略，绝不提交进 Git）。
    3. 使用 MSVC x64 编译链接 native\DeskMouse.VhfHid\DeskMouseVhfHid.c，
       产出 native\DeskMouse.VhfHid\out\x64\DeskMouseVhfHid.dll。
    4. 复制 DeskMouseVhfHid.inf，调用 WDK InfVerif.exe 校验 INF，并调用 Inf2Cat.exe 生成
       deskmousevhfhid.cat。
    5. 如指定 -Sign，则使用当前用户个人证书库（CurrentUser\My）中的
       CN=DeskMouse Local VHF Driver 代码签名证书签名 .dll 与 .cat，并导出公钥 .cer；
       绝不修改 LocalMachine\Root，私钥绝不落盘进仓库。

    仅使用 Windows PowerShell 5.1 与 PowerShell 7 均支持的语法。
#>
[CmdletBinding()]
param(
    [switch]$Sign,
    [string]$SdkVersion = '10.0.26100.0',
    [string]$WdkPackageVersion = '10.0.26100.6584'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

try {
    [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
}
catch {
    # 非交互宿主忽略编码设置失败。
}

$deskMouseRoot = Split-Path -Parent $PSScriptRoot
$driverSrcDir = Join-Path $deskMouseRoot 'native\DeskMouse.VhfHid'
$wdkCacheDir = Join-Path $deskMouseRoot 'native\.wdk'
$outDir = Join-Path $driverSrcDir 'out\x64'
$objDir = Join-Path $driverSrcDir 'out\obj-x64'

$cFile = Join-Path $driverSrcDir 'DeskMouseVhfHid.c'
$hFile = Join-Path $driverSrcDir 'DeskMouseVhfHid.h'
$infFile = Join-Path $driverSrcDir 'DeskMouseVhfHid.inf'

foreach ($required in @($cFile, $hFile, $infFile)) {
    if (-not (Test-Path -LiteralPath $required -PathType Leaf)) {
        throw "缺少驱动源文件：$required"
    }
}

# 1. 定位 VS 2022 vcvars64.bat
$vcvarsCandidates = @(
    'C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\VC\Auxiliary\Build\vcvars64.bat',
    'C:\Program Files\Microsoft Visual Studio\2022\BuildTools\VC\Auxiliary\Build\vcvars64.bat',
    'C:\Program Files\Microsoft Visual Studio\2022\Community\VC\Auxiliary\Build\vcvars64.bat',
    'C:\Program Files\Microsoft Visual Studio\2022\Professional\VC\Auxiliary\Build\vcvars64.bat',
    'C:\Program Files\Microsoft Visual Studio\2022\Enterprise\VC\Auxiliary\Build\vcvars64.bat'
)

$vcvars64 = $vcvarsCandidates | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
if ([string]::IsNullOrWhiteSpace($vcvars64)) {
    throw '找不到 VS 2022 vcvars64.bat。请安装 Visual Studio 2022 BuildTools（C++ x64 工具链）。'
}

# 2. 定位 Windows 11 SDK
$kitsRoot = 'C:\Program Files (x86)\Windows Kits\10'
$sdkIncludeRoot = Join-Path $kitsRoot "Include\$SdkVersion"
$sdkLibRoot = Join-Path $kitsRoot "Lib\$SdkVersion"
$sdkBinX64 = Join-Path $kitsRoot "bin\$SdkVersion\x64"

if (-not (Test-Path -LiteralPath $sdkIncludeRoot) -or -not (Test-Path -LiteralPath $sdkLibRoot)) {
    throw "找不到 Windows SDK $SdkVersion：$kitsRoot"
}

$vhfHeader = Join-Path $sdkIncludeRoot 'shared\vhf.h'
if (-not (Test-Path -LiteralPath $vhfHeader -PathType Leaf)) {
    throw "找不到 vhf.h：$vhfHeader"
}

# 3. 准备 Microsoft.Windows.WDK.x64 NuGet 缓存（位于 gitignored 的 native\.wdk\）
$wdkRoot = Join-Path $wdkCacheDir "Microsoft.Windows.WDK.x64.$WdkPackageVersion"
$wdkUmLib = Join-Path $wdkRoot "c\Lib\$SdkVersion\um\x64\VhfUm.lib"
$umdfVersion = '2.15'
$wdkUmdfInc = Join-Path $wdkRoot "c\Include\wdf\umdf\$umdfVersion"
$wdkUmdfLib = Join-Path $wdkRoot "c\Lib\wdf\umdf\x64\$umdfVersion"
$wdkIncShared = Join-Path $wdkRoot "c\Include\$SdkVersion\shared"
$wdkIncUm = Join-Path $wdkRoot "c\Include\$SdkVersion\um"
$inf2CatExe = Join-Path $wdkRoot "c\bin\$SdkVersion\x86\Inf2Cat.exe"
$infVerifExe = Join-Path $wdkRoot "c\tools\$SdkVersion\x64\infverif.exe"

if (-not (Test-Path -LiteralPath $wdkUmLib -PathType Leaf) -or
    -not (Test-Path -LiteralPath (Join-Path $wdkUmdfInc 'wdf.h') -PathType Leaf) -or
    -not (Test-Path -LiteralPath $inf2CatExe -PathType Leaf)) {
    Write-Host "正在下载并缓存 Microsoft.Windows.WDK.x64 $WdkPackageVersion 到 $wdkCacheDir ..." -ForegroundColor Cyan
    New-Item -ItemType Directory -Path $wdkCacheDir -Force | Out-Null
    $nupkgPath = Join-Path $wdkCacheDir "Microsoft.Windows.WDK.x64.$WdkPackageVersion.nupkg"
    $zipTempPath = Join-Path $wdkCacheDir "wdk-$WdkPackageVersion-extract.zip"
    $extractTempDir = Join-Path $wdkCacheDir "extract-$WdkPackageVersion"

    $nupkgUrl = "https://api.nuget.org/v3-flatcontainer/microsoft.windows.wdk.x64/$WdkPackageVersion/microsoft.windows.wdk.x64.$WdkPackageVersion.nupkg"
    if (-not (Test-Path -LiteralPath $nupkgPath -PathType Leaf)) {
        $curl = Get-Command curl.exe -ErrorAction SilentlyContinue
        if ($null -ne $curl) {
            & $curl.Source --location --fail --silent --show-error --max-time 600 --output $nupkgPath $nupkgUrl
            if ($LASTEXITCODE -ne 0) {
                throw "通过 curl.exe 下载 WDK NuGet 包失败（退出码 $LASTEXITCODE）。"
            }
        }
        else {
            Invoke-WebRequest -Uri $nupkgUrl -OutFile $nupkgPath -TimeoutSec 600
        }
    }

    if (Test-Path -LiteralPath $extractTempDir) {
        Remove-Item -LiteralPath $extractTempDir -Recurse -Force
    }
    if (Test-Path -LiteralPath $wdkRoot) {
        Remove-Item -LiteralPath $wdkRoot -Recurse -Force
    }

    Copy-Item -LiteralPath $nupkgPath -Destination $zipTempPath -Force
    Expand-Archive -LiteralPath $zipTempPath -DestinationPath $extractTempDir -Force
    Remove-Item -LiteralPath $zipTempPath -Force
    Move-Item -LiteralPath $extractTempDir -Destination $wdkRoot -Force
}

foreach ($wdkRequired in @($wdkUmLib, (Join-Path $wdkUmdfInc 'wdf.h'), (Join-Path $wdkUmdfLib 'WdfDriverStubUm.lib'), $inf2CatExe, $infVerifExe)) {
    if (-not (Test-Path -LiteralPath $wdkRequired -PathType Leaf)) {
        throw "WDK 缓存不完整，缺少：$wdkRequired"
    }
}

# 清理残留临时压缩包
$staleZip = Join-Path $wdkCacheDir 'wdk.zip'
if (Test-Path -LiteralPath $staleZip) {
    Remove-Item -LiteralPath $staleZip -Force -ErrorAction SilentlyContinue
}

# 4. 准备输出与中间目录
if (Test-Path -LiteralPath $outDir) {
    Remove-Item -LiteralPath $outDir -Recurse -Force
}
if (Test-Path -LiteralPath $objDir) {
    Remove-Item -LiteralPath $objDir -Recurse -Force
}
New-Item -ItemType Directory -Path $outDir -Force | Out-Null
New-Item -ItemType Directory -Path $objDir -Force | Out-Null

$outDll = Join-Path $outDir 'DeskMouseVhfHid.dll'
$outPdb = Join-Path $objDir 'DeskMouseVhfHid.pdb'
$outInf = Join-Path $outDir 'DeskMouseVhfHid.inf'
$outCat = Join-Path $outDir 'deskmousevhfhid.cat'
$objFile = Join-Path $objDir 'DeskMouseVhfHid.obj'
$objPdb = Join-Path $objDir 'vc140.pdb'

Write-Host ''
Write-Host '================ [1/4] 编译 DeskMouseVhfHid.c (UMDF 2.15 + VHF x64) ================' -ForegroundColor Cyan
Write-Host "VS 环境：$vcvars64"
Write-Host "WDK 缓存：$wdkRoot"

$clArgs = @(
    '/nologo',
    '/utf-8',
    '/c',
    '/W4',
    '/WX',
    '/O2',
    '/Zi',
    '/MT',
    '/GS',
    '/guard:cf',
    '/sdl',
    '/D_AMD64_',
    '/DAMD64',
    '/DUNICODE',
    '/D_UNICODE',
    '/DWIN32_LEAN_AND_MEAN',
    '/D_ATL_NO_WIN_SUPPORT',
    '/DUMDF_VERSION_MAJOR=2',
    '/DUMDF_VERSION_MINOR=15',
    '/DNDEBUG',
    "/I`"$driverSrcDir`"",
    "/I`"$wdkUmdfInc`"",
    "/I`"$wdkIncUm`"",
    "/I`"$wdkIncShared`"",
    "/I`"$(Join-Path $sdkIncludeRoot 'um')`"",
    "/I`"$(Join-Path $sdkIncludeRoot 'shared')`"",
    "/I`"$(Join-Path $sdkIncludeRoot 'ucrt')`"",
    "/Fd`"$objPdb`"",
    "/Fo`"$objFile`"",
    "`"$cFile`""
) -join ' '

$linkArgs = @(
    '/NOLOGO',
    '/DLL',
    '/SUBSYSTEM:WINDOWS',
    '/MACHINE:X64',
    '/DEBUG',
    '/OPT:REF',
    '/OPT:ICF',
    '/GUARD:CF',
    '/DYNAMICBASE',
    '/NXCOMPAT',
    '/NODEFAULTLIB:kernel32.lib',
    '/NODEFAULTLIB:user32.lib',
    "/LIBPATH:`"$wdkUmdfLib`"",
    "/LIBPATH:`"$(Join-Path $wdkRoot "c\Lib\$SdkVersion\um\x64")`"",
    "/LIBPATH:`"$(Join-Path $sdkLibRoot 'um\x64')`"",
    "/LIBPATH:`"$(Join-Path $sdkLibRoot 'ucrt\x64')`"",
    "/OUT:`"$outDll`"",
    "/PDB:`"$outPdb`"",
    "/IMPLIB:`"$(Join-Path $objDir 'DeskMouseVhfHid.lib')`"",
    "`"$objFile`"",
    'WdfDriverStubUm.lib',
    'VhfUm.lib',
    'OneCoreUAP.lib',
    'ntdll.lib',
    'mincore.lib'
) -join ' '

$cmdLine = "`"$vcvars64`" >nul && cl.exe $clArgs && link.exe $linkArgs"
$buildOutput = & cmd.exe /c $cmdLine 2>&1
$buildExit = $LASTEXITCODE
foreach ($line in $buildOutput) {
    Write-Host $line
}
if ($buildExit -ne 0) {
    throw "DeskMouseVhfHid 编译或链接失败（退出码 $buildExit）。"
}

if (-not (Test-Path -LiteralPath $outDll -PathType Leaf)) {
    throw "编译未生成目标 DLL：$outDll"
}

Write-Host ''
Write-Host '================ [2/4] 校验导出表与复制 INF ================' -ForegroundColor Cyan
$exportCmd = "`"$vcvars64`" >nul && dumpbin.exe /EXPORTS `"$outDll`""
$exportOutput = & cmd.exe /c $exportCmd 2>&1 | Out-String
if ($LASTEXITCODE -ne 0 -or $exportOutput -notmatch 'FxDriverEntryUm') {
    Write-Host $exportOutput
    throw 'DeskMouseVhfHid.dll 导出表中未找到 FxDriverEntryUm。'
}
Write-Host '已确认导出函数：FxDriverEntryUm'

Copy-Item -LiteralPath $infFile -Destination $outInf -Force
Write-Host "已复制 INF：$outInf"

Write-Host ''
Write-Host '================ [3/4] 运行 InfVerif 校验 INF ================' -ForegroundColor Cyan
$infVerifOut = & $infVerifExe /w $outInf 2>&1
$infVerifExit = $LASTEXITCODE
foreach ($line in $infVerifOut) {
    Write-Host $line
}
if ($infVerifExit -ne 0) {
    throw "InfVerif 校验失败（退出码 $infVerifExit）。"
}

Write-Host ''
Write-Host '================ [4/4] 运行 Inf2Cat 生成 Catalog (.cat) ================' -ForegroundColor Cyan
$inf2CatArgs = @("/driver:$outDir", '/os:10_VB_X64,10_GE_X64', '/uselocaltime', '/verbose')
$inf2CatOut = & $inf2CatExe @inf2CatArgs 2>&1
$inf2CatExit = $LASTEXITCODE
if ($inf2CatExit -ne 0 -or -not (Test-Path -LiteralPath $outCat -PathType Leaf)) {
    # WDK NuGet 中的独立 Inf2Cat.exe 在部分主机环境缺少配置时会触发 NullReferenceException；
    # 若在 PowerShell 7 (.NET Core) 或本机有 pwsh，通过 Assembly.LoadFrom 调用其托管入口可稳定生成标准 .cat。
    if ($PSVersionTable.PSEdition -eq 'Core') {
        $inf2CatAsm = [System.Reflection.Assembly]::LoadFrom($inf2CatExe)
        $inf2CatExit = [int]$inf2CatAsm.EntryPoint.Invoke($null, @(, [string[]]$inf2CatArgs))
    }
    else {
        $pwshCmd = Get-Command pwsh.exe -ErrorAction SilentlyContinue
        if ($null -eq $pwshCmd) {
            foreach ($line in $inf2CatOut) {
                Write-Host $line
            }
            throw "Inf2Cat 生成 .cat 失败（退出码 $inf2CatExit）。"
        }

        $runnerScript = @"
`$asm = [System.Reflection.Assembly]::LoadFrom('$inf2CatExe')
`$code = [int]`$asm.EntryPoint.Invoke(`$null, @(, [string[]]@('/driver:$outDir', '/os:10_VB_X64,10_GE_X64', '/uselocaltime', '/verbose')))
exit `$code
"@
        $encoded = [Convert]::ToBase64String([System.Text.Encoding]::Unicode.GetBytes($runnerScript))
        & $pwshCmd.Source -NoProfile -EncodedCommand $encoded
        $inf2CatExit = $LASTEXITCODE
    }
}
else {
    foreach ($line in $inf2CatOut) {
        Write-Host $line
    }
}

if ($inf2CatExit -ne 0 -or -not (Test-Path -LiteralPath $outCat -PathType Leaf)) {
    throw "Inf2Cat 生成 .cat 失败（退出码 $inf2CatExit）。"
}

if ($Sign) {
    Write-Host ''
    Write-Host '================ [附加] 使用本地代码签名证书签名（仅 CurrentUser\My，不改 Root） ================' -ForegroundColor Cyan
    $signtool = Join-Path $sdkBinX64 'signtool.exe'
    if (-not (Test-Path -LiteralPath $signtool -PathType Leaf)) {
        throw "找不到 signtool.exe：$signtool"
    }

    $certSubject = 'CN=DeskMouse Local VHF Driver'
    $now = Get-Date
    $cert = Get-ChildItem -Path 'Cert:\CurrentUser\My' |
        Where-Object { $_.Subject -eq $certSubject -and $_.HasPrivateKey -and $_.NotAfter -gt $now.AddDays(30) } |
        Sort-Object NotAfter -Descending |
        Select-Object -First 1

    if ($null -eq $cert) {
        Write-Host "在 CurrentUser\My 创建新的自签代码签名证书：$certSubject ..."
        $cert = New-SelfSignedCertificate `
            -Type CodeSigningCert `
            -Subject $certSubject `
            -CertStoreLocation 'Cert:\CurrentUser\My' `
            -KeyExportPolicy NonExportable `
            -HashAlgorithm SHA256 `
            -NotAfter ($now.AddYears(5))
    }

    $outCer = Join-Path $outDir 'DeskMouseVhfHid.cer'
    Export-Certificate -Cert $cert -FilePath $outCer -Force | Out-Null
    Write-Host "已导出公钥证书：$outCer（指纹 $($cert.Thumbprint)）"

    foreach ($fileToSign in @($outDll, $outCat)) {
        & $signtool sign /fd SHA256 /sha1 $cert.Thumbprint $fileToSign
        if ($LASTEXITCODE -ne 0) {
            throw "signtool 签名失败：$fileToSign（退出码 $LASTEXITCODE）"
        }
    }
    Write-Host '已完成 .dll 与 .cat 的 SHA256 代码签名（未改动 LocalMachine\Root）。'
}

$dllInfo = Get-Item -LiteralPath $outDll
$catInfo = Get-Item -LiteralPath $outCat
$infInfo = Get-Item -LiteralPath $outInf

Write-Host ''
Write-Host '================ VHF 驱动构建成功 ================' -ForegroundColor Green
Write-Host ("  DLL：{0}（{1:N0} 字节）" -f $dllInfo.FullName, $dllInfo.Length)
Write-Host ("  INF：{0}（{1:N0} 字节）" -f $infInfo.FullName, $infInfo.Length)
Write-Host ("  CAT：{0}（{1:N0} 字节）" -f $catInfo.FullName, $catInfo.Length)
exit 0
