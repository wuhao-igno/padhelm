<#
.SYNOPSIS
确保 Steam Controller 桌面鼠使用的官方 SDL3.dll（3.4.22，win32-x64）已就位。

.DESCRIPTION
默认目标：<desk-mouse>/native/win-x64/SDL3.dll。
文件已存在时直接跳过；不存在时从 libsdl-org/SDL 的 GitHub Release 下载
SDL3-3.4.22-win32-x64.zip，校验官方 SHA-256 后只解压其中的 SDL3.dll，并清理临时 zip。

下载按 Invoke-WebRequest → curl.exe → Node fetch 依次回退（部分受限网络里
PowerShell 的 TLS 栈或 schannel 不可用，但 Node 的 fetch 仍可用）。

.PARAMETER Destination
可选：覆盖输出 DLL 路径。

.PARAMETER Force
已存在时也强制重新下载并替换。
#>
[CmdletBinding()]
param(
    [string]$Destination,
    [switch]$Force
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$deskMouseRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($Destination)) {
    $Destination = Join-Path $deskMouseRoot 'native\win-x64\SDL3.dll'
}
$Destination = [System.IO.Path]::GetFullPath($Destination)

if ((Test-Path -LiteralPath $Destination) -and -not $Force) {
    $existing = Get-Item -LiteralPath $Destination
    Write-Host "SDL3.dll 已存在，跳过下载：$Destination（$($existing.Length) 字节）"
    exit 0
}

$version = '3.4.22'
$zipName = "SDL3-$version-win32-x64.zip"
$url = "https://github.com/libsdl-org/SDL/releases/download/release-$version/$zipName"
# GitHub Release API 公布的官方资产 digest（sha256）。
$expectedSha256 = '274a51d063f1e66dc4a529af80e52e5f9de382be3f045b84f0560d76b277f417'

$tempRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('desk-mouse-sdl3-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tempRoot -Force | Out-Null
$zipPath = Join-Path $tempRoot $zipName
$stagingDll = Join-Path $tempRoot 'SDL3.dll'
$errors = [System.Collections.Generic.List[string]]::new()
$archive = $null

try {
    $downloaded = $false

    # 1) 常规 PowerShell 下载。
    try {
        Write-Host "正在下载 SDL3 $version（官方 GitHub Releases）..."
        Invoke-WebRequest -Uri $url -OutFile $zipPath -TimeoutSec 180
        if ((Test-Path -LiteralPath $zipPath) -and (Get-Item -LiteralPath $zipPath).Length -gt 0) {
            $downloaded = $true
        }
    }
    catch {
        $errors.Add("Invoke-WebRequest: $($_.Exception.Message)")
    }

    # 2) Windows 自带 curl.exe 回退。
    if (-not $downloaded) {
        try {
            $curl = Get-Command curl.exe -ErrorAction SilentlyContinue
            if ($null -ne $curl) {
                & $curl.Source --location --fail --silent --show-error --max-time 180 --output $zipPath $url
                $curlExit = $LASTEXITCODE
                if ($curlExit -eq 0 -and (Test-Path -LiteralPath $zipPath) -and (Get-Item -LiteralPath $zipPath).Length -gt 0) {
                    $downloaded = $true
                }
                else {
                    $errors.Add("curl.exe: 退出码 $curlExit")
                }
            }
        }
        catch {
            $errors.Add("curl.exe: $($_.Exception.Message)")
        }
    }

    # 3) Node fetch 回退（DSH 等受限 PowerShell 环境下可用）。
    if (-not $downloaded) {
        try {
            $node = $null
            $nodeCommand = Get-Command node.exe -ErrorAction SilentlyContinue
            if ($null -ne $nodeCommand) {
                $node = $nodeCommand.Source
            }
            elseif (-not [string]::IsNullOrWhiteSpace($env:DSH_NODE_EXECUTABLE) -and (Test-Path -LiteralPath $env:DSH_NODE_EXECUTABLE)) {
                $node = $env:DSH_NODE_EXECUTABLE
            }

            if (-not [string]::IsNullOrWhiteSpace($node)) {
                $nodeScript = Join-Path $tempRoot 'download.cjs'
                $js = @'
const fs = require('fs');
(async () => {
  const r = await fetch(process.argv[2], { signal: AbortSignal.timeout(180000) });
  if (!r.ok) throw new Error('HTTP ' + r.status);
  fs.writeFileSync(process.argv[3], Buffer.from(await r.arrayBuffer()));
})().catch((e) => { console.error(e && e.message ? e.message : String(e)); process.exit(1); });
'@
                Set-Content -LiteralPath $nodeScript -Value $js -Encoding UTF8
                & $node $nodeScript $url $zipPath
                $nodeExit = $LASTEXITCODE
                if ($nodeExit -eq 0 -and (Test-Path -LiteralPath $zipPath) -and (Get-Item -LiteralPath $zipPath).Length -gt 0) {
                    $downloaded = $true
                }
                else {
                    $errors.Add("Node fetch: 退出码 $nodeExit")
                }
            }
        }
        catch {
            $errors.Add("Node fetch: $($_.Exception.Message)")
        }
    }

    if (-not $downloaded) {
        throw "下载 SDL3 $version 失败。已尝试的方式：" + ($errors -join '；')
    }

    $actualHash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actualHash -ne $expectedSha256) {
        throw "SDL3 $version 压缩包 SHA-256 校验失败：期望 $expectedSha256，实际 $actualHash"
    }

    Write-Host "已下载 $zipName（$((Get-Item -LiteralPath $zipPath).Length) 字节），SHA-256 校验通过。"

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [System.IO.Compression.ZipFile]::OpenRead($zipPath)
    $entry = $archive.Entries | Where-Object { $_.FullName -match '(^|/)SDL3\.dll$' } | Select-Object -First 1
    if ($null -eq $entry) {
        throw "压缩包 $zipName 中找不到 SDL3.dll。"
    }

    [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $stagingDll, $true)
    $archive.Dispose()
    $archive = $null

    if (-not (Test-Path -LiteralPath $stagingDll) -or (Get-Item -LiteralPath $stagingDll).Length -le 0) {
        throw '解压 SDL3.dll 失败：文件为空。'
    }

    $destinationDirectory = Split-Path -Parent $Destination
    if (-not [string]::IsNullOrWhiteSpace($destinationDirectory)) {
        New-Item -ItemType Directory -Path $destinationDirectory -Force | Out-Null
    }

    Move-Item -LiteralPath $stagingDll -Destination $Destination -Force
    $final = Get-Item -LiteralPath $Destination
    Write-Host "SDL3.dll 已就位：$Destination（$($final.Length) 字节，SDL $version）"
}
catch {
    Write-Error -Message "ensure-sdl3.ps1 失败：$($_.Exception.Message)"
    exit 1
}
finally {
    if ($null -ne $archive) {
        try { $archive.Dispose() } catch { }
    }

    if (Test-Path -LiteralPath $tempRoot) {
        try { Remove-Item -LiteralPath $tempRoot -Recurse -Force -ErrorAction SilentlyContinue } catch { }
    }
}

# 首次下载也要向启用严格模式的上层脚本返回明确的退出码。
exit 0
