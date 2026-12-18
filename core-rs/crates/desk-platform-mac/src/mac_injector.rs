//! macOS CoreGraphics（`CGEventPost`）原生输入注入后端：
//! - 相对鼠标移动：按住鼠标键拖动时自动切换 `kCGEventLeftMouseDragged` / `RightMouseDragged` / `OtherMouseDragged`；
//! - 像素级平滑 2D 滚轮：`CGEventCreateScrollWheelEvent2(..., kCGScrollEventUnitPixel, 2, dy, dx, 0)`；
//! - 键盘与独立修饰键：维护聚合修饰键位图，单按修饰键（如 `RightControl` 唤起豆包语音）发送 `kCGEventFlagsChanged`。

use std::collections::HashSet;

use desk_core::config::SystemActionType;
use desk_core::input::{
    IInputBackendInfo, IInputInjector, InputBackendKind, MouseButtonKind, VirtualKeyCode,
};

use crate::permissions::probe_mac_permissions;

#[cfg(target_os = "macos")]
use crate::mac_ffi::{
    self, CFRelease, CGEventCreate, CGEventCreateKeyboardEvent, CGEventCreateMouseEvent,
    CGEventCreateScrollWheelEvent2, CGEventGetLocation, CGEventPost, CGEventSetFlags,
    CGEventSetIntegerValueField, CGEventSetType, CGEventSourceCreate, CGPoint,
    K_CG_EVENT_FLAGS_CHANGED, K_CG_EVENT_LEFT_MOUSE_DOWN, K_CG_EVENT_LEFT_MOUSE_DRAGGED,
    K_CG_EVENT_LEFT_MOUSE_UP, K_CG_EVENT_MOUSE_MOVED, K_CG_EVENT_OTHER_MOUSE_DOWN,
    K_CG_EVENT_OTHER_MOUSE_DRAGGED, K_CG_EVENT_OTHER_MOUSE_UP, K_CG_EVENT_RIGHT_MOUSE_DOWN,
    K_CG_EVENT_RIGHT_MOUSE_DRAGGED, K_CG_EVENT_RIGHT_MOUSE_UP,
    K_CG_EVENT_SOURCE_STATE_HID_SYSTEM_STATE, K_CG_HID_EVENT_TAP, K_CG_MOUSE_BUTTON_CENTER,
    K_CG_MOUSE_BUTTON_LEFT, K_CG_MOUSE_BUTTON_RIGHT, K_CG_MOUSE_EVENT_DELTA_X,
    K_CG_MOUSE_EVENT_DELTA_Y, K_CG_SCROLL_EVENT_UNIT_PIXEL,
};

/// macOS 像素级平滑滚轮每标准刻度对应的像素步长（12 px 兼顾顺滑度与滚动速度）。
pub const SCROLL_PIXELS_PER_DETENT: i32 = 12;

/// CoreGraphics 修饰键位图常量（跨平台可用于离线单测）。
pub const CG_FLAG_ALPHA_SHIFT: u64 = 0x0001_0000;
pub const CG_FLAG_SHIFT: u64 = 0x0002_0000;
pub const CG_FLAG_CONTROL: u64 = 0x0004_0000;
pub const CG_FLAG_ALTERNATE: u64 = 0x0008_0000;
pub const CG_FLAG_COMMAND: u64 = 0x0010_0000;

