//! Linux `/dev/uinput` 复合虚拟鼠键注入后端：
//! - 无需 root（SteamOS Stock `70-steam-jupiter-input.rules` 已通过 `uaccess` 授权给 `deck` 用户）；
//! - 原生兼容 KDE Plasma 6 Wayland（`kwin_wayland` / `libinput`）与 `Xwayland`；
//! - 同时上报 `REL_WHEEL_HI_RES`/`REL_HWHEEL_HI_RES` 与 `REL_WHEEL`/`REL_HWHEEL` 实现平滑 2D 滚轮。

use std::collections::HashSet;
use std::path::Path;
use std::process::{Command, Stdio};
use std::thread;

use desk_core::config::SystemActionType;
use desk_core::input::{
    IInputBackendInfo, IInputInjector, InputBackendKind, MouseButtonKind, VirtualKeyCode,
};
use serde::{Deserialize, Serialize};

#[cfg(target_os = "linux")]
use crate::linux_ffi::{
    self, InputEvent, InputId, UinputSetup, BTN_LEFT, BTN_MIDDLE, BTN_RIGHT, BUS_USB, EV_KEY,
    EV_REL, EV_SYN, O_CLOEXEC, O_NONBLOCK, O_WRONLY, REL_HWHEEL, REL_HWHEEL_HI_RES, REL_WHEEL,
    REL_WHEEL_HI_RES, REL_X, REL_Y, SYN_REPORT, UI_DEV_CREATE, UI_DEV_DESTROY, UI_DEV_SETUP,
    UI_SET_EVBIT, UI_SET_KEYBIT, UI_SET_RELBIT,
};

/// Linux `/dev/uinput` 设备路径。
pub const UINPUT_DEVICE_PATH: &str = "/dev/uinput";

/// Linux 内核 `REL_WHEEL_HI_RES` / `REL_HWHEEL_HI_RES` 每标准滚轮刻度对应的微步数（120）。
pub const HI_RES_WHEEL_MULTIPLIER: i32 = 120;

