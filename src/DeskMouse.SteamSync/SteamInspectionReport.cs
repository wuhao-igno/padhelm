namespace DeskMouse.SteamSync;

/// <summary>对一个 configset_*.vdf 的只读扫描结果。</summary>
public sealed class SteamConfigSetScan
{
    /// <summary>文件绝对路径。</summary>
    public required string Path { get; init; }

    /// <summary>文件名，例如 configset_controller_triton.vdf。</summary>
    public required string FileName { get; init; }

    /// <summary>从文件名推断的控制器类型；configset_controller_triton.vdf 对应 controller_triton。</summary>
    public string? ControllerTypeHint { get; init; }

    /// <summary>从文件名推断的控制器序列号（例如 configset_TST0000000001.vdf 对应 TST0000000001）；通用类型 configset 为 null。</summary>
    public string? SerialNumberHint { get; init; }

    /// <summary>controller_config 下的条目数（每个 appid 一条）。</summary>
    public int EntryCount { get; init; }

    /// <summary>controller_config 下出现的 appid，按文件顺序。</summary>
    public IReadOnlyList<string> AppIds { get; init; } = Array.Empty<string>();

    /// <summary>是否包含 413080 条目（Steam Controller 桌面配置使用的 appid）。</summary>
    public bool Has413080Entry { get; init; }

    /// <summary>413080 条目的概要，例如 autosave=1。</summary>
    public string? Entry413080Summary { get; init; }

    /// <summary>解析失败时的中文错误；正常为 null。</summary>
    public string? Error { get; init; }
}

/// <summary>Desktop 预设中一个输入口的绑定摘要。</summary>
public sealed class SteamKeyBindingSummary
{
    /// <summary>面向使用者的逻辑输入名，例如 R1、A、DPadUp、LeftTrackpad。</summary>
    public required string Input { get; init; }

    /// <summary>所属 group 的 id。</summary>
    public required string GroupId { get; init; }

    /// <summary>group_source_bindings 中的来源名，例如 switch、button_diamond、dpad。</summary>
    public required string Source { get; init; }

    /// <summary>VDF inputs 里的输入名，例如 right_bumper、button_a、dpad_north。</summary>
    public required string VdfInput { get; init; }

    /// <summary>VDF 里的原始绑定字符串，例如 key_press RETURN。</summary>
    public required string BindingText { get; init; }

    /// <summary>可 1:1 映射时的规范动作；无法映射时为 null。</summary>
    public string? CanonicalAction { get; init; }

    /// <summary>是否成功映射到 SteamKeyTokenMap 的 Exact 表。</summary>
    public bool IsMapped => CanonicalAction is not null;
}

/// <summary>对一个 controller_mappings VDF 文件的只读解析摘要。</summary>
public sealed class SteamDesktopLayoutScan
{
    /// <summary>文件绝对路径。</summary>
    public required string Path { get; init; }

    /// <summary>文件名。</summary>
    public required string FileName { get; init; }

    /// <summary>根节点 controller_mappings 的 title。</summary>
    public string? Title { get; init; }

    /// <summary>文件内实际解析到的 controller_type（不是按文件名猜的）。</summary>
    public string? ControllerType { get; init; }

    /// <summary>根节点的 description。</summary>
    public string? Description { get; init; }

    public int GroupCount { get; init; }

    /// <summary>mode 不是 disabled 的 group 数量（清零布局必须为 0）。</summary>
    public int EnabledGroupCount { get; init; }

    /// <summary>mode 不是 disabled 的 group id 列表（清零布局必须为空）。</summary>
    public IReadOnlyList<string> NonDisabledGroups { get; init; } = Array.Empty<string>();

    /// <summary>
    /// 是否“事实上全清零”：全部 group 都是 disabled，且全树找不到任何 binding 产出节点或
    /// key_press / mouse_button / mouse_wheel / xinput_button / controller_action 输出 token。
    /// </summary>
    public bool IsEffectivelyBlank { get; init; }

    public int PresetCount { get; init; }

