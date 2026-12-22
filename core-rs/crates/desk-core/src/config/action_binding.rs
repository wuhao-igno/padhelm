//! 手柄按键动作绑定模型，支持文本解析、规范化输出与 JSON 字符串/对象双向兼容反序列化。

use std::fmt;

use serde::de::{self, MapAccess, Visitor};
use serde::{Deserialize, Deserializer, Serialize, Serializer};

use crate::input::{KeyNameCatalog, MouseButtonKind, VirtualKeyCode};

/// 动作绑定的种类。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum ActionKind {
    /// 不绑定任何动作。
    None = 0,
    /// 鼠标按键（Left / Right / Middle）。
    MouseButton = 1,
    /// 键盘按键，值为 [`KeyNameCatalog`] 的规范键名。
    Key = 2,
    /// 内置系统动作（例如切换 Windows 触摸键盘）。
    SystemAction = 3,
    /// 组合键（1..=4 个修饰键 + 1 个主键，例如 `LeftAlt+Tab`）。
    KeyCombo = 4,
}

/// 最多 4 个修饰键 + 1 个主键的紧凑组合键定义（保持 `Copy + Eq + Hash`）。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub struct KeyCombo {
    modifiers: [Option<VirtualKeyCode>; 4],
    modifier_len: u8,
    key: VirtualKeyCode,
}

impl KeyCombo {
    /// 截图工具全局热键。macOS 的 LeftWindows 映射为左 Command。
    pub const fn screenshot() -> Self {
        let second = if cfg!(target_os = "macos") {
            VirtualKeyCode::LeftWindows
        } else {
            VirtualKeyCode::LeftAlt
        };
        Self {
            modifiers: [Some(VirtualKeyCode::LeftControl), Some(second), None, None],
            modifier_len: 2,
            key: VirtualKeyCode::A,
        }
    }

    /// 常用跨平台窗口切换组合键：`LeftAlt+Tab`（Windows 下为 `Alt+Tab`，macOS 下为 `Option+Tab`）。
    pub const fn alt_tab() -> Self {
        Self {
            modifiers: [Some(VirtualKeyCode::LeftAlt), None, None, None],
            modifier_len: 1,
            key: VirtualKeyCode::Tab,
        }
    }

    /// 构造组合键：要求 1..=4 个不重复的修饰键，且修饰键中不能包含主键自身。
    pub fn new(modifiers: &[VirtualKeyCode], key: VirtualKeyCode) -> Result<Self, String> {
        if modifiers.is_empty() {
            return Err("组合键至少需要 1 个修饰键。".to_string());
        }
        let mut slots = [None; 4];
        let mut len = 0usize;
        for &m in modifiers {
            if m == key {
                return Err(format!(
                    "组合键修饰键不能与主键相同：{}",
                    KeyNameCatalog::get_canonical_name(key)
                ));
            }
            if slots[..len].contains(&Some(m)) {
                continue;
            }
            if len >= 4 {
                return Err("组合键最多支持 4 个修饰键。".to_string());
            }
            slots[len] = Some(m);
            len += 1;
        }
        if len == 0 {
            return Err("组合键至少需要 1 个有效修饰键。".to_string());
        }
        Ok(Self {
            modifiers: slots,
            modifier_len: len as u8,
            key,
        })
    }

    /// 按顺序返回组合键的全部修饰键。
    pub fn modifiers(&self) -> Vec<VirtualKeyCode> {
        self.modifiers[..usize::from(self.modifier_len)]
            .iter()
            .flatten()
            .copied()
            .collect()
    }

    /// 组合键主键。
    pub const fn key(&self) -> VirtualKeyCode {
        self.key
    }

    /// 规范化文本表示（例如 `"LeftAlt+Tab"`）。
    pub fn format_canonical(&self) -> String {
        let mut parts: Vec<&'static str> = self
            .modifiers[..usize::from(self.modifier_len)]
            .iter()
            .flatten()
            .map(|&k| KeyNameCatalog::get_canonical_name(k))
            .collect();
        parts.push(KeyNameCatalog::get_canonical_name(self.key));
        parts.join("+")
    }

