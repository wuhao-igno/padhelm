//! SDL3 HIDAPI 运行时动态加载后端（`LoadLibraryW` + `GetProcAddress`，零编译期 `.lib` 依赖）与 `probe` 采集。
//! 与 C# `Sdl3ControllerBackend.cs` 与 `Sdl3Native.cs` 协议与按钮映射完全对齐。

use std::collections::HashSet;
use std::ffi::{c_char, c_int, c_void, CString};
use std::path::{Path, PathBuf};
use std::sync::Arc;
use std::time::{Duration, Instant};

use desk_core::input::lizard;
use desk_core::input::{
    is_physical_steam_controller, normalize_stick, normalize_trigger, ControllerButton,
    ControllerButtonCatalog, ControllerReleaseReason, ControllerState, IControllerBackend,
    IHapticFeedback, TouchpadState,
};

use crate::hid_triton::{
    send_lizard_mode_restore_via_hid_feature, TritonHidHandle, TritonHidHapticFeedback,
    TritonHidOpener,
};

#[cfg(windows)]
use crate::win32_ffi::{self, FreeLibrary, GetProcAddress, LoadLibraryW, HMODULE};

const SDL_INIT_GAMEPAD: u32 = 0x0000_2000;
const ENUMERATE_INTERVAL: Duration = Duration::from_millis(250);
const INIT_RETRY_INTERVAL: Duration = Duration::from_millis(3000);
const PROBE_POLL_INTERVAL: Duration = Duration::from_millis(50);

const SDL_AXIS_RIGHT_X: c_int = 2;
const SDL_AXIS_RIGHT_Y: c_int = 3;
const SDL_AXIS_LEFT_TRIGGER: c_int = 4;
const SDL_AXIS_RIGHT_TRIGGER: c_int = 5;

const BUTTON_MAP: &[(usize, ControllerButton)] = &[
    (0, ControllerButton::SOUTH),
    (1, ControllerButton::EAST),
    (2, ControllerButton::WEST),
    (3, ControllerButton::NORTH),
    (4, ControllerButton::VIEW),
    (5, ControllerButton::STEAM),
    (6, ControllerButton::MENU),
    (9, ControllerButton::LEFT_SHOULDER),
    (10, ControllerButton::RIGHT_SHOULDER),
    (11, ControllerButton::DPAD_UP),
    (12, ControllerButton::DPAD_DOWN),
    (13, ControllerButton::DPAD_LEFT),
    (14, ControllerButton::DPAD_RIGHT),
    (16, ControllerButton::R4),
    (17, ControllerButton::L4),
    (18, ControllerButton::R5),
    (19, ControllerButton::L5),
    (20, ControllerButton::LEFT_TRACKPAD_CLICK),
    (21, ControllerButton::RIGHT_TRACKPAD_CLICK),
];

type FnSdlInit = unsafe extern "C" fn(flags: u32) -> u8;
type FnSdlQuit = unsafe extern "C" fn();
type FnSdlSetHint = unsafe extern "C" fn(name: *const c_char, value: *const c_char) -> u8;
type FnSdlGetError = unsafe extern "C" fn() -> *const c_char;
type FnSdlGetGamepads = unsafe extern "C" fn(count: *mut c_int) -> *mut u32;
type FnSdlFree = unsafe extern "C" fn(mem: *mut c_void);
type FnSdlOpenGamepad = unsafe extern "C" fn(instance_id: u32) -> *mut c_void;
type FnSdlCloseGamepad = unsafe extern "C" fn(gamepad: *mut c_void);
type FnSdlGetGamepadName = unsafe extern "C" fn(gamepad: *mut c_void) -> *const c_char;
type FnSdlGetGamepadPath = unsafe extern "C" fn(gamepad: *mut c_void) -> *const c_char;
type FnSdlGetGamepadVendorForId = unsafe extern "C" fn(instance_id: u32) -> u16;
type FnSdlGetGamepadProductForId = unsafe extern "C" fn(instance_id: u32) -> u16;
type FnSdlGetGamepadNameForId = unsafe extern "C" fn(instance_id: u32) -> *const c_char;
type FnSdlGamepadConnected = unsafe extern "C" fn(gamepad: *mut c_void) -> u8;
type FnSdlUpdateGamepads = unsafe extern "C" fn();
type FnSdlGetGamepadButton = unsafe extern "C" fn(gamepad: *mut c_void, button: c_int) -> u8;
type FnSdlGetGamepadAxis = unsafe extern "C" fn(gamepad: *mut c_void, axis: c_int) -> i16;
type FnSdlSendGamepadEffect =
    unsafe extern "C" fn(gamepad: *mut c_void, data: *const c_void, size: c_int) -> u8;
