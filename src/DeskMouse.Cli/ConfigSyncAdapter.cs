using DeskMouse.Core.Config;
using DeskMouse.Core.Input;
using DeskMouse.SteamSync;

namespace DeskMouse.Cli;

/// <summary>Steam 桌面模板支持的一个逻辑槽位与 DeskMouse 规范按钮名的对应关系。</summary>
public sealed record ConfigSyncSlotDefinition(string Slot, string Button);

/// <summary>单个 Steam 槽位的映射结果（直接映射或带警告的回退）。</summary>
public sealed class ConfigSyncSlot
{
    /// <summary>Steam 模板逻辑输入名：R1、L1、A、B、X、Y、DPadUp…。</summary>
    public required string Slot { get; init; }

    /// <summary>DeskMouse 规范按钮名：RightShoulder、South…。</summary>
    public required string Button { get; init; }

    /// <summary>配置中的动作（规范文本，例如 MouseButton:Left）；未配置 / None 时为 None。</summary>
    public required string Action { get; init; }

    /// <summary>最终写入 SteamSyncProfile 的规范动作（回退时为 Steam 默认动作）。</summary>
    public required string SteamAction { get; init; }

    /// <summary>是否为配置中的动作直接映射（true 表示未回退）。</summary>
    public bool Mapped { get; init; }

    /// <summary>是否使用了 Steam 默认动作回退。</summary>
    public bool Fallback => !Mapped;

    /// <summary>回退时的中文警告；成功映射时为 null。</summary>
    public string? Warning { get; init; }
}

/// <summary>把 AppConfig 桥接为 SteamSyncProfile 的完整结果：模板配置、逐槽位映射与中文警告。</summary>
public sealed class ConfigSyncAdaptation
{
    /// <summary>可直接交给 SteamVdfSyncService 的 Steam 模板配置（10 个槽位全部可精确映射）。</summary>
    public required SteamSyncProfile Profile { get; init; }

    /// <summary>10 个 Steam 槽位的逐项映射结果，顺序与 <see cref="SteamSyncProfile.BindingInputNames"/> 一致。</summary>
    public required IReadOnlyList<ConfigSyncSlot> Slots { get; init; }

    /// <summary>None、Steam 不支持的动作、未支持按钮等中文警告；不会因不支持而崩溃。</summary>
    public required IReadOnlyList<string> Warnings { get; init; }

    /// <summary>直接映射的槽位数量（不含回退）。</summary>
    public int MappedCount => Slots.Count(slot => slot.Mapped);

    /// <summary>是否存在任何回退/警告。</summary>
    public bool HasWarnings => Warnings.Count > 0;
}

/// <summary>
/// 核心桥接：把当前 <see cref="AppConfig.Bindings"/> 映射为 <see cref="SteamSyncProfile"/>。
/// <para>
/// 支持 R1/L1/A/B/X/Y/DPad* 共 10 个槽位（RightShoulder→R1、LeftShoulder→L1、
/// South→A、East→B、West→X、North→Y），动作转为无空格规范格式（MouseButton:Left / Key:RightControl）。
/// </para>
/// <para>
/// Steam 模板要求 10 个槽位都是可精确映射的动作，因此对 None、缺失、Steam 不支持的动作
/// （如 Key:Pause、F13 以上按键）不抛异常，而是发出清晰的中文 warning，并回退为该槽位的 Steam 默认动作。
/// </para>
/// </summary>
public static class ConfigSyncAdapter
{
    private static readonly ConfigSyncSlotDefinition[] SlotDefinitions =
    {
        new("R1", nameof(ControllerButton.RightShoulder)),
        new("L1", nameof(ControllerButton.LeftShoulder)),
        new("A", nameof(ControllerButton.South)),
        new("B", nameof(ControllerButton.East)),
        new("X", nameof(ControllerButton.West)),
        new("Y", nameof(ControllerButton.North)),
        new("DPadUp", nameof(ControllerButton.DPadUp)),
        new("DPadDown", nameof(ControllerButton.DPadDown)),
        new("DPadLeft", nameof(ControllerButton.DPadLeft)),
        new("DPadRight", nameof(ControllerButton.DPadRight)),
    };

    /// <summary>Steam 桌面模板支持的 10 个槽位与 DeskMouse 规范按钮名的顺序映射表。</summary>
    public static IReadOnlyList<ConfigSyncSlotDefinition> SupportedSlots { get; } = Array.AsReadOnly(SlotDefinitions);

    private static readonly Dictionary<ControllerButton, string> SlotByButton = BuildSlotTable();

    private static Dictionary<ControllerButton, string> BuildSlotTable()
    {
        var table = new Dictionary<ControllerButton, string>();
        foreach (var definition in SlotDefinitions)
        {
            if (!ControllerButtonCatalog.TryParseName(definition.Button, out var button))
            {
                throw new InvalidOperationException("内部错误：Steam 槽位映射引用了未知按钮 " + definition.Button);
            }

            table[button] = definition.Slot;
        }

        return table;
    }

