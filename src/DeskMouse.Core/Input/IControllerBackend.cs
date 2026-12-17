namespace DeskMouse.Core.Input;

/// <summary>释放手柄后端的原因；决定是否允许做 Lizard Mode 恢复。</summary>
public enum ControllerReleaseReason
{
    /// <summary>礼让 Steam（包括进入游戏时交权）；绝不发送任何 Lizard Mode 恢复帧。</summary>
    YieldToSteam = 0,

    /// <summary>用户暂停或系统休眠挂起；仅当 Steam 未运行时才允许恢复 Lizard Mode。</summary>
    PauseOrSuspend = 1,

    /// <summary>进程退出；仅当 Steam 未运行时才允许恢复 Lizard Mode。</summary>
    ProcessExit = 2,

    /// <summary>手柄断开或后端出错；不恢复 Lizard Mode。</summary>
    DisconnectOrError = 3,
}

/// <summary>
/// 手柄后端抽象：真实实现是 <see cref="Sdl3ControllerBackend"/>（SDL3 HIDAPI），
/// 离线测试可注入假后端逐帧喂入 <see cref="ControllerState"/>。
/// 实现需容忍热插拔：<see cref="Poll"/> 反复调用即可在断开后自动重连。
/// </summary>
public interface IControllerBackend : IDisposable
{
    /// <summary>
    /// 读取当前手柄快照。未连接返回 <see cref="ControllerState.Disconnected"/>（不会抛异常）；
    /// 初始化失败等需要 UI 关注的错误写入 <see cref="LastError"/>。
    /// </summary>
    ControllerState Poll();

    /// <summary>主动释放手柄与底层库，让出控制权给 Steam（例如礼让/暂停/退出时）；之后仍可再次 Poll 重连。</summary>
    void Release();

    /// <summary>
    /// 按原因释放手柄。只有 <paramref name="reason"/> 为 <see cref="ControllerReleaseReason.PauseOrSuspend"/>
    /// 或 <see cref="ControllerReleaseReason.ProcessExit"/> 且 <paramref name="restoreLizardMode"/> 为 true 时，
    /// 才允许在关闭手柄前向 Triton 发送 Lizard Mode 恢复帧（0x85 / 0x8E）。
    /// 调用方只能在 <see cref="SteamState.NoSteam"/> 时传 true；礼让 Steam 永远传 false。
    /// </summary>
    void Release(ControllerReleaseReason reason, bool restoreLizardMode);

    /// <summary>最近一次初始化/打开失败的中文描述；正常无错误时为 null。</summary>
    string? LastError { get; }
}