/// 将 `desk-core` 的 130 个 [`VirtualKeyCode`] 映射到 Linux `evdev` 硬件键码（`<linux/input-event-codes.h>`）。
pub const fn virtual_key_to_evdev(key: VirtualKeyCode) -> Option<u16> {
    Some(match key {
        VirtualKeyCode::Escape => 1,
        VirtualKeyCode::Number1 => 2,
        VirtualKeyCode::Number2 => 3,
        VirtualKeyCode::Number3 => 4,
        VirtualKeyCode::Number4 => 5,
        VirtualKeyCode::Number5 => 6,
        VirtualKeyCode::Number6 => 7,
        VirtualKeyCode::Number7 => 8,
        VirtualKeyCode::Number8 => 9,
        VirtualKeyCode::Number9 => 10,
        VirtualKeyCode::Number0 => 11,
        VirtualKeyCode::Minus => 12,
        VirtualKeyCode::Equals => 13,
        VirtualKeyCode::Backspace => 14,
        VirtualKeyCode::Tab => 15,
        VirtualKeyCode::Q => 16,
        VirtualKeyCode::W => 17,
        VirtualKeyCode::E => 18,
        VirtualKeyCode::R => 19,
        VirtualKeyCode::T => 20,
        VirtualKeyCode::Y => 21,
        VirtualKeyCode::U => 22,
        VirtualKeyCode::I => 23,
        VirtualKeyCode::O => 24,
        VirtualKeyCode::P => 25,
        VirtualKeyCode::LeftBracket => 26,
        VirtualKeyCode::RightBracket => 27,
        VirtualKeyCode::Return => 28,
        VirtualKeyCode::LeftControl => 29,
        VirtualKeyCode::A => 30,
        VirtualKeyCode::S => 31,
        VirtualKeyCode::D => 32,
        VirtualKeyCode::F => 33,
        VirtualKeyCode::G => 34,
        VirtualKeyCode::H => 35,
        VirtualKeyCode::J => 36,
        VirtualKeyCode::K => 37,
        VirtualKeyCode::L => 38,
        VirtualKeyCode::Semicolon => 39,
        VirtualKeyCode::Quote => 40,
        VirtualKeyCode::Backquote => 41,
        VirtualKeyCode::LeftShift => 42,
        VirtualKeyCode::Backslash => 43,
        VirtualKeyCode::Z => 44,
        VirtualKeyCode::X => 45,
        VirtualKeyCode::C => 46,
        VirtualKeyCode::V => 47,
        VirtualKeyCode::B => 48,
        VirtualKeyCode::N => 49,
        VirtualKeyCode::M => 50,
        VirtualKeyCode::Comma => 51,
        VirtualKeyCode::Period => 52,
        VirtualKeyCode::Slash => 53,
        VirtualKeyCode::RightShift => 54,
        VirtualKeyCode::NumpadMultiply => 55,
        VirtualKeyCode::LeftAlt => 56,
        VirtualKeyCode::Space => 57,
        VirtualKeyCode::CapsLock => 58,
        VirtualKeyCode::F1 => 59,
        VirtualKeyCode::F2 => 60,
        VirtualKeyCode::F3 => 61,
        VirtualKeyCode::F4 => 62,
        VirtualKeyCode::F5 => 63,
        VirtualKeyCode::F6 => 64,
        VirtualKeyCode::F7 => 65,
        VirtualKeyCode::F8 => 66,
        VirtualKeyCode::F9 => 67,
        VirtualKeyCode::F10 => 68,
        VirtualKeyCode::NumLock => 69,
        VirtualKeyCode::ScrollLock => 70,
        VirtualKeyCode::Numpad7 => 71,
        VirtualKeyCode::Numpad8 => 72,
        VirtualKeyCode::Numpad9 => 73,
        VirtualKeyCode::NumpadSubtract => 74,
        VirtualKeyCode::Numpad4 => 75,
        VirtualKeyCode::Numpad5 => 76,
        VirtualKeyCode::Numpad6 => 77,
        VirtualKeyCode::NumpadAdd => 78,
        VirtualKeyCode::Numpad1 => 79,
        VirtualKeyCode::Numpad2 => 80,
        VirtualKeyCode::Numpad3 => 81,
        VirtualKeyCode::Numpad0 => 82,
        VirtualKeyCode::NumpadDecimal => 83,
        VirtualKeyCode::F11 => 87,
        VirtualKeyCode::F12 => 88,
        VirtualKeyCode::NumpadSeparator => 121, // KEY_KPCOMMA
        VirtualKeyCode::RightControl => 97,
        VirtualKeyCode::NumpadDivide => 98,
        VirtualKeyCode::PrintScreen => 99, // KEY_SYSRQ
        VirtualKeyCode::RightAlt => 100,
        VirtualKeyCode::Home => 102,
        VirtualKeyCode::Up => 103,
        VirtualKeyCode::PageUp => 104,
        VirtualKeyCode::Left => 105,
        VirtualKeyCode::Right => 106,
        VirtualKeyCode::End => 107,
        VirtualKeyCode::Down => 108,
        VirtualKeyCode::PageDown => 109,
        VirtualKeyCode::Insert => 110,
        VirtualKeyCode::Delete => 111,
        VirtualKeyCode::VolumeMute => 113,
        VirtualKeyCode::VolumeDown => 114,
        VirtualKeyCode::VolumeUp => 115,
        VirtualKeyCode::Pause => 119,
        VirtualKeyCode::LeftWindows => 125, // KEY_LEFTMETA
        VirtualKeyCode::RightWindows => 126, // KEY_RIGHTMETA
        VirtualKeyCode::Apps => 127, // KEY_COMPOSE
        VirtualKeyCode::BrowserStop => 128, // KEY_STOP
        VirtualKeyCode::BrowserBack => 158, // KEY_BACK
        VirtualKeyCode::BrowserForward => 159, // KEY_FORWARD
        VirtualKeyCode::MediaNextTrack => 163,
        VirtualKeyCode::MediaPlayPause => 164,
        VirtualKeyCode::MediaPrevTrack => 165,
        VirtualKeyCode::MediaStop => 166,
        VirtualKeyCode::BrowserHome => 172, // KEY_HOMEPAGE
        VirtualKeyCode::BrowserRefresh => 173, // KEY_REFRESH
        VirtualKeyCode::F13 => 183,
        VirtualKeyCode::F14 => 184,
        VirtualKeyCode::F15 => 185,
        VirtualKeyCode::F16 => 186,
        VirtualKeyCode::F17 => 187,
        VirtualKeyCode::F18 => 188,
        VirtualKeyCode::F19 => 189,
        VirtualKeyCode::F20 => 190,
        VirtualKeyCode::F21 => 191,
        VirtualKeyCode::F22 => 192,
        VirtualKeyCode::F23 => 193,
        VirtualKeyCode::F24 => 194,
        VirtualKeyCode::BrowserSearch => 217, // KEY_SEARCH
        VirtualKeyCode::BrowserFavorites => 156, // KEY_BOOKMARKS
    })
}

