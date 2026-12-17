//! 6KRO 键盘按下状态跟踪器（8 个修饰位 + 按顺序保留普通键槽位，释放前 6 键后自动补位）。

use crate::input::vhf::{HidUsageMap, VhfProtocol, KEYBOARD_REPORT_SIZE, MAX_KEYBOARD_KEYS};
use crate::input::VirtualKeyCode;

/// 维护当前 VHF 虚拟键盘的按下状态，生成符合 Boot 兼容键盘描述符（9 字节）的 HID 输入报告。
#[derive(Debug, Clone, Default)]
pub struct KeyboardStateTracker {
    active_usages: Vec<u8>,
    modifiers: u8,
}

impl KeyboardStateTracker {
    /// 创建空键盘状态跟踪器。
    pub const fn new() -> Self {
        Self {
            active_usages: Vec::new(),
            modifiers: 0,
        }
    }

    /// 当前生效的 8-bit 修饰键位图。
    pub const fn modifiers(&self) -> u8 {
        self.modifiers
    }

    /// 当前处于按下状态的非修饰键个数。
    pub fn active_key_count(&self) -> usize {
        self.active_usages.len()
    }

    /// 是否有任意修饰键或普通键处于按下状态。
    pub fn has_any_pressed(&self) -> bool {
        self.modifiers != 0 || !self.active_usages.is_empty()
    }

    /// 获取当前所有按住的普通键 Usage ID（按按下顺序）。
    pub fn active_key_usages(&self) -> &[u8] {
        &self.active_usages
    }

    /// 按下或抬起一个虚拟键；仅当映射存在且报告状态实际变化时返回 `true`。
    pub fn update_key(&mut self, key: VirtualKeyCode, down: bool) -> bool {
        let Some(mapping) = HidUsageMap::try_map(key) else {
            return false;
        };

        if mapping.is_modifier() {
            let next = if down {
                self.modifiers | mapping.modifier_bit
            } else {
                self.modifiers & !mapping.modifier_bit
            };
            if next == self.modifiers {
                return false;
            }
            self.modifiers = next;
            return true;
        }

        if down {
            if self.active_usages.contains(&mapping.usage_id) {
                return false;
            }
            self.active_usages.push(mapping.usage_id);
            return true;
        }

        if let Some(pos) = self.active_usages.iter().position(|&u| u == mapping.usage_id) {
            self.active_usages.remove(pos);
            true
        } else {
            false
        }
    }

    /// 按下指定虚拟键；状态变化返回 `true`。
    pub fn key_down(&mut self, key: VirtualKeyCode) -> bool {
        self.update_key(key, true)
    }

    /// 抬起指定虚拟键；状态变化返回 `true`。
    pub fn key_up(&mut self, key: VirtualKeyCode) -> bool {
        self.update_key(key, false)
    }

    /// 清空全部按住的修饰键与普通键。
    pub fn release_all(&mut self) {
        self.modifiers = 0;
        self.active_usages.clear();
    }

    /// 生成 9 字节 HID 键盘输入报告（超出 6 键的部分按 6KRO 截断，释放前 6 键后自动补位）。
    pub fn to_report_bytes(&self) -> [u8; KEYBOARD_REPORT_SIZE] {
        let slot_count = self.active_usages.len().min(MAX_KEYBOARD_KEYS);
        VhfProtocol::build_keyboard_report(self.modifiers, &self.active_usages[..slot_count])
    }
}
