//! SDL3 Valve 物理手柄白名单与轴量归一化，显式排除 `0x11FF` 与 `"Steam Virtual Gamepad"`。

/// Valve USB VID。
pub const VALVE_VENDOR_ID: u16 = 0x28DE;

/// Steam 虚拟手柄（Steam Virtual Gamepad）的 PID，必须显式排除。
pub const STEAM_VIRTUAL_GAMEPAD_PRODUCT_ID: u16 = 0x11FF;

/// Steam Deck 内置 Neptune 物理手柄的 PID（USB VID `0x28DE`）。
pub const STEAM_DECK_PRODUCT_ID: u16 = 0x1205;

/// 物理 Valve Steam Controller 的 PID 白名单：
/// - `0x1102` / `0x1142`：2015 初代 Steam Controller（有线 / 无线接收器）
/// - `0x1302` / `0x1303` / `0x1304` / `0x1305`：2026 Triton（USB / BLE / Puck / Steam Machine）
pub const PHYSICAL_STEAM_CONTROLLER_PRODUCT_IDS: [u16; 6] = [
    0x1102, 0x1142, 0x1302, 0x1303, 0x1304, 0x1305,
];

/// 判断一个手柄身份是否是 Steam Deck 内置物理手柄（Neptune `28DE:1205`）。
pub fn is_physical_steam_deck(vendor_id: u16, product_id: u16) -> bool {
    vendor_id == VALVE_VENDOR_ID && product_id == STEAM_DECK_PRODUCT_ID
}

/// 判断一个手柄身份是否是应该由 DeskMouse 接管的物理 Steam Controller。
/// 显式排除 `0x11FF` 与名称包含 `"Steam Virtual Gamepad"`（忽略大小写）的虚拟手柄。
pub fn is_physical_steam_controller(vendor_id: u16, product_id: u16, name: Option<&str>) -> bool {
    if product_id == STEAM_VIRTUAL_GAMEPAD_PRODUCT_ID {
        return false;
    }

    if let Some(n) = name {
        if n.to_ascii_lowercase().contains("steam virtual gamepad") {
            return false;
        }
    }

    if vendor_id != VALVE_VENDOR_ID {
        return false;
    }

    PHYSICAL_STEAM_CONTROLLER_PRODUCT_IDS.contains(&product_id)
}

/// 把 SDL 扳机轴原始值（`0..32767`）归一化到 `0.0..=1.0`。
pub fn normalize_trigger(raw: i16) -> f64 {
    ((raw as f64) / 32767.0).clamp(0.0, 1.0)
}

/// 把 SDL 摇杆轴原始值（`-32768..32767`）归一化到 `-1.0..=1.0`。
pub fn normalize_stick(raw: i16) -> f64 {
    ((raw as f64) / 32767.0).clamp(-1.0, 1.0)
}