/// `/dev/uinput` 接口探测结果（供 `status --json` 输出，字段语义对齐 Windows VHF 探针）。
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct UinputProbeResult {
    pub ready: bool,
    pub version: Option<String>,
    pub detail: String,
}

/// 探测当前进程是否有权打开 `/dev/uinput`。
pub fn probe_uinput_interface() -> UinputProbeResult {
    #[cfg(target_os = "linux")]
    {
        match linux_ffi::open_path(Path::new(UINPUT_DEVICE_PATH), O_WRONLY | O_NONBLOCK | O_CLOEXEC)
        {
            Ok(fd) => {
                linux_ffi::close_fd(fd);
                UinputProbeResult {
                    ready: true,
                    version: Some("uinput".to_string()),
                    detail: "Linux /dev/uinput 已就绪（Wayland/Xwayland 原生虚拟输入）".to_string(),
                }
            }
            Err(err) => UinputProbeResult {
                ready: false,
                version: None,
                detail: format!("无法打开 {UINPUT_DEVICE_PATH}：{err}"),
            },
        }
    }
    #[cfg(not(target_os = "linux"))]
    {
        let _ = Path::new(UINPUT_DEVICE_PATH);
        UinputProbeResult {
            ready: false,
            version: None,
            detail: "非 Linux 平台不支持 /dev/uinput".to_string(),
        }
    }
}

/// Linux `/dev/uinput` 复合虚拟鼠键输入注入器。
pub struct LinuxUinputInjector {
    #[cfg(target_os = "linux")]
    fd: Option<std::ffi::c_int>,
    ready: bool,
    error_reason: Option<String>,
    pressed_keys: HashSet<VirtualKeyCode>,
    pressed_buttons: HashSet<MouseButtonKind>,
}

impl LinuxUinputInjector {
    /// 创建并初始化 `/dev/uinput` 复合虚拟输入设备（失败时不 panic，记录诊断原因）。
    pub fn new() -> Self {
        let mut injector = Self {
            #[cfg(target_os = "linux")]
            fd: None,
            ready: false,
            error_reason: None,
            pressed_keys: HashSet::new(),
            pressed_buttons: HashSet::new(),
        };
        injector.try_create_device();
        injector
    }

    #[cfg(target_os = "linux")]
    fn try_create_device(&mut self) {
        if self.fd.is_some() {
            return;
        }
        let fd = match linux_ffi::open_path(
            Path::new(UINPUT_DEVICE_PATH),
            O_WRONLY | O_NONBLOCK | O_CLOEXEC,
        ) {
            Ok(fd) => fd,
            Err(err) => {
                self.ready = false;
                self.error_reason = Some(format!("打开 {UINPUT_DEVICE_PATH} 失败：{err}"));
                return;
            }
        };

        let setup_res = (|| -> std::io::Result<()> {
            linux_ffi::ioctl_int(fd, UI_SET_EVBIT, EV_SYN as i32)?;
            linux_ffi::ioctl_int(fd, UI_SET_EVBIT, EV_KEY as i32)?;
            linux_ffi::ioctl_int(fd, UI_SET_EVBIT, EV_REL as i32)?;

            for rel in [
                REL_X,
                REL_Y,
                REL_WHEEL,
                REL_HWHEEL,
                REL_WHEEL_HI_RES,
                REL_HWHEEL_HI_RES,
            ] {
                linux_ffi::ioctl_int(fd, UI_SET_RELBIT, rel as i32)?;
            }

            for btn in [BTN_LEFT, BTN_RIGHT, BTN_MIDDLE] {
                linux_ffi::ioctl_int(fd, UI_SET_KEYBIT, btn as i32)?;
            }

            for &vk in VirtualKeyCode::ALL {
                if let Some(code) = virtual_key_to_evdev(vk) {
                    linux_ffi::ioctl_int(fd, UI_SET_KEYBIT, code as i32)?;
                }
            }

            let mut name_buf = [0u8; 80];
            let label = b"DeskMouse Virtual Input";
            name_buf[..label.len()].copy_from_slice(label);

            let setup = UinputSetup {
                id: InputId {
                    bustype: BUS_USB,
                    vendor: 0x28DE,
                    product: 0xD35C,
                    version: 1,
                },
                name: name_buf,
                ff_effects_max: 0,
            };
            linux_ffi::ioctl_ref(fd, UI_DEV_SETUP, &setup)?;
            linux_ffi::ioctl_none(fd, UI_DEV_CREATE)?;
            Ok(())
        })();

        match setup_res {
            Ok(()) => {
                self.fd = Some(fd);
                self.ready = true;
                self.error_reason = None;
            }
            Err(err) => {
                linux_ffi::close_fd(fd);
                self.ready = false;
                self.error_reason = Some(format!("初始化 /dev/uinput 虚拟设备失败：{err}"));
            }
        }
    }

