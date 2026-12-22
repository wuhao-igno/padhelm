//! Win32 `SendInput` 输入注入器 + COM `ITipInvocation`（`TabTip.exe` 回退）触摸键盘切换。
//! 与 C# `Win32InputInjector.cs` 行为与标志位完全对齐。

use std::collections::HashSet;
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex};

use desk_core::config::SystemActionType;
use desk_core::input::{
    IInputBackendInfo, IInputInjector, InputBackendKind, KeyNameCatalog, MouseButtonKind,
    VirtualKeyCode,
};

use crate::process::is_foreground_window_elevated;

#[cfg(windows)]
use std::ffi::c_void;

#[cfg(windows)]
use crate::win32_ffi::{
    CoCreateInstance, CoInitializeEx, CoUninitialize, GetDesktopWindow, MapVirtualKeyW,
    SendInput, CLSCTX_INPROC_SERVER, CLSCTX_LOCAL_SERVER, COINIT_APARTMENTTHREADED, GUID,
    HRESULT, HWND, INPUT, INPUT_KEYBOARD, INPUT_MOUSE, INPUT_UNION, KEYBDINPUT,
    KEYEVENTF_EXTENDEDKEY, KEYEVENTF_KEYUP, KEYEVENTF_SCANCODE, MOUSEEVENTF_HWHEEL,
    MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP, MOUSEEVENTF_MIDDLEDOWN, MOUSEEVENTF_MIDDLEUP,
    MOUSEEVENTF_MOVE, MOUSEEVENTF_RIGHTDOWN, MOUSEEVENTF_RIGHTUP, MOUSEEVENTF_WHEEL, MOUSEINPUT,
};

/// 一个滚轮格对应的 `mouseData` 数值（`WHEEL_DELTA`）。
pub const WHEEL_DELTA: i32 = 120;

/// CLSID_UIHostNoLaunch `{4CE576FA-83DC-4F88-951C-9D0782B4E376}`。
#[cfg(windows)]
const CLSID_UI_HOST_NO_LAUNCH: GUID = GUID {
    data1: 0x4CE5_76FA,
    data2: 0x83DC,
    data3: 0x4F88,
    data4: [0x95, 0x1C, 0x9D, 0x07, 0x82, 0xB4, 0xE3, 0x76],
};

/// IID_ITipInvocation `{37C994E7-432B-4834-A2F7-DCE1F13B834B}`。
#[cfg(windows)]
const IID_ITIP_INVOCATION: GUID = GUID {
    data1: 0x37C9_94E7,
    data2: 0x432B,
    data3: 0x4834,
    data4: [0xA2, 0xF7, 0xDC, 0xE1, 0xF1, 0x3B, 0x83, 0x4B],
};

/// 一次键盘注入事件实际写入 Win32 `KEYBDINPUT` 的载荷（供离线测试断言）。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct KeyboardInputPayload {
    pub virtual_key: u16,
    pub scan_code: u16,
    pub flags: u32,
}

/// 基于 Win32 `SendInput` 的桌面输入注入器（独立使用或作为 VHF 复合注入器的降级通道）。
pub struct Win32InputInjector {
    pressed_keys: HashSet<VirtualKeyCode>,
    pressed_mouse_buttons: HashSet<MouseButtonKind>,
    last_system_action_error: Arc<Mutex<Option<String>>>,
}

impl Default for Win32InputInjector {
    fn default() -> Self {
        Self::new()
    }
}

impl Win32InputInjector {
    /// 创建一个新的 Win32 输入注入器。
    pub fn new() -> Self {
        Self {
            pressed_keys: HashSet::new(),
            pressed_mouse_buttons: HashSet::new(),
            last_system_action_error: Arc::new(Mutex::new(None)),
        }
    }

    /// 最近一次系统动作（触摸键盘切换）失败的中文原因；成功时为 `None`。
    pub fn last_system_action_error(&self) -> Option<String> {
        self.last_system_action_error
            .lock()
            .ok()
            .and_then(|guard| guard.clone())
    }