/// 将 `desk-core` 的 [`VirtualKeyCode`] 映射到 macOS `CGKeyCode`（`<HIToolbox/Events.h>`）。
pub const fn virtual_key_to_cg_keycode(key: VirtualKeyCode) -> Option<u16> {
    Some(match key {
        // 字母（ANSI 布局标准 CGKeyCode）
        VirtualKeyCode::A => 0x00,
        VirtualKeyCode::S => 0x01,
        VirtualKeyCode::D => 0x02,
        VirtualKeyCode::F => 0x03,
        VirtualKeyCode::H => 0x04,
        VirtualKeyCode::G => 0x05,
        VirtualKeyCode::Z => 0x06,
        VirtualKeyCode::X => 0x07,
        VirtualKeyCode::C => 0x08,
        VirtualKeyCode::V => 0x09,
        VirtualKeyCode::B => 0x0B,
        VirtualKeyCode::Q => 0x0C,
        VirtualKeyCode::W => 0x0D,
        VirtualKeyCode::E => 0x0E,
        VirtualKeyCode::R => 0x0F,
        VirtualKeyCode::Y => 0x10,
        VirtualKeyCode::T => 0x11,
        VirtualKeyCode::O => 0x1F,
        VirtualKeyCode::U => 0x20,
        VirtualKeyCode::I => 0x22,
        VirtualKeyCode::P => 0x23,
        VirtualKeyCode::L => 0x25,
        VirtualKeyCode::J => 0x26,
        VirtualKeyCode::K => 0x28,
        VirtualKeyCode::N => 0x2D,
        VirtualKeyCode::M => 0x2E,

        // 主键盘数字
        VirtualKeyCode::Number1 => 0x12,
        VirtualKeyCode::Number2 => 0x13,
        VirtualKeyCode::Number3 => 0x14,
        VirtualKeyCode::Number4 => 0x15,
        VirtualKeyCode::Number6 => 0x16,
        VirtualKeyCode::Number5 => 0x17,
        VirtualKeyCode::Number9 => 0x19,
        VirtualKeyCode::Number7 => 0x1A,
        VirtualKeyCode::Number8 => 0x1C,
        VirtualKeyCode::Number0 => 0x1D,

        // 标点符号
        VirtualKeyCode::Equals => 0x18,
        VirtualKeyCode::Minus => 0x1B,
        VirtualKeyCode::RightBracket => 0x1E,
        VirtualKeyCode::LeftBracket => 0x21,
        VirtualKeyCode::Quote => 0x27,
        VirtualKeyCode::Semicolon => 0x29,
        VirtualKeyCode::Backslash => 0x2A,
        VirtualKeyCode::Comma => 0x2B,
        VirtualKeyCode::Slash => 0x2C,
        VirtualKeyCode::Period => 0x2F,
        VirtualKeyCode::Backquote => 0x32,

        // 控制键与导航键
        VirtualKeyCode::Return => 0x24,
        VirtualKeyCode::Tab => 0x30,
        VirtualKeyCode::Space => 0x31,
        VirtualKeyCode::Backspace => 0x33, // kVK_Delete
        VirtualKeyCode::Escape => 0x35,
        VirtualKeyCode::RightWindows => 0x36, // kVK_RightCommand
        VirtualKeyCode::LeftWindows => 0x37,  // kVK_Command
        VirtualKeyCode::LeftShift => 0x38,
        VirtualKeyCode::CapsLock => 0x39,
        VirtualKeyCode::LeftAlt => 0x3A, // kVK_Option
        VirtualKeyCode::LeftControl => 0x3B,
        VirtualKeyCode::RightShift => 0x3C,
        VirtualKeyCode::RightAlt => 0x3D, // kVK_RightOption
        VirtualKeyCode::RightControl => 0x3E,
        VirtualKeyCode::Insert => 0x72, // kVK_Help
        VirtualKeyCode::Home => 0x73,
        VirtualKeyCode::PageUp => 0x74,
        VirtualKeyCode::Delete => 0x75, // kVK_ForwardDelete
        VirtualKeyCode::End => 0x77,
        VirtualKeyCode::PageDown => 0x79,
        VirtualKeyCode::Left => 0x7B,
        VirtualKeyCode::Right => 0x7C,
        VirtualKeyCode::Down => 0x7D,
        VirtualKeyCode::Up => 0x7E,

        // 功能键 F1..F20（macOS HIToolbox 最高定义到 F20）
        VirtualKeyCode::F1 => 0x7A,
        VirtualKeyCode::F2 => 0x78,
        VirtualKeyCode::F3 => 0x63,
        VirtualKeyCode::F4 => 0x76,
        VirtualKeyCode::F5 => 0x60,
        VirtualKeyCode::F6 => 0x61,
        VirtualKeyCode::F7 => 0x62,
        VirtualKeyCode::F8 => 0x64,
        VirtualKeyCode::F9 => 0x65,
        VirtualKeyCode::F10 => 0x6D,
        VirtualKeyCode::F11 => 0x67,
        VirtualKeyCode::F12 => 0x6F,
        VirtualKeyCode::F13 => 0x69,
        VirtualKeyCode::F14 => 0x6B,
        VirtualKeyCode::F15 => 0x71,
        VirtualKeyCode::F16 => 0x6A,
        VirtualKeyCode::F17 => 0x40,
        VirtualKeyCode::F18 => 0x4F,
        VirtualKeyCode::F19 => 0x50,
        VirtualKeyCode::F20 => 0x5A,

        // 小键盘
        VirtualKeyCode::NumpadDecimal => 0x41,
        VirtualKeyCode::NumpadMultiply => 0x43,
        VirtualKeyCode::NumpadAdd => 0x45,
        VirtualKeyCode::NumLock => 0x47, // kVK_ANSI_KeypadClear
        VirtualKeyCode::NumpadDivide => 0x4B,
        VirtualKeyCode::NumpadSubtract => 0x4E,
        VirtualKeyCode::Numpad0 => 0x52,
        VirtualKeyCode::Numpad1 => 0x53,
        VirtualKeyCode::Numpad2 => 0x54,
        VirtualKeyCode::Numpad3 => 0x55,
        VirtualKeyCode::Numpad4 => 0x56,
        VirtualKeyCode::Numpad5 => 0x57,
        VirtualKeyCode::Numpad6 => 0x58,
        VirtualKeyCode::Numpad7 => 0x59,
        VirtualKeyCode::Numpad8 => 0x5B,
        VirtualKeyCode::Numpad9 => 0x5C,

        // 音量键
        VirtualKeyCode::VolumeUp => 0x48,
        VirtualKeyCode::VolumeDown => 0x49,
        VirtualKeyCode::VolumeMute => 0x4A,

        // macOS 无直接对应 CGKeyCode 的 Windows 专属键（浏览器/媒体扩展/F21..F24 等）
        VirtualKeyCode::Pause
        | VirtualKeyCode::PrintScreen
        | VirtualKeyCode::ScrollLock
        | VirtualKeyCode::Apps
        | VirtualKeyCode::NumpadSeparator
        | VirtualKeyCode::F21
        | VirtualKeyCode::F22
        | VirtualKeyCode::F23
        | VirtualKeyCode::F24
        | VirtualKeyCode::BrowserBack
        | VirtualKeyCode::BrowserForward
        | VirtualKeyCode::BrowserRefresh
        | VirtualKeyCode::BrowserStop
        | VirtualKeyCode::BrowserSearch
        | VirtualKeyCode::BrowserFavorites
        | VirtualKeyCode::BrowserHome
        | VirtualKeyCode::MediaNextTrack
        | VirtualKeyCode::MediaPrevTrack
        | VirtualKeyCode::MediaStop
        | VirtualKeyCode::MediaPlayPause => return None,
    })
}

