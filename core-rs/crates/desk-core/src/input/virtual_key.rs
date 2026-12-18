//! 虚拟键码枚举与键名目录（与 Win32 VK_* 数值及 C# KeyNameCatalog 完全一致）。

use std::collections::{HashMap, HashSet};
use std::sync::OnceLock;

/// 桌面注入使用的 Windows 虚拟键码（数值与 Win32 的 `VK_*` 一致）。
/// 配置与 UI 里统一使用 [`KeyNameCatalog`] 中的规范键名，而不是数字。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, PartialOrd, Ord)]
#[repr(u16)]
pub enum VirtualKeyCode {
    Backspace = 0x08,
    Tab = 0x09,
    Return = 0x0D,
    Pause = 0x13,
    CapsLock = 0x14,
    Escape = 0x1B,
    Space = 0x20,
    PageUp = 0x21,
    PageDown = 0x22,
    End = 0x23,
    Home = 0x24,
    Left = 0x25,
    Up = 0x26,
    Right = 0x27,
    Down = 0x28,
    PrintScreen = 0x2C,
    Insert = 0x2D,
    Delete = 0x2E,

    Number0 = 0x30,
    Number1 = 0x31,
    Number2 = 0x32,
    Number3 = 0x33,
    Number4 = 0x34,
    Number5 = 0x35,
    Number6 = 0x36,
    Number7 = 0x37,
    Number8 = 0x38,
    Number9 = 0x39,

    A = 0x41,
    B = 0x42,
    C = 0x43,
    D = 0x44,
    E = 0x45,
    F = 0x46,
    G = 0x47,
    H = 0x48,
    I = 0x49,
    J = 0x4A,
    K = 0x4B,
    L = 0x4C,
    M = 0x4D,
    N = 0x4E,
    O = 0x4F,
    P = 0x50,
    Q = 0x51,
    R = 0x52,
    S = 0x53,
    T = 0x54,
    U = 0x55,
    V = 0x56,
    W = 0x57,
    X = 0x58,
    Y = 0x59,
    Z = 0x5A,

    LeftWindows = 0x5B,
    RightWindows = 0x5C,
    Apps = 0x5D,

    Numpad0 = 0x60,
    Numpad1 = 0x61,
    Numpad2 = 0x62,
    Numpad3 = 0x63,
    Numpad4 = 0x64,
    Numpad5 = 0x65,
    Numpad6 = 0x66,
    Numpad7 = 0x67,
    Numpad8 = 0x68,
    Numpad9 = 0x69,
    NumpadMultiply = 0x6A,
    NumpadAdd = 0x6B,
    NumpadSeparator = 0x6C,
    NumpadSubtract = 0x6D,
    NumpadDecimal = 0x6E,
    NumpadDivide = 0x6F,

    F1 = 0x70,
    F2 = 0x71,
    F3 = 0x72,
    F4 = 0x73,
    F5 = 0x74,
    F6 = 0x75,
    F7 = 0x76,
    F8 = 0x77,
    F9 = 0x78,
    F10 = 0x79,
    F11 = 0x7A,
    F12 = 0x7B,
    F13 = 0x7C,
    F14 = 0x7D,
    F15 = 0x7E,
    F16 = 0x7F,
    F17 = 0x80,
    F18 = 0x81,
    F19 = 0x82,
    F20 = 0x83,
    F21 = 0x84,
    F22 = 0x85,
    F23 = 0x86,
    F24 = 0x87,
    NumLock = 0x90,
    ScrollLock = 0x91,

    LeftShift = 0xA0,
    RightShift = 0xA1,
    LeftControl = 0xA2,
    RightControl = 0xA3,
    LeftAlt = 0xA4,
    RightAlt = 0xA5,

    BrowserBack = 0xA6,
    BrowserForward = 0xA7,
    BrowserRefresh = 0xA8,
    BrowserStop = 0xA9,
    BrowserSearch = 0xAA,
    BrowserFavorites = 0xAB,
    BrowserHome = 0xAC,

    VolumeMute = 0xAD,
    VolumeDown = 0xAE,
    VolumeUp = 0xAF,
    MediaNextTrack = 0xB0,
    MediaPrevTrack = 0xB1,
    MediaStop = 0xB2,
    MediaPlayPause = 0xB3,

