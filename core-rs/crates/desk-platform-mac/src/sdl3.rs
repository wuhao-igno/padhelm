//! macOS SDL3 动态加载后端（`dlopen("libSDL3.dylib")`）与独立后台线程 Triton `0x82` LRA 触觉反馈。
//!
//! 关键工程细节（严格对齐 `docs/macos-port-guide.md`）：
//! - 在 `SDL_Init` 前设置 `SDL_HINT_MAC_BACKGROUND_APP=1`、`SDL_HINT_JOYSTICK_ALLOW_BACKGROUND_EVENTS=1`、
//!   `SDL_HINT_JOYSTICK_HIDAPI_STEAM=1`、`SDL_HINT_JOYSTICK_HIDAPI_STEAM_HOME_LED=0`，防止 Dock 弹跳或抢焦点；
//! - 每次轮询泵一次 `SDL_PumpEvents()` 与主线程 `CFRunLoopRunInMode`，驱动无窗口后台的 `IOHIDManager` 热插拔；
//! - 触觉发送运行在独立后台线程，采用 `HapticPendingSlots` 防 BLE 同步阻塞，`SDL_hid_write` 按 `written >= report.len()` 判成功。

use std::ffi::{c_char, c_int, c_void, CString};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Condvar, Mutex};
use std::thread::{self, JoinHandle};
use std::time::{Duration, Instant};

use desk_core::config::TrackpadHapticStrength;
use desk_core::input::haptics::{HapticPendingSlots, TrackpadHapticPulse};
use desk_core::input::lizard;
use desk_core::input::{
    is_physical_steam_controller, normalize_stick, normalize_trigger, ControllerButton,
    ControllerButtonCatalog, ControllerReleaseReason, ControllerState, IControllerBackend,
    IHapticFeedback, TouchpadState, TrackpadSide,
};

#[cfg(target_os = "macos")]
use crate::mac_ffi::{self, dlclose, dlerror, dlopen, dlsym, RTLD_LOCAL, RTLD_NOW};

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
type FnSdlPumpEvents = unsafe extern "C" fn();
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

/// 计算 macOS 端 `libSDL3.dylib` 的候选搜索路径（按优先级排序，可离线单测）。
pub fn build_sdl3_search_candidates(
    custom_path: Option<&Path>,
    exe_dir: Option<&Path>,
) -> Vec<PathBuf> {
    let mut out = Vec::new();
    if let Some(custom) = custom_path {
        if custom.is_dir() {
            out.push(custom.join("libSDL3.dylib"));
        } else {
            out.push(custom.to_path_buf());
        }
        return out;
    }

    if let Some(dir) = exe_dir {
        // 1) .app/Contents/Frameworks/libSDL3.dylib
        if let Some(contents) = dir.parent() {
            out.push(contents.join("Frameworks").join("libSDL3.dylib"));
        }
        // 2) 同目录 libSDL3.dylib
        out.push(dir.join("libSDL3.dylib"));
    }

    // 3) Homebrew（Apple Silicon / Intel）与动态库默认搜索名
    out.push(PathBuf::from("/opt/homebrew/lib/libSDL3.dylib"));
    out.push(PathBuf::from("/usr/local/lib/libSDL3.dylib"));
    out.push(PathBuf::from("libSDL3.dylib"));
    out
}

#[allow(dead_code)]
struct Sdl3Library {
    #[cfg(target_os = "macos")]
    handle: *mut c_void,
    loaded_from: String,
    sdl_init: FnSdlInit,
    sdl_quit: FnSdlQuit,
    sdl_set_hint: FnSdlSetHint,
    sdl_get_error: FnSdlGetError,
    sdl_pump_events: Option<FnSdlPumpEvents>,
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
        #[cfg(target_os = "macos")]
        if !self.handle.is_null() {
            unsafe {
                let _ = dlclose(self.handle);
            }
        }
    }
}

