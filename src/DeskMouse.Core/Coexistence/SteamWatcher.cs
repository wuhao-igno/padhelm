using System.Diagnostics;
using DeskMouse.Core.Config;
using Microsoft.Win32;

namespace DeskMouse.Core.Coexistence;

/// <summary>Steam 的运行状态（NoSteam = 未运行；SteamIdle = 客户端在运行但未进游戏；InGame = 有游戏在运行）。</summary>
public enum SteamState
{
    /// <summary>steam.exe 未运行。</summary>
    NoSteam = 0,

    /// <summary>Steam 客户端在运行，但没有游戏在运行。</summary>
    SteamIdle = 1,

    /// <summary>Steam 正在运行某个游戏（HKCU 的 RunningAppID 非 0）。</summary>
    InGame = 2,
}

/// <summary>一次 Steam 探测的结果。全部探测均可注入，方便离线单测。</summary>
public readonly record struct SteamProbeResult(bool SteamRunning, bool GameRunning)
{
    /// <summary>Steam 未运行。</summary>
    public static SteamProbeResult None => default;
}

/// <summary>
/// Steam 共存监视器。
/// <para>OffWhileSteam（默认）：一旦探测到 steam.exe 运行就立即 <see cref="ShouldYield"/> = true；
/// 退出后必须连续 6 秒都探测不到 steam.exe 才恢复接管（由 Poll 驱动，时间来自可注入的 TimeProvider）。</para>
/// <para>OffOnlyInGame：Steam 客户端空闲（SteamIdle）时仍由 DeskMouse 接管，只有进入游戏（InGame）才礼让；
/// 退出游戏回到 SteamIdle 后保留 400ms 的短去抖 <see cref="InGameReclaimDebounce"/>，
/// 避免与 Steam 拆除虚拟手柄的时机撞车。Steam 进程退出仍走 6 秒 <see cref="ResumeDebounce"/>。</para>
/// <para>Manual：不自动礼让，由 <see cref="ManualYield"/> 手动开关。</para>
/// </summary>
public sealed class SteamWatcher
{
    /// <summary>默认退出后去抖时长：6 秒。</summary>
    public static readonly TimeSpan DefaultResumeDebounce = TimeSpan.FromSeconds(6);

    /// <summary>OffOnlyInGame 下退出游戏（InGame → SteamIdle）后的默认短去抖：400ms。</summary>
    public static readonly TimeSpan DefaultInGameReclaimDebounce = TimeSpan.FromMilliseconds(400);

    private readonly object _gate = new();
    private readonly Func<SteamProbeResult> _probe;
    private readonly TimeProvider _timeProvider;
    private SteamCoexistenceMode _mode;
    private SteamState _state;
    private bool _shouldYield;
    private bool _manualYield;
    private DateTimeOffset? _steamAbsentSince;
    private DateTimeOffset? _inGameReclaimSince;

    /// <summary>退出后去抖时长（测试可缩短，默认 6 秒）。</summary>
    public TimeSpan ResumeDebounce { get; }

    /// <summary>OffOnlyInGame 下退出游戏回到 SteamIdle 的短去抖时长（测试可缩短，默认 400ms）。</summary>
    public TimeSpan InGameReclaimDebounce { get; }

    /// <summary>创建监视器；<paramref name="probe"/> 为空时使用真实进程/注册表探测（<see cref="ProbeDefault"/>）。</summary>
    public SteamWatcher(
        Func<SteamProbeResult>? probe = null,
        TimeProvider? timeProvider = null,
        TimeSpan? resumeDebounce = null,
        SteamCoexistenceMode mode = SteamCoexistenceMode.OffWhileSteam,
        TimeSpan? inGameReclaimDebounce = null)
    {
        _probe = probe ?? ProbeDefault;
        _timeProvider = timeProvider ?? TimeProvider.System;
        ResumeDebounce = resumeDebounce ?? DefaultResumeDebounce;
        InGameReclaimDebounce = inGameReclaimDebounce ?? DefaultInGameReclaimDebounce;
        if (ResumeDebounce < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(resumeDebounce), "退出后去抖时长不能为负。");
        }

