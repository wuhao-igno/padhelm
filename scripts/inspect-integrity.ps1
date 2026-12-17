#Requires -Version 5.1
<#
.SYNOPSIS
    只读查看指定进程的 Windows 令牌完整性级别（排查 UIPI 拦截用）。

.DESCRIPTION
    接收一个或多个进程名（支持通配符），对每个匹配的进程调用
    OpenProcess( PROCESS_QUERY_LIMITED_INFORMATION ) + OpenProcessToken + GetTokenInformation
    读取 TokenIntegrityLevel，并把 SID 翻译成中文级别。

    典型用途：比较 DeskMouse.exe（高完整性）与豆包输入法 ImeService.exe（可能更高）
    以及 Steam.exe 的完整性级别，判断“Steam 接管后左击悬浮按钮不生效”是否与 UIPI 有关。
    本脚本只查询，不修改进程、不改变任何窗口状态。

.PARAMETER Name
    进程名（不带 .exe，支持通配符）。默认同时查看 DeskMouse 与 ImeService。

.EXAMPLE
    pwsh -File .\scripts\inspect-integrity.ps1 -Name DeskMouse,ImeService,steam,explorer

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\inspect-integrity.ps1 -Name ImeService
#>
[CmdletBinding()]
param(
    [string[]]$Name = @('DeskMouse', 'ImeService')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# 通过 `pwsh -File` 传参时，`-Name A,B` 会被当成一个字符串；这里兼容逗号分隔写法。
$Name = @(
    $Name |
        ForEach-Object { $_ -split ',' } |
        ForEach-Object { $_.Trim().Trim('''', '"') } |
        Where-Object { -not [string]::IsNullOrWhiteSpace($_) }
)

if ($Name.Count -eq 0) {
    Write-Host '没有指定要检查的进程名。示例：-Name DeskMouse,ImeService,steam'
    exit 2
}

if (-not ('DeskMouse.Diagnostics.ProcessIntegrity' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

namespace DeskMouse.Diagnostics
{
    public static class ProcessIntegrity
    {
        private const uint ProcessQueryLimitedInformation = 0x1000;
        private const uint TokenQuery = 0x0008;
        private const int TokenIntegrityLevel = 25;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetTokenInformation(
            IntPtr tokenHandle, int tokenInformationClass, IntPtr tokenInformation, int tokenInformationLength, out int returnLength);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool ConvertSidToStringSidW(IntPtr sid, out IntPtr stringSid);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr hMem);

        /// <summary>返回进程令牌完整性级别的字符串 SID（如 S-1-16-12288）；失败时返回 ERROR:Win32码。</summary>
        public static string GetIntegrityLevelSid(int pid)
        {
            IntPtr processHandle = IntPtr.Zero;
            IntPtr tokenHandle = IntPtr.Zero;
            IntPtr buffer = IntPtr.Zero;
            IntPtr stringSid = IntPtr.Zero;
            try
            {
                processHandle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
                if (processHandle == IntPtr.Zero)
                {
                    return "ERROR:" + Marshal.GetLastWin32Error();
                }

                if (!OpenProcessToken(processHandle, TokenQuery, out tokenHandle))
                {
                    return "ERROR:" + Marshal.GetLastWin32Error();
                }

                int length = 0;
                GetTokenInformation(tokenHandle, TokenIntegrityLevel, IntPtr.Zero, 0, out length);
                int firstError = Marshal.GetLastWin32Error();
                if (length <= 0)
                {
                    return "ERROR:" + firstError;
                }

                buffer = Marshal.AllocHGlobal(length);
                if (!GetTokenInformation(tokenHandle, TokenIntegrityLevel, buffer, length, out length))
                {
                    return "ERROR:" + Marshal.GetLastWin32Error();
                }

                // TOKEN_MANDATORY_LABEL 的第一个字段是指向 SID 的指针（x64 下 8 字节对齐）。
                IntPtr sid = Marshal.ReadIntPtr(buffer);
                if (!ConvertSidToStringSidW(sid, out stringSid))
                {
                    return "ERROR:" + Marshal.GetLastWin32Error();
                }

                return Marshal.PtrToStringUni(stringSid) ?? string.Empty;
            }
            finally
            {
                if (stringSid != IntPtr.Zero) { LocalFree(stringSid); }
                if (buffer != IntPtr.Zero) { Marshal.FreeHGlobal(buffer); }
                if (tokenHandle != IntPtr.Zero) { CloseHandle(tokenHandle); }
                if (processHandle != IntPtr.Zero) { CloseHandle(processHandle); }
            }
        }
    }
}
'@
}

function Get-IntegrityLevelText {
    param([string]$Sid)

    if ($Sid.StartsWith('ERROR:', [System.StringComparison]::Ordinal)) {
        return "读取失败（$Sid）"
    }

    switch ($Sid) {
        'S-1-16-4096' { return 'Low / 低' }
        'S-1-16-8192' { return 'Medium / 中' }
        'S-1-16-8448' { return 'Medium Plus / 中高' }
        'S-1-16-12288' { return 'High / 高（管理员）' }
        'S-1-16-16384' { return 'System / 系统' }
        'S-1-16-20480' { return 'Protected Process / 受保护' }
        default { return "其他（$Sid）" }
    }
}

$processes = @(Get-Process -Name $Name -ErrorAction SilentlyContinue | Sort-Object Name, Id)
if ($processes.Count -eq 0) {
    Write-Host "没有找到进程：$($Name -join '、')"
    exit 0
}

$rows = foreach ($process in $processes) {
    $sid = [DeskMouse.Diagnostics.ProcessIntegrity]::GetIntegrityLevelSid($process.Id)
    $path = ''
    try {
        $path = $process.Path
    }
    catch {
        $path = '（无法读取路径）'
    }

    if ([string]::IsNullOrWhiteSpace($path)) {
        $path = '（无法读取路径）'
    }

    [pscustomobject]@{
        Name = $process.ProcessName
        Id = $process.Id
        Integrity = Get-IntegrityLevelText -Sid $sid
        Sid = $sid
        Path = $path
    }
}

$rows | Format-Table -AutoSize -Wrap
Write-Host ''
Write-Host '提示：完整性级别更高的窗口会通过 UIPI 拦截来自较低完整性进程的合成输入；普通桌面进程通常为 Medium，提权进程为 High。'
exit 0