impl Sdl3Library {
    fn load(custom_path: Option<&Path>) -> Result<Arc<Self>, String> {
        #[cfg(not(target_os = "macos"))]
        {
            let _ = custom_path;
            Err("macOS SDL3 动态加载仅支持 macOS。".to_string())
        }

        #[cfg(target_os = "macos")]
        {
            let exe_dir = std::env::current_exe()
                .ok()
                .and_then(|p| p.parent().map(Path::to_path_buf));
            let candidates = build_sdl3_search_candidates(custom_path, exe_dir.as_deref());

            let mut handle: *mut c_void = std::ptr::null_mut();
            let mut loaded_from = String::new();
            let mut last_err = String::new();

            for cand in &candidates {
                let raw = cand.to_string_lossy();
                let Ok(cpath) = CString::new(raw.as_bytes()) else {
                    continue;
                };
                let h = unsafe { dlopen(cpath.as_ptr(), RTLD_NOW | RTLD_LOCAL) };
                if !h.is_null() {
                    handle = h;
                    loaded_from = raw.into_owned();
                    break;
                }
                last_err = unsafe { mac_ffi::c_utf8_ptr_to_string(dlerror()).unwrap_or_default() };
            }

            if handle.is_null() {
                return Err(format!(
                    "无法加载 libSDL3.dylib（已尝试 {} 处候选路径，请通过 brew install sdl3 或内嵌 Frameworks 提供）：{last_err}",
                    candidates.len()
                ));
            }

            unsafe fn resolve_req<T>(handle: *mut c_void, name: &str) -> Result<T, String> {
                let cname = CString::new(name).map_err(|_| format!("符号名无效：{name}"))?;
                let ptr = dlsym(handle, cname.as_ptr());
                if ptr.is_null() {
                    return Err(format!("libSDL3.dylib 缺少必需符号 {name}。"));
                }
                Ok(std::mem::transmute_copy(&ptr))
            }

            unsafe fn resolve_opt<T>(handle: *mut c_void, name: &str) -> Option<T> {
                let cname = CString::new(name).ok()?;
                let ptr = dlsym(handle, cname.as_ptr());
                if ptr.is_null() {
                    None
                } else {
                    Some(std::mem::transmute_copy(&ptr))
                }
            }

            let lib = unsafe {
                Self {
                    handle,
                    loaded_from,
                    sdl_init: resolve_req(handle, "SDL_Init")?,
                    sdl_quit: resolve_req(handle, "SDL_Quit")?,
                    sdl_set_hint: resolve_req(handle, "SDL_SetHint")?,
                    sdl_get_error: resolve_req(handle, "SDL_GetError")?,
                    sdl_pump_events: resolve_opt(handle, "SDL_PumpEvents"),
                    sdl_get_gamepads: resolve_req(handle, "SDL_GetGamepads")?,
                    sdl_free: resolve_req(handle, "SDL_free")?,
                    sdl_open_gamepad: resolve_req(handle, "SDL_OpenGamepad")?,
                    sdl_close_gamepad: resolve_req(handle, "SDL_CloseGamepad")?,
                    sdl_get_gamepad_name: resolve_req(handle, "SDL_GetGamepadName")?,
                    sdl_get_gamepad_path: resolve_opt(handle, "SDL_GetGamepadPath"),
                    sdl_get_gamepad_vendor_for_id: resolve_req(
                        handle,
                        "SDL_GetGamepadVendorForID",
                    )?,
                    sdl_get_gamepad_product_for_id: resolve_req(
                        handle,
                        "SDL_GetGamepadProductForID",
                    )?,
                    sdl_get_gamepad_name_for_id: resolve_req(handle, "SDL_GetGamepadNameForID")?,
                    sdl_gamepad_connected: resolve_req(handle, "SDL_GamepadConnected")?,
                    sdl_update_gamepads: resolve_req(handle, "SDL_UpdateGamepads")?,
                    sdl_get_gamepad_button: resolve_req(handle, "SDL_GetGamepadButton")?,
                    sdl_get_gamepad_axis: resolve_req(handle, "SDL_GetGamepadAxis")?,
                    sdl_get_num_gamepad_touchpads: resolve_req(
                        handle,
                        "SDL_GetNumGamepadTouchpads",
                    )?,
                    sdl_get_gamepad_touchpad_finger: resolve_req(
                        handle,
                        "SDL_GetGamepadTouchpadFinger",
                    )?,
                    sdl_hid_open_path: resolve_opt(handle, "SDL_hid_open_path"),
                    sdl_hid_write: resolve_opt(handle, "SDL_hid_write"),
                    sdl_hid_send_feature_report: resolve_opt(handle, "SDL_hid_send_feature_report"),
                    sdl_hid_close: resolve_opt(handle, "SDL_hid_close"),
                }
            };
            Ok(Arc::new(lib))
        }
    }

