using DeskMouse.Core.Config;

namespace DeskMouse.Core.Input;

/// <summary>触控板所在的一侧（用于触觉反馈寻址，与 Triton 报文的 side 字节不是同一个概念）。</summary>
public enum TrackpadSide
{
    /// <summary>左触控板（2D 滚轮）。</summary>
    Left = 0,

    /// <summary>右触控板（鼠标移动）。</summary>
    Right = 1,
}

/// <summary>
/// 触控板 LRA 触觉反馈抽象。真实实现是 <see cref="TritonHidHapticFeedback"/>；
/// 离线测试与未接通的场景使用 <see cref="NullHapticFeedback"/>。
/// <para>实现必须快速返回、绝不抛异常、绝不阻塞调用线程（调用方是 125Hz 的输入轮询线程）。</para>
/// </summary>
public interface IHapticFeedback
{
    /// <summary>
    /// 在指定触控板下发一次短促的“刻度/tick”反馈。
    /// </summary>
    /// <param name="side">触控板左右侧。</param>
    /// <param name="strength">触觉强度（Low / Medium / High）。</param>
    void PulseTrackpadTick(TrackpadSide side, TrackpadHapticStrength strength);

    /// <summary>
    /// 触摸板被接受为一次有效按压（左板右键 / 右板左键）时触发一次更重的 CLICK_STRONG 反馈。
    /// 被 <see cref="LeftPadClickGate"/> 拦截的误触不会调用本方法。
    /// </summary>
    void PulseTrackpadClick(TrackpadSide side, TrackpadHapticStrength strength);

    /// <summary>8 扇区轮盘换格时触发一次径向选择反馈（双触控板同时反馈）。</summary>
    void PulseRadialSelectionChanged(TrackpadHapticStrength strength);
}

/// <summary>空实现：什么也不做（关闭触觉反馈或离线测试的默认注入）。</summary>
public sealed class NullHapticFeedback : IHapticFeedback
{
    /// <summary>全局单例。</summary>
    public static NullHapticFeedback Instance { get; } = new();

    private NullHapticFeedback()
    {
    }

    /// <inheritdoc />
    public void PulseTrackpadTick(TrackpadSide side, TrackpadHapticStrength strength)
    {
        // 空实现：不产生任何副作用。
    }

    /// <inheritdoc />
    public void PulseTrackpadClick(TrackpadSide side, TrackpadHapticStrength strength)
    {
        // 空实现：不产生任何副作用。
    }

    /// <inheritdoc />
    public void PulseRadialSelectionChanged(TrackpadHapticStrength strength)
    {
        // 空实现：不产生任何副作用。
    }
}