/// 若虚拟键属于 macOS 独立修饰键，返回其对应的 `CGEventFlags` 掩码（需走 `kCGEventFlagsChanged`）。
pub const fn modifier_flag_for_key(key: VirtualKeyCode) -> Option<u64> {
    match key {
        VirtualKeyCode::LeftShift | VirtualKeyCode::RightShift => Some(CG_FLAG_SHIFT),
        VirtualKeyCode::LeftControl | VirtualKeyCode::RightControl => Some(CG_FLAG_CONTROL),
        VirtualKeyCode::LeftAlt | VirtualKeyCode::RightAlt => Some(CG_FLAG_ALTERNATE),
        VirtualKeyCode::LeftWindows | VirtualKeyCode::RightWindows => Some(CG_FLAG_COMMAND),
        VirtualKeyCode::CapsLock => Some(CG_FLAG_ALPHA_SHIFT),
        _ => None,
    }
}

/// 根据当前按住的鼠标按键集合，决定鼠标移动时的拖拽事件优先级（左 > 右 > 中 > 悬停移动）。
pub fn select_drag_button(pressed_buttons: &HashSet<MouseButtonKind>) -> Option<MouseButtonKind> {
    if pressed_buttons.contains(&MouseButtonKind::Left) {
        Some(MouseButtonKind::Left)
    } else if pressed_buttons.contains(&MouseButtonKind::Right) {
        Some(MouseButtonKind::Right)
    } else if pressed_buttons.contains(&MouseButtonKind::Middle) {
        Some(MouseButtonKind::Middle)
    } else {
        None
    }
}

