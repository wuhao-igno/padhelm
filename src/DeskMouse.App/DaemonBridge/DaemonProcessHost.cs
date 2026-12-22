using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace DeskMouse.App.DaemonBridge;

/// <summary>
/// 托管原生 Rust 核心 <c>desk-daemon.exe daemon --control-stdin</c> 的进程宿主：
/// <list type="bullet">
/// <item>优先从 <see cref="AppContext.BaseDirectory"/> 定位 <c>desk-daemon.exe</c>，开发期自动回退 <c>core-rs\target\release|debug</c>；</item>
/// <item>绑定 Windows Job Object（<c>JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE</c>），UI 异常崩溃时由内核立即回收子进程；</item>
/// <item>异步读取 stdout NDJSON 事件与 stderr 日志，通过强类型事件向 UI 广播；</item>
/// <item>异常退出时在 30 秒滑窗内最多退避重启 3 次，主动关闭时先发 <c>shutdown</c> 并关闭 stdin 等待最多 2000ms。</item>
/// </list>
/// </summary>
public sealed class DaemonProcessHost : IDisposable
{
    private const int MaxRestartsInWindow = 3;
    private static readonly TimeSpan RestartWindow = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan GracefulShutdownTimeout = TimeSpan.FromMilliseconds(2000);
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly object _lifecycleGate = new();
    private readonly SemaphoreSlim _stdinLock = new(1, 1);
    private readonly Queue<DateTimeOffset> _recentRestarts = new();
    private readonly CancellationTokenSource _disposeCts = new();

    private IntPtr _jobHandle = IntPtr.Zero;
    private Process? _process;
    private Task? _monitorTask;
    private bool _stopRequested;
    private bool _disposed;
    private int _sessionGeneration;

    /// <summary>收到守护进程就绪事件（pid, version）。</summary>
    public event Action<int, string>? ReadyReceived;

    /// <summary>收到守护进程状态变化或心跳事件。</summary>
    public event Action<DaemonRuntimeStatus>? StatusReceived;

    /// <summary>收到右扳机 8 扇区轮盘事件。</summary>
    public event Action<DaemonRadialEvent>? RadialEventReceived;
    public event Action<KeyboardFrame>? KeyboardReceived;
    public event Action<bool, string>? KeyboardModeReceived;
    public event Action<bool, string>? MicrophoneReceived;

    /// <summary>收到守护进程日志或宿主诊断日志（level: info/warn/error, message）。</summary>
    public event Action<string, string>? LogReceived;

    /// <summary>守护进程退出事件（exitCode）。</summary>
    public event Action<int>? ProcessExited;

    /// <summary>当前守护进程是否仍在运行。</summary>
    public bool IsRunning
    {
        get
        {
            lock (_lifecycleGate)
            {
                return _process is { HasExited: false };
            }
        }
    }

    /// <summary>当前托管守护进程的 PID（未运行或已退出时为 <see langword="null"/>）。</summary>
    public int? CurrentPid
    {
        get
        {
            lock (_lifecycleGate)
            {
                if (_process is { HasExited: false } proc)
                {
                    try
                    {
                        return proc.Id;
                    }
                    catch
                    {
                        return null;
                    }
                }

                return null;
            }
        }
    }

    /// <summary>
    /// 定位 <c>desk-daemon.exe</c>：
    /// 优先 <c>AppContext.BaseDirectory\desk-daemon.exe</c>，
    /// 开发期回退向上搜索 <c>core-rs\target\release\desk-daemon.exe</c> 与 <c>core-rs\target\debug\desk-daemon.exe</c>。
    /// </summary>
    public static string ResolveDaemonExecutablePath()
    {
        var baseCandidate = Path.Combine(AppContext.BaseDirectory, "desk-daemon.exe");
        if (File.Exists(baseCandidate))
        {
            return baseCandidate;
        }

        var searchRoots = new[]
        {
            AppContext.BaseDirectory,
            Environment.CurrentDirectory,
        };

        var relativeFallbacks = new[]
        {
            Path.Combine("core-rs", "target", "release", "desk-daemon.exe"),
            Path.Combine("core-rs", "target", "debug", "desk-daemon.exe"),
        };

        foreach (var relative in relativeFallbacks)
        {
            foreach (var root in searchRoots)
            {
                if (string.IsNullOrWhiteSpace(root))
                {
                    continue;
                }

                var dir = new DirectoryInfo(root);
                for (var depth = 0; depth < 8 && dir is not null; depth++)
                {
                    var candidate = Path.Combine(dir.FullName, relative);
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }

                    dir = dir.Parent;
                }
            }
        }

