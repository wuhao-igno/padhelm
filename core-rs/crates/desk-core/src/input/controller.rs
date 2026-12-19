//! 手柄按键位图、手柄按键名称目录、触控板与完整手柄状态快照。

use std::collections::HashMap;
use std::ops::{BitAnd, BitAndAssign, BitOr, BitOrAssign, Not};
use std::sync::OnceLock;

/// 手柄按键的强类型 32 位位标志。
/// 规范名沿用 SDL 的方位命名（`South`/`East`/`West`/`North`、`LeftShoulder`/`RightShoulder`），
/// 同时提供 `A`/`B`/`X`/`Y`、`L1`/`R1`、`L2_CLICK`/`R2_CLICK` 等别名。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]
pub struct ControllerButton(pub u32);

impl ControllerButton {
    pub const NONE: Self = Self(0);
    pub const SOUTH: Self = Self(1 << 0);
    pub const EAST: Self = Self(1 << 1);
    pub const WEST: Self = Self(1 << 2);
    pub const NORTH: Self = Self(1 << 3);
    pub const LEFT_SHOULDER: Self = Self(1 << 4);
    pub const RIGHT_SHOULDER: Self = Self(1 << 5);
    pub const LEFT_TRIGGER_CLICK: Self = Self(1 << 6);
    pub const RIGHT_TRIGGER_CLICK: Self = Self(1 << 7);
    pub const DPAD_UP: Self = Self(1 << 8);
    pub const DPAD_DOWN: Self = Self(1 << 9);
    pub const DPAD_LEFT: Self = Self(1 << 10);
    pub const DPAD_RIGHT: Self = Self(1 << 11);
    pub const L4: Self = Self(1 << 12);
    pub const L5: Self = Self(1 << 13);
    pub const R4: Self = Self(1 << 14);
    pub const R5: Self = Self(1 << 15);
    pub const VIEW: Self = Self(1 << 16);
    pub const MENU: Self = Self(1 << 17);
    pub const STEAM: Self = Self(1 << 18);
    /// 左触摸板按压（SDL_GAMEPAD_BUTTON_TOUCHPAD = 20）。
    pub const LEFT_TRACKPAD_CLICK: Self = Self(1 << 19);
    /// 右触摸板按压（SDL_GAMEPAD_BUTTON_MISC2 = 21）。
    pub const RIGHT_TRACKPAD_CLICK: Self = Self(1 << 20);

    // 常用别名常量
    pub const A: Self = Self::SOUTH;
    pub const B: Self = Self::EAST;
    pub const X: Self = Self::WEST;
    pub const Y: Self = Self::NORTH;
    pub const L1: Self = Self::LEFT_SHOULDER;
    pub const R1: Self = Self::RIGHT_SHOULDER;
    pub const L2_CLICK: Self = Self::LEFT_TRIGGER_CLICK;
    pub const R2_CLICK: Self = Self::RIGHT_TRIGGER_CLICK;

    /// 判断是否包含指定按键位。
    pub const fn contains(self, other: Self) -> bool {
        (self.0 & other.0) != 0
    }

    /// 是否为空（无任何按键按下）。
    pub const fn is_empty(self) -> bool {
        self.0 == 0
    }
}

impl BitOr for ControllerButton {
    type Output = Self;
    fn bitor(self, rhs: Self) -> Self::Output {
        Self(self.0 | rhs.0)
    }
}

impl BitOrAssign for ControllerButton {
    fn bitor_assign(&mut self, rhs: Self) {
        self.0 |= rhs.0;
    }
}

impl BitAnd for ControllerButton {
    type Output = Self;
    fn bitand(self, rhs: Self) -> Self::Output {
        Self(self.0 & rhs.0)
    }
}

impl BitAndAssign for ControllerButton {
    fn bitand_assign(&mut self, rhs: Self) {
        self.0 &= rhs.0;
    }
}