    Semicolon = 0xBA,
    Equals = 0xBB,
    Comma = 0xBC,
    Minus = 0xBD,
    Period = 0xBE,
    Slash = 0xBF,
    Backquote = 0xC0,
    LeftBracket = 0xDB,
    Backslash = 0xDC,
    RightBracket = 0xDD,
    Quote = 0xDE,
}

impl VirtualKeyCode {
    /// 全部受支持的 130 个虚拟键码。
    pub const ALL: &'static [VirtualKeyCode] = &[
        Self::A, Self::B, Self::C, Self::D, Self::E, Self::F, Self::G, Self::H, Self::I, Self::J,
        Self::K, Self::L, Self::M, Self::N, Self::O, Self::P, Self::Q, Self::R, Self::S, Self::T,
        Self::U, Self::V, Self::W, Self::X, Self::Y, Self::Z,
        Self::Number0, Self::Number1, Self::Number2, Self::Number3, Self::Number4,
        Self::Number5, Self::Number6, Self::Number7, Self::Number8, Self::Number9,
        Self::F1, Self::F2, Self::F3, Self::F4, Self::F5, Self::F6, Self::F7, Self::F8,
        Self::F9, Self::F10, Self::F11, Self::F12, Self::F13, Self::F14, Self::F15, Self::F16,
        Self::F17, Self::F18, Self::F19, Self::F20, Self::F21, Self::F22, Self::F23, Self::F24,
        Self::Backspace, Self::Tab, Self::Return, Self::Pause, Self::CapsLock, Self::Escape,
        Self::Space, Self::PageUp, Self::PageDown, Self::End, Self::Home,
        Self::Left, Self::Up, Self::Right, Self::Down,
        Self::PrintScreen, Self::Insert, Self::Delete,
        Self::LeftWindows, Self::RightWindows, Self::Apps,
        Self::Numpad0, Self::Numpad1, Self::Numpad2, Self::Numpad3, Self::Numpad4,
        Self::Numpad5, Self::Numpad6, Self::Numpad7, Self::Numpad8, Self::Numpad9,
        Self::NumpadMultiply, Self::NumpadAdd, Self::NumpadSeparator,
        Self::NumpadSubtract, Self::NumpadDecimal, Self::NumpadDivide,
        Self::NumLock, Self::ScrollLock,
        Self::LeftShift, Self::RightShift, Self::LeftControl, Self::RightControl,
        Self::LeftAlt, Self::RightAlt,
        Self::BrowserBack, Self::BrowserForward, Self::BrowserRefresh, Self::BrowserStop,
        Self::BrowserSearch, Self::BrowserFavorites, Self::BrowserHome,
        Self::VolumeMute, Self::VolumeDown, Self::VolumeUp,
        Self::MediaNextTrack, Self::MediaPrevTrack, Self::MediaStop, Self::MediaPlayPause,
        Self::Semicolon, Self::Equals, Self::Comma, Self::Minus, Self::Period,
        Self::Slash, Self::Backquote, Self::LeftBracket, Self::Backslash, Self::RightBracket, Self::Quote,
    ];

    /// 返回对应的 Win32 虚拟键码数值。
    pub const fn as_u16(self) -> u16 {
        self as u16
    }
}

struct CatalogData {
    by_name: HashMap<String, VirtualKeyCode>,
    by_key: HashMap<VirtualKeyCode, &'static str>,
    canonical_names: Vec<&'static str>,
    extended_keys: HashSet<VirtualKeyCode>,
}

