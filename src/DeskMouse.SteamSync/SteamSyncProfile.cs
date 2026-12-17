namespace DeskMouse.SteamSync;

/// <summary>Steam 桌面模板的生成模式。</summary>
public enum SteamTemplateMode
{
    /// <summary>默认：映射当前配置的 10 个槽位与两只触摸板（配合 OffWhileSteam 使用）。</summary>
    Mapped = 0,

    /// <summary>全清零透传：克隆真实基线、禁用全部 group 并删除其 inputs/settings/gameactions（配合 OffOnlyInGame 使用）。</summary>
    BlankPassthrough = 1,
}

/// <summary>触控板在桌面布局中的用途；映射到 Steam VDF 的 group mode。</summary>
public enum SteamTrackpadMode
{
    /// <summary>2D 滚轮：映射为 Steam 原生 <c>scrollwheel</c> 模式（默认用于左触摸板）。</summary>
    ScrollWheel2D,

    /// <summary>桌面鼠标：映射为 <c>absolute_mouse</c> 模式（默认用于右触摸板）。</summary>
    Mouse,

    /// <summary>禁用触摸板：映射为 <c>disabled</c> 模式。</summary>
    Disabled
}

/// <summary>
/// Steam Desktop Layout 同步用的中立配置 DTO。
/// 不依赖 DeskMouse.Core 或任何 WinUI/Win32 类型，方便双向调用、JSON 持久化和离线单元测试。
/// </summary>
public sealed class SteamSyncProfile
{
    /// <summary>2026 款 Steam Controller 的 VDF controller_type。</summary>
    public const string TritonControllerType = "controller_triton";

    /// <summary>默认模板标题（写入 VDF 根节点的 title）。</summary>
    public const string DefaultTemplateTitle = "Steam Controller 桌面鼠标";

    /// <summary>清零模板标题（Steam Controller 桌面清零 (DeskMouse 接管)）。</summary>
    public const string BlankTemplateTitle = "Steam Controller 桌面清零 (DeskMouse 接管)";

    /// <summary>Bindings 字典要求的 10 个槽位，顺序固定用于错误提示与结果输出。</summary>
    public static IReadOnlyList<string> BindingInputNames { get; } = Array.AsReadOnly(new[]
    {
        "R1", "L1", "A", "B", "X", "Y", "DPadUp", "DPadDown", "DPadLeft", "DPadRight"
    });

    /// <summary>在 Steam 模板列表中显示的标题。</summary>
    public string TemplateTitle { get; set; } = DefaultTemplateTitle;

    /// <summary>VDF 根字段 controller_type，默认 controller_triton。</summary>
    public string ControllerType { get; set; } = TritonControllerType;

    /// <summary>
    /// 逻辑输入名到规范动作的双向映射。
    /// 键：R1、L1、A、B、X、Y、DPadUp、DPadDown、DPadLeft、DPadRight。
    /// 值：SteamKeyTokenMap 支持的规范动作，例如 MouseButton:Left、Key:RightControl。
    /// </summary>
    public Dictionary<string, string> Bindings { get; set; } = CreateDefaultBindings();

    /// <summary>左触摸板用途，默认 2D 滚轮。</summary>
    public SteamTrackpadMode LeftTrackpadMode { get; set; } = SteamTrackpadMode.ScrollWheel2D;

    /// <summary>右触摸板用途，默认鼠标。</summary>
    public SteamTrackpadMode RightTrackpadMode { get; set; } = SteamTrackpadMode.Mouse;

    /// <summary>创建一期默认配置：R1=左键、L1=右键、A=Enter、B=Esc、X=右 Ctrl、Y=中键、D-Pad=方向键。</summary>
    public static SteamSyncProfile CreateDefault() => new();

    /// <summary>创建一期默认的 10 个绑定，返回新的可变字典。</summary>
    public static Dictionary<string, string> CreateDefaultBindings() =>
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["R1"] = "MouseButton:Left",
            ["L1"] = "MouseButton:Right",
            ["A"] = "Key:Return",
            ["B"] = "Key:Escape",
            ["X"] = "Key:RightControl",
            ["Y"] = "MouseButton:Middle",
            ["DPadUp"] = "Key:Up",
            ["DPadDown"] = "Key:Down",
            ["DPadLeft"] = "Key:Left",
            ["DPadRight"] = "Key:Right"
        };

    /// <summary>深拷贝当前配置，便于在默认配置上做局部修改。</summary>
    public SteamSyncProfile Clone() => new()
    {
        TemplateTitle = TemplateTitle,
        ControllerType = ControllerType,
        Bindings = new Dictionary<string, string>(Bindings, StringComparer.OrdinalIgnoreCase),
        LeftTrackpadMode = LeftTrackpadMode,
        RightTrackpadMode = RightTrackpadMode
    };
}
