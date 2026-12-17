using DeskMouse.Core.Config;

namespace DeskMouse.Core.Input;

/// <summary>触觉反馈请求的种类；数值越大优先级越高。</summary>
public enum TrackpadHapticPulseKind
{
    /// <summary>普通滑动 / 滚轮 tick（0x82 command=1）。</summary>
    Tick = 0,

    /// <summary>轮盘换格（双触控板 0x82 command=1）。</summary>
    RadialSelection = 1,

    /// <summary>触摸板按压确认（0x82 command=2 CLICK_STRONG）。</summary>
    ClickStrong = 2,
}

/// <summary>一次待发送的触觉反馈请求。</summary>
public readonly record struct TrackpadHapticPulse(
    TrackpadHapticPulseKind Kind,
    TrackpadSide Side,
    TrackpadHapticStrength Strength)
{
    /// <summary>数值越大越优先。</summary>
    public int Priority => (int)Kind;

    /// <summary>构造普通 tick 请求。</summary>
    public static TrackpadHapticPulse Tick(TrackpadSide side, TrackpadHapticStrength strength) =>
        new(TrackpadHapticPulseKind.Tick, side, strength);

    /// <summary>构造按压 CLICK_STRONG 请求。</summary>
    public static TrackpadHapticPulse ClickStrong(TrackpadSide side, TrackpadHapticStrength strength) =>
        new(TrackpadHapticPulseKind.ClickStrong, side, strength);

    /// <summary>构造轮盘换格请求（Side 不参与寻址，固定双触控板）。</summary>
    public static TrackpadHapticPulse RadialSelection(TrackpadHapticStrength strength) =>
        new(TrackpadHapticPulseKind.RadialSelection, TrackpadSide.Left, strength);
}

/// <summary>
/// Triton 触觉后台线程的待发送槽（非线程安全，由调用方加锁）。
/// <para>不同种类各占一个槽：CLICK_STRONG 优先级最高，绝不会被紧随其后的普通 tick 覆盖；
/// 同种类仍保持“只保留最新一次”的合并策略，避免写设备变慢时积压成蜂鸣。</para>
/// </summary>
public sealed class HapticPendingSlots
{
    private TrackpadHapticPulse? _clickStrong;
    private TrackpadHapticPulse? _radialSelection;
    private TrackpadHapticPulse? _tick;

    /// <summary>是否有任意待发送请求。</summary>
    public bool HasPending => _clickStrong.HasValue || _radialSelection.HasValue || _tick.HasValue;

    /// <summary>当前占用的槽数（诊断用）。</summary>
    public int Count => (_clickStrong.HasValue ? 1 : 0)
                        + (_radialSelection.HasValue ? 1 : 0)
                        + (_tick.HasValue ? 1 : 0);

    /// <summary>入队一个请求：按种类写入各自槽位，同种类新请求覆盖旧请求。</summary>
    public void Enqueue(TrackpadHapticPulse pulse)
    {
        switch (pulse.Kind)
        {
            case TrackpadHapticPulseKind.ClickStrong:
                _clickStrong = pulse;
                break;
            case TrackpadHapticPulseKind.RadialSelection:
                _radialSelection = pulse;
                break;
            default:
                _tick = pulse;
                break;
        }
    }

    /// <summary>按优先级取出下一个请求：CLICK_STRONG → 轮盘换格 → 普通 tick。</summary>
    public bool TryDequeue(out TrackpadHapticPulse pulse)
    {
        if (_clickStrong is { } click)
        {
            _clickStrong = null;
            pulse = click;
            return true;
        }

        if (_radialSelection is { } radial)
        {
            _radialSelection = null;
            pulse = radial;
            return true;
        }

        if (_tick is { } tick)
        {
            _tick = null;
            pulse = tick;
            return true;
        }

        pulse = default;
        return false;
    }

    /// <summary>清空全部槽位。</summary>
    public void Clear()
    {
        _clickStrong = null;
        _radialSelection = null;
        _tick = null;
    }
}
