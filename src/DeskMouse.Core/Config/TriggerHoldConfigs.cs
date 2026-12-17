namespace DeskMouse.Core.Config;

/// <summary>
/// 左扳机按住时的修饰层配置。
/// <para>默认关闭：<see cref="Enabled"/> = false 时左扳机模拟量完全不参与映射；
/// 开启后扳机值升到 <see cref="EnterThreshold"/> 以上进入修饰层，降到 <see cref="ExitThreshold"/>
/// 以下才退出（迟滞避免在阈值附近抖动）。</para>
/// </summary>
public sealed class TriggerHoldLayerConfig
{
    /// <summary>是否启用左扳机修饰层，默认关闭。</summary>
    public bool Enabled { get; set; }

    /// <summary>进入修饰层的高阈值（0..1），默认 0.65。</summary>
    public double EnterThreshold { get; set; } = 0.65;

    /// <summary>退出修饰层的低阈值（0..1），默认 0.45；必须小于进入阈值。</summary>
    public double ExitThreshold { get; set; } = 0.45;

    /// <summary>修饰层没有为某个按键配置绑定（或值不是 None）时，是否回退到基础绑定；默认 true。</summary>
    public bool FallthroughToBase { get; set; } = true;

    /// <summary>修饰层生效期间的按键绑定，键与 <see cref="AppConfig.Bindings"/> 相同（规范名或别名）。</summary>
    public Dictionary<string, ActionBinding> Bindings { get; set; } = new(StringComparer.Ordinal);

    /// <summary>返回一份独立副本。</summary>
    public TriggerHoldLayerConfig Clone()
    {
        return new TriggerHoldLayerConfig
        {
            Enabled = Enabled,
            EnterThreshold = EnterThreshold,
            ExitThreshold = ExitThreshold,
            FallthroughToBase = FallthroughToBase,
            Bindings = new Dictionary<string, ActionBinding>(
                Bindings ?? new Dictionary<string, ActionBinding>(), StringComparer.Ordinal),
        };
    }
}

/// <summary>右扳机按住时打开的 8 扇区轮盘配置（Phase A 只保留状态机与主机口子，尚未绑定 UI 内容）。</summary>
public sealed class RightTriggerHoldConfig
{
    /// <summary>是否启用右扳机轮盘，默认关闭。</summary>
    public bool Enabled { get; set; }

    /// <summary>打开轮盘的扳机高阈值（0..1），默认 0.65。</summary>
    public double EnterThreshold { get; set; } = 0.65;

    /// <summary>关闭轮盘的扳机低阈值（0..1），默认 0.45；必须小于打开阈值。</summary>
    public double ExitThreshold { get; set; } = 0.45;

    /// <summary>轮盘扇区的几何参数与预留条目列表。</summary>
    public RadialMenuOptions RadialMenu { get; set; } = new();

    /// <summary>返回一份独立副本。</summary>
    public RightTriggerHoldConfig Clone()
    {
        return new RightTriggerHoldConfig
        {
            Enabled = Enabled,
            EnterThreshold = EnterThreshold,
            ExitThreshold = ExitThreshold,
            RadialMenu = (RadialMenu ?? new RadialMenuOptions()).Clone(),
        };
    }
}

/// <summary>8 扇区轮盘的几何参数与预留条目列表（扇区 0 = 正上，顺时针编号）。</summary>
public sealed class RadialMenuOptions
{
    /// <summary>中心死区半径（进入选择所需的最小摇杆矢量长度），默认 0.35。</summary>
    public double InnerDeadzone { get; set; } = 0.35;

    /// <summary>中心死区的迟滞：已选中后要掉到 InnerDeadzone - DeadzoneHysteresis 以下才取消选择，默认 0.05。</summary>
    public double DeadzoneHysteresis { get; set; } = 0.05;

    /// <summary>扇区边界的角度迟滞（度），默认 6；跨过边界再多转这么多度才换格。</summary>
    public double AngularHysteresisDegrees { get; set; } = 6.0;

    /// <summary>扇区编号的旋转偏移（度），按顺时针方向旋转；默认 0（0 号扇区正上）。</summary>
    public double RotationOffsetDegrees { get; set; }

    /// <summary>预留的轮盘条目列表（本阶段不参与输入输出，供 v1.3.0 的 UI 填充）。</summary>
    public List<RadialMenuItem> Items { get; set; } = new();

    /// <summary>返回一份独立副本。</summary>
    public RadialMenuOptions Clone()
    {
        var copy = new RadialMenuOptions
        {
            InnerDeadzone = InnerDeadzone,
            DeadzoneHysteresis = DeadzoneHysteresis,
            AngularHysteresisDegrees = AngularHysteresisDegrees,
            RotationOffsetDegrees = RotationOffsetDegrees,
            Items = new List<RadialMenuItem>(),
        };

        if (Items is not null)
        {
            foreach (var item in Items)
            {
                if (item is not null)
                {
                    copy.Items.Add(item.Clone());
                }
            }
        }

        return copy;
    }
}

/// <summary>轮盘条目（预留给下一阶段的轮盘 UI / 动作绑定）。</summary>
public sealed class RadialMenuItem
{
    /// <summary>稳定的条目 id。</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>展示给用户的标签。</summary>
    public string Label { get; set; } = string.Empty;

    /// <summary>选中时希望触发的动作；本阶段只保存不执行。</summary>
    public ActionBinding Action { get; set; } = ActionBinding.None;

    /// <summary>返回一份独立副本。</summary>
    public RadialMenuItem Clone()
    {
        return new RadialMenuItem
        {
            Id = Id,
            Label = Label,
            Action = Action,
        };
    }
}
