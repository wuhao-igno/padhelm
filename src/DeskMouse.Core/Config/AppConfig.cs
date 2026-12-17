namespace DeskMouse.Core.Config;

/// <summary>Steam 共存策略。</summary>
public enum SteamCoexistenceMode
{
    /// <summary>默认：检测到 Steam 运行即礼让，Steam 退出 6 秒后恢复接管。</summary>
    OffWhileSteam = 0,

    /// <summary>手动：不因 Steam 自动礼让，由用户（UI/CLI）显式切换。</summary>
    Manual = 1,

    /// <summary>
    /// 仅游戏时礼让：Steam 客户端空闲时仍由 DeskMouse 接管，进入游戏后立刻礼让，
    /// 退出游戏回到桌面 400ms 后收回控制权。推荐配合 Steam 桌面「清零布局」使用。
    /// </summary>
    OffOnlyInGame = 2,
}

/// <summary>
/// 触控板 LRA 触觉反馈强度。数值本身无意义，仅用于序列化；
/// 映射到 Triton 0x82 触觉命令报告的 gain_db 为：Low = -6 dB、Medium = -3 dB、High = 0 dB。
/// </summary>
public enum TrackpadHapticStrength
{
    /// <summary>轻柔。</summary>
    Low = 0,

    /// <summary>适中（默认）。</summary>
    Medium = 1,

    /// <summary>明显。</summary>
    High = 2,
}

/// <summary>
/// 强类型 JSON 配置（schemaVersion = 3）。
/// 默认值即一期推荐值 + LT 组合键层预设，键位默认值见 <see cref="DefaultConfig"/>。
/// </summary>
public sealed class AppConfig
{
    /// <summary>当前配置结构版本。</summary>
    public const int CurrentSchemaVersion = 3;

    /// <summary>配置结构版本号，目前为 3（v1/v2 旧配置会在读取时无损迁移）。</summary>
    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    /// <summary>是否随 Windows 登录自动启动（由 AutoStartManager 同步注册表）。</summary>
    public bool AutoStart { get; set; }

    /// <summary>Steam 共存模式，默认 <see cref="SteamCoexistenceMode.OffWhileSteam"/>。</summary>
    public SteamCoexistenceMode SteamCoexistenceMode { get; set; } = SteamCoexistenceMode.OffWhileSteam;

    /// <summary>右触控板相对鼠标灵敏度（像素/整块触控板归一化位移）。</summary>
    public double MouseSensitivity { get; set; } = 1200.0;

    /// <summary>右触控板逐次采样的最小位移阈值（归一化坐标），低于此值视为手抖。</summary>
    public double MouseDeadzone { get; set; } = 0.0005;

    /// <summary>左触控板 2D 滚轮灵敏度（滚轮格数/整块触控板归一化位移）。</summary>
    public double ScrollSensitivity { get; set; } = 32.0;

    /// <summary>是否反转左触控板的垂直滚动方向。</summary>
    public bool InvertVerticalScroll { get; set; }

    /// <summary>是否反转左触控板的水平滚动方向。</summary>
    public bool InvertHorizontalScroll { get; set; }

    /// <summary>是否启用左右触控板下 LRA 的触觉反馈（默认开启；旧 config.json 缺字段时也取 true）。</summary>
    public bool TrackpadHapticsEnabled { get; set; } = true;

    /// <summary>触控板触觉反馈强度，默认 <see cref="TrackpadHapticStrength.Medium"/>。</summary>
    public TrackpadHapticStrength TrackpadHapticsStrength { get; set; } = TrackpadHapticStrength.Medium;

    /// <summary>
    /// 手柄按键 → 动作绑定。键为 <see cref="Input.ControllerButton"/> 的规范名或常用别名
    /// （如 RightShoulder / South / DPadUp，也接受 R1 / A 等别名）。
    /// 未出现的按键等价于 <see cref="ActionBinding.None"/>。
    /// </summary>
    public Dictionary<string, ActionBinding> Bindings { get; set; } = new(StringComparer.Ordinal);

    /// <summary>左扳机（左扳机模拟量）按住时生效的修饰层；默认配置中启用，含 LT+B=Backspace、LT+A=Space。</summary>
    public TriggerHoldLayerConfig LeftTriggerHold { get; set; } = new();

    /// <summary>右扳机按住时打开的 8 扇区轮盘（Phase A 只有状态机与主机口子）；默认关闭。</summary>
    public RightTriggerHoldConfig RightTriggerHold { get; set; } = new();

    /// <summary>音频转震动驱动联动配置（缺省自动初始化，保持 schema v2 向后兼容）。</summary>
    public AudioHapticsConfig AudioHaptics { get; set; } = new();

    /// <summary>返回一份独立副本，修改副本不会影响原配置。</summary>
    public AppConfig Clone()
    {
        return new AppConfig
        {
            SchemaVersion = SchemaVersion,
            AutoStart = AutoStart,
            SteamCoexistenceMode = SteamCoexistenceMode,
            MouseSensitivity = MouseSensitivity,
            MouseDeadzone = MouseDeadzone,
            ScrollSensitivity = ScrollSensitivity,
            InvertVerticalScroll = InvertVerticalScroll,
            InvertHorizontalScroll = InvertHorizontalScroll,
            TrackpadHapticsEnabled = TrackpadHapticsEnabled,
            TrackpadHapticsStrength = TrackpadHapticsStrength,
            Bindings = new Dictionary<string, ActionBinding>(Bindings ?? new Dictionary<string, ActionBinding>(), StringComparer.Ordinal),
            LeftTriggerHold = (LeftTriggerHold ?? new TriggerHoldLayerConfig()).Clone(),
            RightTriggerHold = (RightTriggerHold ?? new RightTriggerHoldConfig()).Clone(),
            AudioHaptics = (AudioHaptics ?? new AudioHapticsConfig()).Clone(),
        };
    }

    /// <summary>统计有效（非 None）的绑定数量，用于运行时状态展示。</summary>
    public int CountEffectiveBindings()
    {
        if (Bindings is null)
        {
            return 0;
        }

        var count = 0;
        foreach (var binding in Bindings.Values)
        {
            if (!binding.IsNone)
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>统计左扳机修饰层有效（非 None）的绑定数量，用于界面展示。</summary>
    public int CountEffectiveLeftTriggerBindings()
    {
        var bindings = LeftTriggerHold?.Bindings;
        if (bindings is null)
        {
            return 0;
        }

        var count = 0;
        foreach (var binding in bindings.Values)
        {
            if (!binding.IsNone)
            {
                count++;
            }
        }

        return count;
    }
}
