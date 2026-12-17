//! DeskMouse.VhfHid 驱动公开协议常数、IOCTL 码、版本握手与 HID 报告帧打包器。
//! 与 `native/DeskMouse.VhfHid/DeskMouseVhfHid.h` 保持字节级完全一致。

use crate::input::MouseButtonKind;

/// 驱动设备接口 GUID 结构体表示。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub struct VhfGuid {
    pub data1: u32,
    pub data2: u16,
    pub data3: u16,
    pub data4: [u8; 8],
}

impl VhfGuid {
    /// 转换为 Windows 小端标准 16 字节序列。
    pub const fn to_le_bytes(self) -> [u8; 16] {
        let d1 = self.data1.to_le_bytes();
        let d2 = self.data2.to_le_bytes();
        let d3 = self.data3.to_le_bytes();
        [
            d1[0], d1[1], d1[2], d1[3],
            d2[0], d2[1],
            d3[0], d3[1],
            self.data4[0], self.data4[1], self.data4[2], self.data4[3],
            self.data4[4], self.data4[5], self.data4[6], self.data4[7],
        ]
    }
}

/// 设备接口 GUID 字符串 `{7A4D8B92-3E1F-4C6A-9D52-8B1E4F7C2A10}`。
pub const DEVICE_INTERFACE_GUID_STR: &str = "7a4d8b92-3e1f-4c6a-9d52-8b1e4f7c2a10";

/// 设备接口 GUID（SetupAPI 按此 GUID 枚举控制句柄）。
pub const DEVICE_INTERFACE_GUID: VhfGuid = VhfGuid {
    data1: 0x7a4d_8b92,
    data2: 0x3e1f,
    data3: 0x4c6a,
    data4: [0x9d, 0x52, 0x8b, 0x1e, 0x4f, 0x7c, 0x2a, 0x10],
};

/// Root-enumerated 虚拟设备的硬件 ID。
pub const HARDWARE_ID: &str = r"ROOT\DESKMOUSE_VHF_HID";
/// 严格 SDDL（仅 SYSTEM 与 Administrators 可打开控制接口）。
pub const REQUIRED_SDDL: &str = "D:P(A;;GA;;;SY)(A;;GA;;;BA)";

/// 协议版本号。
pub const PROTOCOL_VERSION: u32 = 1;
/// 版本握手结构体字节数。
pub const VERSION_INFO_SIZE: usize = 16;

/// TLC 1 键盘报告 ID。
pub const REPORT_ID_KEYBOARD: u8 = 0x01;
/// TLC 2 鼠标报告 ID。
pub const REPORT_ID_MOUSE: u8 = 0x02;

/// 键盘报告固定字节数（1 字节 Report ID + 1 字节修饰位 + 1 字节保留 + 6 字节键码）。
pub const KEYBOARD_REPORT_SIZE: usize = 9;
/// 鼠标报告固定字节数（1 字节 Report ID + 1 字节按键 + 2 字节 X + 2 字节 Y + 1 字节 VWheel + 1 字节 HWheel）。
pub const MOUSE_REPORT_SIZE: usize = 8;

/// 最多同时按住的普通键数量（6KRO）。
pub const MAX_KEYBOARD_KEYS: usize = 6;
/// 相对鼠标单帧位移上限。
pub const MAX_MOUSE_DELTA: i32 = 32767;
/// 滚轮单帧刻度上限。
pub const MAX_WHEEL_DELTA: i32 = 127;

/// `IOCTL_DESKMOUSE_VHF_GET_VERSION = CTL_CODE(FILE_DEVICE_UNKNOWN, 0x801, METHOD_BUFFERED, FILE_READ_ACCESS)`
pub const IOCTL_GET_VERSION: u32 = 0x0022_6004;
/// `IOCTL_DESKMOUSE_VHF_SUBMIT_KEYBOARD = CTL_CODE(FILE_DEVICE_UNKNOWN, 0x802, METHOD_BUFFERED, FILE_WRITE_ACCESS)`
pub const IOCTL_SUBMIT_KEYBOARD: u32 = 0x0022_A008;
/// `IOCTL_DESKMOUSE_VHF_SUBMIT_MOUSE = CTL_CODE(FILE_DEVICE_UNKNOWN, 0x803, METHOD_BUFFERED, FILE_WRITE_ACCESS)`
pub const IOCTL_SUBMIT_MOUSE: u32 = 0x0022_A00C;
/// `IOCTL_DESKMOUSE_VHF_RELEASE_ALL = CTL_CODE(FILE_DEVICE_UNKNOWN, 0x804, METHOD_BUFFERED, FILE_WRITE_ACCESS)`
pub const IOCTL_RELEASE_ALL: u32 = 0x0022_A010;