impl Not for ControllerButton {
    type Output = Self;
    fn not(self) -> Self::Output {
        Self(!self.0)
    }
}

const ALL_BUTTONS: [ControllerButton; 21] = [
    ControllerButton::SOUTH,
    ControllerButton::EAST,
    ControllerButton::WEST,
    ControllerButton::NORTH,
    ControllerButton::LEFT_SHOULDER,
    ControllerButton::RIGHT_SHOULDER,
    ControllerButton::LEFT_TRIGGER_CLICK,
    ControllerButton::RIGHT_TRIGGER_CLICK,
    ControllerButton::DPAD_UP,
    ControllerButton::DPAD_DOWN,
    ControllerButton::DPAD_LEFT,
    ControllerButton::DPAD_RIGHT,
    ControllerButton::L4,
    ControllerButton::L5,
    ControllerButton::R4,
    ControllerButton::R5,
    ControllerButton::VIEW,
    ControllerButton::MENU,
    ControllerButton::STEAM,
    ControllerButton::LEFT_TRACKPAD_CLICK,
    ControllerButton::RIGHT_TRACKPAD_CLICK,
];

const CANONICAL_NAMES: [&str; 21] = [
    "South",
    "East",
    "West",
    "North",
    "LeftShoulder",
    "RightShoulder",
    "LeftTriggerClick",
    "RightTriggerClick",
    "DPadUp",
    "DPadDown",
    "DPadLeft",
    "DPadRight",
    "L4",
    "L5",
    "R4",
    "R5",
    "View",
    "Menu",
    "Steam",
    "LeftTrackpadClick",
    "RightTrackpadClick",
];

fn button_name_map() -> &'static HashMap<String, ControllerButton> {
    static MAP: OnceLock<HashMap<String, ControllerButton>> = OnceLock::new();
    MAP.get_or_init(|| {
        let mut map = HashMap::new();
        for (btn, name) in ALL_BUTTONS.iter().zip(CANONICAL_NAMES.iter()) {
            map.insert(name.to_ascii_lowercase(), *btn);
        }
        map.insert("a".to_string(), ControllerButton::SOUTH);
        map.insert("b".to_string(), ControllerButton::EAST);
        map.insert("x".to_string(), ControllerButton::WEST);
        map.insert("y".to_string(), ControllerButton::NORTH);
        map.insert("l1".to_string(), ControllerButton::LEFT_SHOULDER);
        map.insert("r1".to_string(), ControllerButton::RIGHT_SHOULDER);
        map.insert("l2click".to_string(), ControllerButton::LEFT_TRIGGER_CLICK);
        map.insert("r2click".to_string(), ControllerButton::RIGHT_TRIGGER_CLICK);
        map
    })
}

/// 手柄按键名称目录：提供规范名与别名的解析与友好标签查询。
pub struct ControllerButtonCatalog;

impl ControllerButtonCatalog {
    /// 全部 21 个规范按键（不含 `NONE` 与重复别名）。
    pub fn all() -> &'static [ControllerButton] {
        &ALL_BUTTONS
    }

    /// 全部 21 个规范按键名。
    pub fn canonical_names() -> &'static [&'static str] {
        &CANONICAL_NAMES
    }

    /// 返回单个按键的规范名；组合值或未知值返回 `"None"` / `"Unknown"`。
    pub fn get_canonical_name(button: ControllerButton) -> &'static str {
        for (btn, name) in ALL_BUTTONS.iter().zip(CANONICAL_NAMES.iter()) {
            if *btn == button {
                return name;
            }
        }
        if button == ControllerButton::NONE {
            "None"
        } else {
            "Unknown"
        }
    }

    /// UI 上更亲切的短标签（R1、L1、A、B、X、Y、L2Click…）。
    pub fn get_friendly_name(button: ControllerButton) -> &'static str {
        match button {
            ControllerButton::SOUTH => "A",
            ControllerButton::EAST => "B",
            ControllerButton::WEST => "X",
            ControllerButton::NORTH => "Y",
            ControllerButton::LEFT_SHOULDER => "L1",
            ControllerButton::RIGHT_SHOULDER => "R1",
            ControllerButton::LEFT_TRIGGER_CLICK => "L2Click",
            ControllerButton::RIGHT_TRIGGER_CLICK => "R2Click",
            ControllerButton::LEFT_TRACKPAD_CLICK => "左板按压",
            ControllerButton::RIGHT_TRACKPAD_CLICK => "右板按压",
            _ => Self::get_canonical_name(button),
        }
    }

    /// 按规范名或别名解析单个按键（忽略大小写与首尾空白）。
    pub fn try_parse_name(name: &str) -> Option<ControllerButton> {
        let trimmed = name.trim();
        if trimmed.is_empty() {
            return None;
        }
        button_name_map().get(&trimmed.to_ascii_lowercase()).copied()
    }

    /// 校验按键名是否合法。
    pub fn is_valid_name(name: &str) -> bool {
        Self::try_parse_name(name).is_some()
    }
}