    /// 解析 `"LeftAlt+Tab"` / `"Option+Tab"` / `"Ctrl+Shift+Tab"` 等组合键文本。
    pub fn try_parse(text: &str) -> Option<Self> {
        let parts: Vec<&str> = text.split('+').map(str::trim).collect();
        if parts.len() < 2 || parts.len() > 5 || parts.iter().any(|p| p.is_empty()) {
            return None;
        }
        let key = KeyNameCatalog::try_get_key(parts[parts.len() - 1])?;
        let mut mods = Vec::with_capacity(parts.len() - 1);
        for &mod_text in &parts[..parts.len() - 1] {
            mods.push(KeyNameCatalog::try_get_key(mod_text)?);
        }
        Self::new(&mods, key).ok()
    }
}

impl fmt::Display for KeyCombo {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(&self.format_canonical())
    }
}

/// 内置系统动作的种类。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, PartialOrd, Ord)]
pub enum SystemActionType {
    /// 未指定。
    None = 0,
    /// 安全调起/切换 Windows 11 系统触摸键盘（TabTip）。
    ToggleTouchKeyboard = 1,
    /// 在选定的系统输入设备间循环。
    CycleMicrophone = 2,
    /// 切换浮动键盘右触控板模式（双触控板打字 / 右板保持鼠标）。
    ToggleKeyboardDualPad = 3,
}

impl SystemActionType {
    /// 规范名称。
    pub const fn as_str(self) -> &'static str {
        match self {
            Self::None => "None",
            Self::ToggleTouchKeyboard => "ToggleTouchKeyboard",
            Self::CycleMicrophone => "CycleMicrophone",
            Self::ToggleKeyboardDualPad => "ToggleKeyboardDualPad",
        }
    }

    /// 解析系统动作名（忽略大小写与首尾空白；不接受 `None` 与纯数字）。
    pub fn try_parse(text: &str) -> Option<Self> {
        let trimmed = text.trim();
        if trimmed.eq_ignore_ascii_case("ToggleTouchKeyboard") {
            Some(Self::ToggleTouchKeyboard)
        } else if trimmed.eq_ignore_ascii_case("CycleMicrophone") {
            Some(Self::CycleMicrophone)
        } else if trimmed.eq_ignore_ascii_case("ToggleKeyboardDualPad") {
            Some(Self::ToggleKeyboardDualPad)
        } else {
            None
        }
    }
}

/// 一条不可变的手柄按键动作绑定。
/// JSON 中写作字符串，例如 `"MouseButton: Left"`、`"Key: Return"`、
/// `"KeyCombo: LeftAlt+Tab"`、`"SystemAction: ToggleTouchKeyboard"`、`"None"`；
/// 同时兼容对象写法 `{ "kind": "Key", "value": "Return" }` 与 `{ "key": "Return" }`。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]
pub enum ActionBinding {
    /// 不绑定任何动作。
    #[default]
    None,
    /// 鼠标按键。
    MouseButton(MouseButtonKind),
    /// 键盘虚拟键。
    Key(VirtualKeyCode),
    /// 内置系统动作（不能为 `SystemActionType::None`）。
    SystemAction(SystemActionType),
    /// 键盘组合键（如 `LeftAlt+Tab`）。
    KeyCombo(KeyCombo),
}

impl ActionBinding {
    /// 构造鼠标按键绑定。
    pub const fn mouse(button: MouseButtonKind) -> Self {
        Self::MouseButton(button)
    }

    /// 构造键盘按键绑定。
    pub const fn key(key: VirtualKeyCode) -> Self {
        Self::Key(key)
    }

    /// 构造键盘组合键绑定。
    pub const fn key_combo(combo: KeyCombo) -> Self {
        Self::KeyCombo(combo)
    }

    /// 按键名构造键盘按键绑定；键名非法时返回错误。
    pub fn key_by_name(key_name: &str) -> Result<Self, String> {
        KeyNameCatalog::try_get_key(key_name)
            .map(Self::Key)
            .ok_or_else(|| format!("不存在的按键名：{key_name}"))
    }

    /// 构造内置系统动作绑定；传入 `SystemActionType::None` 返回错误。
    pub fn system(action: SystemActionType) -> Result<Self, String> {
        if action == SystemActionType::None {
            return Err("不支持的系统动作：None".to_string());
        }
        Ok(Self::SystemAction(action))
    }

