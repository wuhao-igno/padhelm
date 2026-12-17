//! 规范键名 / 动作 ↔ Steam VDF binding 字符串的双向查表。
//!
//! 依据本机 Steam 的 `controller_base` VDF 样本与 `steamclient64.dll` 内置键名表实查：
//! - 右 Ctrl 的 token 是 `RIGHT_CONTROL`，不是 `RIGHT_CTRL` / `RCTRL`；
//! - 方向键是 `UP_ARROW` / `DOWN_ARROW` / `LEFT_ARROW` / `RIGHT_ARROW`；
//! - 鼠标键是 `mouse_button LEFT/RIGHT/MIDDLE/BACK/FORWARD`，滚轮是 `mouse_wheel SCROLL_UP/SCROLL_DOWN`。
//! - 不在 `Exact` 表里的规范动作一律拒绝猜测写入。

use std::collections::BTreeMap;
use std::sync::OnceLock;

use serde::{Deserialize, Serialize};

use crate::error::SteamSyncError;

const EXACT_NOTE: &str = "已在本机 Steam VDF 样本 / 客户端键名表核对，可 1:1 精确映射。";
const KEY_PRESS_PREFIX: &str = "key_press ";
const MOUSE_BUTTON_PREFIX: &str = "mouse_button ";
const MOUSE_WHEEL_PREFIX: &str = "mouse_wheel ";

/// 规范键名 / 动作与 Steam VDF 之间映射的保真程度。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum SteamKeyMappingKind {
    /// 可 1:1 精确映射，并且反向查表能回到同一个规范名。
    Exact,
    /// Steam 可接受该写法，但回读会规范化为另一个名字（存在别名合并，属有损项）。
    Lossy,
    /// 未确认合法 token 或 Steam 没有对应语义，本库拒绝写入（不支持项）。
    Unsupported,
}

/// 一条规范动作的映射说明。
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SteamKeyMapping {
    /// 规范动作，例如 `Key:RightControl` 或 `MouseButton:Left`。
    pub canonical_action: String,
    /// 可写入 VDF binding 的完整字符串；仅 Exact 与部分 Lossy 项有值。
    pub vdf_binding: Option<String>,
    /// 映射保真程度。
    pub kind: SteamKeyMappingKind,
    /// 中文说明。
    pub note: String,
}

struct TokenMapTables {
    /// 小写 key_name -> (规范 key_name, steam_token)
    key_by_lower_name: BTreeMap<String, (&'static str, &'static str)>,
    /// 小写 steam_token -> (steam_token, 规范 key_name)
    key_by_lower_token: BTreeMap<String, (&'static str, &'static str)>,
    /// 小写 canonical_action -> (规范 canonical_action, 完整 binding)
    exact_by_lower_canonical: BTreeMap<String, (String, String)>,
    /// 小写 binding -> (完整 binding, 规范 canonical_action)
    exact_by_lower_binding: BTreeMap<String, (String, String)>,
    /// 小写 canonical_action -> SteamKeyMapping（包含 Exact / Lossy / Unsupported）
    mapping_by_lower_canonical: BTreeMap<String, SteamKeyMapping>,
    all_mappings: Vec<SteamKeyMapping>,
    non_exact_mappings: Vec<SteamKeyMapping>,
}

