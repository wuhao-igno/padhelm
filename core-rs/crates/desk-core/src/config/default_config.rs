//! 默认配置工厂：精确对应 12 条默认基础绑定与默认启用的 LT 组合键修饰层。

use std::collections::BTreeMap;

use crate::config::{
    ActionBinding, AppConfig, AudioHapticsConfig, KeyCombo, RightTriggerHoldConfig,
    SteamCoexistenceMode, SystemActionType, TrackpadHapticStrength, TriggerHoldLayerConfig,
};
use crate::input::{ControllerButton, ControllerButtonCatalog, MouseButtonKind, VirtualKeyCode};

/// 默认配置构造入口。
pub struct DefaultConfig;

impl DefaultConfig {
    /// 当前平台 X 键（`West`）默认映射的豆包语音输入触发键：
    /// - macOS：`RightAlt`（右边 Option，`kVK_RightOption`）；
    /// - Windows / Linux：`RightControl`。
    pub const fn default_west_key() -> VirtualKeyCode {
        #[cfg(target_os = "macos")]
        {
            VirtualKeyCode::RightAlt
        }
        #[cfg(not(target_os = "macos"))]
        {
            VirtualKeyCode::RightControl
        }
    }
    /// 创建一个全新的默认配置实例（每次返回独立副本）。
    pub fn create() -> AppConfig {
        AppConfig {
            schema_version: AppConfig::CURRENT_SCHEMA_VERSION,
            auto_start: false,
            steam_coexistence_mode: SteamCoexistenceMode::OffWhileSteam,
            mouse_sensitivity: 1200.0,
            mouse_deadzone: 0.0005,
            scroll_sensitivity: 32.0,
            invert_vertical_scroll: false,
            invert_horizontal_scroll: false,
            trackpad_haptics_enabled: true,
            trackpad_haptics_strength: TrackpadHapticStrength::Medium,
            bindings: Self::create_bindings(),
            left_trigger_hold: Self::create_left_trigger_hold(),
            right_trigger_hold: RightTriggerHoldConfig::default(),
            audio_haptics: AudioHapticsConfig::default(),
        }
    }

    /// 创建默认键位字典（基础 10 条 + 右触摸板按压 1 条 + View 触摸键盘 1 条，共 12 条；不含 `LeftTrackpadClick`）。
    pub fn create_bindings() -> BTreeMap<String, ActionBinding> {
        let mut map = BTreeMap::new();
        let mut insert = |btn: ControllerButton, binding: ActionBinding| {
            map.insert(
                ControllerButtonCatalog::get_canonical_name(btn).to_string(),
                binding,
            );
        };

        insert(
            ControllerButton::RIGHT_SHOULDER,
            ActionBinding::MouseButton(MouseButtonKind::Left),
        );
        insert(
            ControllerButton::LEFT_SHOULDER,
            ActionBinding::MouseButton(MouseButtonKind::Right),
        );
        insert(
            ControllerButton::SOUTH,
            ActionBinding::Key(VirtualKeyCode::Return),
        );
        insert(
            ControllerButton::EAST,
            ActionBinding::Key(VirtualKeyCode::Escape),
        );
        insert(
            ControllerButton::WEST,
            ActionBinding::Key(Self::default_west_key()),
        );
        insert(
            ControllerButton::NORTH,
            ActionBinding::MouseButton(MouseButtonKind::Middle),
        );
        insert(
            ControllerButton::DPAD_UP,
            ActionBinding::Key(VirtualKeyCode::Up),
        );
        insert(
            ControllerButton::DPAD_DOWN,
            ActionBinding::Key(VirtualKeyCode::Down),
        );
        insert(
            ControllerButton::DPAD_LEFT,
            ActionBinding::Key(VirtualKeyCode::Left),
        );
        insert(
            ControllerButton::DPAD_RIGHT,
            ActionBinding::Key(VirtualKeyCode::Right),
        );
        insert(
            ControllerButton::RIGHT_TRACKPAD_CLICK,
            ActionBinding::MouseButton(MouseButtonKind::Left),
        );
        insert(
            ControllerButton::VIEW,
            ActionBinding::SystemAction(SystemActionType::ToggleTouchKeyboard),
        );
        map
    }

    /// 创建默认的左扳机（LT）组合键修饰层配置（默认启用，含 `LT+B=Backspace`、`LT+A=Space`、`LT+Y=LeftAlt+Tab` 切窗口）。
    pub fn create_left_trigger_hold() -> TriggerHoldLayerConfig {
        let mut bindings = BTreeMap::new();
        bindings.insert(
            ControllerButtonCatalog::get_canonical_name(ControllerButton::EAST).to_string(),
            ActionBinding::Key(VirtualKeyCode::Backspace),
        );
        bindings.insert(
            ControllerButtonCatalog::get_canonical_name(ControllerButton::SOUTH).to_string(),
            ActionBinding::Key(VirtualKeyCode::Space),
        );
        bindings.insert(
            ControllerButtonCatalog::get_canonical_name(ControllerButton::NORTH).to_string(),
            ActionBinding::KeyCombo(KeyCombo::alt_tab()),
        );

        TriggerHoldLayerConfig {
            enabled: true,
            enter_threshold: 0.65,
            exit_threshold: 0.45,
            fallthrough_to_base: true,
            bindings,
        }
    }
}