/// macOS CoreGraphics 输入注入器。
pub struct MacCgInputInjector {
    #[cfg(target_os = "macos")]
    event_source: *mut std::ffi::c_void,
    pressed_keys: HashSet<VirtualKeyCode>,
    pressed_buttons: HashSet<MouseButtonKind>,
    accessibility_granted: bool,
    guidance: Option<String>,
}

#[cfg(target_os = "macos")]
unsafe impl Send for MacCgInputInjector {}

impl MacCgInputInjector {
    /// 创建 CoreGraphics 注入器并检测一次辅助功能权限状态。
    pub fn new() -> Self {
        let perms = probe_mac_permissions();
        #[cfg(target_os = "macos")]
        let event_source = unsafe { CGEventSourceCreate(K_CG_EVENT_SOURCE_STATE_HID_SYSTEM_STATE) };

        Self {
            #[cfg(target_os = "macos")]
            event_source,
            pressed_keys: HashSet::new(),
            pressed_buttons: HashSet::new(),
            accessibility_granted: perms.accessibility_granted,
            guidance: perms.guidance,
        }
    }

    /// 根据当前按住的修饰键集合计算聚合 `CGEventFlags`。
    pub fn current_modifier_flags(&self) -> u64 {
        let mut flags = 0u64;
        for &vk in &self.pressed_keys {
            if let Some(mask) = modifier_flag_for_key(vk) {
                flags |= mask;
            }
        }
        flags
    }

    #[cfg(target_os = "macos")]
    fn current_cursor_location(&self) -> CGPoint {
        unsafe {
            let ev = CGEventCreate(std::ptr::null());
            if ev.is_null() {
                return CGPoint::default();
            }
            let pos = CGEventGetLocation(ev);
            CFRelease(ev.cast());
            pos
        }
    }
}

impl Default for MacCgInputInjector {
    fn default() -> Self {
        Self::new()
    }
}

impl IInputBackendInfo for MacCgInputInjector {
    fn backend_kind(&self) -> InputBackendKind {
        InputBackendKind::MacCoreGraphics
    }

    fn backend_name(&self) -> &str {
        "macOS CoreGraphics"
    }

    fn backend_description(&self) -> String {
        if self.accessibility_granted {
            "macOS CoreGraphics (CGEventPost)：支持拖拽事件切换、像素级 2D 平滑滚轮与独立修饰键"
                .to_string()
        } else {
            self.guidance
                .clone()
                .unwrap_or_else(|| "缺少 macOS 辅助功能权限（Accessibility）。".to_string())
        }
    }

    fn virtual_hid_ready(&self) -> bool {
        self.accessibility_granted
    }

    fn virtual_hid_version(&self) -> Option<&str> {
        self.accessibility_granted.then_some("CoreGraphics")
    }