const KEY_PAIRS: &[(&str, &str)] = &[
    ("Return", "RETURN"),
    ("Escape", "ESCAPE"),
    ("Backspace", "BACKSPACE"),
    ("Tab", "TAB"),
    ("Space", "SPACE"),
    ("CapsLock", "CAPSLOCK"),
    ("PrintScreen", "PRINT_SCREEN"),
    ("ScrollLock", "SCROLL_LOCK"),
    ("Break", "BREAK"),
    ("Insert", "INSERT"),
    ("Home", "HOME"),
    ("PageUp", "PAGE_UP"),
    ("Delete", "DELETE"),
    ("End", "END"),
    ("PageDown", "PAGE_DOWN"),
    ("Up", "UP_ARROW"),
    ("Down", "DOWN_ARROW"),
    ("Left", "LEFT_ARROW"),
    ("Right", "RIGHT_ARROW"),
    ("NumLock", "NUM_LOCK"),
    ("LeftControl", "LEFT_CONTROL"),
    ("LeftShift", "LEFT_SHIFT"),
    ("LeftAlt", "LEFT_ALT"),
    ("LeftWindows", "LEFT_WINDOWS"),
    ("RightControl", "RIGHT_CONTROL"),
    ("RightShift", "RIGHT_SHIFT"),
    ("RightAlt", "RIGHT_ALT"),
    ("RightWindows", "RIGHT_WINDOWS"),
    ("VolumeUp", "VOLUME_UP"),
    ("VolumeDown", "VOLUME_DOWN"),
    ("Mute", "MUTE"),
    ("Play", "PLAY"),
    ("Stop", "STOP"),
    ("NextTrack", "NEXT_TRACK"),
    ("PrevTrack", "PREV_TRACK"),
    ("F1", "F1"),
    ("F2", "F2"),
    ("F3", "F3"),
    ("F4", "F4"),
    ("F5", "F5"),
    ("F6", "F6"),
    ("F7", "F7"),
    ("F8", "F8"),
    ("F9", "F9"),
    ("F10", "F10"),
    ("F11", "F11"),
    ("F12", "F12"),
];

const MOUSE_BUTTON_PAIRS: &[(&str, &str)] = &[
    ("Left", "LEFT"),
    ("Right", "RIGHT"),
    ("Middle", "MIDDLE"),
    // 本机 413080\controller_neptune.vdf 的 Default 预设实际使用了以下两个 mouse_button 值。
    ("Back", "BACK"),
    ("Forward", "FORWARD"),
];

const MOUSE_WHEEL_PAIRS: &[(&str, &str)] =
    &[("ScrollUp", "SCROLL_UP"), ("ScrollDown", "SCROLL_DOWN")];

fn tables() -> &'static TokenMapTables {
    static TABLES: OnceLock<TokenMapTables> = OnceLock::new();
    TABLES.get_or_init(|| {
        let mut key_by_lower_name = BTreeMap::new();
        let mut key_by_lower_token = BTreeMap::new();
        let mut exact_by_lower_canonical = BTreeMap::new();
        let mut exact_by_lower_binding = BTreeMap::new();
        let mut mapping_by_lower_canonical = BTreeMap::new();
        let mut all_mappings = Vec::new();

        let mut add_exact = |canonical: String, binding: String| {
            let entry = SteamKeyMapping {
                canonical_action: canonical.clone(),
                vdf_binding: Some(binding.clone()),
                kind: SteamKeyMappingKind::Exact,
                note: EXACT_NOTE.to_string(),
            };
            exact_by_lower_canonical.insert(
                canonical.to_ascii_lowercase(),
                (canonical.clone(), binding.clone()),
            );
            exact_by_lower_binding
                .insert(binding.to_ascii_lowercase(), (binding, canonical.clone()));
            mapping_by_lower_canonical.insert(canonical.to_ascii_lowercase(), entry.clone());
            all_mappings.push(entry);
        };

        for &(name, token) in KEY_PAIRS {
            key_by_lower_name.insert(name.to_ascii_lowercase(), (name, token));
            key_by_lower_token.insert(token.to_ascii_lowercase(), (token, name));
            add_exact(format!("Key:{name}"), format!("{KEY_PRESS_PREFIX}{token}"));
        }

        for &(name, token) in MOUSE_BUTTON_PAIRS {
            add_exact(
                format!("MouseButton:{name}"),
                format!("{MOUSE_BUTTON_PREFIX}{token}"),
            );
        }

        for &(name, token) in MOUSE_WHEEL_PAIRS {
            add_exact(
                format!("MouseWheel:{name}"),
                format!("{MOUSE_WHEEL_PREFIX}{token}"),
            );
        }

        let non_exact_specs = [
            (
                "Key:Enter",
                Some("key_press RETURN"),
                SteamKeyMappingKind::Lossy,
                "Steam 键表同时存在 ENTER 与 RETURN；本库统一写 RETURN，回读只会得到 Key:Return，无法区分两者。",
            ),
            (
                "Key:Esc",
                Some("key_press ESCAPE"),
                SteamKeyMappingKind::Lossy,
                "ESC 是 ESCAPE 的别名 token，回读统一得到 Key:Escape。",
            ),
            (
                "Key:Pause",
                None,
                SteamKeyMappingKind::Unsupported,
                "本机 Steam 键名表只有 BREAK，没有确认 PAUSE token，不做猜测映射。",
            ),
            (
                "Key:ContextMenu",
                None,
                SteamKeyMappingKind::Unsupported,
                "本机 Steam 键名表没有上下文菜单键的 key_press token。",
            ),
            (
                "MouseWheel:Left",
                None,
                SteamKeyMappingKind::Unsupported,
                "本机 Steam 键名表只有 SCROLL_UP / SCROLL_DOWN，没有横向滚轮 token。",
            ),
            (
                "MouseWheel:Right",
                None,
                SteamKeyMappingKind::Unsupported,
                "本机 Steam 键名表只有 SCROLL_UP / SCROLL_DOWN，没有横向滚轮 token。",
            ),
        ];

        let mut non_exact_mappings = Vec::with_capacity(non_exact_specs.len());
        for (canonical, binding, kind, note) in non_exact_specs {
            let entry = SteamKeyMapping {
                canonical_action: canonical.to_string(),
                vdf_binding: binding.map(str::to_string),
                kind,
                note: note.to_string(),
            };
            mapping_by_lower_canonical.insert(canonical.to_ascii_lowercase(), entry.clone());
            all_mappings.push(entry.clone());
            non_exact_mappings.push(entry);
        }

        TokenMapTables {
            key_by_lower_name,
            key_by_lower_token,
            exact_by_lower_canonical,
            exact_by_lower_binding,
            mapping_by_lower_canonical,
            all_mappings,
            non_exact_mappings,
        }
    })
}