        if (InGameReclaimDebounce < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(inGameReclaimDebounce), "退出游戏后的短去抖时长不能为负。");
        }

        _mode = mode;
    }

    /// <summary>
    /// 用两个独立委托构造监视器（进程探测 + “是否在游戏中”探测），便于在测试中分别控制两个信号。
    /// </summary>
    public SteamWatcher(
        Func<bool> isSteamRunning,
        Func<bool> isGameRunning,
        TimeProvider? timeProvider = null,
        TimeSpan? resumeDebounce = null,
        SteamCoexistenceMode mode = SteamCoexistenceMode.OffWhileSteam,
        TimeSpan? inGameReclaimDebounce = null)
        : this(
            () =>
            {
                var steam = isSteamRunning();
                return new SteamProbeResult(steam, steam && isGameRunning());
            },
            timeProvider,
            resumeDebounce,
            mode,
            inGameReclaimDebounce)
    {
    }

    /// <summary>当前共存模式。</summary>
    public SteamCoexistenceMode Mode
    {
        get
        {
            lock (_gate)
            {
                return _mode;
            }
        }
        set
        {
            lock (_gate)
            {
                if (_mode == value)
                {
                    return;
                }

                _mode = value;
                _steamAbsentSince = null;
                _inGameReclaimSince = null;
                // 统一走 ComputeShouldYield：从 OffWhileSteam 切到 OffOnlyInGame 且 Steam 处于
                // SteamIdle 时会立即算出 false，不会残留此前礼让态的 _shouldYield = true。
                _shouldYield = ComputeShouldYield();
            }
        }
    }

    /// <summary>最近一次 Poll 得到的 Steam 状态。</summary>
    public SteamState State
    {
        get
        {
            lock (_gate)
            {
                return _state;
            }
        }
    }

    /// <summary>当前是否应礼让（停止打开手柄并释放所有输入）。</summary>
    public bool ShouldYield
    {
        get
        {
            lock (_gate)
            {
                return _shouldYield;
            }
        }
    }

    /// <summary>Manual 模式下的手动礼让开关；在 OffWhileSteam 模式下只记录不生效。</summary>
    public bool ManualYield
    {
        get
        {
            lock (_gate)
            {
                return _manualYield;
            }
        }
        set
        {
            lock (_gate)
            {
                _manualYield = value;
                if (_mode == SteamCoexistenceMode.Manual)
                {
                    _shouldYield = ComputeShouldYield();
                }
            }
        }
    }

    /// <summary>
    /// 处于去抖宽限期时返回剩余等待时间：OffWhileSteam 下为 Steam 退出后的 6 秒；
    /// OffOnlyInGame 下为退出游戏的 400ms 短去抖（Steam 进程退出仍为 6 秒）。其余情况为 null。
    /// </summary>
    public TimeSpan? RemainingGrace
    {
        get
        {
            lock (_gate)
            {
                if (!_shouldYield || _mode == SteamCoexistenceMode.Manual)
                {
                    return null;
                }

                var now = _timeProvider.GetUtcNow();
                if (_mode == SteamCoexistenceMode.OffOnlyInGame
                    && _state == SteamState.SteamIdle
                    && _inGameReclaimSince is not null)
                {
                    var reclaimRemaining = InGameReclaimDebounce - (now - _inGameReclaimSince.Value);
                    return reclaimRemaining < TimeSpan.Zero ? TimeSpan.Zero : reclaimRemaining;
                }

                if (_state == SteamState.NoSteam && _steamAbsentSince is not null)
                {
                    var remaining = ResumeDebounce - (now - _steamAbsentSince.Value);
                    return remaining < TimeSpan.Zero ? TimeSpan.Zero : remaining;
                }

                return null;
            }
        }
    }

    /// <summary>
    /// 执行一次探测并推进状态机。引擎以轮询频率调用即可，无需内部计时器。
    /// </summary>
    public SteamState Poll()
    {
        var probe = _probe();
        lock (_gate)
        {
            var previousState = _state;
            _state = !probe.SteamRunning
                ? SteamState.NoSteam
                : probe.GameRunning
                    ? SteamState.InGame
                    : SteamState.SteamIdle;
            var now = _timeProvider.GetUtcNow();

            if (_mode == SteamCoexistenceMode.Manual)
            {
                _steamAbsentSince = null;
                _inGameReclaimSince = null;
                _shouldYield = ComputeShouldYield();
                return _state;
            }

            if (_mode == SteamCoexistenceMode.OffWhileSteam)
            {
                _inGameReclaimSince = null;
                if (_state != SteamState.NoSteam)
                {
                    // 一旦看到 steam.exe 就立刻礼让，并重置退出计时。
                    _steamAbsentSince = null;
                }
                else if (previousState != SteamState.NoSteam || _shouldYield)
                {
                    // 之前处于礼让状态，现在探测不到 Steam：开始/继续 6 秒连续去抖。
                    _steamAbsentSince ??= now;
                }
            }
            else
            {
                // OffOnlyInGame：只有 InGame 才礼让；InGame → SteamIdle 用 400ms 短去抖；
                // 一旦 steam.exe 整个退出（NoSteam），仍沿用 6 秒 ResumeDebounce。
                if (_state == SteamState.InGame)
                {
                    _inGameReclaimSince = null;
                    _steamAbsentSince = null;
                }
                else if (_state == SteamState.SteamIdle)
                {
                    _steamAbsentSince = null;
                    if (previousState == SteamState.InGame)
                    {
                        _inGameReclaimSince = now;
                    }
                }
                else
                {
                    _inGameReclaimSince = null;
                    if (previousState == SteamState.InGame
                        || (previousState == SteamState.SteamIdle && _shouldYield)
                        || (previousState == SteamState.NoSteam && _shouldYield))
                    {
                        _steamAbsentSince ??= now;
                    }
                }
            }

            _shouldYield = ComputeShouldYield();
            if (!_shouldYield)
            {
                _steamAbsentSince = null;
                _inGameReclaimSince = null;
            }

            return _state;
        }
    }

    /// <summary>
    /// 当前应否礼让的唯一计算入口：Mode setter、Poll 与 ManualYield 都通过它决定 _shouldYield。
    /// 调用方必须持有 _gate。
    /// </summary>
    private bool ComputeShouldYield()
    {
        if (_mode == SteamCoexistenceMode.Manual)
        {
            return _manualYield;
        }

        var now = _timeProvider.GetUtcNow();
        if (_mode == SteamCoexistenceMode.OffWhileSteam)
        {
            if (_state != SteamState.NoSteam)
            {
                return true;
            }

            return _steamAbsentSince is not null && now - _steamAbsentSince.Value < ResumeDebounce;
        }

        if (_state == SteamState.InGame)
        {
            return true;
        }

        if (_state == SteamState.SteamIdle
            && _inGameReclaimSince is not null
            && now - _inGameReclaimSince.Value < InGameReclaimDebounce)
        {
            return true;
        }

        return _state == SteamState.NoSteam
               && _steamAbsentSince is not null
               && now - _steamAbsentSince.Value < ResumeDebounce;
    }

    /// <summary>
    /// 默认探测：steam.exe 进程是否存在 + HKCU\Software\Valve\Steam 的 RunningAppID 是否非 0。
    /// 任何异常都按未检测到处理，不影响桌面鼠标运行。
    /// </summary>
    public static SteamProbeResult ProbeDefault()
    {
        var steamRunning = IsSteamProcessRunning();
        var gameRunning = steamRunning && IsSteamGameRunning();
        return new SteamProbeResult(steamRunning, gameRunning);
    }

    /// <summary>默认进程探测：Process.GetProcessesByName("steam")。</summary>
    public static bool IsSteamProcessRunning()
    {
        try
        {
            var processes = Process.GetProcessesByName("steam");
            try
            {
                return processes.Length > 0;
            }
            finally
            {
                foreach (var process in processes)
                {
                    process.Dispose();
                }
            }
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// 默认游戏状态探测：只读取 HKCU\Software\Valve\Steam 的 RunningAppID。
    /// 不再把 <c>Apps\*</c> 的 Running 值当作 OR 回退——本机已实锤卸载残留
    /// （Apps\1088850\Running=1）会造成永久的 InGame 假阳性。
    /// </summary>
    public static bool IsSteamGameRunning()
    {
        try
        {
            using var steamKey = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            if (steamKey is null)
            {
                return false;
            }

            return IsSteamGameRunningFrom(name => steamKey.GetValue(name));
        }
        catch (Exception)
        {
            // 注册表不可用（权限/非 Windows 测试环境）时按未在游戏中处理。
        }

        return false;
    }

    /// <summary>
    /// 用注入的注册表读取器判定“是否在游戏中”。只读 RunningAppID 这一项，绝不读取 Apps\*。
    /// 离线单测可注入一个“RunningAppID=0 但 Apps 残留全是 1”的读取器，断言结果必须为 false。
    /// 任何异常都按未在游戏中处理。
    /// </summary>
    public static bool IsSteamGameRunningFrom(Func<string, object?> readSteamValue)
    {
        ArgumentNullException.ThrowIfNull(readSteamValue);
        try
        {
            return TryReadNonZeroDword(readSteamValue("RunningAppID"));
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool TryReadNonZeroDword(object? raw)
    {
        if (raw is null)
        {
            return false;
        }

        try
        {
            return Convert.ToInt64(raw, System.Globalization.CultureInfo.InvariantCulture) != 0;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