    fn set_hint(&self, name: &str, value: &str) {
        if let (Ok(c_name), Ok(c_val)) = (CString::new(name), CString::new(value)) {
            unsafe {
                let _ = (self.sdl_set_hint)(c_name.as_ptr(), c_val.as_ptr());
            }
        }
    }

    #[cfg(target_os = "macos")]
    fn error_text(&self) -> String {
        unsafe { mac_ffi::c_utf8_ptr_to_string((self.sdl_get_error)()).unwrap_or_default() }
    }
}

// -------------------------------------------------------------------------
// 独立后台线程 Triton 0x82 触觉反馈（防 BLE 同步 IOHIDDeviceSetReport 阻塞）
// -------------------------------------------------------------------------

struct MacHapticShared {
    slots: Mutex<HapticPendingSlots>,
    cv: Condvar,
    stop: AtomicBool,
    enabled: AtomicBool,
    target: Mutex<Option<(Arc<Sdl3Library>, String)>>,
}

/// macOS 独立后台线程 Triton `0x82` LRA 触觉反馈器。
pub struct TritonMacHapticFeedback {
    shared: Arc<MacHapticShared>,
    worker: Mutex<Option<JoinHandle<()>>>,
}

impl TritonMacHapticFeedback {
    /// 创建触觉发送器并启动后台线程。
    pub fn new() -> Arc<Self> {
        let shared = Arc::new(MacHapticShared {
            slots: Mutex::new(HapticPendingSlots::new()),
            cv: Condvar::new(),
            stop: AtomicBool::new(false),
            enabled: AtomicBool::new(false),
            target: Mutex::new(None),
        });

        let worker_shared = shared.clone();
        let handle = thread::Builder::new()
            .name("desk-mac-triton-haptics".to_string())
            .spawn(move || run_mac_haptic_worker(worker_shared))
            .ok();

        Arc::new(Self {
            shared,
            worker: Mutex::new(handle),
        })
    }

    fn attach(&self, lib: Arc<Sdl3Library>, path: String) {
        if let Ok(mut guard) = self.shared.target.lock() {
            *guard = Some((lib, path));
        }
        self.shared.enabled.store(true, Ordering::Release);
    }

    fn detach(&self) {
        self.shared.enabled.store(false, Ordering::Release);
        if let Ok(mut guard) = self.shared.target.lock() {
            *guard = None;
        }
        if let Ok(mut slots) = self.shared.slots.lock() {
            slots.clear();
        }
        self.shared.cv.notify_one();
    }

    fn enqueue(&self, pulse: TrackpadHapticPulse) {
        if !self.shared.enabled.load(Ordering::Acquire) {
            return;
        }
        if let Ok(mut slots) = self.shared.slots.lock() {
            slots.enqueue(pulse);
            self.shared.cv.notify_one();
        }
    }
}

impl IHapticFeedback for TritonMacHapticFeedback {
    fn pulse_trackpad_tick(&self, side: TrackpadSide, strength: TrackpadHapticStrength) {
        self.enqueue(TrackpadHapticPulse::tick(side, strength));
    }

    fn pulse_trackpad_click(&self, side: TrackpadSide, strength: TrackpadHapticStrength) {
        self.enqueue(TrackpadHapticPulse::click_strong(side, strength));
    }

    fn pulse_radial_selection_changed(&self, strength: TrackpadHapticStrength) {
        self.enqueue(TrackpadHapticPulse::radial_selection(strength));
    }
}

