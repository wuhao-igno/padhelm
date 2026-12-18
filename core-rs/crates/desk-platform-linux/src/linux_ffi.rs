//! Linux x86_64 极简零依赖 POSIX / `hidraw` / `uinput` 系统调用封装。

use std::ffi::{c_char, c_int, c_long, c_ulong, c_void, CString};
use std::io;
use std::path::Path;

pub const O_RDONLY: c_int = 0;
pub const O_WRONLY: c_int = 1;
pub const O_RDWR: c_int = 2;
pub const O_NONBLOCK: c_int = 0x800;
pub const O_CLOEXEC: c_int = 0x80000;

pub const EINTR: c_int = 4;
pub const EIO: c_int = 5;
pub const EAGAIN: c_int = 11;
pub const ENODEV: c_int = 19;
pub const EPERM: c_int = 1;
pub const ESRCH: c_int = 3;

pub const SIGINT: c_int = 2;
pub const SIGTERM: c_int = 15;

// Linux uinput ioctl 常量（x86_64 已与内核头核对）
pub const UI_SET_EVBIT: c_ulong = 0x4004_5564;
pub const UI_SET_KEYBIT: c_ulong = 0x4004_5565;
pub const UI_SET_RELBIT: c_ulong = 0x4004_5566;
pub const UI_DEV_SETUP: c_ulong = 0x405c_5503;
pub const UI_DEV_CREATE: c_ulong = 0x5501;
pub const UI_DEV_DESTROY: c_ulong = 0x5502;

// Linux hidraw HIDIOCSFEATURE(65)
pub const HIDIOCSFEATURE_65: c_ulong = 0xc041_4806;

// Linux input 事件类型与编码
pub const EV_SYN: u16 = 0x00;
pub const EV_KEY: u16 = 0x01;
pub const EV_REL: u16 = 0x02;

pub const SYN_REPORT: u16 = 0x00;

pub const REL_X: u16 = 0x00;
pub const REL_Y: u16 = 0x01;
pub const REL_HWHEEL: u16 = 0x06;
pub const REL_WHEEL: u16 = 0x08;
pub const REL_WHEEL_HI_RES: u16 = 0x0b;
pub const REL_HWHEEL_HI_RES: u16 = 0x0c;

pub const BTN_LEFT: u16 = 0x110;
pub const BTN_RIGHT: u16 = 0x111;
pub const BTN_MIDDLE: u16 = 0x112;

pub const BUS_USB: u16 = 0x03;

/// Linux 64-bit `struct input_event`（24 字节）。
#[repr(C)]
#[derive(Debug, Clone, Copy, Default)]
pub struct InputEvent {
    pub tv_sec: i64,
    pub tv_usec: i64,
    pub type_: u16,
    pub code: u16,
    pub value: i32,
}

/// Linux `struct input_id`（8 字节）。
#[repr(C)]
#[derive(Debug, Clone, Copy, Default)]
pub struct InputId {
    pub bustype: u16,
    pub vendor: u16,
    pub product: u16,
    pub version: u16,
}

/// Linux `struct uinput_setup`（92 字节）。
#[repr(C)]
#[derive(Debug, Clone, Copy)]
pub struct UinputSetup {
    pub id: InputId,
    pub name: [u8; 80],
    pub ff_effects_max: u32,
}

pub type SighandlerT = extern "C" fn(c_int);

extern "C" {
    pub fn open(path: *const c_char, oflag: c_int, ...) -> c_int;
    pub fn close(fd: c_int) -> c_int;
    pub fn read(fd: c_int, buf: *mut c_void, count: usize) -> isize;
    pub fn write(fd: c_int, buf: *const c_void, count: usize) -> isize;
    pub fn ioctl(fd: c_int, request: c_ulong, ...) -> c_int;
    pub fn kill(pid: c_int, sig: c_int) -> c_int;
    pub fn signal(sig: c_int, handler: SighandlerT) -> c_long;
}

/// 以指定 flags 打开路径并返回原始 fd。
pub fn open_path(path: &Path, flags: c_int) -> io::Result<c_int> {
    let raw = path.to_string_lossy();
    let cstr = CString::new(raw.as_bytes())
        .map_err(|_| io::Error::new(io::ErrorKind::InvalidInput, "路径含非法空字节"))?;
    let fd = unsafe { open(cstr.as_ptr(), flags) };
    if fd < 0 {
        Err(io::Error::last_os_error())
    } else {
        Ok(fd)
    }
}

/// 安全关闭 fd。
pub fn close_fd(fd: c_int) {
    if fd >= 0 {
        unsafe {
            close(fd);
        }
    }
}

/// 向 `uinput` 设备发送无参 ioctl（如 `UI_DEV_CREATE` / `UI_DEV_DESTROY`）。
pub fn ioctl_none(fd: c_int, req: c_ulong) -> io::Result<()> {
    let rc = unsafe { ioctl(fd, req) };
    if rc < 0 {
        Err(io::Error::last_os_error())
    } else {
        Ok(())
    }
}

/// 向 `uinput` 设备发送单整数参数 ioctl（如 `UI_SET_EVBIT` / `UI_SET_KEYBIT` / `UI_SET_RELBIT`）。
pub fn ioctl_int(fd: c_int, req: c_ulong, val: c_int) -> io::Result<()> {
    let rc = unsafe { ioctl(fd, req, val) };
    if rc < 0 {
        Err(io::Error::last_os_error())
    } else {
        Ok(())
    }
}

/// 向 `uinput` 设备发送只读引用参数 ioctl（如 `UI_DEV_SETUP`）。
pub fn ioctl_ref<T>(fd: c_int, req: c_ulong, val: &T) -> io::Result<()> {
    let rc = unsafe { ioctl(fd, req, val as *const T) };
    if rc < 0 {
        Err(io::Error::last_os_error())
    } else {
        Ok(())
    }
}

/// 发送 65 字节 `HIDIOCSFEATURE`（用于 Neptune `0xEA` 触觉 / Lizard 模式控制）。
pub fn hid_send_feature_report_65(fd: c_int, report: &mut [u8; 65]) -> io::Result<usize> {
    let rc = unsafe { ioctl(fd, HIDIOCSFEATURE_65, report.as_mut_ptr()) };
    if rc < 0 {
        Err(io::Error::last_os_error())
    } else {
        Ok(rc as usize)
    }
}
