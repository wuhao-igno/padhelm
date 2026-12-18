//! 把 `AppConfig.Bindings` 适配为 `SteamSyncProfile` 的桥接模块（对齐 `ConfigSyncAdapter.cs`）。

use std::collections::{BTreeMap, HashMap};

use desk_core::config::{ActionBinding, ActionKind, AppConfig};
use desk_core::input::{ControllerButton, ControllerButtonCatalog};
use desk_steamsync::key_token_map;
use desk_steamsync::{SteamSyncProfile, BINDING_INPUT_NAMES};
use serde::Serialize;

/// Steam 桌面模板支持的一个逻辑槽位与 DeskMouse 规范按钮名的对应关系。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ConfigSyncSlotDefinition {
    pub slot: &'static str,
    pub button: &'static str,
}

/// Steam 桌面模板支持的 10 个槽位顺序映射表（与 `SteamSyncProfile` 槽位顺序一致）。
pub const SUPPORTED_SLOTS: [ConfigSyncSlotDefinition; 10] = [
    ConfigSyncSlotDefinition {
        slot: "R1",
        button: "RightShoulder",
    },
    ConfigSyncSlotDefinition {
        slot: "L1",
        button: "LeftShoulder",
    },
    ConfigSyncSlotDefinition {
        slot: "A",
        button: "South",
    },
    ConfigSyncSlotDefinition {
        slot: "B",
        button: "East",
    },
    ConfigSyncSlotDefinition {
        slot: "X",
        button: "West",
    },
    ConfigSyncSlotDefinition {
        slot: "Y",
        button: "North",
    },
    ConfigSyncSlotDefinition {
        slot: "DPadUp",
        button: "DPadUp",
    },
    ConfigSyncSlotDefinition {
        slot: "DPadDown",
        button: "DPadDown",
    },
    ConfigSyncSlotDefinition {
        slot: "DPadLeft",
        button: "DPadLeft",
    },
    ConfigSyncSlotDefinition {
        slot: "DPadRight",
        button: "DPadRight",
    },
];

/// 单个 Steam 槽位的映射结果（直接映射或带警告的回退）。
#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ConfigSyncSlot {
    pub slot: String,
    pub button: String,
    pub action: String,
    pub steam_action: String,
    pub mapped: bool,
    pub fallback: bool,
    pub warning: Option<String>,
}

/// 把 `AppConfig` 桥接为 `SteamSyncProfile` 的完整结果。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ConfigSyncAdaptation {
    pub profile: SteamSyncProfile,
    pub slots: Vec<ConfigSyncSlot>,
    pub warnings: Vec<String>,
}

impl ConfigSyncAdaptation {
    /// 直接映射的槽位数量（不含回退）。
    pub fn mapped_count(&self) -> usize {
        self.slots.iter().filter(|s| s.mapped).count()
    }
}

/// 把 `ActionBinding` 转为 `SteamSyncProfile` 使用的无空格规范动作文本。
pub fn format_canonical_action(binding: &ActionBinding) -> String {
    match binding.kind() {
        ActionKind::Key => format!("Key:{}", binding.value()),
        ActionKind::KeyCombo => format!("KeyCombo:{}", binding.value_string()),
        ActionKind::MouseButton => format!("MouseButton:{}", binding.value()),
        ActionKind::SystemAction => format!("SystemAction:{}", binding.value()),
        ActionKind::None => "None".to_string(),
    }
}