impl Drop for TritonMacHapticFeedback {
    fn drop(&mut self) {
        self.shared.stop.store(true, Ordering::Release);
        self.shared.enabled.store(false, Ordering::Release);
        self.shared.cv.notify_all();
        if let Ok(mut guard) = self.worker.lock() {
            if let Some(join) = guard.take() {
                let _ = join.join();
            }
        }
    }
}

fn run_mac_haptic_worker(shared: Arc<MacHapticShared>) {
    let mut open_dev: Option<(Arc<Sdl3Library>, String, *mut c_void)> = None;

    let close_open = |slot: &mut Option<(Arc<Sdl3Library>, String, *mut c_void)>| {
        if let Some((lib, _, dev)) = slot.take() {
            if !dev.is_null() {
                if let Some(close_fn) = lib.sdl_hid_close {
                    unsafe {
                        let _ = close_fn(dev);
                    }
                }
            }
        }
    };

    'outer: loop {
        let pulse = {
            let Ok(mut guard) = shared.slots.lock() else {
                break 'outer;
            };
            while !guard.has_pending() && !shared.stop.load(Ordering::Acquire) {
                if !shared.enabled.load(Ordering::Acquire) {
                    close_open(&mut open_dev);
                }
                let Ok((g, _)) = shared.cv.wait_timeout(guard, Duration::from_millis(200)) else {
                    break 'outer;
                };
                guard = g;
            }
            if shared.stop.load(Ordering::Acquire) {
                break 'outer;
            }
            guard.try_dequeue()
        };

        if !shared.enabled.load(Ordering::Acquire) {
            close_open(&mut open_dev);
            continue;
        }
        let Some(pulse) = pulse else {
            continue;
        };

        let desired = shared.target.lock().ok().and_then(|g| g.clone());
        let Some((lib, path)) = desired else {
            close_open(&mut open_dev);
            continue;
        };

        let need_reopen = open_dev
            .as_ref()
            .is_none_or(|(_, opened_path, _)| opened_path != &path);
        if need_reopen {
            close_open(&mut open_dev);
            if let (Some(open_fn), Some(_), Ok(cpath)) = (
                lib.sdl_hid_open_path,
                lib.sdl_hid_write,
                CString::new(path.as_bytes()),
            ) {
                let dev = unsafe { open_fn(cpath.as_ptr()) };
                if !dev.is_null() {
                    open_dev = Some((lib, path, dev));
                }
            }
        }

        if let Some((ref lib, _, dev)) = open_dev {
            if let Some(write_fn) = lib.sdl_hid_write {
                let report = pulse.to_report();
                let written = unsafe { write_fn(dev, report.as_ptr(), report.len()) };
                // macOS IOHIDDeviceSetReport 返回实际写入字节数（4），按 >= report.len() 判成功
                if written < report.len() as c_int {
                    close_open(&mut open_dev);
                }
            }
        }
    }

    close_open(&mut open_dev);
}

// -------------------------------------------------------------------------
// macOS SDL3 控制器后端（IControllerBackend）
// -------------------------------------------------------------------------

/// 基于 `libSDL3.dylib` 的 macOS 物理 Steam Controller（Triton）后端。
pub struct MacSdl3ControllerBackend {
    custom_sdl_path: Option<PathBuf>,
    lib: Option<Arc<Sdl3Library>>,
    haptic_feedback: Arc<TritonMacHapticFeedback>,
    gamepad: *mut c_void,
    gamepad_path: Option<String>,
    initialized: bool,
    next_init_attempt_at: Option<Instant>,
    next_enumerate_at: Option<Instant>,
    touchpad_count: usize,
    device_name: String,
    last_error: Option<String>,
}

unsafe impl Send for MacSdl3ControllerBackend {}

impl MacSdl3ControllerBackend {
    /// 创建 macOS SDL3 后端；`custom_sdl_path` 可选指定 `libSDL3.dylib` 文件或目录。
    pub fn new(custom_sdl_path: Option<PathBuf>) -> Self {
        Self {
            custom_sdl_path,
            lib: None,
            haptic_feedback: TritonMacHapticFeedback::new(),
            gamepad: std::ptr::null_mut(),
            gamepad_path: None,
            initialized: false,
            next_init_attempt_at: None,
            next_enumerate_at: None,
            touchpad_count: 0,
            device_name: String::new(),
            last_error: None,
        }
    }

