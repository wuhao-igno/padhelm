//! `VirtualKeyCode` 与 USB HID Usage Page 0x07（Keyboard/Keypad）的完整映射目录。

use std::collections::{HashMap, HashSet};
use std::sync::OnceLock;

use crate::input::VirtualKeyCode;

/// 单个虚拟键到 USB HID Usage Page 0x07 的映射结果。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub struct HidKeyMapping {
    /// 修饰键位掩码（仅当该键属于 0xE0..0xE7 修饰键时非 0）。
    pub modifier_bit: u8,
    /// 普通键 HID Usage ID（0x04..0x85）。
    pub usage_id: u8,
}

impl HidKeyMapping {
    /// 构造映射结果。
    pub const fn new(modifier_bit: u8, usage_id: u8) -> Self {
        Self {
            modifier_bit,
            usage_id,
        }
    }

    /// 该键是否为修饰键（只占用 Report Byte 1 的位掩码）。
    pub const fn is_modifier(self) -> bool {
        self.modifier_bit != 0
    }

    /// 该键是否通过标准 Boot 键盘报告（Report ID = 0x01）发送。
    pub const fn is_boot_keyboard_key(self) -> bool {
        self.modifier_bit != 0 || self.usage_id != 0
    }
}

struct UsageCatalog {
    boot_map: HashMap<VirtualKeyCode, HidKeyMapping>,
    consumer_only: HashSet<VirtualKeyCode>,
}