    public IReadOnlyList<string> PresetNames { get; init; } = Array.Empty<string>();

    public string? DefaultPresetName { get; init; }

    /// <summary>Default 预设中左触摸板激活 group 的 VDF mode；未找到时为 null。</summary>
    public string? LeftTrackpadMode { get; init; }

    /// <summary>Default 预设中右触摸板激活 group 的 VDF mode；未找到时为 null。</summary>
    public string? RightTrackpadMode { get; init; }

    /// <summary>Default 预设的键位摘要（一期关注的 10 个按钮 / D-Pad / 2 个触摸板模式）。</summary>
    public IReadOnlyList<SteamKeyBindingSummary> KeySummaries { get; init; } =
        Array.Empty<SteamKeyBindingSummary>();

    /// <summary>本文件 Default 预设里无法 1:1 映射的绑定或结构项。</summary>
    public IReadOnlyList<string> UnsupportedItems { get; init; } = Array.Empty<string>();

    /// <summary>解析失败时的中文错误；正常为 null。</summary>
    public string? Error { get; init; }
}

/// <summary>InspectCurrentDesktopLayouts 返回的结构化只读诊断报告。</summary>
public sealed class SteamDesktopLayoutReport
{
    public string? SteamDirectory { get; init; }

    public bool SteamDirectoryExists { get; init; }

    /// <summary>Steam Controller Configs 下的全部账号目录 id。</summary>
    public IReadOnlyList<string> AccountIds { get; init; } = Array.Empty<string>();

    /// <summary>当前账号 id（由 loginusers.vdf 的 SteamID64 减去基址换算），无法确定时为 null。</summary>
    public string? CurrentAccountId { get; init; }

    public string? CurrentAccountName { get; init; }

    public string? CurrentAccountDirectory { get; init; }

    /// <summary>当前账号的 config 目录。</summary>
    public string? ConfigDirectory { get; init; }

    /// <summary>configset_controller_triton.vdf 路径。</summary>
    public string? TritonConfigSetPath { get; init; }

    public bool TritonConfigSetPresent { get; init; }

    public int TritonConfigSetEntryCount { get; init; }

    public bool TritonConfigSetHas413080Entry { get; init; }

    /// <summary>当前账号 config 下的 413080 目录（桌面配置）。</summary>
    public string? DesktopConfigDirectory { get; init; }

    /// <summary>
    /// 当前 413080 目录里最相关的布局路径：优先 controller_triton.vdf，没有则回退顺序第一个 *.vdf。
    /// 没有找到任何布局时为 null。
    /// </summary>
    public string? EffectiveLayoutPath { get; init; }

    /// <summary>EffectiveLayoutPath 文件内实际解析到的 controller_type（可能是 controller_neptune）。</summary>
    public string? ActualControllerType { get; init; }

    /// <summary>选中的布局是否是 controller_triton。</summary>
    public bool EffectiveLayoutIsTriton { get; init; }

    /// <summary>当前生效的桌面布局是否已经在事实上全清零（全部 group disabled 且零输出）。</summary>
    public bool EffectiveLayoutIsBlank { get; init; }

    /// <summary>选中布局的键位摘要，便于直接展示。</summary>
    public IReadOnlyList<SteamKeyBindingSummary> KeySummaries { get; init; } =
        Array.Empty<SteamKeyBindingSummary>();

    /// <summary>选中布局的不支持项，以及 controller_type 不匹配等顶层诊断。</summary>
    public IReadOnlyList<string> UnsupportedItems { get; init; } = Array.Empty<string>();

    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();

    /// <summary>所有扫描过的 configset_*.vdf 摘要。</summary>
    public IReadOnlyList<SteamConfigSetScan> ConfigSets { get; init; } = Array.Empty<SteamConfigSetScan>();

    /// <summary>413080 目录里所有扫描过的 *.vdf 布局摘要。</summary>
    public IReadOnlyList<SteamDesktopLayoutScan> Layouts { get; init; } = Array.Empty<SteamDesktopLayoutScan>();
}