    /// 返回触觉反馈 Trait 句柄供 `DeskMouseEngine` 注入。
    pub fn haptic_feedback_trait(&self) -> Arc<dyn IHapticFeedback> {
        self.haptic_feedback.clone()
    }

    fn ensure_initialized(&mut self) -> bool {
        if self.initialized && self.lib.is_some() {
            return true;
        }
        let now = Instant::now();
        if self.next_init_attempt_at.is_some_and(|t| now < t) {
            return false;
        }
        self.next_init_attempt_at = Some(now + INIT_RETRY_INTERVAL);

        let lib = match Sdl3Library::load(self.custom_sdl_path.as_deref()) {
            Ok(lib) => lib,
            Err(err) => {
                self.last_error = Some(err);
                return false;
            }
        };

        // macOS 无窗口后台常驻必需的 4 条 SDL3 Hint
        lib.set_hint("SDL_JOYSTICK_ALLOW_BACKGROUND_EVENTS", "1");
        lib.set_hint("SDL_JOYSTICK_HIDAPI_STEAM", "1");
        lib.set_hint("SDL_JOYSTICK_HIDAPI_STEAM_HOME_LED", "0");
        lib.set_hint("SDL_MAC_BACKGROUND_APP", "1");

        let ok = unsafe { (lib.sdl_init)(SDL_INIT_GAMEPAD) != 0 };
        if !ok {
            #[cfg(target_os = "macos")]
            let detail = lib.error_text();
            #[cfg(not(target_os = "macos"))]
            let detail = String::new();
            self.last_error = Some(format!("SDL_Init(SDL_INIT_GAMEPAD) 失败：{detail}"));
            return false;
        }

        self.lib = Some(lib);
        self.initialized = true;
        self.last_error = None;
        true
    }

    fn close_gamepad(&mut self) {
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
        self.touchpad_count = 0;
        self.device_name.clear();
    }

    fn send_lizard_restore_frames(&self) {
        let Some(ref lib) = self.lib else {
            return;
        };
        let Some(ref path) = self.gamepad_path else {
            return;
        };
        let (Some(open_fn), Some(send_feat), Some(close_fn)) = (
            lib.sdl_hid_open_path,
            lib.sdl_hid_send_feature_report,
            lib.sdl_hid_close,
        ) else {
            return;
        };
        let Ok(cpath) = CString::new(path.as_bytes()) else {
            return;
        };
        let dev = unsafe { open_fn(cpath.as_ptr()) };
        if dev.is_null() {
            return;
        }
        for frame in lizard::create_frames() {
            unsafe {
                let _ = send_feat(dev, frame.as_ptr(), frame.len());
            }
        }
        unsafe {
            let _ = close_fn(dev);
        }
    }

