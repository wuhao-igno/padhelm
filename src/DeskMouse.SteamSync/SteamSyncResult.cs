namespace DeskMouse.SteamSync;

/// <summary>已写入（或在预览中计划写入）Default 预设的一个输入绑定。</summary>
public sealed record AppliedBinding(
    string Input,
    string Source,
    string GroupId,
    string VdfInput,
    string CanonicalAction,
    string BindingText)
{
    /// <summary>便于日志展示的位置描述。</summary>
    public string Location => $"Default/group[{GroupId}]/{VdfInput}";
}

/// <summary>已写入的触摸板 mode 信息。</summary>
public sealed record AppliedTrackpadMode(string Trackpad, string Source, string GroupId, string VdfMode);

/// <summary>SyncTemplateToSteam 返回的结构化结果。</summary>
public sealed class SteamSyncResult
{
    /// <summary>本次生成的模板模式：默认映射布局，或配合 OffOnlyInGame 的全清零布局。</summary>
    public SteamTemplateMode TemplateMode { get; init; } = SteamTemplateMode.Mapped;

    /// <summary>最终目标路径：&lt;Steam&gt;\controller_base\templates\&lt;outputFileName&gt;。</summary>
    public required string TargetPath { get; init; }

    /// <summary>是否真的写盘；dryRun=true 时始终为 false。</summary>
    public bool Written { get; init; }

    public bool DryRun { get; init; }

    /// <summary>输出文本（重新解析后的字段）是否通过完整校验；dryRun 时也在内存里校验。</summary>
    public bool Verified { get; init; }

    /// <summary>生成出来的完整 VDF 文本，可作 dry-run 预览。</summary>
    public required string GeneratedVdf { get; init; }

    /// <summary>相对基线（controller_type、title、10 个绑定、触摸板 mode 等）的中文差异摘要。</summary>
    public required string DiffSummary { get; init; }

    /// <summary>基线来源：实际 desktop_neptune.vdf 的路径，或“内置最小合法基线”。</summary>
    public required string BaselineSource { get; init; }

    /// <summary>本次应用到 Default 预设的 10 个绑定。</summary>
    public IReadOnlyList<AppliedBinding> AppliedBindings { get; init; } = Array.Empty<AppliedBinding>();

    /// <summary>左右触摸板最终采用的 VDF mode。</summary>
    public IReadOnlyList<AppliedTrackpadMode> AppliedTrackpadModes { get; init; } =
        Array.Empty<AppliedTrackpadMode>();

    /// <summary>中文告警；例如回退内置基线。</summary>
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();

    /// <summary>给用户 / Agent 在 Steam UI 里选择模板的简明步骤。</summary>
    public IReadOnlyList<string> NextStepGuide { get; init; } = Array.Empty<string>();
}
