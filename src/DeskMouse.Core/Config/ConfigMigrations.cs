using DeskMouse.Core.Input;

namespace DeskMouse.Core.Config;

/// <summary>
/// 配置结构版本的迁移入口。迁移只补齐新字段的默认值，绝不改写用户已有的
/// 灵敏度、反转滚轮、Steam 模式、触感设置与任何既有按键绑定。
/// </summary>
public static class ConfigMigrations
{
    /// <summary>v1 → v2：升级 schemaVersion，补齐右触摸板按压与 View 默认绑定（不强加左板按压，绝不覆盖用户已有设置）以及默认扩展层。</summary>
    public static AppConfig V1ToV2(AppConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        config.SchemaVersion = 2;
        config.LeftTriggerHold ??= new TriggerHoldLayerConfig();
        config.RightTriggerHold ??= new RightTriggerHoldConfig();
        config.AudioHaptics ??= new AudioHapticsConfig();

        if (config.Bindings is not null)
        {
            EnsureBinding(config, ControllerButton.RightTrackpadClick, ActionBinding.Mouse(MouseButtonKind.Left));
            EnsureBinding(config, ControllerButton.View, ActionBinding.System(SystemActionType.ToggleTouchKeyboard));
        }

        return config;
    }

    /// <summary>
    /// v2 → v3：升级 schemaVersion 为 3，完整保留用户现有参数与基础绑定；
    /// 若 LeftTriggerHold 为 null 或处于未启用且无绑定的默认占位状态，则自动补齐并启用默认 LT 组合键；
    /// 若用户此前已自定义过 LeftTriggerHold（已启用或存在绑定），则原样保留，绝不覆盖。
    /// </summary>
    public static AppConfig V2ToV3(AppConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        config.SchemaVersion = 3;
        config.RightTriggerHold ??= new RightTriggerHoldConfig();
        config.AudioHaptics ??= new AudioHapticsConfig();

        if (config.LeftTriggerHold is null
            || (!config.LeftTriggerHold.Enabled
                && (config.LeftTriggerHold.Bindings is null || config.LeftTriggerHold.Bindings.Count == 0)))
        {
            config.LeftTriggerHold = DefaultConfig.CreateLeftTriggerHold();
        }
        else
        {
            config.LeftTriggerHold.Bindings ??= new Dictionary<string, ActionBinding>(StringComparer.Ordinal);
        }

        return config;
    }

    private static void EnsureBinding(AppConfig config, ControllerButton button, ActionBinding defaultBinding)
    {
        foreach (var key in config.Bindings!.Keys)
        {
            if (ControllerButtonCatalog.TryParseName(key, out var existing) && existing == button)
            {
                // 用户已经显式配置（甚至是 None）就不覆盖。
                return;
            }
        }

        config.Bindings[ControllerButtonCatalog.GetCanonicalName(button)] = defaultBinding;
    }
}
