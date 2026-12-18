using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeskMouse.App.DaemonBridge;

/// <summary>守护进程运行时状态枚举（与 Rust `RuntimeState` 对齐）。</summary>
public enum DaemonRuntimeState
{
    Active,
    YieldedToSteam,
    Paused,
    NoController,
    Error,
    Unknown,
}

/// <summary>Steam 运行状态枚举（与 Rust `SteamState` 对齐）。</summary>
public enum DaemonSteamState
{
    NoSteam,
    SteamIdle,
    InGame,
    Unknown,
}

/// <summary>输入注入后端种类（与 Rust `InputBackendKind` 对齐）。</summary>
public enum DaemonInputBackendKind
{
    Win32SendInput,
    VhfVirtualHid,
    Unknown,
}

/// <summary>Steam 共存策略（与 Rust `SteamCoexistenceMode` 对齐）。</summary>
public enum DaemonSteamCoexistenceMode
{
    OffWhileSteam,
    Manual,
    OffOnlyInGame,
}

/// <summary>触控板震动强度（与 Rust `TrackpadHapticStrength` 对齐）。</summary>
public enum DaemonTrackpadHapticStrength
{
    Low,
    Medium,
    High,
}

/// <summary>Steam 桌面模板生成模式。</summary>
public enum DaemonSteamTemplateMode
{
    Mapped,
    BlankPassthrough,
}

/// <summary>右扳机 8 扇区轮盘事件动作。</summary>
public enum DaemonRadialEventAction
{
    Open,
    Update,
    Commit,
    Cancel,
}

/// <summary>容错枚举 JSON 转换器：大小写不敏感匹配枚举名称，未知值回退默认值。</summary>
public sealed class ForgivingStringEnumConverter<TEnum> : JsonConverter<TEnum>
    where TEnum : struct, Enum
{
    private readonly TEnum _fallback;

    public ForgivingStringEnumConverter()
    {
        _fallback = Enum.GetValues<TEnum>()[^1];
        foreach (var candidate in Enum.GetValues<TEnum>())
        {
            if (string.Equals(candidate.ToString(), "Unknown", StringComparison.OrdinalIgnoreCase))
            {
                _fallback = candidate;
                break;
            }
        }
    }

    public override TEnum Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            var text = reader.GetString();
            if (!string.IsNullOrWhiteSpace(text) && Enum.TryParse<TEnum>(text.Trim(), ignoreCase: true, out var parsed))
            {
                return parsed;
            }

            return _fallback;
        }

        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var num))
        {
            if (Enum.IsDefined(typeof(TEnum), num))
            {
                return (TEnum)Enum.ToObject(typeof(TEnum), num);
            }
        }

        return _fallback;
    }

    public override void Write(Utf8JsonWriter writer, TEnum value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value.ToString());
    }
}

/// <summary>DaemonBridge 共用的 System.Text.Json 序列化选项。</summary>
public static class DaemonJson
{
    public static JsonSerializerOptions Options { get; } = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var opts = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        };
        opts.Converters.Add(new ForgivingStringEnumConverter<DaemonRuntimeState>());
        opts.Converters.Add(new ForgivingStringEnumConverter<DaemonSteamState>());
        opts.Converters.Add(new ForgivingStringEnumConverter<DaemonInputBackendKind>());
        opts.Converters.Add(new JsonStringEnumConverter());
        return opts;
    }
}

/// <summary>守护进程上报的运行时状态快照（与 Rust `RuntimeStatus` 字段对齐）。</summary>
public sealed class DaemonRuntimeStatus
{
    public uint Pid { get; set; }
    public string UpdatedAtUtc { get; set; } = string.Empty;
    public DaemonRuntimeState State { get; set; } = DaemonRuntimeState.NoController;
    public DaemonSteamState SteamState { get; set; } = DaemonSteamState.NoSteam;
    public string ControllerName { get; set; } = string.Empty;
    public bool ForegroundElevated { get; set; }
    public string ConfigPath { get; set; } = string.Empty;
    public int BindingsCount { get; set; }
    public DaemonInputBackendKind InputBackend { get; set; } = DaemonInputBackendKind.Win32SendInput;
    public string InputBackendName { get; set; } = "Win32 SendInput";
    public bool VirtualHidReady { get; set; }
    public string? VirtualHidVersion { get; set; }
    public string? FallbackReason { get; set; }
    public string? LastMessage { get; set; }
}