/// 一个触控板采样点的不可变快照。坐标为 SDL 的归一化 `0..1`（原点在左上角）。
#[derive(Debug, Clone, Copy, PartialEq, Default)]
pub struct TouchpadState {
    pub down: bool,
    pub x: f64,
    pub y: f64,
    pub pressure: f64,
}

impl TouchpadState {
    /// 未触摸/抬起状态。
    pub const UP: Self = Self {
        down: false,
        x: 0.0,
        y: 0.0,
        pressure: 0.0,
    };

    /// 两块板共用轻按和回弹阈值。实体按压与压力合并为同一次按键。
    pub fn light_pressed(self, physical: bool, was_pressed: bool) -> bool {
        const PRESS: f64 = 0.08;
        const RELEASE: f64 = 0.035;
        physical || (self.down && self.pressure.is_finite()
            && self.pressure >= if was_pressed { RELEASE } else { PRESS })
    }

    /// 构造一个触摸采样点。
    pub const fn new(down: bool, x: f64, y: f64, pressure: f64) -> Self {
        Self {
            down,
            x,
            y,
            pressure,
        }
    }
}

/// 单次轮询得到的不可变手柄快照。断开连接时 `connected` 为 `false`。
#[derive(Debug, Clone, PartialEq, Default)]
pub struct ControllerState {
    pub connected: bool,
    pub device_name: String,
    pub buttons: ControllerButton,
    pub left_touchpad: TouchpadState,
    pub right_touchpad: TouchpadState,
    /// 左扳机模拟量（0..1）。
    pub left_trigger: f64,
    /// 右扳机模拟量（0..1）。
    pub right_trigger: f64,
    /// 右摇杆 X 轴（-1..1，向右为正）。
    pub right_stick_x: f64,
    /// 右摇杆 Y 轴（-1..1，向下为正）。
    pub right_stick_y: f64,
    /// 原始 SDL_GamepadButton（0..25）按位掩码。
    pub raw_sdl_button_mask: u32,
}

impl ControllerState {
    /// SDL3 `SDL_GamepadButton` 枚举的按钮总数（0..25）。
    pub const RAW_SDL_BUTTON_COUNT: usize = 26;

    /// 未连接状态快照。
    pub fn disconnected() -> Self {
        Self::default()
    }

    /// 构造已连接的基础状态（模拟量默认 0）。
    pub fn connected(
        device_name: impl Into<String>,
        buttons: ControllerButton,
        left_touchpad: TouchpadState,
        right_touchpad: TouchpadState,
    ) -> Self {
        Self {
            connected: true,
            device_name: device_name.into(),
            buttons,
            left_touchpad,
            right_touchpad,
            ..Self::default()
        }
    }

    /// 判断某个按键当前是否按下。
    pub const fn is_pressed(&self, button: ControllerButton) -> bool {
        self.buttons.contains(button)
    }
}