/// 把配置适配为 Steam 模板配置并返回完整映射信息（不修改传入配置）。
pub fn adapt_config(config: &AppConfig) -> ConfigSyncAdaptation {
    let mut warnings = Vec::new();
    let mut configured: HashMap<ControllerButton, (String, ActionBinding)> = HashMap::new();

    for (raw_key, binding) in &config.bindings {
        let Some(button) = ControllerButtonCatalog::try_parse_name(raw_key) else {
            warnings.push(format!("配置中存在未知的手柄按键“{raw_key}”，已忽略该绑定。"));
            continue;
        };

        if configured.contains_key(&button) {
            warnings.push(format!(
                "配置中手柄按键 {} 重复出现（“{raw_key}”），已采用先出现的一项。",
                ControllerButtonCatalog::get_canonical_name(button)
            ));
            continue;
        }

        configured.insert(button, (raw_key.clone(), *binding));
    }

    let default_profile = SteamSyncProfile::create_default();
    let mut profile = default_profile.clone();
    let mut slots = Vec::with_capacity(SUPPORTED_SLOTS.len());
    let mut slot_buttons = HashMap::new();

    for def in SUPPORTED_SLOTS {
        let btn = ControllerButtonCatalog::try_parse_name(def.button)
            .expect("SUPPORTED_SLOTS 中的按钮名称必须合法");
        slot_buttons.insert(btn, def.slot);

        let fallback = default_profile
            .bindings
            .get(def.slot)
            .cloned()
            .unwrap_or_else(|| "Key:Return".to_string());

        let Some((_, binding)) = configured.get(&btn) else {
            let warning = format!(
                "Steam 模板槽位 {}（{}）未绑定（等价于 None）；Steam 模板不支持空绑定，已回退为默认动作 {}。",
                def.slot, def.button, fallback
            );
            warnings.push(warning.clone());
            slots.push(ConfigSyncSlot {
                slot: def.slot.to_string(),
                button: def.button.to_string(),
                action: "None".to_string(),
                steam_action: fallback,
                mapped: false,
                fallback: true,
                warning: Some(warning),
            });
            continue;
        };

        if binding.is_none() {
            let warning = format!(
                "Steam 模板槽位 {}（{}）的 DeskMouse 绑定为 None（未绑定）；Steam 模板不支持空绑定，已回退为默认动作 {}。",
                def.slot, def.button, fallback
            );
            warnings.push(warning.clone());
            slots.push(ConfigSyncSlot {
                slot: def.slot.to_string(),
                button: def.button.to_string(),
                action: "None".to_string(),
                steam_action: fallback,
                mapped: false,
                fallback: true,
                warning: Some(warning),
            });
            continue;
        }

        let canonical = format_canonical_action(binding);
        if !binding.is_valid() {
            let warning = format!(
                "Steam 模板槽位 {}（{}）的绑定“{}”不是合法的 DeskMouse 动作，已回退为默认动作 {}。",
                def.slot, def.button, canonical, fallback
            );
            warnings.push(warning.clone());
            slots.push(ConfigSyncSlot {
                slot: def.slot.to_string(),
                button: def.button.to_string(),
                action: canonical,
                steam_action: fallback,
                mapped: false,
                fallback: true,
                warning: Some(warning),
            });
            continue;
        }

        if key_token_map::try_map_action(&canonical).is_none() {
            let reason = key_token_map::try_describe(&canonical)
                .map(|d| d.note.as_str())
                .unwrap_or("Steam 键名表没有对应的键名 token，无法 1:1 映射。");
            let warning = format!(
                "Steam 模板槽位 {}（{}）的动作“{}”无法映射为 Steam 动作：{} 已回退为默认动作 {}。",
                def.slot, def.button, canonical, reason, fallback
            );
            warnings.push(warning.clone());
            slots.push(ConfigSyncSlot {
                slot: def.slot.to_string(),
                button: def.button.to_string(),
                action: canonical,
                steam_action: fallback,
                mapped: false,
                fallback: true,
                warning: Some(warning),
            });
            continue;
        }

        profile.bindings.insert(def.slot.to_string(), canonical.clone());
        slots.push(ConfigSyncSlot {
            slot: def.slot.to_string(),
            button: def.button.to_string(),
            action: canonical.clone(),
            steam_action: canonical,
            mapped: true,
            fallback: false,
            warning: None,
        });
    }

    // 不属于 Steam 桌面模板 10 个槽位的额外绑定按原始键有序处理。
    let mut extras: BTreeMap<&str, (ControllerButton, &str, ActionBinding)> = BTreeMap::new();
    for (&btn, (raw_key, binding)) in &configured {
        if slot_buttons.contains_key(&btn) {
            continue;
        }
        let canonical_btn = ControllerButtonCatalog::get_canonical_name(btn);
        extras.insert(canonical_btn, (btn, raw_key.as_str(), *binding));
    }

    for (canonical_btn, (btn, raw_key, binding)) in extras {
        if btn == ControllerButton::LEFT_TRACKPAD_CLICK
            || btn == ControllerButton::RIGHT_TRACKPAD_CLICK
            || (btn == ControllerButton::VIEW && binding.kind() == ActionKind::SystemAction)
        {
            continue;
        }

        if binding.is_none() {
            continue;
        }

        let canonical = format_canonical_action(&binding);
        warnings.push(format!(
            "按键 {}（配置键“{}”）的动作“{}”不在 Steam 桌面模板支持的 10 个槽位（{}）内，已忽略。",
            canonical_btn,
            raw_key,
            canonical,
            BINDING_INPUT_NAMES.join("、")
        ));
    }

    ConfigSyncAdaptation {
        profile,
        slots,
        warnings,
    }
}
