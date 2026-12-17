//! 配置语义校验：版本、数值范围、迟滞约束、路径合法性与按键重复检测。

use std::collections::{BTreeMap, HashSet};

use thiserror::Error;

use crate::config::{ActionBinding, AppConfig};
use crate::input::{ControllerButton, ControllerButtonCatalog};

/// 配置语义校验失败错误。
#[derive(Debug, Clone, Error, PartialEq, Eq)]
#[error("配置校验失败：{}", .errors.join("；"))]
pub struct ConfigValidationError {
    /// 逐条中文错误描述。
    pub errors: Vec<String>,
}

/// 配置语义校验器。
pub struct ConfigValidator;

impl ConfigValidator {
    /// 校验配置并返回中文错误列表（空列表代表合法）。
    pub fn validate(config: &AppConfig) -> Vec<String> {
        let mut errors = Vec::new();

        if config.schema_version != AppConfig::CURRENT_SCHEMA_VERSION {
            errors.push(format!(
                "不支持的配置版本 schemaVersion={}，本程序只接受 {}。",
                config.schema_version,
                AppConfig::CURRENT_SCHEMA_VERSION
            ));
        }

        if !config.mouse_sensitivity.is_finite() || config.mouse_sensitivity <= 0.0 {
            errors.push("mouseSensitivity 必须是大于 0 的有限数字。".to_string());
        }

        if !config.mouse_deadzone.is_finite()
            || config.mouse_deadzone < 0.0
            || config.mouse_deadzone >= 1.0
        {
            errors.push("mouseDeadzone 必须在 [0, 1) 范围内。".to_string());
        }

        if !config.scroll_sensitivity.is_finite() || config.scroll_sensitivity <= 0.0 {
            errors.push("scrollSensitivity 必须是大于 0 的有限数字。".to_string());
        }

        validate_layer_bindings(&config.bindings, "bindings", &mut errors);

        validate_thresholds(
            config.left_trigger_hold.enter_threshold,
            config.left_trigger_hold.exit_threshold,
            "leftTriggerHold",
            &mut errors,
        );
        validate_layer_bindings(
            &config.left_trigger_hold.bindings,
            "leftTriggerHold.bindings",
            &mut errors,
        );

        validate_thresholds(
            config.right_trigger_hold.enter_threshold,
            config.right_trigger_hold.exit_threshold,
            "rightTriggerHold",
            &mut errors,
        );
        let radial = &config.right_trigger_hold.radial_menu;
        if !radial.inner_deadzone.is_finite()
            || radial.inner_deadzone <= 0.0
            || radial.inner_deadzone >= 1.0
        {
            errors.push(
                "rightTriggerHold.radialMenu.innerDeadzone 必须在 (0, 1) 范围内。".to_string(),
            );
        }

        if !radial.deadzone_hysteresis.is_finite() || radial.deadzone_hysteresis < 0.0 {
            errors.push(
                "rightTriggerHold.radialMenu.deadzoneHysteresis 必须是非负有限数字。".to_string(),
            );
        } else if radial.inner_deadzone.is_finite()
            && radial.inner_deadzone - radial.deadzone_hysteresis < 0.0
        {
            errors.push(
                "rightTriggerHold.radialMenu.deadzoneHysteresis 不能大于 innerDeadzone。"
                    .to_string(),
            );
        }

        if !radial.angular_hysteresis_degrees.is_finite()
            || radial.angular_hysteresis_degrees < 0.0
            || radial.angular_hysteresis_degrees >= 45.0
        {
            errors.push(
                "rightTriggerHold.radialMenu.angularHysteresisDegrees 必须在 [0, 45) 范围内。"
                    .to_string(),
            );
        }

        if !radial.rotation_offset_degrees.is_finite() {
            errors.push(
                "rightTriggerHold.radialMenu.rotationOffsetDegrees 必须是有限数字。".to_string(),
            );
        }

        validate_audio_haptics(&config.audio_haptics.executable_path, &mut errors);

        errors
    }

    /// 配置是否合法。
    pub fn is_valid(config: &AppConfig) -> bool {
        Self::validate(config).is_empty()
    }

    /// 不合法时返回 [`ConfigValidationError`]。
    pub fn check(config: &AppConfig) -> Result<(), ConfigValidationError> {
        let errors = Self::validate(config);
        if errors.is_empty() {
            Ok(())
        } else {
            Err(ConfigValidationError { errors })
        }
    }
}

fn validate_thresholds(enter: f64, exit: f64, field: &str, errors: &mut Vec<String>) {
    if !enter.is_finite() || enter <= 0.0 || enter > 1.0 {
        errors.push(format!("{field}.enterThreshold 必须在 (0, 1] 范围内。"));
    }
    if !exit.is_finite() || !(0.0..=1.0).contains(&exit) {
        errors.push(format!("{field}.exitThreshold 必须在 [0, 1] 范围内。"));
    }
    if enter.is_finite() && exit.is_finite() && enter <= exit {
        errors.push(format!("{field}.enterThreshold 必须大于 exitThreshold。"));
    }
}

fn validate_layer_bindings(
    bindings: &BTreeMap<String, ActionBinding>,
    field: &str,
    errors: &mut Vec<String>,
) {
    let mut seen: HashSet<ControllerButton> = HashSet::new();
    for (key, value) in bindings {
        let Some(button) = ControllerButtonCatalog::try_parse_name(key) else {
            if field == "bindings" {
                errors.push(format!("未知的手柄按键名：{key}。"));
            } else {
                errors.push(format!("{field} 存在未知的手柄按键名：{key}。"));
            }
            continue;
        };

        if !seen.insert(button) {
            let canonical = ControllerButtonCatalog::get_canonical_name(button);
            if field == "bindings" {
                errors.push(format!("手柄按键重复绑定：{key}（{canonical}）。"));
            } else {
                errors.push(format!(
                    "{field} 存在手柄按键重复绑定：{key}（{canonical}）。"
                ));
            }
        }

        if !value.is_valid() {
            if field == "bindings" {
                errors.push(format!("按键 {key} 的动作绑定无效：{value}。"));
            } else {
                errors.push(format!("{field} 中按键 {key} 的动作绑定无效：{value}。"));
            }
        }
    }
}

fn validate_audio_haptics(executable_path: &str, errors: &mut Vec<String>) {
    if executable_path.is_empty() {
        return;
    }

    // 与 Windows Path.GetInvalidPathChars() 对齐：拒绝控制字符与 Windows 路径保留非法字符。
    const INVALID_CHARS: [char; 7] = ['"', '<', '>', '|', '\0', '*', '?'];
    for ch in executable_path.chars() {
        if ch.is_control() || INVALID_CHARS.contains(&ch) {
            errors.push("audioHaptics.executablePath 包含非法控制字符或路径字符。".to_string());
            break;
        }
    }
}