    /// 该键是否应使用 `wVk = 0 + wScan + KEYEVENTF_SCANCODE` 的硬件扫描码注入。
    /// 与 C# `Win32InputInjector.UsesScanCodeInjection` 白名单完全一致。
    pub fn uses_scan_code_injection(key: VirtualKeyCode) -> bool {
        if matches!(
            key,
            VirtualKeyCode::Backspace
                | VirtualKeyCode::Tab
                | VirtualKeyCode::Return
                | VirtualKeyCode::Escape
                | VirtualKeyCode::Space
                | VirtualKeyCode::PageUp
                | VirtualKeyCode::PageDown
                | VirtualKeyCode::End
                | VirtualKeyCode::Home
                | VirtualKeyCode::Left
                | VirtualKeyCode::Up
                | VirtualKeyCode::Right
                | VirtualKeyCode::Down
                | VirtualKeyCode::Insert
                | VirtualKeyCode::Delete
                | VirtualKeyCode::LeftShift
                | VirtualKeyCode::RightShift
                | VirtualKeyCode::LeftControl
                | VirtualKeyCode::RightControl
                | VirtualKeyCode::LeftAlt
                | VirtualKeyCode::RightAlt
                | VirtualKeyCode::Semicolon
                | VirtualKeyCode::Equals
                | VirtualKeyCode::Comma
                | VirtualKeyCode::Minus
                | VirtualKeyCode::Period
                | VirtualKeyCode::Slash
                | VirtualKeyCode::Backquote
                | VirtualKeyCode::LeftBracket
                | VirtualKeyCode::Backslash
                | VirtualKeyCode::RightBracket
                | VirtualKeyCode::Quote
        ) {
            return true;
        }

        let code = key.as_u16();
        (0x30..=0x39).contains(&code)
            || (0x41..=0x5A).contains(&code)
            || (0x70..=0x7B).contains(&code)
    }

    /// 计算键盘事件所需的 Win32 `dwFlags`（`EXTENDEDKEY` / `SCANCODE` / `KEYUP`）。
    pub fn get_key_event_flags(key: VirtualKeyCode, down: bool) -> u32 {
        #[cfg(windows)]
        let (ext_flag, scan_flag, up_flag) =
            (KEYEVENTF_EXTENDEDKEY, KEYEVENTF_SCANCODE, KEYEVENTF_KEYUP);
        #[cfg(not(windows))]
        let (ext_flag, scan_flag, up_flag) = (0x0001u32, 0x0008u32, 0x0002u32);

        let mut flags = 0u32;
        if KeyNameCatalog::is_extended_key(key) {
            flags |= ext_flag;
        }
        if Self::uses_scan_code_injection(key) {
            flags |= scan_flag;
        }
        if !down {
            flags |= up_flag;
        }
        flags
    }

    /// 通过 `MapVirtualKeyW(VK_TO_VSC)` 获取硬件扫描码。
    pub fn get_scan_code(key: VirtualKeyCode) -> u16 {
        #[cfg(windows)]
        {
            (unsafe { MapVirtualKeyW(u32::from(key.as_u16()), 0) } & 0xFFFF) as u16
        }
        #[cfg(not(windows))]
        {
            let _ = key;
            0
        }
    }

    /// 生成一次键盘事件实际写入 `KEYBDINPUT` 的载荷。
    pub fn create_keyboard_input_payload(key: VirtualKeyCode, down: bool) -> KeyboardInputPayload {
        let use_scan = Self::uses_scan_code_injection(key);
        KeyboardInputPayload {
            virtual_key: if use_scan { 0 } else { key.as_u16() },
            scan_code: Self::get_scan_code(key),
            flags: Self::get_key_event_flags(key, down),
        }
    }

    /// 解析系统触摸键盘 `TabTip.exe` 的固定回退路径（`%CommonProgramFiles%\microsoft shared\ink\TabTip.exe`）。
    pub fn resolve_tab_tip_path() -> Option<PathBuf> {
        let common = std::env::var_os("CommonProgramFiles")
            .or_else(|| std::env::var_os("COMMONPROGRAMFILES"))?;
        if common.is_empty() {
            return None;
        }
        let candidate = Path::new(&common)
            .join("microsoft shared")
            .join("ink")
            .join("TabTip.exe");
        candidate.is_file().then_some(candidate)
    }

    #[cfg(windows)]
    fn send_mouse_input(&self, dx: i32, dy: i32, mouse_data: u32, flags: u32) {
        let input = INPUT {
            r#type: INPUT_MOUSE,
            u: INPUT_UNION {
                mi: MOUSEINPUT {
                    dx,
                    dy,
                    mouse_data,
                    dw_flags: flags,
                    time: 0,
                    dw_extra_info: 0,
                },
            },
        };
        unsafe {
            let _ = SendInput(1, &input, std::mem::size_of::<INPUT>() as i32);
        }
    }

