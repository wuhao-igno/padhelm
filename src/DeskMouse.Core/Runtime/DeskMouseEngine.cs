using System.Diagnostics;
using DeskMouse.Core.Coexistence;
using DeskMouse.Core.Config;
using DeskMouse.Core.Input;
using DeskMouse.Core.Input.Vhf;

namespace DeskMouse.Core.Runtime;

/// <summary>
/// Padhelm 核心引擎：后台轮询线程（默认 8ms ≈ 125Hz）协调
/// <see cref="SteamWatcher"/>、<see cref="IControllerBackend"/>、<see cref="InputMapper"/>、
/// <see cref="IInputInjector"/>、<see cref="ConfigStore"/> 与 <see cref="RuntimeStatusStore"/>。
/// <para>生命周期：<see cref="Start"/> →（可选 Pause/Resume、NotifyPowerSuspend/NotifyPowerResume、
/// ReloadConfig 或配置文件热重载）→ <see cref="Stop"/>/<see cref="Dispose"/>。</para>
/// <para>礼让、暂停、休眠、断开都会先 <see cref="InputMapper.ResetAndRelease"/> 再释放手柄后端；退出时亦同。</para>
/// </summary>
public sealed class DeskMouseEngine : IDisposable
{
    private readonly ConfigStore _configStore;
    private readonly IControllerBackend _backend;
    private readonly IInputInjector _injector;
    private readonly SteamWatcher _steamWatcher;
    private readonly RuntimeStatusStore? _statusStore;
    private readonly DeskMouseEngineOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly IHapticFeedback _hapticFeedback;

    private readonly object _lifecycleGate = new();
    private readonly object _statusGate = new();

    private AppConfig _config;
    private InputMapper? _mapper;
    private Thread? _thread;
    private RuntimeStatus _snapshot;
    private RuntimeStatus? _publishedStatus;
    private long _nextHeartbeatAt;
    private long _nextElevatedCheckAt;
    private bool _foregroundElevated;
    private bool _wasGated;
    private bool _wasConnected;
    private string _lastControllerName = string.Empty;
    private string? _configNotice;
    private bool _disposed;

    private volatile bool _stopRequested;
    private volatile bool _pauseRequested;
    private volatile bool _suspended;
    private volatile bool _reloadRequested;
    private volatile bool _running;

    /// <summary>状态发生变化或心跳（约 1 秒一次）时在轮询线程触发；参数是状态副本。</summary>
    public event Action<RuntimeStatus>? StatusChanged;

    /// <summary>创建工作线程引擎（不立即启动，需调用 <see cref="Start"/>）。</summary>
    public DeskMouseEngine(
        ConfigStore configStore,
        IControllerBackend backend,
        IInputInjector injector,
        SteamWatcher steamWatcher,
        RuntimeStatusStore? statusStore = null,
        DeskMouseEngineOptions? options = null,
        TimeProvider? timeProvider = null,
        IHapticFeedback? hapticFeedback = null)
    {
        _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _injector = injector ?? throw new ArgumentNullException(nameof(injector));
        _steamWatcher = steamWatcher ?? throw new ArgumentNullException(nameof(steamWatcher));
        _statusStore = statusStore;
        _options = options ?? new DeskMouseEngineOptions();
        _timeProvider = timeProvider ?? TimeProvider.System;

        // 默认直接使用 SDL 后端自己管理的触觉反馈（与手柄打开/断开/礼让同生命周期）；
        // 离线集成测试可显式注入 Mock，假后端则退化为空实现。
        _hapticFeedback = hapticFeedback
                          ?? (backend as Sdl3ControllerBackend)?.HapticFeedback
                          ?? NullHapticFeedback.Instance;

        if (_options.PollInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "PollInterval 必须大于 0。");
        }