fn catalog() -> &'static CatalogData {
    static CATALOG: OnceLock<CatalogData> = OnceLock::new();
    CATALOG.get_or_init(|| {
        let mut by_name = HashMap::new();
        let mut by_key = HashMap::new();
        let mut canonical_names = Vec::new();

        let mut add = |key: VirtualKeyCode, canonical: &'static str, aliases: &[&'static str]| {
            by_key.insert(key, canonical);
            canonical_names.push(canonical);
            by_name.insert(canonical.to_ascii_lowercase(), key);
            for alias in aliases {
                by_name.insert(alias.to_ascii_lowercase(), key);
            }
        };

        // 字母 A~Z
        let letters: [(VirtualKeyCode, &'static str); 26] = [
            (VirtualKeyCode::A, "A"), (VirtualKeyCode::B, "B"), (VirtualKeyCode::C, "C"),
            (VirtualKeyCode::D, "D"), (VirtualKeyCode::E, "E"), (VirtualKeyCode::F, "F"),
            (VirtualKeyCode::G, "G"), (VirtualKeyCode::H, "H"), (VirtualKeyCode::I, "I"),
            (VirtualKeyCode::J, "J"), (VirtualKeyCode::K, "K"), (VirtualKeyCode::L, "L"),
            (VirtualKeyCode::M, "M"), (VirtualKeyCode::N, "N"), (VirtualKeyCode::O, "O"),
            (VirtualKeyCode::P, "P"), (VirtualKeyCode::Q, "Q"), (VirtualKeyCode::R, "R"),
            (VirtualKeyCode::S, "S"), (VirtualKeyCode::T, "T"), (VirtualKeyCode::U, "U"),
            (VirtualKeyCode::V, "V"), (VirtualKeyCode::W, "W"), (VirtualKeyCode::X, "X"),
            (VirtualKeyCode::Y, "Y"), (VirtualKeyCode::Z, "Z"),
        ];
        for (k, name) in letters {
            add(k, name, &[]);
        }

        // 数字 0~9
        let digits: [(VirtualKeyCode, &'static str); 10] = [
            (VirtualKeyCode::Number0, "0"), (VirtualKeyCode::Number1, "1"),
            (VirtualKeyCode::Number2, "2"), (VirtualKeyCode::Number3, "3"),
            (VirtualKeyCode::Number4, "4"), (VirtualKeyCode::Number5, "5"),
            (VirtualKeyCode::Number6, "6"), (VirtualKeyCode::Number7, "7"),
            (VirtualKeyCode::Number8, "8"), (VirtualKeyCode::Number9, "9"),
        ];
        for (k, name) in digits {
            add(k, name, &[]);
        }

        // F1~F24
        let fkeys: [(VirtualKeyCode, &'static str); 24] = [
            (VirtualKeyCode::F1, "F1"), (VirtualKeyCode::F2, "F2"), (VirtualKeyCode::F3, "F3"),
            (VirtualKeyCode::F4, "F4"), (VirtualKeyCode::F5, "F5"), (VirtualKeyCode::F6, "F6"),
            (VirtualKeyCode::F7, "F7"), (VirtualKeyCode::F8, "F8"), (VirtualKeyCode::F9, "F9"),
            (VirtualKeyCode::F10, "F10"), (VirtualKeyCode::F11, "F11"), (VirtualKeyCode::F12, "F12"),
            (VirtualKeyCode::F13, "F13"), (VirtualKeyCode::F14, "F14"), (VirtualKeyCode::F15, "F15"),
            (VirtualKeyCode::F16, "F16"), (VirtualKeyCode::F17, "F17"), (VirtualKeyCode::F18, "F18"),
            (VirtualKeyCode::F19, "F19"), (VirtualKeyCode::F20, "F20"), (VirtualKeyCode::F21, "F21"),
            (VirtualKeyCode::F22, "F22"), (VirtualKeyCode::F23, "F23"), (VirtualKeyCode::F24, "F24"),
        ];
        for (k, name) in fkeys {
            add(k, name, &[]);
        }

        add(VirtualKeyCode::Backspace, "Backspace", &["Back", "BkSp"]);
        add(VirtualKeyCode::Tab, "Tab", &[]);
        add(VirtualKeyCode::Return, "Return", &["Enter"]);
        add(VirtualKeyCode::Pause, "Pause", &[]);
        add(VirtualKeyCode::CapsLock, "CapsLock", &["Caps"]);
        add(VirtualKeyCode::Escape, "Escape", &["Esc"]);
        add(VirtualKeyCode::Space, "Space", &["Spacebar"]);
        add(VirtualKeyCode::PageUp, "PageUp", &["PgUp", "Prior"]);
        add(VirtualKeyCode::PageDown, "PageDown", &["PgDn", "Next"]);
        add(VirtualKeyCode::End, "End", &[]);
        add(VirtualKeyCode::Home, "Home", &[]);
        add(VirtualKeyCode::Left, "Left", &["ArrowLeft", "LeftArrow"]);
        add(VirtualKeyCode::Up, "Up", &["ArrowUp", "UpArrow"]);
        add(VirtualKeyCode::Right, "Right", &["ArrowRight", "RightArrow"]);
        add(VirtualKeyCode::Down, "Down", &["ArrowDown", "DownArrow"]);
        add(VirtualKeyCode::PrintScreen, "PrintScreen", &["Print", "PrtSc"]);
        add(VirtualKeyCode::Insert, "Insert", &["Ins"]);
        add(VirtualKeyCode::Delete, "Delete", &["Del"]);

        add(
            VirtualKeyCode::LeftWindows,
            "LeftWindows",
            &["LWin", "LeftWin", "Win", "LeftCommand", "LCommand", "LCmd", "Command", "Cmd"],
        );
        add(
            VirtualKeyCode::RightWindows,
            "RightWindows",
            &["RWin", "RightWin", "RightCommand", "RCommand", "RCmd"],
        );
        add(VirtualKeyCode::Apps, "Apps", &["AppsKey", "Application"]);

        let numpads: [(VirtualKeyCode, &'static str, &'static str); 10] = [
            (VirtualKeyCode::Numpad0, "Numpad0", "Num0"),
            (VirtualKeyCode::Numpad1, "Numpad1", "Num1"),
            (VirtualKeyCode::Numpad2, "Numpad2", "Num2"),
            (VirtualKeyCode::Numpad3, "Numpad3", "Num3"),
            (VirtualKeyCode::Numpad4, "Numpad4", "Num4"),
            (VirtualKeyCode::Numpad5, "Numpad5", "Num5"),
            (VirtualKeyCode::Numpad6, "Numpad6", "Num6"),
            (VirtualKeyCode::Numpad7, "Numpad7", "Num7"),
            (VirtualKeyCode::Numpad8, "Numpad8", "Num8"),
            (VirtualKeyCode::Numpad9, "Numpad9", "Num9"),
        ];
        for (k, name, alias) in numpads {
            add(k, name, &[alias]);
        }

        add(VirtualKeyCode::NumpadMultiply, "NumpadMultiply", &["NumMultiply"]);
        add(VirtualKeyCode::NumpadAdd, "NumpadAdd", &["NumPlus"]);
        add(VirtualKeyCode::NumpadSeparator, "NumpadSeparator", &[]);
        add(VirtualKeyCode::NumpadSubtract, "NumpadSubtract", &["NumMinus"]);
        add(VirtualKeyCode::NumpadDecimal, "NumpadDecimal", &["NumDecimal"]);
        add(VirtualKeyCode::NumpadDivide, "NumpadDivide", &["NumDivide"]);
        add(VirtualKeyCode::NumLock, "NumLock", &[]);
        add(VirtualKeyCode::ScrollLock, "ScrollLock", &["Scroll"]);

        add(VirtualKeyCode::LeftShift, "LeftShift", &["LShift"]);
        add(VirtualKeyCode::RightShift, "RightShift", &["RShift"]);
        add(VirtualKeyCode::LeftControl, "LeftControl", &["LCtrl", "LControl", "Ctrl"]);
        add(VirtualKeyCode::RightControl, "RightControl", &["RControl", "RCtrl"]);
        add(
            VirtualKeyCode::LeftAlt,
            "LeftAlt",
            &["LAlt", "Alt", "LeftOption", "LOption", "LOpt", "Option", "Opt"],
        );
        add(
            VirtualKeyCode::RightAlt,
            "RightAlt",
            &["RAlt", "RightOption", "ROption", "ROpt"],
        );

        add(VirtualKeyCode::BrowserBack, "BrowserBack", &["BackWeb"]);
        add(VirtualKeyCode::BrowserForward, "BrowserForward", &["ForwardWeb"]);
        add(VirtualKeyCode::BrowserRefresh, "BrowserRefresh", &["Refresh"]);
        add(VirtualKeyCode::BrowserStop, "BrowserStop", &["StopWeb"]);
        add(VirtualKeyCode::BrowserSearch, "BrowserSearch", &["SearchWeb"]);
        add(VirtualKeyCode::BrowserFavorites, "BrowserFavorites", &["Favorites"]);
        add(VirtualKeyCode::BrowserHome, "BrowserHome", &["HomeWeb"]);

        add(VirtualKeyCode::VolumeMute, "VolumeMute", &["VolMute", "Mute"]);
        add(VirtualKeyCode::VolumeDown, "VolumeDown", &["VolDown"]);
        add(VirtualKeyCode::VolumeUp, "VolumeUp", &["VolUp"]);
        add(VirtualKeyCode::MediaNextTrack, "MediaNextTrack", &["MediaNext", "NextTrack"]);
        add(
            VirtualKeyCode::MediaPrevTrack,
            "MediaPrevTrack",
            &["MediaPrev", "PrevTrack", "MediaPreviousTrack"],
        );
        add(VirtualKeyCode::MediaStop, "MediaStop", &["StopMedia"]);
        add(VirtualKeyCode::MediaPlayPause, "MediaPlayPause", &["PlayPause"]);

        add(VirtualKeyCode::Semicolon, "Semicolon", &[";"]);
        add(VirtualKeyCode::Equals, "Equals", &["="]);
        add(VirtualKeyCode::Comma, "Comma", &[","]);
        add(VirtualKeyCode::Minus, "Minus", &["-"]);
        add(VirtualKeyCode::Period, "Period", &["."]);
        add(VirtualKeyCode::Slash, "Slash", &["/"]);
        add(VirtualKeyCode::Backquote, "Backquote", &["`"]);
        add(VirtualKeyCode::LeftBracket, "LeftBracket", &["["]);
        add(VirtualKeyCode::Backslash, "Backslash", &["\\"]);
        add(VirtualKeyCode::RightBracket, "RightBracket", &["]"]);
        add(VirtualKeyCode::Quote, "Quote", &["'"]);

        let extended_keys = HashSet::from([
            VirtualKeyCode::PageUp,
            VirtualKeyCode::PageDown,
            VirtualKeyCode::End,
            VirtualKeyCode::Home,
            VirtualKeyCode::Left,
            VirtualKeyCode::Up,
            VirtualKeyCode::Right,
            VirtualKeyCode::Down,
            VirtualKeyCode::PrintScreen,
            VirtualKeyCode::Insert,
            VirtualKeyCode::Delete,
            VirtualKeyCode::LeftWindows,
            VirtualKeyCode::RightWindows,
            VirtualKeyCode::Apps,
            VirtualKeyCode::NumpadDivide,
            VirtualKeyCode::NumLock,
            VirtualKeyCode::RightControl,
            VirtualKeyCode::RightAlt,
            VirtualKeyCode::BrowserBack,
            VirtualKeyCode::BrowserForward,
            VirtualKeyCode::BrowserRefresh,
            VirtualKeyCode::BrowserStop,
            VirtualKeyCode::BrowserSearch,
            VirtualKeyCode::BrowserFavorites,
            VirtualKeyCode::BrowserHome,
            VirtualKeyCode::VolumeMute,
            VirtualKeyCode::VolumeDown,
            VirtualKeyCode::VolumeUp,
            VirtualKeyCode::MediaNextTrack,
            VirtualKeyCode::MediaPrevTrack,
            VirtualKeyCode::MediaStop,
            VirtualKeyCode::MediaPlayPause,
        ]);

        CatalogData {
            by_name,
            by_key,
            canonical_names,
            extended_keys,
        }
    })
}

/// 键名目录：配置、UI 与 Agent CLI 共用的合法键名和别名（大小写不敏感）。
pub struct KeyNameCatalog;

impl KeyNameCatalog {
    /// 全部规范键名。
    pub fn canonical_names() -> &'static [&'static str] {
        &catalog().canonical_names
    }

    /// 该键是否属于需要 `KEYEVENTF_EXTENDEDKEY` 的扩展键。
    pub fn is_extended_key(key: VirtualKeyCode) -> bool {
        catalog().extended_keys.contains(&key)
    }

    /// 按规范名或别名查找键码，忽略大小写与首尾空白。
    pub fn try_get_key(name: &str) -> Option<VirtualKeyCode> {
        let trimmed = name.trim();
        if trimmed.is_empty() {
            return None;
        }
        catalog().by_name.get(&trimmed.to_ascii_lowercase()).copied()
    }

    /// 取指定键码的规范名。
    pub fn get_canonical_name(key: VirtualKeyCode) -> &'static str {
        catalog()
            .by_key
            .get(&key)
            .copied()
            .expect("VirtualKeyCode 枚举均已在 KeyNameCatalog 注册")
    }

    /// 校验键名是否合法。
    pub fn is_valid_key_name(name: &str) -> bool {
        Self::try_get_key(name).is_some()
    }

    /// 把别名规范化为统一键名；非法输入返回 `None`。
    pub fn try_normalize(name: &str) -> Option<&'static str> {
        Self::try_get_key(name).map(Self::get_canonical_name)
    }
}
