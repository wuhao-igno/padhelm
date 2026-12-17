using DeskMouse.Core.Input;

namespace DeskMouse.Core.Config;

/// <summary>配置语义校验（版本、数值范围、按键名与绑定完整性）。</summary>
public static class ConfigValidator
{
    /// <summary>
    /// 校验配置并返回错误列表（空列表代表合法）。
    /// 键名接受规范名与 A/B/X/Y/L1/R1/L2Click/R2Click 等别名，但同一个手柄按键只能出现一次。
    /// </summary>
    public static IReadOnlyList<string> Validate(AppConfig? config)
    {
        var errors = new List<string>();
        if (config is null)
        {
            errors.Add("配置为空。");
            return errors;
        }

        if (config.SchemaVersion != AppConfig.CurrentSchemaVersion)
        {
            errors.Add($"不支持的配置版本 schemaVersion={config.SchemaVersion}，本程序只接受 {AppConfig.CurrentSchemaVersion}。");
        }

        if (!Enum.IsDefined(config.SteamCoexistenceMode))
        {
            errors.Add($"未知的 Steam 共存模式：{config.SteamCoexistenceMode}。");
        }

        if (!double.IsFinite(config.MouseSensitivity) || config.MouseSensitivity <= 0)
        {
            errors.Add("mouseSensitivity 必须是大于 0 的有限数字。");
        }

        if (!double.IsFinite(config.MouseDeadzone) || config.MouseDeadzone < 0 || config.MouseDeadzone >= 1)
        {
            errors.Add("mouseDeadzone 必须在 [0, 1) 范围内。");
        }

        if (!double.IsFinite(config.ScrollSensitivity) || config.ScrollSensitivity <= 0)
        {
            errors.Add("scrollSensitivity 必须是大于 0 的有限数字。");
        }

        if (!Enum.IsDefined(config.TrackpadHapticsStrength))
        {
            errors.Add($"未知的触控板触觉强度 trackpadHapticsStrength：{config.TrackpadHapticsStrength}。");
        }

        if (config.Bindings is null)
        {
            errors.Add("bindings 不能为 null。");
            return errors;
        }

        var seen = new HashSet<ControllerButton>();
        foreach (var pair in config.Bindings)
        {
            if (!ControllerButtonCatalog.TryParseName(pair.Key, out var button))
            {
                errors.Add($"未知的手柄按键名：{pair.Key}。");
                continue;
            }

            if (!seen.Add(button))
            {
                errors.Add($"手柄按键重复绑定：{pair.Key}（{ControllerButtonCatalog.GetCanonicalName(button)}）。");
            }

            if (!pair.Value.IsValid)
            {
                errors.Add($"按键 {pair.Key} 的动作绑定无效：{pair.Value}。");
            }
        }

        ValidateLeftTriggerHold(config.LeftTriggerHold, errors);
        ValidateRightTriggerHold(config.RightTriggerHold, errors);
        ValidateAudioHaptics(config.AudioHaptics, errors);

        return errors;
    }

    private static void ValidateAudioHaptics(AudioHapticsConfig? audioHaptics, List<string> errors)
    {
        if (audioHaptics is null)
        {
            errors.Add("audioHaptics 不能为 null。");
            return;
        }

        if (audioHaptics.ExecutablePath is null)
        {
            errors.Add("audioHaptics.executablePath 不能为 null（未配置请使用空字符串）。");
            return;
        }

        if (audioHaptics.ExecutablePath.Length == 0)
        {
            return;
        }

        var invalidPathChars = Path.GetInvalidPathChars();
        foreach (var ch in audioHaptics.ExecutablePath)
        {
            if (char.IsControl(ch) || Array.IndexOf(invalidPathChars, ch) >= 0)
            {
                errors.Add("audioHaptics.executablePath 包含非法控制字符或路径字符。");
                break;
            }
        }
    }

    private static void ValidateLeftTriggerHold(TriggerHoldLayerConfig? layer, List<string> errors)
    {
        if (layer is null)
        {
            errors.Add("leftTriggerHold 不能为 null。");
            return;
        }

        ValidateThresholds(layer.EnterThreshold, layer.ExitThreshold, "leftTriggerHold", errors);
        ValidateLayerBindings(layer.Bindings, "leftTriggerHold.bindings", errors);
    }

