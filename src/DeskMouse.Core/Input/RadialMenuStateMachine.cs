using DeskMouse.Core.Config;

namespace DeskMouse.Core.Input;

/// <summary>
/// 轮盘 UI 的主机口子：Phase A 只定义最小回调，不强绑任何 WinUI 轮盘内容。
/// 实现必须快速返回、绝不抛异常（调用方是输入轮询线程）。
/// </summary>
public interface IRadialMenuHost
{
    /// <summary>一次轮盘会话打开（<paramref name="sessionId"/> 递增唯一，<paramref name="itemCount"/> 为预留条目数）。</summary>
    void Open(int sessionId, int itemCount);

    /// <summary>当前选中的扇区（0 = 正上，顺时针 0..7；null 表示位于中心死区）。</summary>
    void UpdateSelection(int sessionId, int? selectedIndex);

    /// <summary>会话关闭；<paramref name="selectedIndex"/> 是关闭瞬间选中的扇区（可空）。</summary>
    void Close(int sessionId, int? selectedIndex);
}

/// <summary>空轮盘主机：什么都不做（默认注入，离线测试也用它）。</summary>
public sealed class NullRadialMenuHost : IRadialMenuHost
{
    /// <summary>全局单例。</summary>
    public static NullRadialMenuHost Instance { get; } = new();

    private NullRadialMenuHost()
    {
    }

    /// <inheritdoc />
    public void Open(int sessionId, int itemCount)
    {
    }

    /// <inheritdoc />
    public void UpdateSelection(int sessionId, int? selectedIndex)
    {
    }

    /// <inheritdoc />
    public void Close(int sessionId, int? selectedIndex)
    {
    }
}

/// <summary>一次 <see cref="RadialMenuStateMachine.Update"/> 的结果快照。</summary>
public readonly record struct RadialMenuUpdate(
    bool SessionOpened,
    bool SessionClosed,
    bool SelectionChanged,
    int SessionId,
    int? SelectedIndex,
    double AngleDegrees,
    double Magnitude,
    bool InDeadzone);

/// <summary>
/// 右扳机 8 扇区轮盘的纯逻辑状态机（不依赖 WinUI / SDL）。
/// <list type="bullet">
/// <item>扇区编号 0 = 正上，按顺时针 0..7；方向角 = <c>atan2(x, -y)</c>，wrap 到 [-180, 180)，
/// 再减去 <see cref="RadialMenuOptions.RotationOffsetDegrees"/>。</item>
/// <item>角度迟滞：已选中某扇区时，要越过边界再多转
/// <see cref="RadialMenuOptions.AngularHysteresisDegrees"/> 度才会换格。</item>
/// <item>中心死区迟滞：未选中时需要摇杆长度 ≥ InnerDeadzone 才进入扇区；
/// 已选中后要掉到 InnerDeadzone - DeadzoneHysteresis 以下才取消选择。</item>
/// <item>每次打开一个新会话 <see cref="SessionId"/> 递增；换到新的非空扇区时
/// 调用 <see cref="IHapticFeedback.PulseRadialSelectionChanged"/>。</item>
/// <item>右扳机 ≥ EnterThreshold 打开，&lt; ExitThreshold 关闭（阈值迟滞）。</item>
/// </list>
/// </summary>
public sealed class RadialMenuStateMachine
{
    /// <summary>扇区数量固定为 8。</summary>
    public const int SectorCount = 8;

    /// <summary>每个扇区张角（度）。</summary>
    public const double SectorAngleDegrees = 360.0 / SectorCount;

    private readonly RadialMenuOptions _options;
    private readonly IHapticFeedback _hapticFeedback;
    private readonly double _enterThreshold;
    private readonly double _exitThreshold;
    private bool _open;
    private int _sessionId;
    private int? _selectedIndex;
    private double _angleDegrees;
    private double _magnitude;

    /// <summary>创建状态机；<paramref name="options"/> 省略时用默认几何参数。</summary>
    public RadialMenuStateMachine(
        RadialMenuOptions? options = null,
        IHapticFeedback? hapticFeedback = null,
        double enterThreshold = 0.65,
        double exitThreshold = 0.45)
    {
        _options = options ?? new RadialMenuOptions();
        _hapticFeedback = hapticFeedback ?? NullHapticFeedback.Instance;
        _enterThreshold = enterThreshold;
        _exitThreshold = exitThreshold;
    }

    /// <summary>当前是否处于打开会话。</summary>
    public bool IsOpen => _open;

    /// <summary>会话编号：初始 0，每次打开递增 1。</summary>
    public int SessionId => _sessionId;

    /// <summary>当前选中的扇区（0..7）；在中心死区内为 null。</summary>
    public int? SelectedIndex => _selectedIndex;

    /// <summary>最近一次 Update 的相对角度（已 wrap 到 [-180, 180) 并减去旋转偏移；死区内为 0）。</summary>
    public double AngleDegrees => _angleDegrees;

    /// <summary>最近一次 Update 的摇杆矢量长度。</summary>
    public double Magnitude => _magnitude;

    /// <summary>预留条目数（仅用于传给主机，不参与选格）。</summary>
    public int ItemCount => _options.Items?.Count ?? 0;