    #[cfg(windows)]
    fn send_keyboard_input(&self, key: VirtualKeyCode, down: bool) {
        let payload = Self::create_keyboard_input_payload(key, down);
        let input = INPUT {
            r#type: INPUT_KEYBOARD,
            u: INPUT_UNION {
                ki: KEYBDINPUT {
                    w_vk: payload.virtual_key,
                    w_scan: payload.scan_code,
                    dw_flags: payload.flags,
                    time: 0,
                    dw_extra_info: 0,
                },
            },
        };
        unsafe {
            let _ = SendInput(1, &input, std::mem::size_of::<INPUT>() as i32);
        }
    }

    #[cfg(windows)]
    fn mouse_button_flags(btn: MouseButtonKind, down: bool) -> u32 {
        match (btn, down) {
            (MouseButtonKind::Left, true) => MOUSEEVENTF_LEFTDOWN,
            (MouseButtonKind::Left, false) => MOUSEEVENTF_LEFTUP,
            (MouseButtonKind::Right, true) => MOUSEEVENTF_RIGHTDOWN,
            (MouseButtonKind::Right, false) => MOUSEEVENTF_RIGHTUP,
            (MouseButtonKind::Middle, true) => MOUSEEVENTF_MIDDLEDOWN,
            (MouseButtonKind::Middle, false) => MOUSEEVENTF_MIDDLEUP,
        }
    }
}

impl Drop for Win32InputInjector {
    fn drop(&mut self) {
        self.release_all();
    }
}

impl IInputBackendInfo for Win32InputInjector {
    fn backend_kind(&self) -> InputBackendKind {
        InputBackendKind::Win32SendInput
    }

    fn backend_name(&self) -> &str {
        "Win32 SendInput"
    }

    fn backend_description(&self) -> String {
        "Win32 SendInput 桌面输入注入（降级通道或独立模式）。".to_string()
    }
}

impl IInputInjector for Win32InputInjector {
    fn move_mouse(&mut self, dx: i32, dy: i32) {
        if dx == 0 && dy == 0 {
            return;
        }
        #[cfg(windows)]
        self.send_mouse_input(dx, dy, 0, MOUSEEVENTF_MOVE);
    }

    fn mouse_button(&mut self, btn: MouseButtonKind, down: bool) {
        if down {
            if !self.pressed_mouse_buttons.insert(btn) {
                return;
            }
        } else {
            self.pressed_mouse_buttons.remove(&btn);
        }

        #[cfg(windows)]
        {
            let flags = Self::mouse_button_flags(btn, down);
            self.send_mouse_input(0, 0, 0, flags);
        }
    }

    fn mouse_wheel(&mut self, vertical_delta: i32, horizontal_delta: i32) {
        if vertical_delta == 0 && horizontal_delta == 0 {
            return;
        }

        #[cfg(windows)]
        {
            if vertical_delta != 0 {
                let data = (vertical_delta.saturating_mul(WHEEL_DELTA)) as u32;
                self.send_mouse_input(0, 0, data, MOUSEEVENTF_WHEEL);
            }
            if horizontal_delta != 0 {
                let data = (horizontal_delta.saturating_mul(WHEEL_DELTA)) as u32;
                self.send_mouse_input(0, 0, data, MOUSEEVENTF_HWHEEL);
            }
        }
    }

    fn key(&mut self, key: VirtualKeyCode, down: bool) {
        if down {
            if !self.pressed_keys.insert(key) {
                return;
            }
        } else {
            self.pressed_keys.remove(&key);
        }

        #[cfg(windows)]
        self.send_keyboard_input(key, down);
    }

    fn system_action(&mut self, action: SystemActionType) {
        if action != SystemActionType::ToggleTouchKeyboard {
            return;
        }

        let err_slot = self.last_system_action_error.clone();
        let spawn_result = std::thread::Builder::new()
            .name("DeskMouse 触摸键盘切换".to_string())
            .spawn(move || {
                let result = toggle_touch_keyboard_worker();
                if let Ok(mut guard) = err_slot.lock() {
                    *guard = result.err();
                }
            });

        if let Err(err) = spawn_result {
            if let Ok(mut guard) = self.last_system_action_error.lock() {
                *guard = Some(format!("启动触摸键盘切换线程失败：{err}"));
            }
        }
    }