    private static void ValidateRightTriggerHold(RightTriggerHoldConfig? hold, List<string> errors)
    {
        if (hold is null)
        {
            errors.Add("rightTriggerHold 不能为 null。");
            return;
        }

        ValidateThresholds(hold.EnterThreshold, hold.ExitThreshold, "rightTriggerHold", errors);
        var radial = hold.RadialMenu;
        if (radial is null)
        {
            errors.Add("rightTriggerHold.radialMenu 不能为 null。");
            return;
        }

        if (!double.IsFinite(radial.InnerDeadzone) || radial.InnerDeadzone <= 0 || radial.InnerDeadzone >= 1)
        {
            errors.Add("rightTriggerHold.radialMenu.innerDeadzone 必须在 (0, 1) 范围内。");
        }

        if (!double.IsFinite(radial.DeadzoneHysteresis) || radial.DeadzoneHysteresis < 0)
        {
            errors.Add("rightTriggerHold.radialMenu.deadzoneHysteresis 必须是非负有限数字。");
        }
        else if (double.IsFinite(radial.InnerDeadzone) && radial.InnerDeadzone - radial.DeadzoneHysteresis < 0)
        {
            errors.Add("rightTriggerHold.radialMenu.deadzoneHysteresis 不能大于 innerDeadzone。");
        }

        if (!double.IsFinite(radial.AngularHysteresisDegrees)
            || radial.AngularHysteresisDegrees < 0
            || radial.AngularHysteresisDegrees >= 45)
        {
            errors.Add("rightTriggerHold.radialMenu.angularHysteresisDegrees 必须在 [0, 45) 范围内。");
        }

        if (!double.IsFinite(radial.RotationOffsetDegrees))
        {
            errors.Add("rightTriggerHold.radialMenu.rotationOffsetDegrees 必须是有限数字。");
        }

        if (radial.Items is null)
        {
            errors.Add("rightTriggerHold.radialMenu.items 不能为 null。");
        }
    }

    private static void ValidateThresholds(double enter, double exit, string field, List<string> errors)
    {
        if (!double.IsFinite(enter) || enter <= 0 || enter > 1)
        {
            errors.Add($"{field}.enterThreshold 必须在 (0, 1] 范围内。");
        }

        if (!double.IsFinite(exit) || exit < 0 || exit > 1)
        {
            errors.Add($"{field}.exitThreshold 必须在 [0, 1] 范围内。");
        }

        if (double.IsFinite(enter) && double.IsFinite(exit) && enter <= exit)
        {
            errors.Add($"{field}.enterThreshold 必须大于 exitThreshold。");
        }
    }

    private static void ValidateLayerBindings(
        Dictionary<string, ActionBinding>? bindings, string field, List<string> errors)
    {
        if (bindings is null)
        {
            errors.Add($"{field} 不能为 null。");
            return;
        }

        var seen = new HashSet<ControllerButton>();
        foreach (var pair in bindings)
        {
            if (!ControllerButtonCatalog.TryParseName(pair.Key, out var button))
            {
                errors.Add($"{field} 存在未知的手柄按键名：{pair.Key}。");
                continue;
            }

            if (!seen.Add(button))
            {
                errors.Add($"{field} 存在手柄按键重复绑定：{pair.Key}（{ControllerButtonCatalog.GetCanonicalName(button)}）。");
            }

            if (!pair.Value.IsValid)
            {
                errors.Add($"{field} 中按键 {pair.Key} 的动作绑定无效：{pair.Value}。");
            }
        }
    }

    /// <summary>配置是否合法。</summary>
    public static bool IsValid(AppConfig? config) => Validate(config).Count == 0;

    /// <summary>不合法时抛出 <see cref="ConfigValidationException"/>。</summary>
    public static void ThrowIfInvalid(AppConfig? config)
    {
        var errors = Validate(config);
        if (errors.Count > 0)
        {
            throw new ConfigValidationException(errors);
        }
    }
}

/// <summary>配置语义校验失败。</summary>
public sealed class ConfigValidationException : Exception
{
    /// <summary>逐条中文错误描述。</summary>
    public IReadOnlyList<string> Errors { get; }

    /// <summary>由错误列表构造。</summary>
    public ConfigValidationException(IReadOnlyList<string> errors)
        : base("配置校验失败：" + string.Join("；", errors))
    {
        Errors = errors;
    }
}
