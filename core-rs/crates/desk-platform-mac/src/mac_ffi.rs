//! macOS 原生系统框架零依赖 FFI 声明（CoreFoundation / CoreGraphics / ApplicationServices / IOKit / libSystem）。

use std::ffi::{c_char, c_int, c_void, CStr};

pub const RTLD_NOW: c_int = 0x2;
pub const RTLD_LOCAL: c_int = 0x4;

pub const EPERM: c_int = 1;
pub const SIGINT: c_int = 2;
pub const SIGTERM: c_int = 15;

// CoreGraphics 事件类型
pub const K_CG_EVENT_LEFT_MOUSE_DOWN: u32 = 1;
pub const K_CG_EVENT_LEFT_MOUSE_UP: u32 = 2;
pub const K_CG_EVENT_RIGHT_MOUSE_DOWN: u32 = 3;
pub const K_CG_EVENT_RIGHT_MOUSE_UP: u32 = 4;
pub const K_CG_EVENT_MOUSE_MOVED: u32 = 5;
pub const K_CG_EVENT_LEFT_MOUSE_DRAGGED: u32 = 6;
pub const K_CG_EVENT_RIGHT_MOUSE_DRAGGED: u32 = 7;
pub const K_CG_EVENT_KEY_DOWN: u32 = 10;
pub const K_CG_EVENT_KEY_UP: u32 = 11;
pub const K_CG_EVENT_FLAGS_CHANGED: u32 = 12;
pub const K_CG_EVENT_OTHER_MOUSE_DOWN: u32 = 25;
pub const K_CG_EVENT_OTHER_MOUSE_UP: u32 = 26;
pub const K_CG_EVENT_OTHER_MOUSE_DRAGGED: u32 = 27;

// CoreGraphics 鼠标按键
pub const K_CG_MOUSE_BUTTON_LEFT: u32 = 0;
pub const K_CG_MOUSE_BUTTON_RIGHT: u32 = 1;
pub const K_CG_MOUSE_BUTTON_CENTER: u32 = 2;

// CoreGraphics 投递点与事件源
pub const K_CG_HID_EVENT_TAP: u32 = 0;
pub const K_CG_EVENT_SOURCE_STATE_HID_SYSTEM_STATE: i32 = 1;

// CoreGraphics 滚轮单位（0 = Pixel，触发连续平滑触控板级滚动）
pub const K_CG_SCROLL_EVENT_UNIT_PIXEL: u32 = 0;

// CoreGraphics 鼠标事件字段
pub const K_CG_MOUSE_EVENT_CLICK_STATE: u32 = 1;
pub const K_CG_MOUSE_EVENT_DELTA_X: u32 = 4;
pub const K_CG_MOUSE_EVENT_DELTA_Y: u32 = 5;

// CoreGraphics 修饰键位图
pub const K_CG_EVENT_FLAG_MASK_ALPHA_SHIFT: u64 = 0x0001_0000;
pub const K_CG_EVENT_FLAG_MASK_SHIFT: u64 = 0x0002_0000;
pub const K_CG_EVENT_FLAG_MASK_CONTROL: u64 = 0x0004_0000;
pub const K_CG_EVENT_FLAG_MASK_ALTERNATE: u64 = 0x0008_0000;
pub const K_CG_EVENT_FLAG_MASK_COMMAND: u64 = 0x0010_0000;

// IOKit Input Monitoring 权限检查常量
pub const K_IO_HID_REQUEST_TYPE_LISTEN_EVENT: u32 = 1;
pub const K_IO_HID_ACCESS_TYPE_GRANTED: u32 = 0;

#[repr(C)]
#[derive(Debug, Clone, Copy, Default, PartialEq)]
pub struct CGPoint {
    pub x: f64,
    pub y: f64,
}

#[repr(C)]
#[derive(Debug, Clone, Copy, Default, PartialEq)]
pub struct CGSize {
    pub width: f64,
    pub height: f64,
}

#[repr(C)]
#[derive(Debug, Clone, Copy, Default, PartialEq)]
pub struct CGRect {
    pub origin: CGPoint,
    pub size: CGSize,
}

pub type SighandlerT = extern "C" fn(c_int);

#[link(name = "CoreFoundation", kind = "framework")]
extern "C" {
    pub static kCFRunLoopDefaultMode: *const c_void;
    pub fn CFRunLoopRunInMode(
        mode: *const c_void,
        seconds: f64,
        return_after_source_handled: u8,
    ) -> i32;
    pub fn CFRelease(cf: *const c_void);
}

#[link(name = "CoreGraphics", kind = "framework")]
extern "C" {
    pub fn CGEventSourceCreate(state_id: i32) -> *mut c_void;
    pub fn CGEventCreate(source: *const c_void) -> *mut c_void;
    pub fn CGEventGetLocation(event: *const c_void) -> CGPoint;
    pub fn CGEventCreateMouseEvent(
        source: *const c_void,
        mouse_type: u32,
        mouse_cursor_position: CGPoint,
        mouse_button: u32,
    ) -> *mut c_void;
    pub fn CGEventCreateKeyboardEvent(
        source: *const c_void,
        virtual_key: u16,
        key_down: bool,
    ) -> *mut c_void;
    pub fn CGEventCreateScrollWheelEvent2(
        source: *const c_void,
        units: u32,
        wheel_count: u32,
        wheel1: i32,
        wheel2: i32,
        wheel3: i32,
    ) -> *mut c_void;
    pub fn CGEventSetType(event: *mut c_void, event_type: u32);
    pub fn CGEventSetFlags(event: *mut c_void, flags: u64);
    pub fn CGEventSetIntegerValueField(event: *mut c_void, field: u32, value: i64);
    pub fn CGEventPost(tap: u32, event: *mut c_void);
    pub fn CGGetActiveDisplayList(
        max_displays: u32,
        active_displays: *mut u32,
        display_count: *mut u32,
    ) -> i32;
    pub fn CGDisplayBounds(display: u32) -> CGRect;
}