/// 仅当规范动作可 1:1 精确映射时返回 `Some(完整 VDF binding)`。
pub fn try_map_action(canonical_action: &str) -> Option<&'static str> {
    let trimmed = canonical_action.trim();
    if trimmed.is_empty() {
        return None;
    }
    tables()
        .exact_by_lower_canonical
        .get(&trimmed.to_ascii_lowercase())
        .map(|(_, binding)| binding.as_str())
}

/// 把规范动作映射为完整 VDF binding 字符串；未知、有损或不支持时返回中文错误。
pub fn map_action(canonical_action: &str) -> Result<&'static str, SteamSyncError> {
    if let Some(binding) = try_map_action(canonical_action) {
        return Ok(binding);
    }

    if let Some(known) = try_describe(canonical_action) {
        return Err(SteamSyncError::InvalidArgument(format!(
            "规范动作 \"{canonical_action}\" 不能 1:1 映射（{:?}）：{}",
            known.kind, known.note
        )));
    }

    Err(SteamSyncError::InvalidArgument(format!(
        "未知的规范动作 \"{canonical_action}\"。"
    )))
}

/// 把 VDF binding 字符串反向解析为规范动作。
///
/// 允许 binding 末尾带 Steam 显示标签（例如 `key_press LEFT_ALT, Alt-Tab` 或
/// 413080 实际文件里的 `key_press LEFT_ALT #232323 #E4E4E4` 颜色标注），标签不参与语义；
/// 仅 `Exact` 项会命中，`Lossy` / `Unsupported` 不会命中。
pub fn try_map_binding(vdf_binding: &str) -> Option<&'static str> {
    let trimmed = vdf_binding.trim();
    if trimmed.is_empty() {
        return None;
    }

    let normalized = normalize_binding(trimmed);
    let exact = &tables().exact_by_lower_binding;
    if let Some((_, canonical)) = exact.get(&normalized.to_ascii_lowercase()) {
        return Some(canonical.as_str());
    }

    // 真实 413080 布局使用空格 + #RRGGBB 颜色标注作为绑定显示后缀：
    // "key_press LEFT_ALT #232323 #E4E4E4"。剥掉 " #" 之后部分再查 Exact 表。
    if let Some(idx) = normalized.find(" #") {
        if idx > 0 {
            let head = normalized[..idx].trim_end();
            if let Some((_, canonical)) = exact.get(&head.to_ascii_lowercase()) {
                return Some(canonical.as_str());
            }
        }
    }

    None
}