/// DeskMouse VHF 驱动版本握手响应（与 `DESKMOUSE_VHF_VERSION_INFO` 字节级一致，共 16 字节）。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub struct VhfVersionInfo {
    pub struct_size: u32,
    pub protocol_version: u32,
    pub driver_major: u16,
    pub driver_minor: u16,
    pub driver_patch: u16,
    pub reserved: u16,
}

impl VhfVersionInfo {
    /// 格式化的驱动版本号（例如 `"1.3.0"`）。
    pub fn version_text(&self) -> String {
        format!("{}.{}.{}", self.driver_major, self.driver_minor, self.driver_patch)
    }

    /// 从 16 字节小端缓冲区解析版本响应。
    pub fn try_parse(buffer: &[u8]) -> Option<Self> {
        if buffer.len() < VERSION_INFO_SIZE {
            return None;
        }

        let info = Self {
            struct_size: u32::from_le_bytes(buffer[0..4].try_into().ok()?),
            protocol_version: u32::from_le_bytes(buffer[4..8].try_into().ok()?),
            driver_major: u16::from_le_bytes(buffer[8..10].try_into().ok()?),
            driver_minor: u16::from_le_bytes(buffer[10..12].try_into().ok()?),
            driver_patch: u16::from_le_bytes(buffer[12..14].try_into().ok()?),
            reserved: u16::from_le_bytes(buffer[14..16].try_into().ok()?),
        };

        if (info.struct_size as usize) < VERSION_INFO_SIZE {
            return None;
        }

        Some(info)
    }

    /// 序列化为 16 字节小端缓冲区。
    pub const fn to_le_bytes(self) -> [u8; VERSION_INFO_SIZE] {
        let s = self.struct_size.to_le_bytes();
        let p = self.protocol_version.to_le_bytes();
        let maj = self.driver_major.to_le_bytes();
        let min = self.driver_minor.to_le_bytes();
        let pat = self.driver_patch.to_le_bytes();
        let res = self.reserved.to_le_bytes();
        [
            s[0], s[1], s[2], s[3],
            p[0], p[1], p[2], p[3],
            maj[0], maj[1],
            min[0], min[1],
            pat[0], pat[1],
            res[0], res[1],
        ]
    }
}

/// VHF 报告帧与掩码打包辅助。
pub struct VhfProtocol;

impl VhfProtocol {
    /// 把 [`MouseButtonKind`] 转换为 TLC 2 的按键位掩码。
    pub const fn get_mouse_button_mask(button: MouseButtonKind) -> u8 {
        match button {
            MouseButtonKind::Left => 0x01,
            MouseButtonKind::Right => 0x02,
            MouseButtonKind::Middle => 0x04,
        }
    }

    /// 构造 9 字节 Boot 键盘输入报告（`ReportId = 0x01`，最多 6 键）。
    pub fn build_keyboard_report(modifiers: u8, key_codes: &[u8]) -> [u8; KEYBOARD_REPORT_SIZE] {
        let mut report = [0u8; KEYBOARD_REPORT_SIZE];
        report[0] = REPORT_ID_KEYBOARD;
        report[1] = modifiers;
        report[2] = 0x00;

        let count = key_codes.len().min(MAX_KEYBOARD_KEYS);
        report[3..3 + count].copy_from_slice(&key_codes[..count]);
        report
    }

    /// 构造 8 字节相对鼠标 + 2D 滚轮输入报告（`ReportId = 0x02`）。
    /// X/Y 钳位到 `[-32767, 32767]` 小端 `i16`；滚轮钳位到 `[-127, 127]` `i8`。
    pub fn build_mouse_report(
        buttons: u8,
        delta_x: i32,
        delta_y: i32,
        vertical_wheel: i32,
        horizontal_wheel: i32,
    ) -> [u8; MOUSE_REPORT_SIZE] {
        let clamped_x = delta_x.clamp(-MAX_MOUSE_DELTA, MAX_MOUSE_DELTA) as i16;
        let clamped_y = delta_y.clamp(-MAX_MOUSE_DELTA, MAX_MOUSE_DELTA) as i16;
        let clamped_v = vertical_wheel.clamp(-MAX_WHEEL_DELTA, MAX_WHEEL_DELTA) as i8;
        let clamped_h = horizontal_wheel.clamp(-MAX_WHEEL_DELTA, MAX_WHEEL_DELTA) as i8;

        let x_bytes = clamped_x.to_le_bytes();
        let y_bytes = clamped_y.to_le_bytes();

        [
            REPORT_ID_MOUSE,
            buttons & 0x1F,
            x_bytes[0],
            x_bytes[1],
            y_bytes[0],
            y_bytes[1],
            clamped_v as u8,
            clamped_h as u8,
        ]
    }
}
