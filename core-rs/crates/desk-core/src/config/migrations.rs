//! 配置结构版本迁移入口：`v1 → v2 → v3` 链式无损迁移，绝不覆盖用户既有设置。

use crate::config::{ActionBinding, AppConfig, DefaultConfig, SystemActionType};
use crate::input::{ControllerButton, ControllerButtonCatalog, MouseButtonKind};

/// 配置结构版本迁移工具。
pub struct ConfigMigrations;

impl ConfigMigrations {
    /// `v1 → v2`：升级 `schemaVersion` 为 `2`，补齐 `RightTrackpadClick=Left` 与 `View=ToggleTouchKeyboard`
    /// （不强加 `LeftTrackpadClick`，绝不覆盖用户已有设置或显式 `None`）。
    pub fn v1_to_v2(config: &mut AppConfig) {
        config.schema_version = 2;
        ensure_binding(
            config,
            ControllerButton::RIGHT_TRACKPAD_CLICK,
            ActionBinding::MouseButton(MouseButtonKind::Left),
        );
        ensure_binding(
            config,
            ControllerButton::VIEW,
            ActionBinding::SystemAction(SystemActionType::ToggleTouchKeyboard),
        );
    }

    /// `v2 → v3`：升级 `schemaVersion` 为 `3`，完整保留用户现有参数与基础绑定；
    /// 仅当 `left_trigger_hold` 处于未启用且无任何绑定的占位状态时，自动启用并补齐默认 LT 组合键；
    /// 若用户此前已启用或配置过绑定，则原样保留，绝不覆盖。
    pub fn v2_to_v3(config: &mut AppConfig) {
        config.schema_version = 3;
        if !config.left_trigger_hold.enabled && config.left_trigger_hold.bindings.is_empty() {
            config.left_trigger_hold = DefaultConfig::create_left_trigger_hold();
        }
    }

    /// 若配置为旧版本（v1 或 v2），执行链式迁移并返回 `(migrated_from_v1, migrated_from_v2)`。
    pub fn migrate_to_current(config: &mut AppConfig) -> (bool, bool) {
        match config.schema_version {
            1 => {
                Self::v1_to_v2(config);
                Self::v2_to_v3(config);
                (true, false)
            }
            2 => {
                Self::v2_to_v3(config);
                (false, true)
            }
            _ => (false, false),
        }
    }
}

fn ensure_binding(config: &mut AppConfig, button: ControllerButton, default_binding: ActionBinding) {
    for key in config.bindings.keys() {
        if ControllerButtonCatalog::try_parse_name(key) == Some(button) {
            // 用户已经显式配置（包括设为 None）时绝不覆盖。
            return;
        }
    }

    config.bindings.insert(
        ControllerButtonCatalog::get_canonical_name(button).to_string(),
        default_binding,
    );
}