type FnSdlGetNumGamepadTouchpads = unsafe extern "C" fn(gamepad: *mut c_void) -> c_int;
type FnSdlGetGamepadTouchpadFinger = unsafe extern "C" fn(
    gamepad: *mut c_void,
    touchpad: c_int,
    finger: c_int,
    down: *mut u8,
    x: *mut f32,
    y: *mut f32,
    pressure: *mut f32,
) -> u8;
type FnSdlHidOpenPath = unsafe extern "C" fn(path: *const c_char) -> *mut c_void;
type FnSdlHidWrite =
    unsafe extern "C" fn(dev: *mut c_void, data: *const u8, length: usize) -> c_int;
type FnSdlHidSendFeatureReport =
    unsafe extern "C" fn(dev: *mut c_void, data: *const u8, length: usize) -> c_int;
type FnSdlHidClose = unsafe extern "C" fn(dev: *mut c_void) -> c_int;

struct Sdl3Library {
    #[cfg(windows)]
    module: HMODULE,
    loaded_from: String,
    sdl_init: FnSdlInit,
    sdl_quit: FnSdlQuit,
    sdl_set_hint: FnSdlSetHint,
    sdl_get_error: FnSdlGetError,
    sdl_get_gamepads: FnSdlGetGamepads,
    sdl_free: FnSdlFree,
    sdl_open_gamepad: FnSdlOpenGamepad,
    sdl_close_gamepad: FnSdlCloseGamepad,
    sdl_get_gamepad_name: FnSdlGetGamepadName,
    sdl_get_gamepad_path: Option<FnSdlGetGamepadPath>,
    sdl_get_gamepad_vendor_for_id: FnSdlGetGamepadVendorForId,
    sdl_get_gamepad_product_for_id: FnSdlGetGamepadProductForId,
    sdl_get_gamepad_name_for_id: FnSdlGetGamepadNameForId,
    sdl_gamepad_connected: FnSdlGamepadConnected,
    sdl_update_gamepads: FnSdlUpdateGamepads,
    sdl_get_gamepad_button: FnSdlGetGamepadButton,
    sdl_get_gamepad_axis: FnSdlGetGamepadAxis,
    sdl_send_gamepad_effect: Option<FnSdlSendGamepadEffect>,
    sdl_get_num_gamepad_touchpads: FnSdlGetNumGamepadTouchpads,
    sdl_get_gamepad_touchpad_finger: FnSdlGetGamepadTouchpadFinger,
    sdl_hid_open_path: Option<FnSdlHidOpenPath>,
    sdl_hid_write: Option<FnSdlHidWrite>,
    sdl_hid_send_feature_report: Option<FnSdlHidSendFeatureReport>,
    sdl_hid_close: Option<FnSdlHidClose>,
}

unsafe impl Send for Sdl3Library {}
unsafe impl Sync for Sdl3Library {}

impl Drop for Sdl3Library {
    fn drop(&mut self) {
        #[cfg(windows)]
        if !self.module.is_null() {
            unsafe {
                FreeLibrary(self.module);
            }
        }
    }
}