fn usage_catalog() -> &'static UsageCatalog {
    static CATALOG: OnceLock<UsageCatalog> = OnceLock::new();
    CATALOG.get_or_init(|| {
        let mut map = HashMap::new();

        // 8 个修饰键：精准区分左右 Control/Shift/Alt/Win（RightControl = 0x10）。
        map.insert(VirtualKeyCode::LeftControl, HidKeyMapping::new(0x01, 0));
        map.insert(VirtualKeyCode::LeftShift, HidKeyMapping::new(0x02, 0));
        map.insert(VirtualKeyCode::LeftAlt, HidKeyMapping::new(0x04, 0));
        map.insert(VirtualKeyCode::LeftWindows, HidKeyMapping::new(0x08, 0));
        map.insert(VirtualKeyCode::RightControl, HidKeyMapping::new(0x10, 0));
        map.insert(VirtualKeyCode::RightShift, HidKeyMapping::new(0x20, 0));
        map.insert(VirtualKeyCode::RightAlt, HidKeyMapping::new(0x40, 0));
        map.insert(VirtualKeyCode::RightWindows, HidKeyMapping::new(0x80, 0));

        // 字母 A~Z -> HID 0x04..0x1D
        let letters = [
            VirtualKeyCode::A, VirtualKeyCode::B, VirtualKeyCode::C, VirtualKeyCode::D,
            VirtualKeyCode::E, VirtualKeyCode::F, VirtualKeyCode::G, VirtualKeyCode::H,
            VirtualKeyCode::I, VirtualKeyCode::J, VirtualKeyCode::K, VirtualKeyCode::L,
            VirtualKeyCode::M, VirtualKeyCode::N, VirtualKeyCode::O, VirtualKeyCode::P,
            VirtualKeyCode::Q, VirtualKeyCode::R, VirtualKeyCode::S, VirtualKeyCode::T,
            VirtualKeyCode::U, VirtualKeyCode::V, VirtualKeyCode::W, VirtualKeyCode::X,
            VirtualKeyCode::Y, VirtualKeyCode::Z,
        ];
        for (i, vk) in letters.into_iter().enumerate() {
            map.insert(vk, HidKeyMapping::new(0, 0x04 + (i as u8)));
        }

        // 数字 1~9 -> HID 0x1E..0x26，数字 0 -> HID 0x27
        let digits_1_9 = [
            VirtualKeyCode::Number1, VirtualKeyCode::Number2, VirtualKeyCode::Number3,
            VirtualKeyCode::Number4, VirtualKeyCode::Number5, VirtualKeyCode::Number6,
            VirtualKeyCode::Number7, VirtualKeyCode::Number8, VirtualKeyCode::Number9,
        ];
        for (i, vk) in digits_1_9.into_iter().enumerate() {
            map.insert(vk, HidKeyMapping::new(0, 0x1E + (i as u8)));
        }
        map.insert(VirtualKeyCode::Number0, HidKeyMapping::new(0, 0x27));

        // 常用控制与导航键
        map.insert(VirtualKeyCode::Return, HidKeyMapping::new(0, 0x28));
        map.insert(VirtualKeyCode::Escape, HidKeyMapping::new(0, 0x29));
        map.insert(VirtualKeyCode::Backspace, HidKeyMapping::new(0, 0x2A));
        map.insert(VirtualKeyCode::Tab, HidKeyMapping::new(0, 0x2B));
        map.insert(VirtualKeyCode::Space, HidKeyMapping::new(0, 0x2C));

        // 标点键（US ANSI 布局）
        map.insert(VirtualKeyCode::Minus, HidKeyMapping::new(0, 0x2D));
        map.insert(VirtualKeyCode::Equals, HidKeyMapping::new(0, 0x2E));
        map.insert(VirtualKeyCode::LeftBracket, HidKeyMapping::new(0, 0x2F));
        map.insert(VirtualKeyCode::RightBracket, HidKeyMapping::new(0, 0x30));
        map.insert(VirtualKeyCode::Backslash, HidKeyMapping::new(0, 0x31));
        map.insert(VirtualKeyCode::Semicolon, HidKeyMapping::new(0, 0x33));
        map.insert(VirtualKeyCode::Quote, HidKeyMapping::new(0, 0x34));
        map.insert(VirtualKeyCode::Backquote, HidKeyMapping::new(0, 0x35));
        map.insert(VirtualKeyCode::Comma, HidKeyMapping::new(0, 0x36));
        map.insert(VirtualKeyCode::Period, HidKeyMapping::new(0, 0x37));
        map.insert(VirtualKeyCode::Slash, HidKeyMapping::new(0, 0x38));
        map.insert(VirtualKeyCode::CapsLock, HidKeyMapping::new(0, 0x39));

        // F1~F12 -> HID 0x3A..0x45
        let f1_12 = [
            VirtualKeyCode::F1, VirtualKeyCode::F2, VirtualKeyCode::F3, VirtualKeyCode::F4,
            VirtualKeyCode::F5, VirtualKeyCode::F6, VirtualKeyCode::F7, VirtualKeyCode::F8,
            VirtualKeyCode::F9, VirtualKeyCode::F10, VirtualKeyCode::F11, VirtualKeyCode::F12,
        ];
        for (i, vk) in f1_12.into_iter().enumerate() {
            map.insert(vk, HidKeyMapping::new(0, 0x3A + (i as u8)));
        }

        map.insert(VirtualKeyCode::PrintScreen, HidKeyMapping::new(0, 0x46));
        map.insert(VirtualKeyCode::ScrollLock, HidKeyMapping::new(0, 0x47));
        map.insert(VirtualKeyCode::Pause, HidKeyMapping::new(0, 0x48));
        map.insert(VirtualKeyCode::Insert, HidKeyMapping::new(0, 0x49));
        map.insert(VirtualKeyCode::Home, HidKeyMapping::new(0, 0x4A));
        map.insert(VirtualKeyCode::PageUp, HidKeyMapping::new(0, 0x4B));
        map.insert(VirtualKeyCode::Delete, HidKeyMapping::new(0, 0x4C));
        map.insert(VirtualKeyCode::End, HidKeyMapping::new(0, 0x4D));
        map.insert(VirtualKeyCode::PageDown, HidKeyMapping::new(0, 0x4E));
        map.insert(VirtualKeyCode::Right, HidKeyMapping::new(0, 0x4F));
        map.insert(VirtualKeyCode::Left, HidKeyMapping::new(0, 0x50));
        map.insert(VirtualKeyCode::Down, HidKeyMapping::new(0, 0x51));
        map.insert(VirtualKeyCode::Up, HidKeyMapping::new(0, 0x52));

        // 小键盘区
        map.insert(VirtualKeyCode::NumLock, HidKeyMapping::new(0, 0x53));
        map.insert(VirtualKeyCode::NumpadDivide, HidKeyMapping::new(0, 0x54));
        map.insert(VirtualKeyCode::NumpadMultiply, HidKeyMapping::new(0, 0x55));
        map.insert(VirtualKeyCode::NumpadSubtract, HidKeyMapping::new(0, 0x56));
        map.insert(VirtualKeyCode::NumpadAdd, HidKeyMapping::new(0, 0x57));
        let num_1_9 = [
            VirtualKeyCode::Numpad1, VirtualKeyCode::Numpad2, VirtualKeyCode::Numpad3,
            VirtualKeyCode::Numpad4, VirtualKeyCode::Numpad5, VirtualKeyCode::Numpad6,
            VirtualKeyCode::Numpad7, VirtualKeyCode::Numpad8, VirtualKeyCode::Numpad9,
        ];
        for (i, vk) in num_1_9.into_iter().enumerate() {
            map.insert(vk, HidKeyMapping::new(0, 0x59 + (i as u8)));
        }
        map.insert(VirtualKeyCode::Numpad0, HidKeyMapping::new(0, 0x62));
        map.insert(VirtualKeyCode::NumpadDecimal, HidKeyMapping::new(0, 0x63));
        map.insert(VirtualKeyCode::Apps, HidKeyMapping::new(0, 0x65));

        // F13~F24 -> HID 0x68..0x73
        let f13_24 = [
            VirtualKeyCode::F13, VirtualKeyCode::F14, VirtualKeyCode::F15, VirtualKeyCode::F16,
            VirtualKeyCode::F17, VirtualKeyCode::F18, VirtualKeyCode::F19, VirtualKeyCode::F20,
            VirtualKeyCode::F21, VirtualKeyCode::F22, VirtualKeyCode::F23, VirtualKeyCode::F24,
        ];
        for (i, vk) in f13_24.into_iter().enumerate() {
            map.insert(vk, HidKeyMapping::new(0, 0x68 + (i as u8)));
        }

        // 键盘页音量键与小键盘分隔符
        map.insert(VirtualKeyCode::VolumeMute, HidKeyMapping::new(0, 0x7F));
        map.insert(VirtualKeyCode::VolumeUp, HidKeyMapping::new(0, 0x80));
        map.insert(VirtualKeyCode::VolumeDown, HidKeyMapping::new(0, 0x81));
        map.insert(VirtualKeyCode::NumpadSeparator, HidKeyMapping::new(0, 0x85));

        let consumer_only = HashSet::from([
            VirtualKeyCode::BrowserBack,
            VirtualKeyCode::BrowserForward,
            VirtualKeyCode::BrowserRefresh,
            VirtualKeyCode::BrowserStop,
            VirtualKeyCode::BrowserSearch,
            VirtualKeyCode::BrowserFavorites,
            VirtualKeyCode::BrowserHome,
            VirtualKeyCode::MediaNextTrack,
            VirtualKeyCode::MediaPrevTrack,
            VirtualKeyCode::MediaStop,
            VirtualKeyCode::MediaPlayPause,
        ]);

        UsageCatalog {
            boot_map: map,
            consumer_only,
        }
    })
}

/// [`VirtualKeyCode`] 与 USB HID Usage Page 0x07 的映射目录。
pub struct HidUsageMap;

impl HidUsageMap {
    /// 全部支持通过 Boot 键盘报告（Report ID = 0x01）发送的映射表。
    pub fn all_boot_mappings() -> &'static HashMap<VirtualKeyCode, HidKeyMapping> {
        &usage_catalog().boot_map
    }

    /// 尝试把虚拟键映射为 HID 键盘修饰位或 Usage ID。
    pub fn try_map(key: VirtualKeyCode) -> Option<HidKeyMapping> {
        usage_catalog().boot_map.get(&key).copied()
    }

    /// 该虚拟键是否属于必须走 Consumer Page / Win32 的浏览器与媒体控制键。
    pub fn is_consumer_only_key(key: VirtualKeyCode) -> bool {
        usage_catalog().consumer_only.contains(&key)
    }

    /// 该枚举值是否在已知覆盖范围内（Boot 键盘或 Consumer-only）。
    pub fn is_known_key(key: VirtualKeyCode) -> bool {
        let cat = usage_catalog();
        cat.boot_map.contains_key(&key) || cat.consumer_only.contains(&key)
    }
}
