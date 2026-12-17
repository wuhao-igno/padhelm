using System.ComponentModel;
using System.Diagnostics;
using DeskMouse.Core.Config;

namespace DeskMouse.Core.Companion;

/// <summary>探测到的运行中关联进程信息。</summary>
public sealed record AudioHapticsProcessInfo(int Pid, string ProcessName, string? ExecutablePath);

/// <summary>音频转震动驱动（<c>音频转震动.exe</c>）状态快照。</summary>
public sealed class AudioHapticsStatus
{
    /// <summary>目标进程当前是否正在运行。</summary>
    public bool IsRunning { get; init; }

    /// <summary>运行中的主进程 PID；未运行时为 null。</summary>
    public int? Pid { get; init; }

    /// <summary>规范化后的配置可执行文件路径（未配置时为空字符串）。</summary>
    public string ExecutablePath { get; init; } = string.Empty;

    /// <summary>配置的可执行文件在磁盘上是否存在。</summary>
    public bool FileExists { get; init; }

    /// <summary>可执行文件同目录是否存在 USBPcapSetup-*.exe 安装包（仅作温和提示，绝不改动用户文件）。</summary>
    public bool HasAutoInstallUsbpcapWarning { get; init; }

    /// <summary>面向用户/日志的中文状态或操作结果说明。</summary>
    public string Message { get; init; } = string.Empty;
}

/// <summary>
/// 音频转震动进程与文件探针抽象，便于在离线单元测试中用 mock 替身验证，
/// 避免真实拉起外部可执行文件。
/// </summary>
public interface IAudioHapticsProcessOps
{
    /// <summary>检查文件是否存在。</summary>
    bool FileExists(string path);

    /// <summary>检查目录中是否存在匹配通配符的顶层文件（纯只读）。</summary>
    bool HasMatchingFile(string directory, string searchPattern);

    /// <summary>查找正在运行的匹配进程（按规范化路径或默认进程名匹配）。</summary>
    IReadOnlyList<AudioHapticsProcessInfo> FindMatchingProcesses(string? normalizedExecutablePath, string defaultProcessName);

    /// <summary>启动进程并返回新进程 PID。</summary>
    int StartProcess(ProcessStartInfo startInfo);

    /// <summary>判断指定 PID 的进程是否仍在运行。</summary>
    bool IsProcessAlive(int pid);

    /// <summary>向进程主窗口发送关闭请求（WM_CLOSE），返回是否成功投递。</summary>
    bool TryCloseMainWindow(int pid);

    /// <summary>等待进程在指定毫秒数内退出；已退出返回 true，超时仍存活返回 false。</summary>
    bool WaitForExit(int pid, int timeoutMs);

    /// <summary>强制终止整个进程树（优雅关闭超时后的兜底）。</summary>
    void KillProcessTree(int pid);
}

/// <summary>默认的 Windows 进程与文件系统实现。</summary>
public sealed class DefaultAudioHapticsProcessOps : IAudioHapticsProcessOps
{
    /// <inheritdoc />
    public bool FileExists(string path)
    {
        return !string.IsNullOrWhiteSpace(path) && File.Exists(path);
    }

    /// <inheritdoc />
    public bool HasMatchingFile(string directory, string searchPattern)
    {
        if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(searchPattern))
        {
            return false;
        }

        try
        {
            return Directory.Exists(directory)
                   && Directory.EnumerateFiles(directory, searchPattern, SearchOption.TopDirectoryOnly).Any();
        }
        catch
        {
            return false;
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<AudioHapticsProcessInfo> FindMatchingProcesses(
        string? normalizedExecutablePath, string defaultProcessName)
    {
        var result = new List<AudioHapticsProcessInfo>();
        Process[] processes;
        try
        {
            processes = Process.GetProcesses();
        }
        catch
        {
            return result;
        }

        foreach (var proc in processes)
        {
            try
            {
                if (IsProcessExitedSafe(proc))
                {
                    continue;
                }

                var procName = SafeGetProcessName(proc);
                var modulePath = TryGetNormalizedModulePath(proc);
                var pathMatched = !string.IsNullOrWhiteSpace(normalizedExecutablePath)
                                  && !string.IsNullOrWhiteSpace(modulePath)
                                  && string.Equals(modulePath, normalizedExecutablePath, StringComparison.OrdinalIgnoreCase);
                var nameMatched = !string.IsNullOrWhiteSpace(defaultProcessName)
                                  && string.Equals(procName, defaultProcessName, StringComparison.OrdinalIgnoreCase);

                if (pathMatched || nameMatched)
                {
                    result.Add(new AudioHapticsProcessInfo(proc.Id, procName, modulePath));
                }
            }
            catch
            {
                // 进程在枚举瞬间退出或无权限读取时忽略。
            }
            finally
            {
                proc.Dispose();
            }
        }

        result.Sort((a, b) => a.Pid.CompareTo(b.Pid));
        return result;
    }

    /// <inheritdoc />
    public int StartProcess(ProcessStartInfo startInfo)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        using var process = Process.Start(startInfo)
                            ?? throw new InvalidOperationException("系统未返回新启动的进程句柄。");
        return process.Id;
    }