    /// 动作种类。
    pub const fn kind(&self) -> ActionKind {
        match self {
            Self::None => ActionKind::None,
            Self::MouseButton(_) => ActionKind::MouseButton,
            Self::Key(_) => ActionKind::Key,
            Self::SystemAction(_) => ActionKind::SystemAction,
            Self::KeyCombo(_) => ActionKind::KeyCombo,
        }
    }

    /// 规范化后的动作值文本（单值动作）；`None` 或动态组合键返回空字符串，通用请用 [`Self::value_string`]。
    pub fn value(&self) -> &'static str {
        match self {
            Self::None | Self::KeyCombo(_) => "",
            Self::MouseButton(btn) => btn.as_str(),
            Self::Key(k) => KeyNameCatalog::get_canonical_name(*k),
            Self::SystemAction(act) => act.as_str(),
        }
    }

    /// 规范化后的动作值完整文本（支持组合键如 `"LeftAlt+Tab"`）。
    pub fn value_string(&self) -> String {
        match self {
            Self::KeyCombo(combo) => combo.format_canonical(),
            _ => self.value().to_string(),
        }
    }

    /// 是否为“不绑定”。
    pub const fn is_none(&self) -> bool {
        matches!(self, Self::None)
    }

    /// 该绑定是否完整合法。
    pub const fn is_valid(&self) -> bool {
        !matches!(self, Self::SystemAction(SystemActionType::None))
    }

    /// 尝试取出鼠标按键。
    pub const fn as_mouse_button(&self) -> Option<MouseButtonKind> {
        match *self {
            Self::MouseButton(btn) => Some(btn),
            _ => None,
        }
    }

    /// 尝试取出键盘按键。
    pub const fn as_key(&self) -> Option<VirtualKeyCode> {
        match *self {
            Self::Key(k) => Some(k),
            _ => None,
        }
    }

    /// 尝试取出合法的内置系统动作。
    pub const fn as_system_action(&self) -> Option<SystemActionType> {
        match *self {
            Self::SystemAction(act) if !matches!(act, SystemActionType::None) => Some(act),
            _ => None,
        }
    }

    /// 尝试取出键盘组合键。
    pub const fn as_key_combo(&self) -> Option<KeyCombo> {
        match *self {
            Self::KeyCombo(combo) => Some(combo),
            _ => None,
        }
    }

    /// 解析 `"MouseButton: Left"`、`"Key: Return"`、`"SystemAction: ToggleTouchKeyboard"` 或 `"None"` 文本。
    /// 冒号与等号都可作为分隔符，种类和键名均忽略大小写；解析成功后自动规范化为标准键名。
    pub fn try_parse(text: &str) -> Option<Self> {
        let trimmed = text.trim();
        if trimmed.is_empty() {
            return None;
        }

        if trimmed.eq_ignore_ascii_case("None") {
            return Some(Self::None);
        }

        let sep = trimmed.find(':').or_else(|| trimmed.find('='))?;
        if sep == 0 || sep >= trimmed.len() - 1 {
            return None;
        }

        let kind_text = trimmed[..sep].trim();
        let value_text = trimmed[sep + 1..].trim();
        if value_text.is_empty() {
            return None;
        }

        if kind_text.eq_ignore_ascii_case("MouseButton") {
            return MouseButtonKind::try_parse(value_text).map(Self::MouseButton);
        }

        if kind_text.eq_ignore_ascii_case("Key") {
            if value_text.contains('+') {
                return KeyCombo::try_parse(value_text).map(Self::KeyCombo);
            }
            return KeyNameCatalog::try_get_key(value_text).map(Self::Key);
        }

        if kind_text.eq_ignore_ascii_case("KeyCombo")
            || kind_text.eq_ignore_ascii_case("Combo")
            || kind_text.eq_ignore_ascii_case("KeyChord")
        {
            return KeyCombo::try_parse(value_text).map(Self::KeyCombo);
        }

        if kind_text.eq_ignore_ascii_case("SystemAction") {
            return SystemActionType::try_parse(value_text).map(Self::SystemAction);
        }

        None
    }

    /// 解析动作绑定文本，失败时返回中文格式错误描述。
    pub fn parse(text: &str) -> Result<Self, String> {
        Self::try_parse(text).ok_or_else(|| {
            format!(
                "无法解析动作绑定“{text}”，合法格式为 MouseButton: Left / Key: Return / KeyCombo: LeftAlt+Tab / SystemAction: ToggleTouchKeyboard / None。"
            )
        })
    }

    /// 校验文本形式的动作绑定是否合法。
    pub fn is_valid_text(text: &str) -> bool {
        Self::try_parse(text).is_some_and(|b| b.is_valid())
    }
}