    fn fallback_reason(&self) -> Option<&str> {
        if self.accessibility_granted {
            None
        } else {
            self.guidance.as_deref()
        }
    }
}

impl IInputInjector for MacCgInputInjector {
    fn move_mouse(&mut self, dx: i32, dy: i32) {
        #[cfg(target_os = "macos")]
        if dx != 0 || dy != 0 {
            let cur = self.current_cursor_location();
            let target = CGPoint {
                x: cur.x + f64::from(dx),
                y: cur.y + f64::from(dy),
            };
            let (ev_type, btn) = match select_drag_button(&self.pressed_buttons) {
                Some(MouseButtonKind::Left) => {
                    (K_CG_EVENT_LEFT_MOUSE_DRAGGED, K_CG_MOUSE_BUTTON_LEFT)
                }
                Some(MouseButtonKind::Right) => {
                    (K_CG_EVENT_RIGHT_MOUSE_DRAGGED, K_CG_MOUSE_BUTTON_RIGHT)
                }
                Some(MouseButtonKind::Middle) => {
                    (K_CG_EVENT_OTHER_MOUSE_DRAGGED, K_CG_MOUSE_BUTTON_CENTER)
                }
                None => (K_CG_EVENT_MOUSE_MOVED, K_CG_MOUSE_BUTTON_LEFT),
            };
            unsafe {
                let ev = CGEventCreateMouseEvent(self.event_source, ev_type, target, btn);
                if !ev.is_null() {
                    CGEventSetIntegerValueField(ev, K_CG_MOUSE_EVENT_DELTA_X, i64::from(dx));
                    CGEventSetIntegerValueField(ev, K_CG_MOUSE_EVENT_DELTA_Y, i64::from(dy));
                    let flags = self.current_modifier_flags();
                    if flags != 0 {
                        CGEventSetFlags(ev, flags);
                    }
                    CGEventPost(K_CG_HID_EVENT_TAP, ev);
                    CFRelease(ev.cast());
                }
            }
        }
        #[cfg(not(target_os = "macos"))]
        let _ = (dx, dy);
    }

    fn mouse_button(&mut self, btn: MouseButtonKind, down: bool) {
        if down {
            self.pressed_buttons.insert(btn);
        } else {
            self.pressed_buttons.remove(&btn);
        }

        #[cfg(target_os = "macos")]
        {
            let pos = self.current_cursor_location();
            let (ev_type, cg_btn) = match (btn, down) {
                (MouseButtonKind::Left, true) => {
                    (K_CG_EVENT_LEFT_MOUSE_DOWN, K_CG_MOUSE_BUTTON_LEFT)
                }
                (MouseButtonKind::Left, false) => {
                    (K_CG_EVENT_LEFT_MOUSE_UP, K_CG_MOUSE_BUTTON_LEFT)
                }
                (MouseButtonKind::Right, true) => {
                    (K_CG_EVENT_RIGHT_MOUSE_DOWN, K_CG_MOUSE_BUTTON_RIGHT)
                }
                (MouseButtonKind::Right, false) => {
                    (K_CG_EVENT_RIGHT_MOUSE_UP, K_CG_MOUSE_BUTTON_RIGHT)
                }
                (MouseButtonKind::Middle, true) => {
                    (K_CG_EVENT_OTHER_MOUSE_DOWN, K_CG_MOUSE_BUTTON_CENTER)
                }
                (MouseButtonKind::Middle, false) => {
                    (K_CG_EVENT_OTHER_MOUSE_UP, K_CG_MOUSE_BUTTON_CENTER)
                }
            };
            unsafe {
                let ev = CGEventCreateMouseEvent(self.event_source, ev_type, pos, cg_btn);
                if !ev.is_null() {
                    let flags = self.current_modifier_flags();
                    if flags != 0 {
                        CGEventSetFlags(ev, flags);
                    }
                    CGEventPost(K_CG_HID_EVENT_TAP, ev);
                    CFRelease(ev.cast());
                }
            }
        }
    }