    #[cfg(not(target_os = "linux"))]
    fn try_create_device(&mut self) {
        self.ready = false;
        self.error_reason = Some("非 Linux 平台不支持 /dev/uinput".to_string());
    }

    #[cfg(target_os = "linux")]
    fn emit_events(&mut self, events: &[(u16, u16, i32)]) {
        let Some(fd) = self.fd else {
            return;
        };
        let mut buf: Vec<InputEvent> = Vec::with_capacity(events.len() + 1);
        for &(type_, code, value) in events {
            buf.push(InputEvent {
                tv_sec: 0,
                tv_usec: 0,
                type_,
                code,
                value,
            });
        }
        buf.push(InputEvent {
            tv_sec: 0,
            tv_usec: 0,
            type_: EV_SYN,
            code: SYN_REPORT,
            value: 0,
        });

        let byte_len = std::mem::size_of_val(buf.as_slice());
        let written = unsafe { linux_ffi::write(fd, buf.as_ptr().cast(), byte_len) };
        if written < 0 {
            let err = std::io::Error::last_os_error();
            self.error_reason = Some(format!("写入 /dev/uinput 失败：{err}"));
        }
    }

    #[cfg(target_os = "linux")]
    const fn mouse_btn_code(btn: MouseButtonKind) -> u16 {
        match btn {
            MouseButtonKind::Left => BTN_LEFT,
            MouseButtonKind::Right => BTN_RIGHT,
            MouseButtonKind::Middle => BTN_MIDDLE,
        }
    }
}

impl Default for LinuxUinputInjector {
    fn default() -> Self {
        Self::new()
    }
}

impl IInputBackendInfo for LinuxUinputInjector {
    fn backend_kind(&self) -> InputBackendKind {
        InputBackendKind::LinuxUinput
    }

    fn backend_name(&self) -> &str {
        "Linux uinput"
    }

    fn backend_description(&self) -> String {
        if self.ready {
            "Linux /dev/uinput 复合虚拟鼠键（Wayland/Xwayland 原生，支持高分辨率 2D 滚轮）"
                .to_string()
        } else {
            self.error_reason
                .clone()
                .unwrap_or_else(|| "Linux /dev/uinput 尚未就绪".to_string())
        }
    }

    fn virtual_hid_ready(&self) -> bool {
        self.ready
    }

    fn virtual_hid_version(&self) -> Option<&str> {
        self.ready.then_some("uinput")
    }

    fn fallback_reason(&self) -> Option<&str> {
        if self.ready {
            None
        } else {
            self.error_reason.as_deref()
        }
    }
}

impl IInputInjector for LinuxUinputInjector {
    fn move_mouse(&mut self, dx: i32, dy: i32) {
        #[cfg(target_os = "linux")]
        if dx != 0 || dy != 0 {
            let mut events = Vec::with_capacity(2);
            if dx != 0 {
                events.push((EV_REL, REL_X, dx));
            }
            if dy != 0 {
                events.push((EV_REL, REL_Y, dy));
            }
            self.emit_events(&events);
        }
        #[cfg(not(target_os = "linux"))]
        let _ = (dx, dy);
    }

    fn mouse_button(&mut self, btn: MouseButtonKind, down: bool) {
        if down {
            self.pressed_buttons.insert(btn);
        } else {
            self.pressed_buttons.remove(&btn);
        }
        #[cfg(target_os = "linux")]
        {
            let code = Self::mouse_btn_code(btn);
            self.emit_events(&[(EV_KEY, code, i32::from(down))]);
        }
    }