    /// <summary>
    /// 用一帧的右扳机模拟量（0..1）与右摇杆坐标（-1..1）推进状态机。
    /// <paramref name="strength"/> 是换格时传给触觉反馈的强度。
    /// </summary>
    public RadialMenuUpdate Update(
        double trigger,
        double x,
        double y,
        TrackpadHapticStrength strength = TrackpadHapticStrength.Medium)
    {
        var magnitude = Math.Sqrt(x * x + y * y);
        if (double.IsNaN(magnitude) || double.IsInfinity(magnitude))
        {
            magnitude = 0;
        }

        var opened = false;
        var closed = false;

        if (!_open)
        {
            if (!double.IsFinite(trigger) || trigger < _enterThreshold)
            {
                _magnitude = magnitude;
                return new RadialMenuUpdate(false, false, false, _sessionId, _selectedIndex, _angleDegrees, magnitude, true);
            }

            _open = true;
            _sessionId++;
            _selectedIndex = null;
            _angleDegrees = 0;
            opened = true;
        }
        else if (!double.IsFinite(trigger) || trigger < _exitThreshold)
        {
            _open = false;
            _selectedIndex = null;
            _angleDegrees = 0;
            _magnitude = magnitude;
            return new RadialMenuUpdate(false, true, false, _sessionId, null, 0, magnitude, true);
        }

        var previousIndex = _selectedIndex;
        _magnitude = magnitude;

        var innerDeadzone = _options.InnerDeadzone;
        var exitDeadzone = Math.Max(0, innerDeadzone - Math.Max(0, _options.DeadzoneHysteresis));
        var hasAngle = false;
        var angle = 0.0;

        if (magnitude >= innerDeadzone || (previousIndex is not null && magnitude >= exitDeadzone))
        {
            hasAngle = true;
            angle = RelativeAngle(x, y, _options.RotationOffsetDegrees);
        }

        if (previousIndex is int current)
        {
            if (magnitude >= exitDeadzone)
            {
                // 还在迟滞带内或更远处：默认保持当前扇区，只有角度越过边界 + 迟滞才换格。
                if (hasAngle)
                {
                    _angleDegrees = angle;
                    if (magnitude >= innerDeadzone)
                    {
                        var center = current * SectorAngleDegrees;
                        var delta = Math.Abs(WrapDegrees(angle - center));
                        if (delta > SectorAngleDegrees / 2 + Math.Max(0, _options.AngularHysteresisDegrees))
                        {
                            _selectedIndex = GetSectorIndex(angle);
                        }
                    }
                }
            }
            else
            {
                _selectedIndex = null;
                _angleDegrees = 0;
            }
        }
        else if (magnitude >= innerDeadzone && hasAngle)
        {
            _angleDegrees = angle;
            _selectedIndex = GetSectorIndex(angle);
        }
        else
        {
            _angleDegrees = 0;
        }

        var selectionChanged = previousIndex != _selectedIndex;
        if (selectionChanged && _selectedIndex is not null)
        {
            _hapticFeedback.PulseRadialSelectionChanged(strength);
        }

        return new RadialMenuUpdate(
            opened,
            closed,
            selectionChanged,
            _sessionId,
            _selectedIndex,
            _angleDegrees,
            magnitude,
            _selectedIndex is null);
    }

    /// <summary>
    /// 立即取消当前会话（例如断连、配置切换、轮盘被外部关闭）。
    /// 返回 true 表示此前确实处于打开状态；SessionId 不再回退。
    /// </summary>
    public bool Cancel()
    {
        if (!_open)
        {
            return false;
        }

        _open = false;
        _selectedIndex = null;
        _angleDegrees = 0;
        _magnitude = 0;
        return true;
    }

    /// <summary>把任意角度 wrap 到 [-180, 180) 区间（180 归一到 -180，-0 归一到 0）。</summary>
    public static double WrapDegrees(double degrees)
    {
        if (!double.IsFinite(degrees))
        {
            return 0;
        }

        var wrapped = degrees % 360.0;
        if (wrapped >= 180.0)
        {
            wrapped -= 360.0;
        }
        else if (wrapped < -180.0)
        {
            wrapped += 360.0;
        }

        return wrapped == 0.0 ? 0.0 : wrapped;
    }

    /// <summary>把 [-180,180) 的角度换算成扇区编号（0 = 正上、顺时针）。</summary>
    public static int GetSectorIndex(double angleDegrees)
    {
        var angle = WrapDegrees(angleDegrees);
        var index = (int)Math.Floor((angle + SectorAngleDegrees / 2) / SectorAngleDegrees);
        return ((index % SectorCount) + SectorCount) % SectorCount;
    }

    /// <summary>计算方向角：<c>atan2(x, -y)</c> 转度后 wrap 到 [-180,180)，再减去旋转偏移。</summary>
    public static double RelativeAngle(double x, double y, double rotationOffsetDegrees = 0)
    {
        var degrees = Math.Atan2(x, -y) * 180.0 / Math.PI;
        return WrapDegrees(degrees - rotationOffsetDegrees);
    }
}