    fn release_all(&mut self) {
        #[cfg(windows)]
        {
            let buttons: Vec<MouseButtonKind> = self.pressed_mouse_buttons.drain().collect();
            for btn in buttons {
                let flags = Self::mouse_button_flags(btn, false);
                self.send_mouse_input(0, 0, 0, flags);
            }

            let keys: Vec<VirtualKeyCode> = self.pressed_keys.drain().collect();
            for key in keys {
                self.send_keyboard_input(key, false);
            }
        }
        #[cfg(not(windows))]
        {
            self.pressed_mouse_buttons.clear();
            self.pressed_keys.clear();
        }
    }

    #[cfg(windows)]
    fn foreground_id(&self) -> Option<i64> {
        Some(unsafe { crate::win32_ffi::GetForegroundWindow() as i64 })
    }

    fn is_foreground_elevated(&self) -> bool {
        is_foreground_window_elevated()
    }

    fn backend_info(&self) -> Option<&dyn IInputBackendInfo> {
        Some(self)
    }
}

fn toggle_touch_keyboard_worker() -> Result<(), String> {
    #[cfg(windows)]
    {
        if try_toggle_touch_keyboard_via_com().is_ok() {
            return Ok(());
        }

        let Some(tab_tip) = Win32InputInjector::resolve_tab_tip_path() else {
            return Err(
                "找不到系统触摸键盘 TabTip.exe（已尝试 COM ITipInvocation 与 CommonProgramFiles 回退路径）。"
                    .to_string(),
            );
        };

        std::process::Command::new(&tab_tip)
            .spawn()
            .map(|_| ())
            .map_err(|e| format!("启动 TabTip.exe 失败：{e}"))
    }

    #[cfg(not(windows))]
    {
        Err("触摸键盘切换仅支持 Windows。".to_string())
    }
}

#[cfg(windows)]
fn try_toggle_touch_keyboard_via_com() -> Result<(), String> {
    #[repr(C)]
    struct ITipInvocationVtbl {
        query_interface: unsafe extern "system" fn(
            this: *mut c_void,
            riid: *const GUID,
            ppv: *mut *mut c_void,
        ) -> HRESULT,
        add_ref: unsafe extern "system" fn(this: *mut c_void) -> u32,
        release: unsafe extern "system" fn(this: *mut c_void) -> u32,
        toggle: unsafe extern "system" fn(this: *mut c_void, hwnd: HWND) -> HRESULT,
    }

    #[repr(C)]
    struct ITipInvocationRaw {
        vtbl: *const ITipInvocationVtbl,
    }

    // RPC_E_CHANGED_MODE = 0x80010106 (说明当前线程已以不同套间初始化)
    const RPC_E_CHANGED_MODE: HRESULT = 0x8001_0106u32 as i32;

    let init_hr = unsafe { CoInitializeEx(std::ptr::null_mut(), COINIT_APARTMENTTHREADED) };
    let need_uninit = init_hr >= 0;
    if init_hr < 0 && init_hr != RPC_E_CHANGED_MODE {
        return Err(format!("CoInitializeEx 失败（HRESULT 0x{init_hr:08X}）。"));
    }

    struct ComScope(bool);
    impl Drop for ComScope {
        fn drop(&mut self) {
            if self.0 {
                unsafe {
                    CoUninitialize();
                }
            }
        }
    }
    let _scope = ComScope(need_uninit);

    let mut raw_obj: *mut c_void = std::ptr::null_mut();
    let hr = unsafe {
        CoCreateInstance(
            &CLSID_UI_HOST_NO_LAUNCH,
            std::ptr::null_mut(),
            CLSCTX_INPROC_SERVER | CLSCTX_LOCAL_SERVER,
            &IID_ITIP_INVOCATION,
            &mut raw_obj,
        )
    };
    if hr < 0 || raw_obj.is_null() {
        return Err(format!(
            "COM 创建 ITipInvocation 失败（HRESULT 0x{hr:08X}）。"
        ));
    }

    let tip = raw_obj as *mut ITipInvocationRaw;
    let toggle_hr = unsafe {
        let vtbl = &*(*tip).vtbl;
        let desktop = GetDesktopWindow();
        let res = (vtbl.toggle)(raw_obj, desktop);
        (vtbl.release)(raw_obj);
        res
    };

    if toggle_hr < 0 {
        return Err(format!(
            "COM ITipInvocation::Toggle 失败（HRESULT 0x{toggle_hr:08X}）。"
        ));
    }

    Ok(())
}