impl Sdl3Library {
    fn load(custom_path: Option<&Path>) -> Result<Arc<Self>, String> {
        #[cfg(not(windows))]
        {
            let _ = custom_path;
            Err("SDL3 动态加载仅支持 Windows。".to_string())
        }

        #[cfg(windows)]
        {
            let mut candidates: Vec<PathBuf> = Vec::new();
            let mut seen = HashSet::<String>::new();
            let mut push_candidate = |p: PathBuf| {
                let key = p.to_string_lossy().to_ascii_lowercase();
                if seen.insert(key) {
                    candidates.push(p);
                }
            };

            let mut module: HMODULE = std::ptr::null_mut();
            let mut loaded_from = String::new();

            if let Some(custom) = custom_path {
                let target = if custom.is_dir() {
                    custom.join("SDL3.dll")
                } else {
                    custom.to_path_buf()
                };
                if !target.is_file() {
                    return Err(format!("指定的 SDL3.dll 不存在：{}", target.display()));
                }
                let wide = win32_ffi::path_to_wide_null(&target);
                let handle = unsafe { LoadLibraryW(wide.as_ptr()) };
                if handle.is_null() {
                    let err = unsafe { win32_ffi::GetLastError() };
                    return Err(format!(
                        "无法加载指定的 SDL3.dll（{}）：{}（错误码 {err}）。",
                        target.display(),
                        win32_ffi::format_win32_error(err)
                    ));
                }
                module = handle;
                loaded_from = target.to_string_lossy().into_owned();
            } else {
                if let Some(env_path) = std::env::var_os("DESK_MOUSE_SDL3_PATH") {
                    if !env_path.is_empty() {
                        let p = PathBuf::from(env_path);
                        if p.is_dir() {
                            push_candidate(p.join("SDL3.dll"));
                        } else {
                            push_candidate(p);
                        }
                    }
                }
                if let Some(env_dir) = std::env::var_os("DESK_MOUSE_SDL3_DIR") {
                    if !env_dir.is_empty() {
                        push_candidate(PathBuf::from(env_dir).join("SDL3.dll"));
                    }
                }

                if let Ok(exe) = std::env::current_exe() {
                    if let Some(exe_dir) = exe.parent() {
                        push_candidate(exe_dir.join("SDL3.dll"));
                        push_candidate(
                            exe_dir
                                .join("..")
                                .join("..")
                                .join("native")
                                .join("win-x64")
                                .join("SDL3.dll"),
                        );
                        let mut cur = Some(exe_dir);
                        for _ in 0..8 {
                            if let Some(dir) = cur {
                                push_candidate(dir.join("native").join("win-x64").join("SDL3.dll"));
                                cur = dir.parent();
                            }
                        }
                    }
                }

                if let Ok(cwd) = std::env::current_dir() {
                    let mut cur = Some(cwd.as_path());
                    for _ in 0..6 {
                        if let Some(dir) = cur {
                            push_candidate(dir.join("native").join("win-x64").join("SDL3.dll"));
                            cur = dir.parent();
                        }
                    }
                }

                for candidate in candidates {
                    if candidate.is_file() {
                        let wide = win32_ffi::path_to_wide_null(&candidate);
                        let handle = unsafe { LoadLibraryW(wide.as_ptr()) };
                        if !handle.is_null() {
                            module = handle;
                            loaded_from = candidate.to_string_lossy().into_owned();
                            break;
                        }
                    }
                }

                if module.is_null() {
                    let default_wide = win32_ffi::to_wide_null("SDL3.dll");
                    let handle = unsafe { LoadLibraryW(default_wide.as_ptr()) };
                    if handle.is_null() {
                        let err = unsafe { win32_ffi::GetLastError() };
                        return Err(format!(
                            "无法加载 SDL3.dll：{}（错误码 {err}）。请将 SDL3.dll 放在程序同目录或 native\\win-x64\\SDL3.dll。",
                            win32_ffi::format_win32_error(err)
                        ));
                    }
                    module = handle;
                    loaded_from = "SDL3.dll".to_string();
                }
            }

            unsafe fn resolve_req<T>(module: HMODULE, name: &str) -> Result<T, String> {
                let cname = CString::new(name).map_err(|e| e.to_string())?;
                let ptr = GetProcAddress(module, cname.as_ptr());
                if ptr.is_null() {
                    return Err(format!("SDL3.dll 缺少导出函数 {name}。"));
                }
                Ok(std::mem::transmute_copy(&ptr))
            }

            unsafe fn resolve_opt<T>(module: HMODULE, name: &str) -> Option<T> {
                let cname = CString::new(name).ok()?;
                let ptr = GetProcAddress(module, cname.as_ptr());
                if ptr.is_null() {
                    None
                } else {
                    Some(std::mem::transmute_copy(&ptr))
                }
            }

            let lib = unsafe {
                Self {
                    module,
                    loaded_from,
                    sdl_init: resolve_req(module, "SDL_Init")?,
                    sdl_quit: resolve_req(module, "SDL_Quit")?,
                    sdl_set_hint: resolve_req(module, "SDL_SetHint")?,
                    sdl_get_error: resolve_req(module, "SDL_GetError")?,
                    sdl_get_gamepads: resolve_req(module, "SDL_GetGamepads")?,
                    sdl_free: resolve_req(module, "SDL_free")?,
                    sdl_open_gamepad: resolve_req(module, "SDL_OpenGamepad")?,
                    sdl_close_gamepad: resolve_req(module, "SDL_CloseGamepad")?,
                    sdl_get_gamepad_name: resolve_req(module, "SDL_GetGamepadName")?,
                    sdl_get_gamepad_path: resolve_opt(module, "SDL_GetGamepadPath"),
                    sdl_get_gamepad_vendor_for_id: resolve_req(module, "SDL_GetGamepadVendorForID")?,
                    sdl_get_gamepad_product_for_id: resolve_req(module, "SDL_GetGamepadProductForID")?,
                    sdl_get_gamepad_name_for_id: resolve_req(module, "SDL_GetGamepadNameForID")?,
                    sdl_gamepad_connected: resolve_req(module, "SDL_GamepadConnected")?,
                    sdl_update_gamepads: resolve_req(module, "SDL_UpdateGamepads")?,
                    sdl_get_gamepad_button: resolve_req(module, "SDL_GetGamepadButton")?,
                    sdl_get_gamepad_axis: resolve_req(module, "SDL_GetGamepadAxis")?,
                    sdl_send_gamepad_effect: resolve_opt(module, "SDL_SendGamepadEffect"),
                    sdl_get_num_gamepad_touchpads: resolve_req(module, "SDL_GetNumGamepadTouchpads")?,
                    sdl_get_gamepad_touchpad_finger: resolve_req(module, "SDL_GetGamepadTouchpadFinger")?,
                    sdl_hid_open_path: resolve_opt(module, "SDL_hid_open_path"),
                    sdl_hid_write: resolve_opt(module, "SDL_hid_write"),
                    sdl_hid_send_feature_report: resolve_opt(module, "SDL_hid_send_feature_report"),
                    sdl_hid_close: resolve_opt(module, "SDL_hid_close"),
                }
            };
            Ok(Arc::new(lib))
        }
    }