/// 把 VDF binding 反向解析为规范动作；找不到时返回中文错误。
pub fn map_binding(vdf_binding: &str) -> Result<&'static str, SteamSyncError> {
    try_map_binding(vdf_binding).ok_or_else(|| {
        SteamSyncError::InvalidArgument(format!(
            "无法把 VDF binding \"{vdf_binding}\" 1:1 映射为规范动作。"
        ))
    })
}

/// 查询规范动作的映射说明（包括 Exact / Lossy / Unsupported）。
pub fn try_describe(canonical_action: &str) -> Option<&'static SteamKeyMapping> {
    let trimmed = canonical_action.trim();
    if trimmed.is_empty() {
        return None;
    }
    tables()
        .mapping_by_lower_canonical
        .get(&trimmed.to_ascii_lowercase())
}

/// 规范键名（可带或不带 `Key:` 前缀）→ `key_press` token；只查 Exact 键。
pub fn try_get_key_press_token(canonical_key_name: &str) -> Option<&'static str> {
    let mut name = canonical_key_name.trim();
    if name.is_empty() {
        return None;
    }
    if name.len() >= 4 && name[..4].eq_ignore_ascii_case("Key:") {
        name = &name[4..];
    }
    tables()
        .key_by_lower_name
        .get(&name.to_ascii_lowercase())
        .map(|(_, token)| *token)
}

/// Steam `key_press` token → 规范键名（不带 `Key:` 前缀）；只查 Exact 键。
pub fn try_get_canonical_key_name(steam_token: &str) -> Option<&'static str> {
    let trimmed = steam_token.trim();
    if trimmed.is_empty() {
        return None;
    }
    tables()
        .key_by_lower_token
        .get(&trimmed.to_ascii_lowercase())
        .map(|(_, name)| *name)
}

/// 返回全部映射说明（先 Exact，再 Lossy / Unsupported）。
pub fn all_mappings() -> &'static [SteamKeyMapping] {
    &tables().all_mappings
}

/// 返回所有有损 / 不支持的已知项，便于调用方展示告警。
pub fn non_exact_mappings() -> &'static [SteamKeyMapping] {
    &tables().non_exact_mappings
}

/// 返回所有可 1:1 映射的 `(规范动作, VDF binding)` 列表。
pub fn exact_canonical_bindings() -> Vec<(&'static str, &'static str)> {
    tables()
        .exact_by_lower_canonical
        .values()
        .map(|(c, b)| (c.as_str(), b.as_str()))
        .collect()
}

/// 返回 Exact 映射表的条目数。
pub fn exact_count() -> usize {
    tables().exact_by_lower_canonical.len()
}

/// 返回 Exact 反向表的条目数。
pub fn exact_reverse_count() -> usize {
    tables().exact_by_lower_binding.len()
}