    fn mouse_wheel(&mut self, vertical_delta: i32, horizontal_delta: i32) {
        #[cfg(target_os = "macos")]
        if vertical_delta != 0 || horizontal_delta != 0 {
            // CoreGraphics: wheel1 正值向上，wheel2 正值向左（故 horizontal_delta 取反以对齐“正值向右”契约）
            let wheel1 = vertical_delta.saturating_mul(SCROLL_PIXELS_PER_DETENT);
            let wheel2 = (-horizontal_delta).saturating_mul(SCROLL_PIXELS_PER_DETENT);
            unsafe {
                let ev = CGEventCreateScrollWheelEvent2(
                    self.event_source,
                    K_CG_SCROLL_EVENT_UNIT_PIXEL,
                    2,
                    wheel1,
                    wheel2,
                    0,
                );
                if !ev.is_null() {
                    let flags = self.current_modifier_flags();
                    if flags != 0 {
                        CGEventSetFlags(ev, flags);
                    }
                    CGEventPost(K_CG_HID_EVENT_TAP, ev);
                    CFRelease(ev.cast());
                }
            }
        }
        #[cfg(not(target_os = "macos"))]
        let _ = (vertical_delta, horizontal_delta);
    }

    fn key(&mut self, key: VirtualKeyCode, down: bool) {
        if down {
            self.pressed_keys.insert(key);
        } else {
            self.pressed_keys.remove(&key);
        }

        #[cfg(target_os = "macos")]
        if let Some(keycode) = virtual_key_to_cg_keycode(key) {
            let flags = self.current_modifier_flags();
            unsafe {
                let ev = CGEventCreateKeyboardEvent(self.event_source, keycode, down);
                if !ev.is_null() {
                    if modifier_flag_for_key(key).is_some() {
                        // 独立修饰键（如 RightControl 唤醒豆包语音）必须发 kCGEventFlagsChanged
                        CGEventSetType(ev, K_CG_EVENT_FLAGS_CHANGED);
                    } else {
                        CGEventSetType(
                            ev,
                            if down {
                                mac_ffi::K_CG_EVENT_KEY_DOWN
                            } else {
                                mac_ffi::K_CG_EVENT_KEY_UP
                            },
                        );
                    }
                    CGEventSetFlags(ev, flags);
                    CGEventPost(K_CG_HID_EVENT_TAP, ev);
                    CFRelease(ev.cast());
                }
            }
        }
    }

    fn system_action(&mut self, action: SystemActionType) {
        // macOS 无等价 Windows 触摸键盘（TabTip），按移植文档约定静默忽略。
        let _ = action;
    }

    fn release_all(&mut self) {
        let keys: Vec<VirtualKeyCode> = self.pressed_keys.drain().collect();
        let btns: Vec<MouseButtonKind> = self.pressed_buttons.drain().collect();
        for key in keys {
            self.key(key, false);
        }
        for btn in btns {
            self.mouse_button(btn, false);
        }
    }

    fn is_foreground_elevated(&self) -> bool {
        // macOS 不存在 Windows UIPI 完整性级别概念（SecurityAgent 属于系统级安全输入隔离）
        false
    }

    fn backend_info(&self) -> Option<&dyn IInputBackendInfo> {
        Some(self)
    }

    fn refresh_backend_if_idle(&mut self) {
        let perms = probe_mac_permissions();
        self.accessibility_granted = perms.accessibility_granted;
        self.guidance = perms.guidance;
    }
}

#[cfg(target_os = "macos")]
impl Drop for MacCgInputInjector {
    fn drop(&mut self) {
        self.release_all();
        if !self.event_source.is_null() {
            unsafe {
                CFRelease(self.event_source.cast());
            }
            self.event_source = std::ptr::null_mut();
        }
    }
}