impl fmt::Display for ActionBinding {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Self::None => f.write_str("None"),
            Self::MouseButton(btn) => write!(f, "MouseButton: {}", btn.as_str()),
            Self::Key(k) => write!(f, "Key: {}", KeyNameCatalog::get_canonical_name(*k)),
            Self::SystemAction(act) => write!(f, "SystemAction: {}", act.as_str()),
            Self::KeyCombo(combo) => write!(f, "KeyCombo: {combo}"),
        }
    }
}

impl Serialize for ActionBinding {
    fn serialize<S: Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
        serializer.serialize_str(&self.to_string())
    }
}

impl<'de> Deserialize<'de> for ActionBinding {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        struct BindingVisitor;

        impl<'de> Visitor<'de> for BindingVisitor {
            type Value = ActionBinding;

            fn expecting(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
                formatter.write_str("动作绑定字符串或对象（如 \"MouseButton: Left\" / \"Key: Return\" / \"None\"）")
            }

            fn visit_str<E: de::Error>(self, value: &str) -> Result<Self::Value, E> {
                ActionBinding::parse(value).map_err(de::Error::custom)
            }

            fn visit_map<M: MapAccess<'de>>(self, mut map: M) -> Result<Self::Value, M::Error> {
                let mut kind: Option<String> = None;
                let mut value: Option<String> = None;
                let mut key_name: Option<String> = None;
                let mut mouse_name: Option<String> = None;

                while let Some(prop_name) = map.next_key::<String>()? {
                    let prop_val: Option<String> = map.next_value()?;
                    let Some(text) = prop_val else {
                        continue;
                    };

                    if prop_name.eq_ignore_ascii_case("kind")
                        || prop_name.eq_ignore_ascii_case("type")
                        || prop_name.eq_ignore_ascii_case("action")
                    {
                        kind = Some(text);
                    } else if prop_name.eq_ignore_ascii_case("value") {
                        value = Some(text);
                    } else if prop_name.eq_ignore_ascii_case("key") {
                        key_name = Some(text);
                    } else if prop_name.eq_ignore_ascii_case("mouseButton")
                        || prop_name.eq_ignore_ascii_case("button")
                    {
                        mouse_name = Some(text);
                    }
                }

                if let Some(k) = key_name.filter(|s| !s.trim().is_empty()) {
                    if k.contains('+') {
                        return KeyCombo::try_parse(&k)
                            .map(ActionBinding::KeyCombo)
                            .ok_or_else(|| de::Error::custom(format!("未知的组合键：{k}")));
                    }
                    return KeyNameCatalog::try_get_key(&k)
                        .map(ActionBinding::Key)
                        .ok_or_else(|| de::Error::custom(format!("未知的按键名：{k}")));
                }

                if let Some(m) = mouse_name.filter(|s| !s.trim().is_empty()) {
                    return MouseButtonKind::try_parse(&m)
                        .map(ActionBinding::MouseButton)
                        .ok_or_else(|| de::Error::custom(format!("未知的鼠标按键：{m}")));
                }

                if let Some(ref k) = kind {
                    if k.eq_ignore_ascii_case("None") {
                        return Ok(ActionBinding::None);
                    }
                    if let Some(ref v) = value {
                        if let Some(parsed) = ActionBinding::try_parse(&format!("{k}: {v}")) {
                            return Ok(parsed);
                        }
                    }
                }

                Err(de::Error::custom(
                    "无法识别的动作绑定对象，请使用字符串形式 MouseButton: Left / Key: Return / SystemAction: ToggleTouchKeyboard / None。",
                ))
            }
        }

        deserializer.deserialize_any(BindingVisitor)
    }
}