fn normalize_binding(binding: &str) -> String {
    let first = binding.split(',').next().unwrap_or(binding);
    first.split_whitespace().collect::<Vec<_>>().join(" ")
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn forward_and_reverse_mapping_matches_steam_table() {
        assert_eq!(try_get_key_press_token("RightControl"), Some("RIGHT_CONTROL"));
        assert_eq!(
            try_get_key_press_token("Key:RightControl"),
            Some("RIGHT_CONTROL")
        );
        assert_eq!(try_get_key_press_token("RightCtrl"), None);
        assert_eq!(try_get_key_press_token("RCTRL"), None);
        assert_eq!(try_get_canonical_key_name("RIGHT_CTRL"), None);
        assert_eq!(try_get_canonical_key_name("RCTRL"), None);

        assert_eq!(
            map_action("Key:RightControl").unwrap(),
            "key_press RIGHT_CONTROL"
        );
        assert_eq!(
            try_map_action("key:rightcontrol"),
            Some("key_press RIGHT_CONTROL")
        );
        assert_eq!(map_action("Key:Return").unwrap(), "key_press RETURN");
        assert_eq!(map_action("Key:Escape").unwrap(), "key_press ESCAPE");
        assert_eq!(map_action("Key:Up").unwrap(), "key_press UP_ARROW");
        assert_eq!(map_action("Key:Down").unwrap(), "key_press DOWN_ARROW");
        assert_eq!(map_action("Key:Left").unwrap(), "key_press LEFT_ARROW");
        assert_eq!(map_action("Key:Right").unwrap(), "key_press RIGHT_ARROW");
        assert_eq!(map_action("Key:Backspace").unwrap(), "key_press BACKSPACE");
        assert_eq!(map_action("Key:Space").unwrap(), "key_press SPACE");
        assert_eq!(
            map_action("MouseButton:Left").unwrap(),
            "mouse_button LEFT"
        );
        assert_eq!(
            map_action("MouseButton:Right").unwrap(),
            "mouse_button RIGHT"
        );
        assert_eq!(
            map_action("MouseButton:Middle").unwrap(),
            "mouse_button MIDDLE"
        );
        assert_eq!(
            map_action("MouseButton:Back").unwrap(),
            "mouse_button BACK"
        );
        assert_eq!(
            map_action("MouseButton:Forward").unwrap(),
            "mouse_button FORWARD"
        );
        assert_eq!(
            map_action("MouseWheel:ScrollUp").unwrap(),
            "mouse_wheel SCROLL_UP"
        );
        assert_eq!(
            map_action("MouseWheel:ScrollDown").unwrap(),
            "mouse_wheel SCROLL_DOWN"
        );

        assert_eq!(
            try_map_binding("key_press RIGHT_CONTROL"),
            Some("Key:RightControl")
        );
        assert_eq!(
            try_map_binding("mouse_button LEFT"),
            Some("MouseButton:Left")
        );
        assert_eq!(
            try_map_binding("mouse_wheel SCROLL_DOWN"),
            Some("MouseWheel:ScrollDown")
        );
        assert_eq!(
            try_map_binding("key_press LEFT_ALT, Alt-Tab"),
            Some("Key:LeftAlt")
        );
        assert_eq!(
            try_map_binding("  key_press   RETURN  "),
            Some("Key:Return")
        );
        assert_eq!(
            try_map_binding("key_press LEFT_ALT #232323 #E4E4E4"),
            Some("Key:LeftAlt")
        );
    }

    #[test]
    fn all_exact_entries_roundtrip_and_non_exact_are_rejected() {
        let pairs = exact_canonical_bindings();
        assert!(pairs.len() >= 50);
        assert_eq!(exact_count(), exact_reverse_count());

        for (canonical, binding) in pairs {
            assert_eq!(
                try_map_binding(binding),
                Some(canonical),
                "往返映射不一致: {canonical} <-> {binding}"
            );
        }

        let non_exact = non_exact_mappings();
        assert!(non_exact.len() >= 4);
        assert!(non_exact
            .iter()
            .all(|m| m.kind != SteamKeyMappingKind::Exact));

        let enter = try_describe("Key:Enter").unwrap();
        assert_eq!(enter.kind, SteamKeyMappingKind::Lossy);
        assert_eq!(enter.vdf_binding.as_deref(), Some("key_press RETURN"));

        let pause = try_describe("Key:Pause").unwrap();
        assert_eq!(pause.kind, SteamKeyMappingKind::Unsupported);
        assert_eq!(pause.vdf_binding, None);

        assert!(try_map_action("Key:Enter").is_none());
        assert!(try_map_action("Key:Pause").is_none());
        assert!(try_map_action("mouse_button LEFT").is_none());
        assert!(try_map_binding("key_press FOO").is_none());
        assert!(map_action("Key:Enter").is_err());
        assert!(map_action("Key:不存在的键").is_err());
        assert!(map_binding("key_press FOO").is_err());
    }
}