    /// <inheritdoc />
    public bool IsProcessAlive(int pid)
    {
        if (pid <= 0)
        {
            return false;
        }

        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (Win32Exception)
        {
            return true;
        }
    }

    /// <inheritdoc />
    public bool TryCloseMainWindow(int pid)
    {
        if (pid <= 0)
        {
            return false;
        }

        try
        {
            using var process = Process.GetProcessById(pid);
            if (process.HasExited)
            {
                return false;
            }

            return process.CloseMainWindow();
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (Win32Exception)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public bool WaitForExit(int pid, int timeoutMs)
    {
        if (pid <= 0)
        {
            return true;
        }

        try
        {
            using var process = Process.GetProcessById(pid);
            return process.WaitForExit(Math.Max(0, timeoutMs));
        }
        catch (ArgumentException)
        {
            return true;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
        catch (Win32Exception)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public void KillProcessTree(int pid)
    {
        if (pid <= 0)
        {
            return;
        }

        try
        {
            using var process = Process.GetProcessById(pid);
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (ArgumentException)
        {
            // 进程已退出。
        }
        catch (InvalidOperationException)
        {
            // 进程已退出。
        }
    }

    private static bool IsProcessExitedSafe(Process proc)
    {
        try
        {
            return proc.HasExited;
        }
        catch (Win32Exception)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    private static string SafeGetProcessName(Process proc)
    {
        try
        {
            return proc.ProcessName ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string? TryGetNormalizedModulePath(Process proc)
    {
        try
        {
            var raw = proc.MainModule?.FileName;
            return string.IsNullOrWhiteSpace(raw) ? null : Path.GetFullPath(raw);
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>
/// 音频转震动驱动（<c>音频转震动.exe</c>）联动管理器：
/// 提供状态检测（含同目录 USBPcapSetup 安装包提醒）、防双开启动（自动注入 <c>SC_LIZARD_RESCUE=0</c>）
/// 以及优雅关闭（优先 <c>CloseMainWindow()</c> 等 1500ms，超时再强杀进程树）。
/// </summary>
public sealed class AudioHapticsManager
{
    /// <summary>默认的音频转震动进程名（不含 .exe）。</summary>
    public const string DefaultProcessName = "音频转震动";

    /// <summary>同目录 USBPcap 安装包匹配模式（仅作只读提示，绝不修改用户文件）。</summary>
    public const string UsbpcapSetupPattern = "USBPcapSetup-*.exe";

    /// <summary>抑制 8 秒 Lizard 兜底恢复的环境变量名。</summary>
    public const string LizardRescueEnvVar = "SC_LIZARD_RESCUE";

    /// <summary>优雅关闭等待超时（毫秒）。</summary>
    public const int GracefulStopTimeoutMs = 1500;

    /// <summary>启动后确认进程存活的等待时间（毫秒）。</summary>
    public const int StartupConfirmTimeoutMs = 250;

    private readonly IAudioHapticsProcessOps _processOps;

    /// <summary>使用默认 Windows 进程实现创建管理器。</summary>
    public AudioHapticsManager()
        : this(new DefaultAudioHapticsProcessOps())
    {
    }

    /// <summary>使用指定的进程操作抽象创建管理器（用于离线单元测试）。</summary>
    public AudioHapticsManager(IAudioHapticsProcessOps processOps)
    {
        _processOps = processOps ?? throw new ArgumentNullException(nameof(processOps));
    }

    /// <summary>查询当前运行状态、文件存在性与同目录 USBPcap 安装包提示。</summary>
    public AudioHapticsStatus GetStatus(AudioHapticsConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var (normalizedPath, fileExists, hasUsbpcapWarning) = InspectPath(config.ExecutablePath);
        var running = _processOps.FindMatchingProcesses(
            normalizedPath.Length > 0 ? normalizedPath : null,
            DefaultProcessName);

        if (running.Count > 0)
        {
            var pid = running[0].Pid;
            return new AudioHapticsStatus
            {
                IsRunning = true,
                Pid = pid,
                ExecutablePath = normalizedPath,
                FileExists = fileExists,
                HasAutoInstallUsbpcapWarning = hasUsbpcapWarning,
                Message = $"音频转震动运行中（PID {pid}）。",
            };
        }

        if (normalizedPath.Length == 0)
        {
            return new AudioHapticsStatus
            {
                IsRunning = false,
                Pid = null,
                ExecutablePath = string.Empty,
                FileExists = false,
                HasAutoInstallUsbpcapWarning = false,
                Message = "未配置音频转震动程序路径。",
            };
        }

        if (!fileExists)
        {
            return new AudioHapticsStatus
            {
                IsRunning = false,
                Pid = null,
                ExecutablePath = normalizedPath,
                FileExists = false,
                HasAutoInstallUsbpcapWarning = hasUsbpcapWarning,
                Message = $"未找到音频转震动程序：{normalizedPath}",
            };
        }

        return new AudioHapticsStatus
        {
            IsRunning = false,
            Pid = null,
            ExecutablePath = normalizedPath,
            FileExists = true,
            HasAutoInstallUsbpcapWarning = hasUsbpcapWarning,
            Message = "音频转震动已停止。",
        };
    }

    /// <summary>
    /// 启动音频转震动驱动：若已运行则幂等返回（防双开）；否则校验文件存在、设置工作目录并按配置注入
    /// <c>SC_LIZARD_RESCUE=0</c>，拉起后短等待确认进程存活。
    /// </summary>
    public AudioHapticsStatus Start(AudioHapticsConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var (normalizedPath, fileExists, hasUsbpcapWarning) = InspectPath(config.ExecutablePath);
        var existing = _processOps.FindMatchingProcesses(
            normalizedPath.Length > 0 ? normalizedPath : null,
            DefaultProcessName);
        if (existing.Count > 0)
        {
            var pid = existing[0].Pid;
            return new AudioHapticsStatus
            {
                IsRunning = true,
                Pid = pid,
                ExecutablePath = normalizedPath,
                FileExists = fileExists,
                HasAutoInstallUsbpcapWarning = hasUsbpcapWarning,
                Message = $"音频转震动已在运行中（PID {pid}），已幂等跳过重复启动。",
            };
        }

        if (normalizedPath.Length == 0)
        {
            return new AudioHapticsStatus
            {
                IsRunning = false,
                Pid = null,
                ExecutablePath = string.Empty,
                FileExists = false,
                HasAutoInstallUsbpcapWarning = false,
                Message = "无法启动：未配置音频转震动程序路径。",
            };
        }

        if (!fileExists)
        {
            return new AudioHapticsStatus
            {
                IsRunning = false,
                Pid = null,
                ExecutablePath = normalizedPath,
                FileExists = false,
                HasAutoInstallUsbpcapWarning = hasUsbpcapWarning,
                Message = $"无法启动：未找到音频转震动程序 {normalizedPath}。",
            };
        }

        var workingDirectory = Path.GetDirectoryName(normalizedPath) ?? string.Empty;
        var startInfo = new ProcessStartInfo
        {
            FileName = normalizedPath,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
        };
        if (config.DisableLizardRescue)
        {
            startInfo.Environment[LizardRescueEnvVar] = "0";
        }

        int launchedPid;
        try
        {
            launchedPid = _processOps.StartProcess(startInfo);
        }
        catch (Exception ex)
        {
            return new AudioHapticsStatus
            {
                IsRunning = false,
                Pid = null,
                ExecutablePath = normalizedPath,
                FileExists = true,
                HasAutoInstallUsbpcapWarning = hasUsbpcapWarning,
                Message = $"启动音频转震动失败：{ex.Message}",
            };
        }

        // WaitForExit 在确认窗内提前退出时返回 true；若超时仍运行则返回 false。
        var exitedEarly = _processOps.WaitForExit(launchedPid, StartupConfirmTimeoutMs);
        var alive = !exitedEarly && _processOps.IsProcessAlive(launchedPid);
        if (!alive)
        {
            return new AudioHapticsStatus
            {
                IsRunning = false,
                Pid = null,
                ExecutablePath = normalizedPath,
                FileExists = true,
                HasAutoInstallUsbpcapWarning = hasUsbpcapWarning,
                Message = "音频转震动启动后已退出，请检查驱动状态或设备连接。",
            };
        }

        return new AudioHapticsStatus
        {
            IsRunning = true,
            Pid = launchedPid,
            ExecutablePath = normalizedPath,
            FileExists = true,
            HasAutoInstallUsbpcapWarning = hasUsbpcapWarning,
            Message = $"音频转震动已启动（PID {launchedPid}）。",
        };
    }

    /// <summary>
    /// 优雅关闭音频转震动驱动：优先调用 <c>CloseMainWindow()</c> 并等待最多 1500ms，
    /// 超时再强杀进程树；未运行时幂等返回。
    /// </summary>
    public AudioHapticsStatus Stop(AudioHapticsConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var (normalizedPath, fileExists, hasUsbpcapWarning) = InspectPath(config.ExecutablePath);
        var running = _processOps.FindMatchingProcesses(
            normalizedPath.Length > 0 ? normalizedPath : null,
            DefaultProcessName);

        if (running.Count == 0)
        {
            return new AudioHapticsStatus
            {
                IsRunning = false,
                Pid = null,
                ExecutablePath = normalizedPath,
                FileExists = fileExists,
                HasAutoInstallUsbpcapWarning = hasUsbpcapWarning,
                Message = "音频转震动未在运行。",
            };
        }

        var forcedKill = false;
        foreach (var proc in running)
        {
            var closedGracefully = _processOps.TryCloseMainWindow(proc.Pid)
                                   && _processOps.WaitForExit(proc.Pid, GracefulStopTimeoutMs);

            if (!closedGracefully && _processOps.IsProcessAlive(proc.Pid))
            {
                _processOps.KillProcessTree(proc.Pid);
                _processOps.WaitForExit(proc.Pid, 500);
                forcedKill = true;
            }
        }

        var remaining = _processOps.FindMatchingProcesses(
            normalizedPath.Length > 0 ? normalizedPath : null,
            DefaultProcessName);
        if (remaining.Count > 0)
        {
            return new AudioHapticsStatus
            {
                IsRunning = true,
                Pid = remaining[0].Pid,
                ExecutablePath = normalizedPath,
                FileExists = fileExists,
                HasAutoInstallUsbpcapWarning = hasUsbpcapWarning,
                Message = $"音频转震动关闭未完全退出（仍有进程 PID {remaining[0].Pid} 存活）。",
            };
        }

        return new AudioHapticsStatus
        {
            IsRunning = false,
            Pid = null,
            ExecutablePath = normalizedPath,
            FileExists = fileExists,
            HasAutoInstallUsbpcapWarning = hasUsbpcapWarning,
            Message = forcedKill
                ? "音频转震动未在 1500ms 内响应优雅关闭，已强制终止进程树。"
                : "已优雅关闭音频转震动。",
        };
    }

    private (string NormalizedPath, bool FileExists, bool HasUsbpcapWarning) InspectPath(string? rawPath)
    {
        var trimmed = (rawPath ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return (string.Empty, false, false);
        }

        string normalized;
        try
        {
            normalized = Path.GetFullPath(trimmed);
        }
        catch
        {
            return (trimmed, false, false);
        }

        var fileExists = _processOps.FileExists(normalized);
        var directory = Path.GetDirectoryName(normalized) ?? string.Empty;
        var hasUsbpcapWarning = !string.IsNullOrWhiteSpace(directory)
                                && _processOps.HasMatchingFile(directory, UsbpcapSetupPattern);
        return (normalized, fileExists, hasUsbpcapWarning);
    }
}
