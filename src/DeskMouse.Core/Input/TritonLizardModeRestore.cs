using DeskMouse.Core.Coexistence;

namespace DeskMouse.Core.Input;

/// <summary>
/// Triton 0 秒 Lizard Mode 恢复帧与安全策略。
/// <para>SDL 打开手柄时会发送 SETTING_LIZARD_MODE=0 关闭固件自带的触摸板/按键默认行为。
/// 当 DeskMouse 因为暂停/退出而释放手柄、且此时 Steam 并不在运行时，需要主动把固件恢复为默认：
/// <c>[0x01, 0x85, 0x00…]</c>（ID_SET_DEFAULT_DIGITAL_MAPPINGS）与
/// <c>[0x01, 0x8E, 0x00…]</c>（ID_LOAD_DEFAULT_SETTINGS）两条 64 字节报告。</para>
/// <para>安全约束：<see cref="ControllerReleaseReason.YieldToSteam"/> 与
/// <see cref="ControllerReleaseReason.DisconnectOrError"/> 绝不发送这两帧；礼让 Steam（含进游戏交权）
/// 由 Steam 自己接管固件设置。只有 Steam 未运行时暂停/退出才允许。</para>
/// </summary>
public static class TritonLizardModeRestore
{
    /// <summary>报告首字节（报告 ID）。</summary>
    public const byte ReportId = 0x01;

    /// <summary>Triton SET_SETTINGS 设置项：恢复默认数字映射。</summary>
    public const byte SetDefaultDigitalMappingsCommand = 0x85;

    /// <summary>Triton SET_SETTINGS 设置项：加载默认设置。</summary>
    public const byte LoadDefaultSettingsCommand = 0x8E;

    /// <summary>恢复帧长度：64 字节。</summary>
    public const int ReportLength = 64;

    /// <summary>构造 [0x01, 0x85, 0x00…] 的 64 字节恢复帧。</summary>
    public static byte[] BuildSetDefaultDigitalMappingsFrame()
    {
        return BuildFrame(SetDefaultDigitalMappingsCommand);
    }

    /// <summary>构造 [0x01, 0x8E, 0x00…] 的 64 字节恢复帧。</summary>
    public static byte[] BuildLoadDefaultSettingsFrame()
    {
        return BuildFrame(LoadDefaultSettingsCommand);
    }

    /// <summary>按顺序返回需要发送的两条恢复帧（先 0x85 再 0x8E）。</summary>
    public static IReadOnlyList<byte[]> CreateFrames()
    {
        return new[] { BuildSetDefaultDigitalMappingsFrame(), BuildLoadDefaultSettingsFrame() };
    }

    /// <summary>后端发送前的最终安全判定：只有暂停/退出原因且调用方明确要求恢复时才允许。</summary>
    public static bool ShouldRestore(ControllerReleaseReason reason, bool restoreLizardMode)
    {
        return restoreLizardMode
               && (reason == ControllerReleaseReason.PauseOrSuspend
                   || reason == ControllerReleaseReason.ProcessExit);
    }

    /// <summary>
    /// 引擎计算 <c>restoreLizardMode</c> 参数用的安全判定：
    /// 仅 PauseOrSuspend / ProcessExit 且 SteamWatcher.State == NoSteam 时为 true。
    /// </summary>
    public static bool ShouldRequestRestore(ControllerReleaseReason reason, SteamState steamState)
    {
        return steamState == SteamState.NoSteam
               && (reason == ControllerReleaseReason.PauseOrSuspend
                   || reason == ControllerReleaseReason.ProcessExit);
    }

    private static byte[] BuildFrame(byte command)
    {
        var frame = new byte[ReportLength];
        frame[0] = ReportId;
        frame[1] = command;
        return frame;
    }
}
