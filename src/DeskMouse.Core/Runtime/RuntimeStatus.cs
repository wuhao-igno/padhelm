using DeskMouse.Core.Coexistence;
using DeskMouse.Core.Input;

namespace DeskMouse.Core.Runtime;

/// <summary>引擎对外报告的运行状态。</summary>
public enum RuntimeState
{
    /// <summary>已接管手柄并正在注入。</summary>
    Active = 0,

    /// <summary>检测到 Steam 运行，已释放手柄礼让。</summary>
    YieldedToSteam = 1,

    /// <summary>用户暂停或系统休眠挂起。</summary>
    Paused = 2,

    /// <summary>没有检测到已连接的 Steam Controller。</summary>
    NoController = 3,

    /// <summary>初始化/注入/配置等出现错误，详细原因见 LastMessage。</summary>
    Error = 4,
}

/// <summary>
/// 可序列化的运行时状态模型，写入
/// <c>%LOCALAPPDATA%\SteamControllerDesk\runtime-status.json</c> 供 CLI / Agent 读取。
/// JSON 字段为 camelCase，State 与 SteamState 序列化为字符串。
/// </summary>
public sealed class RuntimeStatus
{
    /// <summary>引擎进程 PID。</summary>
    public int Pid { get; set; }

    /// <summary>本次状态生成时间（UTC，ISO 8601）。</summary>
    public DateTimeOffset UpdatedAtUtc { get; set; }

    /// <summary>引擎运行态。</summary>
    public RuntimeState State { get; set; }

    /// <summary>最近一次探测到的 Steam 状态。</summary>
    public SteamState SteamState { get; set; }

    /// <summary>当前/最近打开的手柄名称；未连接时为空字符串。</summary>
    public string ControllerName { get; set; } = string.Empty;

    /// <summary>前台窗口进程完整性级别是否高于当前进程（UIPI 可能拦截注入）。</summary>
    public bool ForegroundElevated { get; set; }

    /// <summary>当前配置文件绝对路径。</summary>
    public string ConfigPath { get; set; } = string.Empty;

    /// <summary>当前生效的非 None 绑定数量。</summary>
    public int BindingsCount { get; set; }

    /// <summary>当前输入注入后端种类（VhfVirtualHid 或降级为 Win32SendInput）。</summary>
    public InputBackendKind InputBackend { get; set; } = InputBackendKind.Win32SendInput;

    /// <summary>输入后端的中文名称（诊断用）。</summary>
    public string InputBackendName { get; set; } = "Win32 SendInput";

    /// <summary>VHF 虚拟 HID 驱动是否就绪。</summary>
    public bool VirtualHidReady { get; set; }

    /// <summary>VHF 虚拟 HID 驱动版本（未就绪时为 null）。</summary>
    public string? VirtualHidVersion { get; set; }

    /// <summary>处于 Win32 降级模式时的中文原因；VHF 就绪时为 null。</summary>
    public string? FallbackReason { get; set; }

    /// <summary>面向人的中文提示（暂停、礼让、错误原因等）；正常 Active 时可为 null。</summary>
    public string? LastMessage { get; set; }

    /// <summary>返回一份独立副本。</summary>
    public RuntimeStatus Clone()
    {
        return new RuntimeStatus
        {
            Pid = Pid,
            UpdatedAtUtc = UpdatedAtUtc,
            State = State,
            SteamState = SteamState,
            ControllerName = ControllerName,
            ForegroundElevated = ForegroundElevated,
            ConfigPath = ConfigPath,
            BindingsCount = BindingsCount,
            InputBackend = InputBackend,
            InputBackendName = InputBackendName,
            VirtualHidReady = VirtualHidReady,
            VirtualHidVersion = VirtualHidVersion,
            FallbackReason = FallbackReason,
            LastMessage = LastMessage,
        };
    }
}