    fn error_text(&self) -> String {
        #[cfg(windows)]
        unsafe {
            win32_ffi::c_utf8_ptr_to_string((self.sdl_get_error)()).unwrap_or_default()
        }
        #[cfg(not(windows))]
        String::new()
    }

    fn set_hint(&self, name: &str, value: &str) {
        if let (Ok(c_name), Ok(c_val)) = (CString::new(name), CString::new(value)) {
            unsafe {
                let _ = (self.sdl_set_hint)(c_name.as_ptr(), c_val.as_ptr());
            }
        }
    }
}

struct SdlHidOpener {
    lib: Arc<Sdl3Library>,
}

struct SdlHidHandle {
    lib: Arc<Sdl3Library>,
    dev: *mut c_void,
}

unsafe impl Send for SdlHidHandle {}

impl TritonHidHandle for SdlHidHandle {
    fn write_output(&mut self, report: &[u8]) -> bool {
        let Some(write_fn) = self.lib.sdl_hid_write else {
            return false;
        };
        let written = unsafe { write_fn(self.dev, report.as_ptr(), report.len()) };
        written >= report.len() as c_int
    }
}

impl Drop for SdlHidHandle {
    fn drop(&mut self) {
        if !self.dev.is_null() {
            if let Some(close_fn) = self.lib.sdl_hid_close {
                unsafe {
                    let _ = close_fn(self.dev);
                }
            }
        }
    }
}

impl TritonHidOpener for SdlHidOpener {
    fn open_path(&self, path: &str) -> Option<Box<dyn TritonHidHandle>> {
        let open_fn = self.lib.sdl_hid_open_path?;
        let _ = self.lib.sdl_hid_write?;
        let _ = self.lib.sdl_hid_close?;
        let c_path = CString::new(path).ok()?;
        let dev = unsafe { open_fn(c_path.as_ptr()) };
        if dev.is_null() {
            None
        } else {
            Some(Box::new(SdlHidHandle {
                lib: self.lib.clone(),
                dev,
            }))
        }
    }
}

/// 基于 SDL3 HIDAPI 的物理 Steam Controller 后端。
pub struct Sdl3ControllerBackend {
    custom_sdl_path: Option<PathBuf>,
    lib: Option<Arc<Sdl3Library>>,
    haptic_feedback: Arc<TritonHidHapticFeedback>,
    gamepad: *mut c_void,
    gamepad_path: Option<String>,
    initialized: bool,
    next_init_attempt_at: Option<Instant>,
    next_enumerate_at: Option<Instant>,
    touchpad_count: usize,
    // 只有 Triton 提供用于轻按的连续压力。旧款仍使用实体按压位。
    right_press: Option<bool>,
    device_name: String,
    last_error: Option<String>,
    lizard_restore_attempts: u32,
    lizard_restore_frames_sent: u32,
}

unsafe impl Send for Sdl3ControllerBackend {}

