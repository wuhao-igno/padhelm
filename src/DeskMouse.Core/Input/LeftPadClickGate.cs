namespace DeskMouse.Core.Input;

/// <summary>
/// 左触摸板「滚轮中防误按右键」的纯逻辑门（可注入 <see cref="TimeProvider"/> 做离线单测）。
/// <list type="bullet">
/// <item>左触摸板只有真正输出滚轮刻度或累计滚动位移跨过防误触阈值时，才调用 <see cref="RegisterScrollActivity"/> 更新最近活动时间。</item>
/// <item>滚动活动后 <see cref="LeftScrollGuardMs"/>（120ms）内的左板按压视为误触：静默抑制，
/// 直到物理抬起都不补充发送，也不会在抬起后补发。</item>
/// <item>两次被接受的左板按压之间至少间隔 <see cref="LeftClickMinIntervalMs"/>（75ms），防止按压弹跳。</item>
/// <item>一旦接受一次左板右键按下，<see cref="IsScrollPaused"/> 在按住期间为 true
/// （调用方据此暂停左板滚轮输出），物理抬起后恢复。</item>
/// </list>
/// <para>本类非线程安全，由单一输入轮询线程驱动。</para>
/// </summary>
public sealed class LeftPadClickGate
{
    /// <summary>滚动活动后的误触保护窗口（毫秒）。</summary>
    public const int LeftScrollGuardMs = 120;

    /// <summary>两次被接受的按压之间的最小间隔（毫秒），防按压弹跳。</summary>
    public const int LeftClickMinIntervalMs = 75;

    private readonly TimeProvider _timeProvider;
    private long? _lastScrollActivityTimestamp;
    private long? _lastAcceptedPressTimestamp;
    private bool _pressDown;
    private bool _acceptedPressDown;
    private bool _suppressedUntilRelease;

    /// <summary>创建门控；<paramref name="timeProvider"/> 省略时使用系统单调时钟。</summary>
    public LeftPadClickGate(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>当前物理按压是否正被接受并按住（也即左板滚轮输出应暂停）。</summary>
    public bool IsAcceptedPressHeld => _acceptedPressDown;

    /// <summary>按住已被接受的左板右键期间为 true：调用方必须暂停左板滚轮输出。</summary>
    public bool IsScrollPaused => _acceptedPressDown;

    /// <summary>当前这次物理按压是否已被判为误触/弹跳并在等待抬起。</summary>
    public bool IsSuppressedUntilRelease => _suppressedUntilRelease;

    /// <summary>记录一次“有意义的左板滚动活动”（实际产出滚轮刻度或单次位移跨过防误触阈值时调用）。</summary>
    public void RegisterScrollActivity()
    {
        _lastScrollActivityTimestamp = _timeProvider.GetTimestamp();
    }

    /// <summary>
    /// 处理左板按压的按下沿（重复调用同一次按住返回 false）。
    /// 返回 true 表示接受这次按压（调用方应发出右键按下并触发 CLICK_STRONG 触觉）。
    /// </summary>
    public bool OnPressDown()
    {
        if (_pressDown)
        {
            return false;
        }

        _pressDown = true;
        var now = _timeProvider.GetTimestamp();

        if (_lastScrollActivityTimestamp is long scrollAt
            && _timeProvider.GetElapsedTime(scrollAt, now).TotalMilliseconds < LeftScrollGuardMs)
        {
            // 滚轮中误按：静默抑制到物理抬起，绝不补发。
            _suppressedUntilRelease = true;
            return false;
        }

        if (_lastAcceptedPressTimestamp is long acceptedAt
            && _timeProvider.GetElapsedTime(acceptedAt, now).TotalMilliseconds < LeftClickMinIntervalMs)
        {
            // 距上一次被接受的按下不足 75ms：判为按压弹跳，抑制到抬起。
            _suppressedUntilRelease = true;
            return false;
        }

        _acceptedPressDown = true;
        _lastAcceptedPressTimestamp = now;
        return true;
    }

    /// <summary>
    /// 处理左板按压的抬起沿。返回 true 表示这次按压此前被接受并按住
    /// （调用方应发出右键抬起并清空左板滚轮余量）。
    /// </summary>
    public bool OnPressUp()
    {
        if (!_pressDown)
        {
            return false;
        }

        _pressDown = false;
        var accepted = _acceptedPressDown;
        _acceptedPressDown = false;
        _suppressedUntilRelease = false;
        return accepted;
    }

    /// <summary>清空全部内部状态（配置切换、断连、重置时调用）。</summary>
    public void Reset()
    {
        _lastScrollActivityTimestamp = null;
        _lastAcceptedPressTimestamp = null;
        _pressDown = false;
        _acceptedPressDown = false;
        _suppressedUntilRelease = false;
    }
}
