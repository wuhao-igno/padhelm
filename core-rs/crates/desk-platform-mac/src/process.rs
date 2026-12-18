//! macOS 进程探活与 POSIX 信号优雅退出处理。

use std::sync::atomic::AtomicBool;
#[cfg(target_os = "macos")]
use std::sync::atomic::Ordering;
use std::sync::{Arc, OnceLock};

#[cfg(target_os = "macos")]
use crate::mac_ffi::{self, EPERM, SIGINT, SIGTERM};

static STOP_FLAG: OnceLock<Arc<AtomicBool>> = OnceLock::new();

#[cfg(target_os = "macos")]
extern "C" fn handle_termination_signal(_sig: std::ffi::c_int) {
    if let Some(flag) = STOP_FLAG.get() {
        flag.store(true, Ordering::Release);
    }
}

/// 信号处理器守卫。
pub struct SignalGuard;

/// 注册 `SIGINT` / `SIGTERM` 处理函数，收到信号时置 `stop_requested = true`。
pub fn install_signal_handler(stop_requested: Arc<AtomicBool>) -> SignalGuard {
    let _ = STOP_FLAG.set(stop_requested);
    #[cfg(target_os = "macos")]
    unsafe {
        mac_ffi::signal(SIGINT, handle_termination_signal);
        mac_ffi::signal(SIGTERM, handle_termination_signal);
    }
    SignalGuard
}

/// 判断指定 PID 是否存活（`kill(pid, 0)`，区分 `EPERM` 与 `ESRCH`）。
pub fn is_pid_alive(pid: u32) -> bool {
    if pid == 0 {
        return false;
    }
    #[cfg(target_os = "macos")]
    {
        let Ok(raw_pid) = std::ffi::c_int::try_from(pid) else {
            return false;
        };
        let rc = unsafe { mac_ffi::kill(raw_pid, 0) };
        if rc == 0 {
            return true;
        }
        let err = std::io::Error::last_os_error();
        err.raw_os_error() == Some(EPERM)
    }
    #[cfg(not(target_os = "macos"))]
    {
        pid == std::process::id()
    }
}