impl Sdl3ControllerBackend {
    /// 创建 SDL3 后端；`custom_sdl_path` 可选指定 `SDL3.dll` 文件或其所在目录。
    pub fn new(custom_sdl_path: Option<PathBuf>) -> Self {
        Self {
            custom_sdl_path,
            lib: None,
            haptic_feedback: Arc::new(TritonHidHapticFeedback::new()),
            gamepad: std::ptr::null_mut(),
            gamepad_path: None,
            initialized: false,
            next_init_attempt_at: None,
            next_enumerate_at: None,
            touchpad_count: 0,
            right_press: None,
            device_name: String::new(),
            last_error: None,
            lizard_restore_attempts: 0,
            lizard_restore_frames_sent: 0,
        }
    }

    /// 返回与当前手柄生命周期绑定的触觉反馈控制器。
    pub fn haptic_feedback(&self) -> Arc<TritonHidHapticFeedback> {
        self.haptic_feedback.clone()
    }

    /// 返回用于注入 `DeskMouseEngine` 的 `Arc<dyn IHapticFeedback>`。
    pub fn haptic_feedback_trait(&self) -> Arc<dyn IHapticFeedback> {
        self.haptic_feedback.clone()
    }

    /// 已加载的 `SDL3.dll` 路径说明（若尚未加载则为 `None`）。
    pub fn loaded_library_path(&self) -> Option<&str> {
        self.lib.as_ref().map(|l| l.loaded_from.as_str())
    }

    /// 当前是否已打开手柄。
    pub fn is_open(&self) -> bool {
        !self.gamepad.is_null()
    }

    /// Lizard Mode 恢复尝试次数（诊断用）。
    pub const fn lizard_restore_attempts(&self) -> u32 {
        self.lizard_restore_attempts
    }

    /// Lizard Mode 恢复帧成功发送的条数（诊断用）。
    pub const fn lizard_restore_frames_sent(&self) -> u32 {
        self.lizard_restore_frames_sent
    }

    fn try_initialize(&mut self) -> bool {
        let lib = match self.lib.clone() {
            Some(existing) => existing,
            None => match Sdl3Library::load(self.custom_sdl_path.as_deref()) {
                Ok(loaded) => {
                    self.lib = Some(loaded.clone());
                    loaded
                }
                Err(err) => {
                    self.last_error = Some(err);
                    return false;
                }
            },
        };

        // 在 SDL_Init 之前设置必备 hints
        lib.set_hint("SDL_JOYSTICK_ALLOW_BACKGROUND_EVENTS", "1");
        lib.set_hint("SDL_JOYSTICK_HIDAPI_STEAM", "1");
        lib.set_hint("SDL_JOYSTICK_HIDAPI_STEAM_HOME_LED", "0");
        lib.set_hint("SDL_JOYSTICK_HIDAPI", "1");
        lib.set_hint("SDL_HINT_JOYSTICK_HIDAPI_STEAM", "1");

        let ok = unsafe { (lib.sdl_init)(SDL_INIT_GAMEPAD) } != 0;
        if !ok {
            self.last_error = Some(format!("SDL 初始化失败：{}", lib.error_text()));
            return false;
        }

        self.initialized = true;
        self.last_error = None;
        self.next_enumerate_at = None;
        true
    }

    fn try_discover_and_open(&mut self) {
        let Some(lib) = self.lib.clone() else {
            return;
        };

        let mut count: c_int = 0;
        let list = unsafe { (lib.sdl_get_gamepads)(&mut count) };
        if list.is_null() || count <= 0 {
            if !list.is_null() {
                unsafe {
                    (lib.sdl_free)(list.cast::<c_void>());
                }
            }
            self.last_error = None;
            return;
        }

        let mut open_error: Option<String> = None;
        let ids = unsafe { std::slice::from_raw_parts(list, count as usize) }.to_vec();
        unsafe {
            (lib.sdl_free)(list.cast::<c_void>());
        }

        for instance_id in ids {
            let vendor = unsafe { (lib.sdl_get_gamepad_vendor_for_id)(instance_id) };
            let product = unsafe { (lib.sdl_get_gamepad_product_for_id)(instance_id) };
            #[cfg(windows)]
            let name = unsafe {
                win32_ffi::c_utf8_ptr_to_string((lib.sdl_get_gamepad_name_for_id)(instance_id))
            };
            #[cfg(not(windows))]
            let name: Option<String> = None;

            if !is_physical_steam_controller(vendor, product, name.as_deref()) {
                continue;
            }

            let pad = unsafe { (lib.sdl_open_gamepad)(instance_id) };
            if pad.is_null() {
                open_error = Some(format!("打开 Steam Controller 失败：{}", lib.error_text()));
                continue;
            }

            #[cfg(windows)]
            let pad_name = unsafe {
                win32_ffi::c_utf8_ptr_to_string((lib.sdl_get_gamepad_name)(pad))
            }
            .filter(|s| !s.trim().is_empty())
            .unwrap_or_else(|| "Steam Controller".to_string());
            #[cfg(not(windows))]
            let pad_name = "Steam Controller".to_string();

            let tp_count = unsafe { (lib.sdl_get_num_gamepad_touchpads)(pad) };
            self.touchpad_count = if tp_count > 0 { tp_count as usize } else { 0 };
            self.device_name = pad_name;
            self.right_press = matches!(product, 0x1302..=0x1305).then_some(false);

            #[cfg(windows)]
            let path = lib.sdl_get_gamepad_path.and_then(|f| unsafe {
                win32_ffi::c_utf8_ptr_to_string(f(pad))
            });
            #[cfg(not(windows))]
            let path: Option<String> = None;

            self.gamepad_path = path.clone();
            if lib.sdl_hid_open_path.is_some() && lib.sdl_hid_write.is_some() {
                self.haptic_feedback.attach_with_opener(
                    path.as_deref(),
                    Arc::new(SdlHidOpener { lib: lib.clone() }),
                );
            } else {
                self.haptic_feedback.attach(path.as_deref());
            }

            self.gamepad = pad;
            self.last_error = None;
            return;
        }

        self.last_error = open_error;
    }