    fn mouse_wheel(&mut self, vertical_delta: i32, horizontal_delta: i32) {
        #[cfg(target_os = "linux")]
        if vertical_delta != 0 || horizontal_delta != 0 {
            let mut events = Vec::with_capacity(4);
            if vertical_delta != 0 {
                events.push((
                    EV_REL,
                    REL_WHEEL_HI_RES,
                    vertical_delta.saturating_mul(HI_RES_WHEEL_MULTIPLIER),
                ));
                events.push((EV_REL, REL_WHEEL, vertical_delta));
            }
            if horizontal_delta != 0 {
                events.push((
                    EV_REL,
                    REL_HWHEEL_HI_RES,
                    horizontal_delta.saturating_mul(HI_RES_WHEEL_MULTIPLIER),
                ));
                events.push((EV_REL, REL_HWHEEL, horizontal_delta));
            }
            self.emit_events(&events);
        }
        #[cfg(not(target_os = "linux"))]
        let _ = (vertical_delta, horizontal_delta);
    }

    fn key(&mut self, key: VirtualKeyCode, down: bool) {
        if down {
            self.pressed_keys.insert(key);
        } else {
            self.pressed_keys.remove(&key);
        }
        #[cfg(target_os = "linux")]
        {
            if let Some(code) = virtual_key_to_evdev(key) {
                self.emit_events(&[(EV_KEY, code, i32::from(down))]);
            }
        }
    }

    fn system_action(&mut self, action: SystemActionType) {
        match action {
            SystemActionType::None
            | SystemActionType::CycleMicrophone
            | SystemActionType::ToggleKeyboardDualPad => {}
            SystemActionType::ToggleTouchKeyboard => {
                // 放到独立后台线程执行，绝不阻塞 125Hz 轮询循环。
                // Steam Deck 桌面模式下推荐由 Steam Blank 模板直接保留 View -> SHOW_KEYBOARD，
                // 此处作为手动绑定兜底（尝试唤起 Steam 软键盘或 KDE Plasma VirtualKeyboard）。
                let _ = thread::Builder::new()
                    .name("desk-linux-osk".to_string())
                    .spawn(|| {
                        let status = Command::new("steam")
                            .arg("steam://open/keyboard")
                            .stdin(Stdio::null())
                            .stdout(Stdio::null())
                            .stderr(Stdio::null())
                            .status();
                        if !status.is_ok_and(|s| s.success()) {
                            let _ = Command::new("qdbus6")
                                .args([
                                    "org.kde.KWin",
                                    "/VirtualKeyboard",
                                    "org.kde.kwin.VirtualKeyboard.forceActivate",
                                ])
                                .stdin(Stdio::null())
                                .stdout(Stdio::null())
                                .stderr(Stdio::null())
                                .status();
                        }
                    });
            }
        }
    }

    fn release_all(&mut self) {
        let keys: Vec<VirtualKeyCode> = self.pressed_keys.drain().collect();
        let btns: Vec<MouseButtonKind> = self.pressed_buttons.drain().collect();
        #[cfg(target_os = "linux")]
        if !keys.is_empty() || !btns.is_empty() {
            let mut events = Vec::with_capacity(keys.len() + btns.len());
            for key in keys {
                if let Some(code) = virtual_key_to_evdev(key) {
                    events.push((EV_KEY, code, 0));
                }
            }
            for btn in btns {
                events.push((EV_KEY, Self::mouse_btn_code(btn), 0));
            }
            if !events.is_empty() {
                self.emit_events(&events);
            }
        }
        #[cfg(not(target_os = "linux"))]
        let _ = (keys, btns);
    }

    fn is_foreground_elevated(&self) -> bool {
        // Linux Wayland/uinput 不存在 Windows UIPI 提权拦截边界
        false
    }

    fn backend_info(&self) -> Option<&dyn IInputBackendInfo> {
        Some(self)
    }

    fn refresh_backend_if_idle(&mut self) {
        if !self.ready {
            self.try_create_device();
        }
    }
}

impl Drop for LinuxUinputInjector {
    fn drop(&mut self) {
        self.release_all();
        #[cfg(target_os = "linux")]
        if let Some(fd) = self.fd.take() {
            let _ = linux_ffi::ioctl_none(fd, UI_DEV_DESTROY);
            linux_ffi::close_fd(fd);
        }
    }
}