    fn try_open_physical_controller(&mut self) {
        let Some(lib) = self.lib.clone() else {
            return;
        };
        let mut count: c_int = 0;
        let ids_ptr = unsafe { (lib.sdl_get_gamepads)(&mut count) };
        if ids_ptr.is_null() || count <= 0 {
            if !ids_ptr.is_null() {
                unsafe {
                    (lib.sdl_free)(ids_ptr.cast());
                }
            }
            return;
        }

        let ids = unsafe { std::slice::from_raw_parts(ids_ptr, count as usize).to_vec() };
        unsafe {
            (lib.sdl_free)(ids_ptr.cast());
        }

        for id in ids {
            let vid = unsafe { (lib.sdl_get_gamepad_vendor_for_id)(id) };
            let pid = unsafe { (lib.sdl_get_gamepad_product_for_id)(id) };
            let name_opt = unsafe {
                let ptr = (lib.sdl_get_gamepad_name_for_id)(id);
                if ptr.is_null() {
                    None
                } else {
                    Some(std::ffi::CStr::from_ptr(ptr).to_string_lossy().into_owned())
                }
            };
            if !is_physical_steam_controller(vid, pid, name_opt.as_deref()) {
                continue;
            }

            let gp = unsafe { (lib.sdl_open_gamepad)(id) };
            if gp.is_null() {
                continue;
            }

            let dev_name = unsafe {
                let ptr = (lib.sdl_get_gamepad_name)(gp);
                if ptr.is_null() {
                    name_opt.unwrap_or_else(|| "Steam Controller".to_string())
                } else {
                    std::ffi::CStr::from_ptr(ptr).to_string_lossy().into_owned()
                }
            };
            let path = lib.sdl_get_gamepad_path.and_then(|f| unsafe {
                let ptr = f(gp);
                if ptr.is_null() {
                    None
                } else {
                    Some(std::ffi::CStr::from_ptr(ptr).to_string_lossy().into_owned())
                }
            });
            let tp_count = unsafe { (lib.sdl_get_num_gamepad_touchpads)(gp).max(0) as usize };

            self.gamepad = gp;
            self.device_name = dev_name;
            self.touchpad_count = tp_count;
            self.gamepad_path = path.clone();
            if let Some(p) = path {
                self.haptic_feedback.attach(lib, p);
            }
            return;
        }
    }
}

impl Default for MacSdl3ControllerBackend {
    fn default() -> Self {
        Self::new(None)
    }
}

impl IControllerBackend for MacSdl3ControllerBackend {
    fn poll(&mut self) -> ControllerState {
        if !self.ensure_initialized() {
            return ControllerState::disconnected();
        }
        let Some(lib) = self.lib.clone() else {
            return ControllerState::disconnected();
        };

        // 泵主线程 CFRunLoop 与 SDL 事件，保障无窗口后台热插拔生效
        #[cfg(target_os = "macos")]
        mac_ffi::pump_main_run_loop_once();
        if let Some(pump) = lib.sdl_pump_events {
            unsafe { pump() };
        }
        unsafe { (lib.sdl_update_gamepads)() };

        if !self.gamepad.is_null() && unsafe { (lib.sdl_gamepad_connected)(self.gamepad) == 0 } {
            self.close_gamepad();
        }

        if self.gamepad.is_null() {
            let now = Instant::now();
            if self.next_enumerate_at.is_none_or(|t| now >= t) {
                self.next_enumerate_at = Some(now + ENUMERATE_INTERVAL);
                self.try_open_physical_controller();
            }
        }

        if self.gamepad.is_null() {
            return ControllerState::disconnected();
        }

        let mut buttons = ControllerButton::NONE;
        let mut raw_mask = 0u32;
        for raw_idx in 0..ControllerState::RAW_SDL_BUTTON_COUNT {
            let down = unsafe { (lib.sdl_get_gamepad_button)(self.gamepad, raw_idx as c_int) != 0 };
            if down {
                raw_mask |= 1u32 << raw_idx;
            }
        }
        for &(sdl_btn, logical_btn) in BUTTON_MAP {
            if (raw_mask & (1u32 << sdl_btn)) != 0 {
                buttons |= logical_btn;
            }
        }

        let read_tp = |index: usize| -> TouchpadState {
            if index >= self.touchpad_count {
                return TouchpadState::UP;
            }
            let mut down: u8 = 0;
            let mut x: f32 = 0.0;
            let mut y: f32 = 0.0;
            let mut p: f32 = 0.0;
            let ok = unsafe {
                (lib.sdl_get_gamepad_touchpad_finger)(
                    self.gamepad,
                    index as c_int,
                    0,
                    &mut down,
                    &mut x,
                    &mut y,
                    &mut p,
                ) != 0
            };
            if ok && down != 0 {
                TouchpadState::new(true, f64::from(x), f64::from(y), f64::from(p))
            } else {
                TouchpadState::UP
            }
        };

        let left_touchpad = read_tp(0);
        let right_touchpad = read_tp(1);
        let left_trigger =
            normalize_trigger(unsafe { (lib.sdl_get_gamepad_axis)(self.gamepad, SDL_AXIS_LEFT_TRIGGER) });
        let right_trigger =
            normalize_trigger(unsafe { (lib.sdl_get_gamepad_axis)(self.gamepad, SDL_AXIS_RIGHT_TRIGGER) });
        let right_stick_x =
            normalize_stick(unsafe { (lib.sdl_get_gamepad_axis)(self.gamepad, SDL_AXIS_RIGHT_X) });
        let right_stick_y =
            normalize_stick(unsafe { (lib.sdl_get_gamepad_axis)(self.gamepad, SDL_AXIS_RIGHT_Y) });

        ControllerState {
            connected: true,
            device_name: self.device_name.clone(),
            buttons,
            left_touchpad,
            right_touchpad,
            left_trigger,
            right_trigger,
            right_stick_x,
            right_stick_y,
            raw_sdl_button_mask: raw_mask,
        }
    }