    fn read_raw_sdl_button_mask(&self, lib: &Sdl3Library) -> u32 {
        let mut mask = 0u32;
        for sdl_btn in 0..ControllerState::RAW_SDL_BUTTON_COUNT {
            let pressed = unsafe { (lib.sdl_get_gamepad_button)(self.gamepad, sdl_btn as c_int) };
            if pressed != 0 {
                mask |= 1u32 << sdl_btn;
            }
        }
        mask
    }

    fn map_buttons(&mut self, raw_mask: u32, right: TouchpadState) -> ControllerButton {
        let mut buttons = ControllerButton::NONE;
        for &(sdl_btn, btn) in BUTTON_MAP {
            if (raw_mask & (1u32 << sdl_btn)) != 0 {
                buttons |= btn;
            }
        }
        if let Some(held) = &mut self.right_press {
            let click = ControllerButton::RIGHT_TRACKPAD_CLICK;
            *held = right.light_pressed(buttons.contains(click), *held);
            if *held {
                buttons |= click;
            }
        }
        buttons
    }

    fn read_touchpad(&self, lib: &Sdl3Library, index: usize) -> TouchpadState {
        if self.gamepad.is_null() || index >= self.touchpad_count {
            return TouchpadState::UP;
        }

        let mut down: u8 = 0;
        let mut x: f32 = 0.0;
        let mut y: f32 = 0.0;
        let mut pressure: f32 = 0.0;

        let ok = unsafe {
            (lib.sdl_get_gamepad_touchpad_finger)(
                self.gamepad,
                index as c_int,
                0,
                &mut down,
                &mut x,
                &mut y,
                &mut pressure,
            )
        };
        if ok == 0 {
            TouchpadState::UP
        } else {
            TouchpadState::new(down != 0, f64::from(x), f64::from(y), f64::from(pressure))
        }
    }

    fn try_restore_lizard_mode(&mut self) {
        if self.gamepad.is_null() {
            return;
        }

        self.lizard_restore_attempts = self.lizard_restore_attempts.saturating_add(1);
        let frames = lizard::create_frames();
        let lib_opt = self.lib.clone();
        let mut sent_this_attempt = 0u32;

        for frame in &frames {
            let mut sent = false;
            if let Some(ref lib) = lib_opt {
                if let Some(send_effect) = lib.sdl_send_gamepad_effect {
                    sent = unsafe {
                        send_effect(self.gamepad, frame.as_ptr().cast::<c_void>(), frame.len() as c_int)
                    } != 0;
                }

                if !sent {
                    if let (Some(ref path), Some(open_fn), Some(feat_fn), Some(close_fn)) = (
                        &self.gamepad_path,
                        lib.sdl_hid_open_path,
                        lib.sdl_hid_send_feature_report,
                        lib.sdl_hid_close,
                    ) {
                        if let Ok(c_path) = CString::new(path.as_str()) {
                            let dev = unsafe { open_fn(c_path.as_ptr()) };
                            if !dev.is_null() {
                                sent = unsafe { feat_fn(dev, frame.as_ptr(), frame.len()) } >= 0;
                                unsafe {
                                    let _ = close_fn(dev);
                                }
                            }
                        }
                    }
                }
            }

            if sent {
                sent_this_attempt = sent_this_attempt.saturating_add(1);
                self.lizard_restore_frames_sent = self.lizard_restore_frames_sent.saturating_add(1);
            }
        }

        if sent_this_attempt == 0 {
            let sent_via_win32 =
                send_lizard_mode_restore_via_hid_feature(self.gamepad_path.as_deref());
            self.lizard_restore_frames_sent = self.lizard_restore_frames_sent
                .saturating_add(sent_via_win32 as u32);
        }
    }