        throw new FileNotFoundException(
            $"未找到原生守护核心 desk-daemon.exe（已检查 {baseCandidate} 与 core-rs\\target\\release|debug）。",
            baseCandidate);
    }

    /// <summary>启动守护进程并建立 Job Object 绑定与控制管道。</summary>
    public void Start()
    {
        lock (_lifecycleGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_process is { HasExited: false })
            {
                return;
            }

            _stopRequested = false;
            EnsureJobObjectCreated();
            SpawnDaemonProcessLocked();
        }
    }

    /// <summary>发送暂停注入指令（<c>{"cmd":"pause"}</c>）。</summary>
    public Task SendPauseAsync(CancellationToken cancellationToken = default)
        => SendCommandJsonAsync("{\"cmd\":\"pause\"}", cancellationToken);

    /// <summary>发送恢复注入指令（<c>{"cmd":"resume"}</c>）。</summary>
    public Task SendResumeAsync(CancellationToken cancellationToken = default)
        => SendCommandJsonAsync("{\"cmd\":\"resume\"}", cancellationToken);

    /// <summary>发送立即热重载配置指令（<c>{"cmd":"reload"}</c>）。</summary>
    public Task SendReloadAsync(CancellationToken cancellationToken = default)
        => SendCommandJsonAsync("{\"cmd\":\"reload\"}", cancellationToken);

    /// <summary>发送手动礼让指令（<c>{"cmd":"yield","active":true|false}</c>）。</summary>
    public Task SendYieldAsync(bool active, CancellationToken cancellationToken = default)
        => SendCommandJsonAsync(active ? "{\"cmd\":\"yield\",\"active\":true}" : "{\"cmd\":\"yield\",\"active\":false}", cancellationToken);

    /// <summary>
    /// 优雅关闭守护进程：先发送 <c>{"cmd":"shutdown"}</c> 并关闭 stdin，
    /// 最多等待 2000ms 让 daemon 释放全部按键并按策略恢复 Lizard Mode，超时后强制终止。
    /// </summary>
    public async Task ShutdownGracefullyAsync()
    {
        Process? processToStop;
        Task? monitorToAwait;

        lock (_lifecycleGate)
        {
            if (_stopRequested && _process is null)
            {
                return;
            }

            _stopRequested = true;
            _sessionGeneration++;
            processToStop = _process;
            monitorToAwait = _monitorTask;
        }

        if (processToStop is not null)
        {
            await _stdinLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!processToStop.HasExited)
                {
                    try
                    {
                        await processToStop.StandardInput.WriteLineAsync("{\"cmd\":\"shutdown\"}").ConfigureAwait(false);
                        await processToStop.StandardInput.FlushAsync().ConfigureAwait(false);
                    }
                    catch
                    {
                        // 管道可能已关闭，继续关闭 stdin 并等待退出。
                    }

                    try
                    {
                        processToStop.StandardInput.Close();
                    }
                    catch
                    {
                        // 忽略关闭异常。
                    }
                }
            }
            finally
            {
                _stdinLock.Release();
            }

            try
            {
                using var timeoutCts = new CancellationTokenSource(GracefulShutdownTimeout);
                await processToStop.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    if (!processToStop.HasExited)
                    {
                        EmitLog("warn", "守护进程未在 2000ms 内完成优雅退出，正在强制结束。");
                        processToStop.Kill(entireProcessTree: true);
                        using var killWaitCts = new CancellationTokenSource(500);
                        await processToStop.WaitForExitAsync(killWaitCts.Token).ConfigureAwait(false);
                    }
                }
                catch
                {
                    // 尽力终止。
                }
            }
            catch
            {
                // 进程可能已退出。
            }
        }

        if (monitorToAwait is not null)
        {
            try
            {
                using var monitorWaitCts = new CancellationTokenSource(500);
                await monitorToAwait.WaitAsync(monitorWaitCts.Token).ConfigureAwait(false);
            }
            catch
            {
                // 忽略清理等待超时。
            }
        }

        lock (_lifecycleGate)
        {
            if (ReferenceEquals(_process, processToStop))
            {
                _process = null;
                _monitorTask = null;
            }
        }

        try
        {
            processToStop?.Dispose();
        }
        catch
        {
            // 忽略。
        }
    }

    public void Dispose()
    {
        lock (_lifecycleGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _stopRequested = true;
        }

        try
        {
            ShutdownGracefullyAsync().GetAwaiter().GetResult();
        }
        catch
        {
            // 退出阶段尽力清理。
        }

        try
        {
            _disposeCts.Cancel();
        }
        catch
        {
            // 忽略。
        }

        CloseJobObject();
        _disposeCts.Dispose();
        _stdinLock.Dispose();
    }

    private void SpawnDaemonProcessLocked()
    {
        var exePath = ResolveDaemonExecutablePath();
        var workingDir = Path.GetDirectoryName(exePath);
        if (string.IsNullOrWhiteSpace(workingDir))
        {
            workingDir = AppContext.BaseDirectory;
        }

        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            WorkingDirectory = workingDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8NoBom,
            StandardOutputEncoding = Utf8NoBom,
            StandardErrorEncoding = Utf8NoBom,
        };
        psi.ArgumentList.Add("daemon");
        psi.ArgumentList.Add("--control-stdin");

        var process = new Process
        {
            StartInfo = psi,
            EnableRaisingEvents = true,
        };

        if (!process.Start())
        {
            process.Dispose();
            throw new InvalidOperationException("无法启动原生守护进程 desk-daemon.exe。");
        }

        if (_jobHandle != IntPtr.Zero && !AssignProcessToJobObject(_jobHandle, process.Handle))
        {
            var err = Marshal.GetLastWin32Error();
            EmitLog("warn", $"绑定 Windows Job Object 失败（Win32 错误码 {err}），将在应用退出时执行显式清理。");
        }

        _process = process;
        var generation = ++_sessionGeneration;
        _monitorTask = Task.Run(() => MonitorProcessSessionAsync(process, generation));
    }

    public Task EnableKeyboardAsync() => SendCommandJsonAsync("{\"cmd\":\"keyboardEnable\"}", default);

    public Task SendKeyboardAsync(KeyboardFrame state, object action, long foreground = 0) =>
        SendCommandJsonAsync(JsonSerializer.Serialize(new
        {
            cmd = "keyboard", state.Session, state.Revision, action, foreground
        }, DaemonJson.Options), default);

    private async Task SendCommandJsonAsync(string jsonLine, CancellationToken cancellationToken)
    {
        Process? target;
        lock (_lifecycleGate)
        {
            if (_disposed || _stopRequested || _process is null || _process.HasExited)
            {
                return;
            }

            target = _process;
        }

        await _stdinLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed || _stopRequested || target.HasExited)
            {
                return;
            }

            await target.StandardInput.WriteLineAsync(jsonLine.AsMemory(), cancellationToken).ConfigureAwait(false);
            await target.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            EmitLog("warn", "向守护进程发送控制指令失败：" + ex.Message);
        }
        finally
        {
            _stdinLock.Release();
        }
    }

    private async Task MonitorProcessSessionAsync(Process process, int generation)
    {
        var stdoutTask = ReadStdoutLoopAsync(process);
        var stderrTask = ReadStderrLoopAsync(process);

        try
        {
            await process.WaitForExitAsync(_disposeCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch
        {
            // 继续读取剩余输出并清理。
        }

        try
        {
            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
        }
        catch
        {
            // 管道关闭阶段忽略读取异常。
        }

        var exitCode = -1;
        try
        {
            if (process.HasExited)
            {
                exitCode = process.ExitCode;
            }
        }
        catch
        {
            // 忽略读取退出码异常。
        }

        bool shouldAttemptRestart;
        lock (_lifecycleGate)
        {
            if (ReferenceEquals(_process, process))
            {
                _process = null;
            }

            shouldAttemptRestart = !_disposed && !_stopRequested && generation == _sessionGeneration;
        }

        try
        {
            process.Dispose();
        }
        catch
        {
            // 忽略。
        }

        try
        {
            ProcessExited?.Invoke(exitCode);
        }
        catch
        {
            // 事件订阅方异常不影响宿主调度。
        }

        if (!shouldAttemptRestart)
        {
            return;
        }

        await TryScheduleRestartAsync(exitCode, generation).ConfigureAwait(false);
    }

    private async Task TryScheduleRestartAsync(int exitCode, int expectedGeneration)
    {
        TimeSpan delay;
        int attemptCount;

        lock (_lifecycleGate)
        {
            if (_disposed || _stopRequested || expectedGeneration != _sessionGeneration)
            {
                return;
            }

            var now = DateTimeOffset.UtcNow;
            while (_recentRestarts.Count > 0 && now - _recentRestarts.Peek() > RestartWindow)
            {
                _recentRestarts.Dequeue();
            }

            if (_recentRestarts.Count >= MaxRestartsInWindow)
            {
                EmitLog(
                    "error",
                    $"守护进程异常退出（退出码 {exitCode}），30 秒内已连续重启 {MaxRestartsInWindow} 次，已停止自动重启。");
                return;
            }

            _recentRestarts.Enqueue(now);
            attemptCount = _recentRestarts.Count;
            delay = attemptCount switch
            {
                1 => TimeSpan.FromSeconds(1),
                2 => TimeSpan.FromSeconds(2),
                _ => TimeSpan.FromSeconds(4),
            };
        }

        EmitLog(
            "warn",
            $"守护进程意外退出（退出码 {exitCode}），将在 {delay.TotalSeconds:0} 秒后自动重启（30 秒内第 {attemptCount}/{MaxRestartsInWindow} 次）…");

        try
        {
            await Task.Delay(delay, _disposeCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        lock (_lifecycleGate)
        {
            if (_disposed || _stopRequested || expectedGeneration != _sessionGeneration)
            {
                return;
            }

            try
            {
                SpawnDaemonProcessLocked();
                EmitLog("info", "已自动重启 desk-daemon.exe 守护核心。");
            }
            catch (Exception ex)
            {
                EmitLog("error", "自动重启 desk-daemon.exe 失败：" + ex.Message);
            }
        }
    }

    private async Task ReadStdoutLoopAsync(Process process)
    {
        try
        {
            while (!_disposeCts.IsCancellationRequested)
            {
                var line = await process.StandardOutput.ReadLineAsync(_disposeCts.Token).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                DispatchControlLine(line);
            }
        }
        catch (OperationCanceledException)
        {
            // 正常取消。
        }
        catch (Exception ex)
        {
            if (!_stopRequested && !_disposed)
            {
                EmitLog("warn", "读取守护进程 stdout 异常：" + ex.Message);
            }
        }
    }

    private async Task ReadStderrLoopAsync(Process process)
    {
        try
        {
            while (!_disposeCts.IsCancellationRequested)
            {
                var line = await process.StandardError.ReadLineAsync(_disposeCts.Token).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                var trimmed = line.Trim();
                if (trimmed.Length == 0)
                {
                    continue;
                }

                EmitLog("warn", "[daemon stderr] " + trimmed);
            }
        }
        catch (OperationCanceledException)
        {
            // 正常取消。
        }
        catch
        {
            // 管道退出时忽略。
        }
    }

    private void DispatchControlLine(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("event", out var eventProp)
                || eventProp.ValueKind != JsonValueKind.String)
            {
                return;
            }

            var eventType = eventProp.GetString();
            switch (eventType)
            {
                case "ready":
                {
                    var pid = root.TryGetProperty("pid", out var pidProp) && pidProp.TryGetInt32(out var p) ? p : 0;
                    var version = root.TryGetProperty("version", out var verProp) && verProp.ValueKind == JsonValueKind.String
                        ? verProp.GetString() ?? string.Empty
                        : string.Empty;
                    ReadyReceived?.Invoke(pid, version);
                    break;
                }

                case "status":
                {
                    if (root.TryGetProperty("status", out var statusProp))
                    {
                        var status = statusProp.Deserialize<DaemonRuntimeStatus>(DaemonJson.Options);
                        if (status is not null)
                        {
                            StatusReceived?.Invoke(status);
                        }
                    }

                    break;
                }

                case "keyboard":
                    if (root.GetProperty("state").Deserialize<KeyboardFrame>(DaemonJson.Options) is { } frame)
                        KeyboardReceived?.Invoke(frame);
                    break;
                case "microphone":
                    MicrophoneReceived?.Invoke(root.GetProperty("ok").GetBoolean(),
                        root.GetProperty("message").GetString() ?? "");
                    break;
                case "keyboardMode":
                    KeyboardModeReceived?.Invoke(root.GetProperty("dualPad").GetBoolean(),
                        root.GetProperty("message").GetString() ?? "");
                    break;

                case "radial":
                {
                    var radial = root.Deserialize<DaemonRadialEvent>(DaemonJson.Options);
                    if (radial is not null)
                    {
                        RadialEventReceived?.Invoke(radial);
                    }

                    break;
                }

                case "log":
                {
                    var level = root.TryGetProperty("level", out var levelProp) && levelProp.ValueKind == JsonValueKind.String
                        ? levelProp.GetString() ?? "info"
                        : "info";
                    var message = root.TryGetProperty("message", out var msgProp) && msgProp.ValueKind == JsonValueKind.String
                        ? msgProp.GetString() ?? string.Empty
                        : string.Empty;
                    if (!string.IsNullOrWhiteSpace(message))
                    {
                        LogReceived?.Invoke(level, message);
                    }

                    break;
                }
            }
        }
        catch (Exception ex)
        {
            EmitLog("warn", $"解析守护进程控制事件失败：{ex.Message}（原始行：{line}）");
        }
    }

    private void EmitLog(string level, string message)
    {
        try
        {
            LogReceived?.Invoke(level, message);
        }
        catch
        {
            // 忽略订阅方日志回调异常。
        }
    }

    private void EnsureJobObjectCreated()
    {
        if (_jobHandle != IntPtr.Zero)
        {
            return;
        }

        var handle = CreateJobObjectW(IntPtr.Zero, null);
        if (handle == IntPtr.Zero)
        {
            var err = Marshal.GetLastWin32Error();
            EmitLog("warn", $"创建 Windows Job Object 失败（Win32 错误码 {err}）。");
            return;
        }

        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
            {
                LimitFlags = JobObjectLimitKillOnJobClose,
            },
        };

        var size = (uint)Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        if (!SetInformationJobObject(handle, JobObjectExtendedLimitInformation, ref info, size))
        {
            var err = Marshal.GetLastWin32Error();
            CloseHandle(handle);
            EmitLog("warn", $"配置 Windows Job Object 失败（Win32 错误码 {err}）。");
            return;
        }

        _jobHandle = handle;
    }

    private void CloseJobObject()
    {
        var handle = Interlocked.Exchange(ref _jobHandle, IntPtr.Zero);
        if (handle != IntPtr.Zero)
        {
            CloseHandle(handle);
        }
    }

    // ------------------------------------------------------------------
    // Win32 Job Object P/Invoke
    // ------------------------------------------------------------------

    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x00002000;

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(
        IntPtr hJob,
        int jobObjectInfoClass,
        ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION lpJobObjectInfo,
        uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}