#[link(name = "ApplicationServices", kind = "framework")]
extern "C" {
    pub fn AXIsProcessTrusted() -> u8;
}

#[link(name = "IOKit", kind = "framework")]
extern "C" {
    pub fn IOHIDCheckAccess(request_type: u32) -> u32;
}

#[link(name = "AppKit", kind = "framework")]
extern "C" {}

#[link(name = "objc")]
extern "C" {
    fn objc_getClass(name: *const c_char) -> *mut c_void;
    fn sel_registerName(name: *const c_char) -> *mut c_void;
    fn objc_msgSend();
    #[cfg(target_arch = "x86_64")]
    fn objc_msgSend_fpret();
    fn objc_autoreleasePoolPush() -> *mut c_void;
    fn objc_autoreleasePoolPop(pool: *mut c_void);
}

/// 读取 macOS 系统双击时间阈值（`[NSEvent doubleClickInterval]`，毫秒），异常时回退 `500ms`。
pub fn system_double_click_interval_ms() -> u64 {
    const FALLBACK_MS: u64 = 500;
    unsafe {
        let pool = objc_autoreleasePoolPush();
        let secs = (|| {
            let cls = objc_getClass(c"NSEvent".as_ptr());
            if cls.is_null() {
                return f64::NAN;
            }
            let sel = sel_registerName(c"doubleClickInterval".as_ptr());
            #[cfg(target_arch = "x86_64")]
            let msg_send_f64: unsafe extern "C" fn(*mut c_void, *mut c_void) -> f64 =
                std::mem::transmute(objc_msgSend_fpret as *const ());
            #[cfg(not(target_arch = "x86_64"))]
            let msg_send_f64: unsafe extern "C" fn(*mut c_void, *mut c_void) -> f64 =
                std::mem::transmute(objc_msgSend as *const ());
            msg_send_f64(cls, sel)
        })();
        objc_autoreleasePoolPop(pool);

        if secs.is_finite() && (0.15..=2.0).contains(&secs) {
            (secs * 1000.0).round() as u64
        } else {
            FALLBACK_MS
        }
    }
}

/// 返回当前前台接收键盘输入的应用 PID（无前台应用时返回 `0`）。
pub fn frontmost_app_pid() -> i64 {
    unsafe {
        let pool = objc_autoreleasePoolPush();
        let pid = (|| {
            let cls = objc_getClass(c"NSWorkspace".as_ptr());
            if cls.is_null() {
                return 0;
            }
            let msg_send_id: unsafe extern "C" fn(*mut c_void, *mut c_void) -> *mut c_void =
                std::mem::transmute(objc_msgSend as *const ());
            let msg_send_i32: unsafe extern "C" fn(*mut c_void, *mut c_void) -> i32 =
                std::mem::transmute(objc_msgSend as *const ());

            let sel_shared = sel_registerName(c"sharedWorkspace".as_ptr());
            let workspace = msg_send_id(cls, sel_shared);
            if workspace.is_null() {
                return 0;
            }
            let sel_frontmost = sel_registerName(c"frontmostApplication".as_ptr());
            let app = msg_send_id(workspace, sel_frontmost);
            if app.is_null() {
                return 0;
            }
            let sel_pid = sel_registerName(c"processIdentifier".as_ptr());
            i64::from(msg_send_i32(app, sel_pid))
        })();
        objc_autoreleasePoolPop(pool);
        pid
    }
}

extern "C" {
    pub fn dlopen(filename: *const c_char, flag: c_int) -> *mut c_void;
    pub fn dlsym(handle: *mut c_void, symbol: *const c_char) -> *mut c_void;
    pub fn dlclose(handle: *mut c_void) -> c_int;
    pub fn dlerror() -> *const c_char;
    pub fn kill(pid: c_int, sig: c_int) -> c_int;
    pub fn signal(sig: c_int, handler: SighandlerT) -> isize;
    pub fn proc_listallpids(buffer: *mut c_void, buffersize: c_int) -> c_int;
    pub fn proc_name(pid: c_int, buffer: *mut c_void, buffersize: u32) -> c_int;
}

/// 将 C UTF-8 指针安全转为 Rust `String`。
///
/// # Safety
/// `ptr` 若非空必须指向以 `\0` 结尾的有效 C 字符串。
pub unsafe fn c_utf8_ptr_to_string(ptr: *const c_char) -> Option<String> {
    if ptr.is_null() {
        return None;
    }
    Some(CStr::from_ptr(ptr).to_string_lossy().into_owned())
}

/// 泵一次主线程 `CFRunLoop`（无窗口后台守护进程驱动 `IOHIDManager` 热插拔必备）。
pub fn pump_main_run_loop_once() {
    unsafe {
        let _ = CFRunLoopRunInMode(kCFRunLoopDefaultMode, 0.0, 1);
    }
}