    fn close_gamepad_only(&mut self) {
        self.haptic_feedback.detach();

        if !self.gamepad.is_null() {
            if let Some(ref lib) = self.lib {
                unsafe {
                    (lib.sdl_close_gamepad)(self.gamepad);
                }
            }
            self.gamepad = std::ptr::null_mut();
        }
        self.gamepad_path = None;
        self.device_name.clear();
        self.touchpad_count = 0;
        self.right_press = None;
    }
}

impl Drop for Sdl3ControllerBackend {
    fn drop(&mut self) {
        self.close_gamepad_only();
        if self.initialized {
            if let Some(ref lib) = self.lib {
                unsafe {
                    (lib.sdl_quit)();
                }
            }
            self.initialized = false;
        }
    }
}

impl IControllerBackend for Sdl3ControllerBackend {
    fn poll(&mut self) -> ControllerState {
        if !self.initialized {
            let now = Instant::now();
            if let Some(next_at) = self.next_init_attempt_at {
                if now < next_at {
                    return ControllerState::disconnected();
                }
            }
            if !self.try_initialize() {
                self.next_init_attempt_at = Some(Instant::now() + INIT_RETRY_INTERVAL);
                return ControllerState::disconnected();
            }
        }

        let Some(lib) = self.lib.clone() else {
            return ControllerState::disconnected();
        };

        unsafe {
            (lib.sdl_update_gamepads)();
        }

        if !self.gamepad.is_null() && unsafe { (lib.sdl_gamepad_connected)(self.gamepad) } == 0 {
            self.close_gamepad_only();
        }

        if self.gamepad.is_null() {
            let now = Instant::now();
            let due = self.next_enumerate_at.is_none_or(|next_at| now >= next_at);
            if due {
                self.next_enumerate_at = Some(now + ENUMERATE_INTERVAL);
                self.try_discover_and_open();
            }

            if self.gamepad.is_null() {
                return ControllerState::disconnected();
            }
        }

        let raw_mask = self.read_raw_sdl_button_mask(&lib);
        let left = self.read_touchpad(&lib, 0);
        let right = self.read_touchpad(&lib, 1);
        let buttons = self.map_buttons(raw_mask, right);

        let left_trigger = normalize_trigger(unsafe {
            (lib.sdl_get_gamepad_axis)(self.gamepad, SDL_AXIS_LEFT_TRIGGER)
        });
        let right_trigger = normalize_trigger(unsafe {
            (lib.sdl_get_gamepad_axis)(self.gamepad, SDL_AXIS_RIGHT_TRIGGER)
        });
        let right_stick_x = normalize_stick(unsafe {
            (lib.sdl_get_gamepad_axis)(self.gamepad, SDL_AXIS_RIGHT_X)
        });
        let right_stick_y = normalize_stick(unsafe {
            (lib.sdl_get_gamepad_axis)(self.gamepad, SDL_AXIS_RIGHT_Y)
        });

        let mut snapshot =
            ControllerState::connected(self.device_name.clone(), buttons, left, right);
        snapshot.left_trigger = left_trigger;
        snapshot.right_trigger = right_trigger;
        snapshot.right_stick_x = right_stick_x;
        snapshot.right_stick_y = right_stick_y;
        snapshot.raw_sdl_button_mask = raw_mask;
        snapshot
    }

    fn release(&mut self, reason: ControllerReleaseReason, restore_lizard_mode: bool) {
        if lizard::should_restore(reason, restore_lizard_mode) {
            self.try_restore_lizard_mode();
        }

        self.close_gamepad_only();
        if self.initialized {
            if let Some(ref lib) = self.lib {
                unsafe {
                    (lib.sdl_quit)();
                }
            }
            self.initialized = false;
        }
        self.last_error = None;
        self.next_init_attempt_at = None;
        self.next_enumerate_at = None;
    }

    fn last_error(&self) -> Option<&str> {
        self.last_error.as_deref()
    }
}