    /// <summary>把配置适配为 Steam 模板配置并返回完整映射信息；不会修改传入的配置。</summary>
    public static ConfigSyncAdaptation Adapt(AppConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var warnings = new List<string>();
        var bindings = config.Bindings ?? new Dictionary<string, ActionBinding>();

        // 按规范按钮归并（兼容 R1 / RightShoulder 等别名写法）。
        var configured = new Dictionary<ControllerButton, (string Key, ActionBinding Binding)>();
        foreach (var pair in bindings)
        {
            if (!ControllerButtonCatalog.TryParseName(pair.Key, out var button))
            {
                warnings.Add($"配置中存在未知的手柄按键“{pair.Key}”，已忽略该绑定。");
                continue;
            }

            if (configured.ContainsKey(button))
            {
                warnings.Add(
                    $"配置中手柄按键 {ControllerButtonCatalog.GetCanonicalName(button)} 重复出现（“{pair.Key}”），已采用先出现的一项。");
                continue;
            }

            configured[button] = (pair.Key, pair.Value);
        }

        var defaultProfile = SteamSyncProfile.CreateDefault();
        var profile = defaultProfile.Clone();
        var slots = new List<ConfigSyncSlot>(SlotDefinitions.Length);

        foreach (var definition in SlotDefinitions)
        {
            var slot = definition.Slot;
            var button = definition.Button;
            var fallback = defaultProfile.Bindings[slot];

            if (!configured.TryGetValue(ParseButton(button), out var entry))
            {
                var warning =
                    $"Steam 模板槽位 {slot}（{button}）未绑定（等价于 None）；Steam 模板不支持空绑定，已回退为默认动作 {fallback}。";
                warnings.Add(warning);
                slots.Add(new ConfigSyncSlot
                {
                    Slot = slot,
                    Button = button,
                    Action = "None",
                    SteamAction = fallback,
                    Mapped = false,
                    Warning = warning,
                });
                continue;
            }

            var binding = entry.Binding;
            if (binding.IsNone)
            {
                var warning =
                    $"Steam 模板槽位 {slot}（{button}）的 DeskMouse 绑定为 None（未绑定）；Steam 模板不支持空绑定，已回退为默认动作 {fallback}。";
                warnings.Add(warning);
                slots.Add(new ConfigSyncSlot
                {
                    Slot = slot,
                    Button = button,
                    Action = "None",
                    SteamAction = fallback,
                    Mapped = false,
                    Warning = warning,
                });
                continue;
            }

            var canonical = FormatCanonicalAction(binding);
            if (!binding.IsValid)
            {
                var warning =
                    $"Steam 模板槽位 {slot}（{button}）的绑定“{canonical}”不是合法的 DeskMouse 动作，已回退为默认动作 {fallback}。";
                warnings.Add(warning);
                slots.Add(new ConfigSyncSlot
                {
                    Slot = slot,
                    Button = button,
                    Action = canonical,
                    SteamAction = fallback,
                    Mapped = false,
                    Warning = warning,
                });
                continue;
            }

            if (!SteamKeyTokenMap.TryMapAction(canonical, out _))
            {
                var reason = SteamKeyTokenMap.TryDescribe(canonical, out var description)
                    ? description.Note
                    : "Steam 键名表没有对应的键名 token，无法 1:1 映射。";
                var warning =
                    $"Steam 模板槽位 {slot}（{button}）的动作“{canonical}”无法映射为 Steam 动作：{reason} 已回退为默认动作 {fallback}。";
                warnings.Add(warning);
                slots.Add(new ConfigSyncSlot
                {
                    Slot = slot,
                    Button = button,
                    Action = canonical,
                    SteamAction = fallback,
                    Mapped = false,
                    Warning = warning,
                });
                continue;
            }

            profile.Bindings[slot] = canonical;
            slots.Add(new ConfigSyncSlot
            {
                Slot = slot,
                Button = button,
                Action = canonical,
                SteamAction = canonical,
                Mapped = true,
                Warning = null,
            });
        }

        // 不属于 Steam 桌面模板 10 个槽位的额外绑定（扳机点击、背键 L4/L5/R4/R5、View/Menu/Steam 等）只告警不写入。
        foreach (var pair in configured)
        {
            if (SlotByButton.ContainsKey(pair.Key))
            {
                continue;
            }

            if (pair.Key == ControllerButton.LeftTrackpadClick
                || pair.Key == ControllerButton.RightTrackpadClick
                || (pair.Key == ControllerButton.View && pair.Value.Binding.Kind == ActionKind.SystemAction))
            {
                // 双触摸板按压与 View 默认的 SystemAction（切换触摸键盘）都由 DeskMouse 自己注入，
                // 不属于 Steam 模板 10 个槽位：安静忽略，不产生警告（默认配置会带这些条目）。
                continue;
            }

            var binding = pair.Value.Binding;
            if (binding.IsNone)
            {
                continue;
            }

            var canonical = FormatCanonicalAction(binding);
            warnings.Add(
                $"按键 {ControllerButtonCatalog.GetCanonicalName(pair.Key)}（配置键“{pair.Value.Key}”）的动作“{canonical}”" +
                "不在 Steam 桌面模板支持的 10 个槽位（R1、L1、A、B、X、Y、DPadUp、DPadDown、DPadLeft、DPadRight）内，已忽略。");
        }

        return new ConfigSyncAdaptation
        {
            Profile = profile,
            Slots = slots.AsReadOnly(),
            Warnings = warnings.AsReadOnly(),
        };
    }

    /// <summary>仅取适配后的 Steam 模板配置（等价于 <c>Adapt(config).Profile</c>）；需要警告时请用 <see cref="Adapt"/>。</summary>
    public static SteamSyncProfile ToProfile(AppConfig config) => Adapt(config).Profile;

    /// <summary>把 ActionBinding 转为 SteamSyncProfile 使用的无空格规范动作文本。</summary>
    public static string FormatCanonicalAction(ActionBinding binding)
    {
        return binding.Kind switch
        {
            ActionKind.Key => "Key:" + binding.Value,
            ActionKind.MouseButton => "MouseButton:" + binding.Value,
            ActionKind.SystemAction => "SystemAction:" + binding.Value,
            _ => "None",
        };
    }

    private static ControllerButton ParseButton(string name)
    {
        return ControllerButtonCatalog.TryParseName(name, out var button)
            ? button
            : throw new InvalidOperationException("内部错误：未知的 Steam 槽位按钮 " + name);
    }
}