        if (_options.ConfigWatcherDebounce < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "ConfigWatcherDebounce 不能为负。");
        }

        _config = DefaultConfig.Create();
        var backendInfo = _injector as IInputBackendInfo;
        _snapshot = new RuntimeStatus
        {
            Pid = Environment.ProcessId,
            UpdatedAtUtc = _timeProvider.GetUtcNow(),
            State = RuntimeState.NoController,
            SteamState = SteamState.NoSteam,
            ControllerName = string.Empty,
            ForegroundElevated = false,
            ConfigPath = _configStore.ConfigPath,
            BindingsCount = _config.CountEffectiveBindings(),
            InputBackend = backendInfo?.BackendKind ?? InputBackendKind.Win32SendInput,
            InputBackendName = backendInfo?.BackendName ?? "Win32 SendInput",
            VirtualHidReady = backendInfo?.VirtualHidReady ?? false,
            VirtualHidVersion = backendInfo?.VirtualHidVersion,
            FallbackReason = backendInfo?.FallbackReason,
            LastMessage = null,
        };
    }

    /// <summary>当前是否正在运行（工作线程存活）。</summary>
    public bool IsRunning => _running;

    /// <summary>是否处于用户暂停或系统休眠挂起。</summary>
    public bool IsPaused => _pauseRequested || _suspended;

    /// <summary>是否处于系统休眠挂起。</summary>
    public bool IsSuspended => _suspended;

    /// <summary>当前生效配置的独立副本。</summary>
    public AppConfig CurrentConfig
    {
        get
        {
            lock (_statusGate)
            {
                return _config.Clone();
            }
        }
    }

    /// <summary>最近一次已发布状态的独立副本。</summary>
    public RuntimeStatus Snapshot
    {
        get
        {
            lock (_statusGate)
            {
                return _snapshot.Clone();
            }
        }
    }

    /// <summary>启动后台轮询线程，并读取配置；重复调用会抛出 <see cref="InvalidOperationException"/>。</summary>
    public void Start()
    {
        lock (_lifecycleGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_thread is not null)
            {
                throw new InvalidOperationException("引擎已经在运行。");
            }

            _stopRequested = false;
            _pauseRequested = false;
            _suspended = false;
            _reloadRequested = false;
            _wasGated = false;
            _wasConnected = false;
            _lastControllerName = string.Empty;
            _foregroundElevated = false;
            _nextElevatedCheckAt = 0;
            _nextHeartbeatAt = 0;
            _publishedStatus = null;
            _configNotice = null;

            try
            {
                var result = _configStore.LoadWithResult();
                lock (_statusGate)
                {
                    _config = result.Config;
                }

                if (result.RecoveredFromCorruptFile)
                {
                    _configNotice = "配置文件损坏，已备份并回退默认配置"
                                    + (string.IsNullOrEmpty(result.BackupPath) ? "。" : "：" + result.BackupPath);
                }
            }
            catch (Exception ex)
            {
                lock (_statusGate)
                {
                    _config = DefaultConfig.Create();
                }

                _configNotice = "配置加载失败，暂用内存默认配置：" + ex.Message;
            }

            _mapper = new InputMapper(_config, _hapticFeedback, _timeProvider);
            _steamWatcher.Mode = _config.SteamCoexistenceMode;
            _running = true;
            _thread = new Thread(WorkerMain)
            {
                IsBackground = true,
                Name = "DeskMouse 输入轮询",
            };
            _thread.Start();
        }
    }

    /// <summary>请求暂停：下一个轮询周期释放全部按键并让出手柄；暂停期间继续轮询以便恢复。</summary>
    public void Pause()
    {
        _pauseRequested = true;
    }

    /// <summary>恢复用户暂停（若处于休眠挂起，仍需 <see cref="NotifyPowerResume"/>）。</summary>
    public void Resume()
    {
        _pauseRequested = false;
    }

    /// <summary>系统即将休眠（WM_POWERBROADCAST / WTS）：立即进入暂停态，下一个周期释放全部按键与手柄。</summary>
    public void NotifyPowerSuspend()
    {
        _suspended = true;
    }

    /// <summary>系统已唤醒：退出休眠暂停并重新读取配置、重新初始化手柄后端。</summary>
    public void NotifyPowerResume()
    {
        _suspended = false;
        _reloadRequested = true;
    }

    /// <summary>请求从磁盘重新加载配置（防抖热重载最终也是走到这里）。</summary>
    public void ReloadConfig()
    {
        _reloadRequested = true;
    }

    /// <summary>Manual 共存模式下由用户手动礼让/恢复；OffWhileSteam 模式下无效果（状态仍记录）。</summary>
    public void SetManualYield(bool yield)
    {
        _steamWatcher.ManualYield = yield;
    }

    /// <summary>
    /// 优雅停止：通知工作线程退出，等待释放全部按键与手柄并删除运行时状态文件。
    /// 返回后仍可再次 <see cref="Start"/>；超时未退出时保留线程引用，可再次调用 Stop。
    /// </summary>
    public void Stop(TimeSpan? timeout = null)
    {
        Thread? thread;
        lock (_lifecycleGate)
        {
            thread = _thread;
            if (thread is null)
            {
                return;
            }

            _stopRequested = true;
        }

        if (!ReferenceEquals(thread, Thread.CurrentThread))
        {
            var wait = timeout ?? _options.StopTimeout;
            var joined = wait <= TimeSpan.Zero ? thread.Join(0) : thread.Join(wait);
            if (!joined)
            {
                return;
            }
        }

        lock (_lifecycleGate)
        {
            if (ReferenceEquals(_thread, thread) && !thread.IsAlive)
            {
                _thread = null;
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        Stop();
        lock (_lifecycleGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        // 兜底：即使工作线程未能及时退出，也保证用户退出时没有残留按下状态。
        try
        {
            _injector.ReleaseAll();
        }
        catch (Exception)
        {
            // 退出阶段尽力而为。
        }
    }

    private void WorkerMain()
    {
        Win32TimerResolution? resolution = _options.UseHighResolutionTimer ? Win32TimerResolution.TryBegin(1) : null;
        ConfigWatcher? watcher = null;

        try
        {
            if (_options.EnableConfigWatcher)
            {
                try
                {
                    watcher = new ConfigWatcher(_configStore, _options.ConfigWatcherDebounce, _timeProvider);
                    watcher.Changed += OnConfigFileChanged;
                }
                catch (Exception ex)
                {
                    _configNotice = MergeNotice(_configNotice, "配置热重载不可用：" + ex.Message);
                }
            }

            RunLoop();
        }
        catch (Exception ex)
        {
            try
            {
                Publish(RuntimeState.Error, _steamWatcher.State, string.Empty, "引擎后台线程异常：" + ex.Message);
            }
            catch (Exception)
            {
                // 已经处于致命错误路径，忽略。
            }
        }
        finally
        {
            try
            {
                watcher?.Dispose();
            }
            catch (Exception)
            {
                // 退出阶段忽略。
            }

            try
            {
                _mapper?.ResetAndRelease(_injector);
            }
            catch (Exception)
            {
                // 退出阶段尽力释放。
            }

            try
            {
                var exitReason = ControllerReleaseReason.ProcessExit;
                _backend.Release(
                    exitReason,
                    TritonLizardModeRestore.ShouldRequestRestore(exitReason, _steamWatcher.State));
            }
            catch (Exception)
            {
                // 退出阶段尽力释放。
            }

            if (_options.WriteRuntimeStatus && _statusStore is not null)
            {
                try
                {
                    _statusStore.Delete();
                }
                catch (Exception)
                {
                    // 删除状态文件失败不影响退出。
                }
            }

            _running = false;
            resolution?.Dispose();

            lock (_lifecycleGate)
            {
                if (ReferenceEquals(_thread, Thread.CurrentThread))
                {
                    _thread = null;
                }
            }
        }
    }

    private void OnConfigFileChanged(object? sender, ConfigChangedEventArgs e)
    {
        _reloadRequested = true;
    }

    private void RunLoop()
    {
        var pollTicks = Math.Max(1L, (long)(_options.PollInterval.TotalSeconds * Stopwatch.Frequency));
        var nextTick = Stopwatch.GetTimestamp();

        while (!_stopRequested)
        {
            Tick();

            nextTick += pollTicks;
            var now = Stopwatch.GetTimestamp();
            if (nextTick <= now)
            {
                // 处理耗时超过了间隔：重新对齐，避免累积追赶造成忙循环。
                nextTick = now;
                continue;
            }

            while (!_stopRequested)
            {
                var remaining = nextTick - Stopwatch.GetTimestamp();
                if (remaining <= 0)
                {
                    break;
                }

                var remainingMs = remaining * 1000.0 / Stopwatch.Frequency;
                if (remainingMs > 1.5)
                {
                    Thread.Sleep((int)(remainingMs - 1.0));
                }
                else
                {
                    // 最后 1~1.5ms 用让出时间片的方式收尾，保证约 125Hz 的稳定节奏。
                    Thread.Sleep(0);
                }
            }
        }
    }

    private void Tick()
    {
        if (_reloadRequested)
        {
            _reloadRequested = false;
            ApplyReloadOnWorker();
        }

        if (_injector is CompositeInputInjector composite && !(_mapper?.HasActiveState ?? false))
        {
            // 空闲时按节流周期探测 VHF 驱动是否上线或断链，便于界面实时刷新与热恢复。
            composite.RefreshBackendIfIdle();
        }

        SteamState steamState;
        try
        {
            steamState = _steamWatcher.Poll();
        }
        catch (Exception ex)
        {
            Publish(RuntimeState.Error, _steamWatcher.State, string.Empty, "Steam 探测失败：" + ex.Message);
            return;
        }

        var gated = _pauseRequested || _suspended || _steamWatcher.ShouldYield;

        if (gated)
        {
            if (!_wasGated)
            {
                // 进入礼让/暂停/休眠：先释放所有已按下的键，再按原因把控制器让给 Steam 或归还固件。
                SafeResetAndRelease();
                var reason = _pauseRequested || _suspended
                    ? ControllerReleaseReason.PauseOrSuspend
                    : ControllerReleaseReason.YieldToSteam;
                SafeReleaseBackend(reason);
                _wasGated = true;
                _wasConnected = false;
                _lastControllerName = string.Empty;
            }

            if (_suspended)
            {
                Publish(RuntimeState.Paused, steamState, string.Empty, "系统休眠，已暂停注入");
            }
            else if (_pauseRequested)
            {
                Publish(RuntimeState.Paused, steamState, string.Empty, "已暂停");
            }
            else
            {
                Publish(RuntimeState.YieldedToSteam, steamState, string.Empty, "检测到 Steam 运行，已让出控制权");
            }

            return;
        }

        _wasGated = false;

        ControllerState snapshot;
        try
        {
            snapshot = _backend.Poll();
        }
        catch (Exception ex)
        {
            SafeResetAndRelease();
            Publish(RuntimeState.Error, steamState, string.Empty, "读取手柄失败：" + ex.Message);
            return;
        }

        if (!snapshot.Connected)
        {
            if (_wasConnected || (_mapper?.HasActiveState ?? false))
            {
                // 断连瞬间释放所有仍按住的键，绝不粘键。
                SafeResetAndRelease();
            }

            if (_wasConnected)
            {
                SafeReleaseBackend(ControllerReleaseReason.DisconnectOrError);
            }

            _wasConnected = false;
            _lastControllerName = string.Empty;

            var backendError = _backend.LastError;
            if (!string.IsNullOrWhiteSpace(backendError))
            {
                Publish(RuntimeState.Error, steamState, string.Empty, backendError);
            }
            else
            {
                Publish(RuntimeState.NoController, steamState, string.Empty, null);
            }

            return;
        }

        _wasConnected = true;
        _lastControllerName = snapshot.DeviceName ?? string.Empty;

        try
        {
            _mapper!.Process(snapshot, _injector);
        }
        catch (Exception ex)
        {
            SafeResetAndRelease();
            Publish(RuntimeState.Error, steamState, _lastControllerName, "输入注入失败：" + ex.Message);
            return;
        }

        Publish(RuntimeState.Active, steamState, _lastControllerName, null);
    }

    private void ApplyReloadOnWorker()
    {
        ConfigLoadResult result;
        try
        {
            result = _configStore.LoadWithResult();
        }
        catch (Exception ex)
        {
            _configNotice = "配置重新加载失败：" + ex.Message;
            return;
        }

        lock (_statusGate)
        {
            _config = result.Config;
        }

        _configNotice = result.RecoveredFromCorruptFile
            ? "配置文件损坏，已备份并回退默认配置"
              + (string.IsNullOrEmpty(result.BackupPath) ? "。" : "：" + result.BackupPath)
            : null;

        try
        {
            // ApplyConfig 内部会 ResetAndRelease：旧键位先全部抬起，再换新配置。
            _mapper!.ApplyConfig(_config, _injector);
        }
        catch (Exception ex)
        {
            _configNotice = MergeNotice(_configNotice, "应用新配置失败：" + ex.Message);
        }

        _steamWatcher.Mode = _config.SteamCoexistenceMode;
    }

    private void SafeResetAndRelease()
    {
        try
        {
            _mapper?.ResetAndRelease(_injector);
        }
        catch (Exception)
        {
            // 注入器已不可用时由下一次 Process/Poll 的错误路径继续报告；绝不向上抛让线程退出。
        }
    }

    private void SafeReleaseBackend(ControllerReleaseReason reason)
    {
        try
        {
            // 只有暂停/退出且 Steam 未运行时才允许传 restoreLizardMode=true；
            // 礼让 Steam（含进游戏交权）永远为 false，绝不发送 0x85 / 0x8E。
            var restoreLizardMode = TritonLizardModeRestore.ShouldRequestRestore(reason, _steamWatcher.State);
            _backend.Release(reason, restoreLizardMode);
        }
        catch (Exception)
        {
            // 释放失败不阻塞礼让/暂停流程。
        }
    }

    private void Publish(RuntimeState state, SteamState steamState, string controllerName, string? message)
    {
        var now = Stopwatch.GetTimestamp();
        if (now >= _nextElevatedCheckAt)
        {
            _nextElevatedCheckAt = now + Stopwatch.Frequency; // 约 1 秒一次，避免每 8ms 查进程 Token。
            try
            {
                _foregroundElevated = _injector.IsForegroundElevated();
            }
            catch (Exception)
            {
                _foregroundElevated = false;
            }
        }

        var effectiveMessage = message;
        if (!string.IsNullOrEmpty(_configNotice))
        {
            effectiveMessage = string.IsNullOrEmpty(message) ? _configNotice : message + "；" + _configNotice;
        }

        int bindingsCount;
        lock (_statusGate)
        {
            bindingsCount = _config.CountEffectiveBindings();
        }

        var backendInfo = _injector as IInputBackendInfo;
        var status = new RuntimeStatus
        {
            Pid = Environment.ProcessId,
            UpdatedAtUtc = _timeProvider.GetUtcNow(),
            State = state,
            SteamState = steamState,
            ControllerName = controllerName ?? string.Empty,
            ForegroundElevated = _foregroundElevated,
            ConfigPath = _configStore.ConfigPath,
            BindingsCount = bindingsCount,
            InputBackend = backendInfo?.BackendKind ?? InputBackendKind.Win32SendInput,
            InputBackendName = backendInfo?.BackendName ?? "Win32 SendInput",
            VirtualHidReady = backendInfo?.VirtualHidReady ?? false,
            VirtualHidVersion = backendInfo?.VirtualHidVersion,
            FallbackReason = backendInfo?.FallbackReason,
            LastMessage = effectiveMessage,
        };

        var changed = _publishedStatus is null || !SameStatus(_publishedStatus, status);
        var heartbeatDue = now >= _nextHeartbeatAt;
        if (!changed && !heartbeatDue)
        {
            return;
        }

        _nextHeartbeatAt = now + Stopwatch.Frequency;
        _publishedStatus = status;
        lock (_statusGate)
        {
            _snapshot = status;
        }

        if (_options.WriteRuntimeStatus && _statusStore is not null)
        {
            try
            {
                _statusStore.Write(status);
            }
            catch (Exception)
            {
                // 状态文件写失败不应中断输入轮询。
            }
        }

        try
        {
            StatusChanged?.Invoke(status.Clone());
        }
        catch (Exception)
        {
            // UI 订阅者异常不应影响后台线程。
        }
    }

    private static bool SameStatus(RuntimeStatus a, RuntimeStatus b)
    {
        return a.Pid == b.Pid
               && a.State == b.State
               && a.SteamState == b.SteamState
               && string.Equals(a.ControllerName, b.ControllerName, StringComparison.Ordinal)
               && a.ForegroundElevated == b.ForegroundElevated
               && string.Equals(a.ConfigPath, b.ConfigPath, StringComparison.Ordinal)
               && a.BindingsCount == b.BindingsCount
               && a.InputBackend == b.InputBackend
               && string.Equals(a.InputBackendName, b.InputBackendName, StringComparison.Ordinal)
               && a.VirtualHidReady == b.VirtualHidReady
               && string.Equals(a.VirtualHidVersion, b.VirtualHidVersion, StringComparison.Ordinal)
               && string.Equals(a.FallbackReason, b.FallbackReason, StringComparison.Ordinal)
               && string.Equals(a.LastMessage, b.LastMessage, StringComparison.Ordinal);
    }

    private static string MergeNotice(string? existing, string notice)
    {
        return string.IsNullOrEmpty(existing) ? notice : existing + "；" + notice;
    }
}