    fn release(&mut self, reason: ControllerReleaseReason, restore_lizard_mode: bool) {
        if lizard::should_restore(reason, restore_lizard_mode) {
            self.send_lizard_restore_frames();
        }
        self.close_gamepad();
        if self.initialized {
            if let Some(ref lib) = self.lib {
                unsafe {
                    (lib.sdl_quit)();
                }
            }
            self.initialized = false;
        }
        self.next_init_attempt_at = None;
        self.next_enumerate_at = None;
    }

    fn last_error(&self) -> Option<&str> {
        self.last_error.as_deref()
    }
}

impl Drop for MacSdl3ControllerBackend {
    fn drop(&mut self) {
        self.release(ControllerReleaseReason::ProcessExit, false);
    }
}

/// `probe` 子命令结果（字段与 Windows / Linux 端完全对齐）。
#[derive(Debug, Clone)]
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

/// 探测 macOS 上的物理 Steam Controller（采样结束后安全释放，不发 Lizard 恢复帧）。
pub fn probe_controllers(seconds: f64) -> ControllerProbeResult {
    let mut backend = MacSdl3ControllerBackend::new(None);
    let clamped = seconds.clamp(0.1, 30.0);
    let deadline = Instant::now() + Duration::from_secs_f64(clamped);

    let mut poll_count = 0usize;
    let mut connected = false;
    let mut device_name = String::new();
    let mut seen_buttons = ControllerButton::NONE;
    let mut seen_raw_mask = 0u32;
    let mut left_tp = TouchpadState::UP;
    let mut right_tp = TouchpadState::UP;
    let mut left_max_p = 0.0f64;
    let mut right_max_p = 0.0f64;

    loop {
        poll_count += 1;
        let state = backend.poll();
        if state.connected {
            connected = true;
            device_name = state.device_name;
            seen_buttons |= state.buttons;
            seen_raw_mask |= state.raw_sdl_button_mask;
            if state.left_touchpad.down {
                left_tp = state.left_touchpad;
                left_max_p = left_max_p.max(state.left_touchpad.pressure);
            }
            if state.right_touchpad.down {
                right_tp = state.right_touchpad;
                right_max_p = right_max_p.max(state.right_touchpad.pressure);
            }
        }
        if Instant::now() >= deadline {
            break;
        }
        thread::sleep(PROBE_POLL_INTERVAL);
    }

    let last_error = backend.last_error().map(str::to_string);
    backend.release(ControllerReleaseReason::YieldToSteam, false);

    let buttons = ControllerButtonCatalog::all()
        .iter()
        .copied()
        .filter(|b| seen_buttons.contains(*b))
        .map(|b| ControllerButtonCatalog::get_canonical_name(b).to_string())
        .collect();
    let raw_sdl_buttons = (0..ControllerState::RAW_SDL_BUTTON_COUNT)
        .filter(|&idx| (seen_raw_mask & (1u32 << idx)) != 0)
        .collect();

    ControllerProbeResult {
        seconds: clamped,
        poll_count,
        connected,
        device_name,
        buttons,
        raw_sdl_buttons,
        left_touchpad: left_tp,
        right_touchpad: right_tp,
        left_touchpad_max_pressure: left_max_p,
        right_touchpad_max_pressure: right_max_p,
        last_error,
    }
}