/// `probe` 子命令的采集结果。
#[derive(Debug, Clone, PartialEq)]
pub struct ControllerProbeResult {
    pub seconds: f64,
    pub poll_count: usize,
    pub connected: bool,
    pub device_name: String,
    pub buttons: Vec<String>,
    pub raw_sdl_buttons: Vec<usize>,
    pub left_touchpad: TouchpadState,
    pub right_touchpad: TouchpadState,
    pub left_touchpad_max_pressure: f64,
    pub right_touchpad_max_pressure: f64,
    pub last_error: Option<String>,
}

/// 加载真实 SDL3 后端并采样指定秒数，结束后自动安全释放（`YieldToSteam`, `restore_lizard_mode=false`）。
pub fn probe_controllers(seconds: f64) -> ControllerProbeResult {
    let mut backend = Sdl3ControllerBackend::new(None);
    probe_controllers_with_backend(&mut backend, seconds)
}

/// 使用可注入的 [`IControllerBackend`] 执行采样（便于离线测试）。
pub fn probe_controllers_with_backend<B: IControllerBackend>(
    backend: &mut B,
    seconds: f64,
) -> ControllerProbeResult {
    let clamped_seconds = if seconds.is_finite() {
        seconds.clamp(0.01, 30.0)
    } else {
        0.01
    };
    let duration = Duration::from_secs_f64(clamped_seconds);
    let started = Instant::now();

    let mut poll_count = 0usize;
    let mut connected = false;
    let mut device_name = String::new();
    let mut pressed_union = ControllerButton::NONE;
    let mut raw_mask_union = 0u32;
    let mut last_left = TouchpadState::UP;
    let mut last_right = TouchpadState::UP;
    let mut left_max_pressure = 0.0f64;
    let mut right_max_pressure = 0.0f64;

    loop {
        let state = backend.poll();
        poll_count += 1;

        if state.connected {
            connected = true;
            if !state.device_name.trim().is_empty() {
                device_name = state.device_name.clone();
            }
            pressed_union |= state.buttons;
            raw_mask_union |= state.raw_sdl_button_mask;
            last_left = state.left_touchpad;
            last_right = state.right_touchpad;
            if state.left_touchpad.pressure > left_max_pressure {
                left_max_pressure = state.left_touchpad.pressure;
            }
            if state.right_touchpad.pressure > right_max_pressure {
                right_max_pressure = state.right_touchpad.pressure;
            }
        }

        let elapsed = started.elapsed();
        if elapsed >= duration {
            break;
        }
        let remaining = duration.saturating_sub(elapsed);
        std::thread::sleep(remaining.min(PROBE_POLL_INTERVAL));
    }

    let last_error = backend.last_error().map(str::to_string);
    backend.release(ControllerReleaseReason::YieldToSteam, false);

    let mut buttons = Vec::new();
    for &btn in ControllerButtonCatalog::all() {
        if pressed_union.contains(btn) {
            buttons.push(ControllerButtonCatalog::get_canonical_name(btn).to_string());
        }
    }

    let mut raw_sdl_buttons = Vec::new();
    for idx in 0..ControllerState::RAW_SDL_BUTTON_COUNT {
        if (raw_mask_union & (1u32 << idx)) != 0 {
            raw_sdl_buttons.push(idx);
        }
    }

    ControllerProbeResult {
        seconds,
        poll_count,
        connected,
        device_name,
        buttons,
        raw_sdl_buttons,
        left_touchpad: last_left,
        right_touchpad: last_right,
        left_touchpad_max_pressure: left_max_pressure,
        right_touchpad_max_pressure: right_max_pressure,
        last_error,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn right_pressure_and_hardware_share_one_press() {
        let mut backend = Sdl3ControllerBackend::new(None);
        let pad = |p| TouchpadState::new(true, 0.5, 0.5, p);
        let click = ControllerButton::RIGHT_TRACKPAD_CLICK;
        assert!(!backend.map_buttons(0, pad(1.0)).contains(click));
        backend.right_press = Some(false);
        for (raw, pressure, expected) in [
            (0, 0.079, false), (0, 0.08, true), (1 << 21, 0.4, true),
            (0, 0.035, true), (0, 0.034, false), (1 << 21, 0.0, true),
            (0, f64::NAN, false), (0, 0.08, true),
        ] {
            assert_eq!(backend.map_buttons(raw, pad(pressure)).contains(click), expected);
        }
        assert!(!backend.map_buttons(0, TouchpadState::UP).contains(click));
        backend.close_gamepad_only();
        assert!(!backend.map_buttons(0, pad(0.1)).contains(click));
    }
}