/// <summary>轮盘条目 DTO（与 Rust `RadialMenuItem` 对齐）。</summary>
public sealed class DaemonRadialMenuItem
{
    public string Id { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string Action { get; set; } = "None";
}

/// <summary>右扳机 8 扇区轮盘 NDJSON 事件负载。</summary>
public sealed class DaemonRadialEvent
{
    public DaemonRadialEventAction Action { get; set; }
    public ulong SessionId { get; set; }
    public int ActiveIndex { get; set; } = -1;
    public List<DaemonRadialMenuItem> Items { get; set; } = new();
}

/// <summary>左扳机（LT）修饰层配置 DTO。</summary>
public sealed class DaemonTriggerHoldLayerConfig
{
    public bool Enabled { get; set; } = true;
    public double EnterThreshold { get; set; } = 0.65;
    public double ExitThreshold { get; set; } = 0.45;
    public bool FallthroughToBase { get; set; } = true;
    public Dictionary<string, string> Bindings { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>右扳机轮盘配置 DTO。</summary>
public sealed class DaemonRadialMenuOptions
{
    public double InnerDeadzone { get; set; } = 0.35;
    public double DeadzoneHysteresis { get; set; } = 0.05;
    public double AngularHysteresisDegrees { get; set; } = 6.0;
    public double RotationOffsetDegrees { get; set; }
    public List<DaemonRadialMenuItem> Items { get; set; } = new();
}

/// <summary>右扳机按住轮盘配置 DTO。</summary>
public sealed class DaemonRightTriggerHoldConfig
{
    public bool Enabled { get; set; }
    public double EnterThreshold { get; set; } = 0.65;
    public double ExitThreshold { get; set; } = 0.45;
    public DaemonRadialMenuOptions RadialMenu { get; set; } = new();
}

/// <summary>音频转震动联动配置 DTO。</summary>
public sealed class DaemonAudioHapticsConfig
{
    public const string DefaultExecutablePath =
        @"C:\User Apps\Apps\steam controller 音频控制驱动\音频转震动.exe";

    public string ExecutablePath { get; set; } = DefaultExecutablePath;
    public bool DisableLizardRescue { get; set; } = true;
}

/// <summary>强类型配置 DTO（与 Rust `AppConfig` camelCase JSON 对齐）。</summary>
public sealed class DaemonAppConfig
{
    public int SchemaVersion { get; set; } = 3;
    public bool AutoStart { get; set; }
    public DaemonSteamCoexistenceMode SteamCoexistenceMode { get; set; } = DaemonSteamCoexistenceMode.OffWhileSteam;
    public double MouseSensitivity { get; set; } = 1200.0;
    public double MouseDeadzone { get; set; } = 0.0005;
    public double ScrollSensitivity { get; set; } = 32.0;
    public bool InvertVerticalScroll { get; set; }
    public bool InvertHorizontalScroll { get; set; }
    public bool TrackpadHapticsEnabled { get; set; } = true;
    public DaemonTrackpadHapticStrength TrackpadHapticsStrength { get; set; } = DaemonTrackpadHapticStrength.Medium;
    public Dictionary<string, string> Bindings { get; set; } = new(StringComparer.Ordinal);
    public DaemonTriggerHoldLayerConfig LeftTriggerHold { get; set; } = new();
    public DaemonRightTriggerHoldConfig RightTriggerHold { get; set; } = new();
    public DaemonAudioHapticsConfig AudioHaptics { get; set; } = new();

    public int CountEffectiveBindings()
    {
        return CountNonNone(Bindings);
    }

    public int CountEffectiveLeftTriggerBindings()
    {
        return CountNonNone(LeftTriggerHold?.Bindings);
    }

    private static int CountNonNone(IReadOnlyDictionary<string, string>? map)
    {
        if (map is null)
        {
            return 0;
        }

        var count = 0;
        foreach (var value in map.Values)
        {
            if (!IsNoneAction(value))
            {
                count++;
            }
        }

        return count;
    }

    public static bool IsNoneAction(string? action)
    {
        return string.IsNullOrWhiteSpace(action)
               || string.Equals(action.Trim(), "None", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>创建界面占位用默认配置快照（真实值以 `config get --json` 为准）。</summary>
    public static DaemonAppConfig CreateDefaultPlaceholder()
    {
        return new DaemonAppConfig
        {
            Bindings = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["RightShoulder"] = "MouseButton: Left",
                ["LeftShoulder"] = "MouseButton: Right",
                ["South"] = "Key: Return",
                ["East"] = "Key: Escape",
                ["West"] = "Key: RightControl",
                ["North"] = "MouseButton: Middle",
                ["DPadUp"] = "Key: Up",
                ["DPadDown"] = "Key: Down",
                ["DPadLeft"] = "Key: Left",
                ["DPadRight"] = "Key: Right",
                ["RightTrackpadClick"] = "MouseButton: Left",
                ["View"] = "SystemAction: ToggleTouchKeyboard",
            },
            LeftTriggerHold = new DaemonTriggerHoldLayerConfig
            {
                Enabled = true,
                Bindings = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["East"] = "Key: Backspace",
                    ["South"] = "Key: Space",
                    ["North"] = "KeyCombo: LeftAlt+Tab",
                },
            },
        };
    }
}

/// <summary>CLI 失败响应 DTO。</summary>
public sealed class DaemonErrorResponse
{
    public bool Ok { get; set; }
    public string? Error { get; set; }
    public string? ErrorCode { get; set; }
}

/// <summary>`config path --json` 响应。</summary>
public sealed class DaemonConfigPathResponse
{
    public bool Ok { get; set; }
    public string? Command { get; set; }
    public string ConfigPath { get; set; } = string.Empty;
}

/// <summary>`config set` / `config bind` / `config reset` 响应。</summary>
public sealed class DaemonConfigMutationResponse
{
    public bool Ok { get; set; }
    public string? Command { get; set; }
    public string? ConfigPath { get; set; }
    public DaemonAppConfig? Config { get; set; }
    public string? Message { get; set; }
    public bool HotReload { get; set; }
    public int? BindingsCount { get; set; }
    public int? LeftTriggerBindingsCount { get; set; }
}

/// <summary>`autostart status|on|off --json` 响应。</summary>
public sealed class DaemonAutoStartStatusResponse
{
    public bool Ok { get; set; }
    public string? Command { get; set; }
    public bool Enabled { get; set; }
    public string? TaskName { get; set; }
    public string? ExePath { get; set; }
    public string? Message { get; set; }
}

/// <summary>`audio-haptics status|start|stop --json` 响应。</summary>
public sealed class DaemonAudioHapticsStatusResponse
{
    public bool Ok { get; set; }
    public string? Command { get; set; }
    public bool IsRunning { get; set; }
    public int? Pid { get; set; }
    public string ExecutablePath { get; set; } = string.Empty;
    public bool FileExists { get; set; }
    public bool HasAutoInstallUsbpcapWarning { get; set; }
    public bool DisableLizardRescue { get; set; }
    public string Message { get; set; } = string.Empty;
    public string? ConfigPath { get; set; }
}

/// <summary>Steam `configset_*.vdf` 扫描摘要。</summary>
public sealed class DaemonSteamConfigSetScan
{
    public string Path { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string? ControllerTypeHint { get; set; }
    public string? SerialNumberHint { get; set; }
    public int EntryCount { get; set; }
    public List<string> AppIds { get; set; } = new();
    public bool Has413080Entry { get; set; }
    public string? Entry413080Summary { get; set; }
    public string? Error { get; set; }
}

/// <summary>Steam 布局中单个输入口键位摘要。</summary>
public sealed class DaemonSteamKeyBindingSummary
{
    public string Input { get; set; } = string.Empty;
    public string GroupId { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public string VdfInput { get; set; } = string.Empty;
    public string BindingText { get; set; } = string.Empty;
    public string? CanonicalAction { get; set; }
    public bool IsMapped { get; set; }
}

/// <summary>Steam 桌面布局文件扫描摘要。</summary>
public sealed class DaemonSteamLayoutScan
{
    public string Path { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string? Title { get; set; }
    public string? ControllerType { get; set; }
    public string? Description { get; set; }
    public int GroupCount { get; set; }
    public int EnabledGroupCount { get; set; }
    public List<string> NonDisabledGroups { get; set; } = new();
    public bool IsEffectivelyBlank { get; set; }
    public int PresetCount { get; set; }
    public List<string> PresetNames { get; set; } = new();
    public string? DefaultPresetName { get; set; }
    public string? LeftTrackpadMode { get; set; }
    public string? RightTrackpadMode { get; set; }
    public List<DaemonSteamKeyBindingSummary> KeySummaries { get; set; } = new();
    public List<string> UnsupportedItems { get; set; } = new();
    public string? Error { get; set; }
}

/// <summary>Steam 桌面布局只读巡检报告。</summary>
public sealed class DaemonSteamLayoutReport
{
    public string? SteamDirectory { get; set; }
    public bool SteamDirectoryExists { get; set; }
    public List<string> AccountIds { get; set; } = new();
    public string? CurrentAccountId { get; set; }
    public string? CurrentAccountName { get; set; }
    public string? CurrentAccountDirectory { get; set; }
    public string? ConfigDirectory { get; set; }
    public string? TritonConfigSetPath { get; set; }
    public bool TritonConfigSetPresent { get; set; }
    public int TritonConfigSetEntryCount { get; set; }
    public bool TritonConfigSetHas413080Entry { get; set; }
    public string? DesktopConfigDirectory { get; set; }
    public string? EffectiveLayoutPath { get; set; }
    public string? ActualControllerType { get; set; }
    public bool EffectiveLayoutIsTriton { get; set; }
    public bool EffectiveLayoutIsBlank { get; set; }
    public List<DaemonSteamKeyBindingSummary> KeySummaries { get; set; } = new();
    public List<string> UnsupportedItems { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
    public List<DaemonSteamConfigSetScan> ConfigSets { get; set; } = new();
    public List<DaemonSteamLayoutScan> Layouts { get; set; } = new();
}

/// <summary>`sync-steam --inspect --json` 响应。</summary>
public sealed class DaemonSteamSyncInspectResponse
{
    public bool Ok { get; set; }
    public string? Command { get; set; }
    public string? Mode { get; set; }
    public bool ReadOnly { get; set; }
    public string? SteamDir { get; set; }
    public string? SteamDirectory { get; set; }
    public bool SteamDirectoryExists { get; set; }
    public List<string> Warnings { get; set; } = new();
    public DaemonSteamLayoutReport? Inspection { get; set; }
}

/// <summary>`sync-steam` 槽位映射详情。</summary>
public sealed class DaemonConfigSyncSlot
{
    public string Slot { get; set; } = string.Empty;
    public string Button { get; set; } = string.Empty;
    public string Action { get; set; } = string.Empty;
    public string SteamAction { get; set; } = string.Empty;
    public bool Mapped { get; set; }
    public bool Fallback { get; set; }
    public string? Warning { get; set; }
}

/// <summary>`sync-steam --dry-run|--apply --json` 响应。</summary>
public sealed class DaemonSteamSyncResultResponse
{
    public bool Ok { get; set; }
    public string? Command { get; set; }
    public string? Mode { get; set; }
    public bool DryRun { get; set; }
    public bool Written { get; set; }
    public bool Verified { get; set; }
    public string TemplateMode { get; set; } = "Mapped";
    public string? SteamDir { get; set; }
    public string? SteamDirectory { get; set; }
    public string TargetPath { get; set; } = string.Empty;
    public string BaselineSource { get; set; } = string.Empty;
    public string DiffSummary { get; set; } = string.Empty;
    public string GeneratedVdf { get; set; } = string.Empty;
    public List<string> Warnings { get; set; } = new();
    public List<string> NextStepGuide { get; set; } = new();
    public List<DaemonConfigSyncSlot> Mapping { get; set; } = new();
    public int MappedBindingCount { get; set; }
    public string? ConfigPath { get; set; }
}
