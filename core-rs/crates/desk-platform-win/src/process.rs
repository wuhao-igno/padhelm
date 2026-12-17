//! Windows 进程探测、权限检测、进程枚举与窗口关闭辅助。

use std::path::{Path, PathBuf};

#[cfg(windows)]
use std::ffi::c_void;

#[cfg(windows)]
use crate::paths::normalize_absolute_path;
#[cfg(windows)]
use crate::win32_ffi::{
    self, EnumWindows, GetCurrentProcess, GetExitCodeProcess, GetForegroundWindow, GetLastError,
    GetSidSubAuthority, GetSidSubAuthorityCount, GetTokenInformation, GetWindow,
    GetWindowThreadProcessId, IsWindowVisible, OpenProcess, OpenProcessToken, OwnedHandle,
    PostMessageW, Process32FirstW, Process32NextW, QueryFullProcessImageNameW, TerminateProcess,
    WaitForSingleObject, BOOL, CREATE_NO_WINDOW, DWORD, ERROR_ACCESS_DENIED, GW_OWNER, HWND,
    LPARAM, PROCESSENTRY32W, PROCESS_QUERY_LIMITED_INFORMATION, PROCESS_TERMINATE, STILL_ACTIVE,
    SYNCHRONIZE, TH32CS_SNAPPROCESS, TOKEN_ELEVATION, TOKEN_ELEVATION_CLASS,
    TOKEN_INTEGRITY_LEVEL_CLASS, TOKEN_QUERY, WAIT_TIMEOUT, WM_CLOSE,
};

/// 枚举到的 Windows 进程基本信息。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct EnumeratedProcess {
    pub pid: u32,
    pub exe_name: String,
    pub full_path: Option<PathBuf>,
}

/// 判断指定 PID 的进程是否仍在运行（用于 `status` 检测 `staleStatusFile`）。
pub fn is_pid_alive(pid: u32) -> bool {
    if pid == 0 {
        return false;
    }

    #[cfg(windows)]
    {
        let raw = unsafe { OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE, 0, pid) };
        let Some(handle) = OwnedHandle::from_raw(raw) else {
            let err = unsafe { GetLastError() };
            // 权限不足说明目标进程存在（通常为管理员或受保护进程）
            return err == ERROR_ACCESS_DENIED;
        };

        let mut exit_code: DWORD = 0;
        let ok = unsafe { GetExitCodeProcess(handle.as_raw(), &mut exit_code) };
        if ok == 0 {
            return false;
        }
        if exit_code != STILL_ACTIVE {
            return false;
        }

        // 双重确认内核对象未处于已发信号状态（避免退出码恰好为 259 的极罕见情况）
        let wait = unsafe { WaitForSingleObject(handle.as_raw(), 0) };
        wait == WAIT_TIMEOUT
    }

    #[cfg(not(windows))]
    {
        let _ = pid;
        false
    }
}

/// 判断当前进程是否以管理员权限（提权令牌）运行。
pub fn is_current_process_administrator() -> bool {
    #[cfg(windows)]
    {
        let mut token_raw: win32_ffi::HANDLE = std::ptr::null_mut();
        let ok = unsafe { OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut token_raw) };
        if ok == 0 {
            return false;
        }
        let Some(token) = OwnedHandle::from_raw(token_raw) else {
            return false;
        };

        let mut elevation = TOKEN_ELEVATION {
            token_is_elevated: 0,
        };
        let mut ret_len: DWORD = 0;
        let info_ok = unsafe {
            GetTokenInformation(
                token.as_raw(),
                TOKEN_ELEVATION_CLASS,
                (&mut elevation as *mut TOKEN_ELEVATION).cast::<c_void>(),
                std::mem::size_of::<TOKEN_ELEVATION>() as DWORD,
                &mut ret_len,
            )
        };
        info_ok != 0 && elevation.token_is_elevated != 0
    }

    #[cfg(not(windows))]
    {
        false
    }
}

/// 使用 Toolhelp32 枚举当前系统中所有进程（支持可选读取完整可执行文件路径）。
pub fn enumerate_processes(resolve_full_path: bool) -> Vec<EnumeratedProcess> {
    #[cfg(windows)]
    {
        let snap_raw = unsafe { win32_ffi::CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0) };
        let Some(snap) = OwnedHandle::from_raw(snap_raw) else {
            return Vec::new();
        };

        let mut result = Vec::new();
        let mut entry = PROCESSENTRY32W::default();
        let mut has_next = unsafe { Process32FirstW(snap.as_raw(), &mut entry) };

        while has_next != 0 {
            let pid = entry.th32_process_id;
            let exe_name = win32_ffi::wide_slice_to_string(&entry.sz_exe_file);
            let full_path = if resolve_full_path && pid != 0 {
                query_process_full_path(pid)
            } else {
                None
            };
            result.push(EnumeratedProcess {
                pid,
                exe_name,
                full_path,
            });
            has_next = unsafe { Process32NextW(snap.as_raw(), &mut entry) };
        }

        result.sort_by_key(|p| p.pid);
        result
    }

    #[cfg(not(windows))]
    {
        let _ = resolve_full_path;
        Vec::new()
    }
}

/// 查询指定进程的可执行文件规范化完整路径（通过 `QueryFullProcessImageNameW`）。
pub fn query_process_full_path(pid: u32) -> Option<PathBuf> {
    #[cfg(windows)]
    {
        if pid == 0 {
            return None;
        }
        let raw = unsafe { OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid) };
        let handle = OwnedHandle::from_raw(raw)?;
        let mut buf = vec![0u16; 1024];
        let mut len = buf.len() as DWORD;
        let ok = unsafe { QueryFullProcessImageNameW(handle.as_raw(), 0, buf.as_mut_ptr(), &mut len) };
        if ok == 0 || len == 0 {
            return None;
        }
        let raw_str = win32_ffi::wide_slice_to_string(&buf[..len as usize]);
        if raw_str.trim().is_empty() {
            None
        } else {
            Some(normalize_absolute_path(Path::new(&raw_str)))
        }
    }

    #[cfg(not(windows))]
    {
        let _ = pid;
        None
    }
}

/// 检测指定进程名（例如 `"steam.exe"`，忽略大小写）当前是否有任意实例在运行。
pub fn is_process_name_running(target_exe_name: &str) -> bool {
    #[cfg(windows)]
    {
        let snap_raw = unsafe { win32_ffi::CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0) };
        let Some(snap) = OwnedHandle::from_raw(snap_raw) else {
            return false;
        };

        let mut entry = PROCESSENTRY32W::default();
        let mut has_next = unsafe { Process32FirstW(snap.as_raw(), &mut entry) };
        while has_next != 0 {
            let exe_name = win32_ffi::wide_slice_to_string(&entry.sz_exe_file);
            if exe_name.eq_ignore_ascii_case(target_exe_name) {
                return true;
            }
            has_next = unsafe { Process32NextW(snap.as_raw(), &mut entry) };
        }
        false
    }

    #[cfg(not(windows))]
    {
        let _ = target_exe_name;
        false
    }
}

/// 向指定 PID 的主顶层窗口发送 `WM_CLOSE` 请求，返回是否至少投递成功一次。
pub fn try_close_main_window(pid: u32) -> bool {
    if pid == 0 {
        return false;
    }

    #[cfg(windows)]
    {
        struct EnumContext {
            target_pid: u32,
            visible_unowned: Vec<HWND>,
            fallback_windows: Vec<HWND>,
        }

        unsafe extern "system" fn enum_proc(hwnd: HWND, lparam: LPARAM) -> BOOL {
            let ctx = &mut *(lparam as *mut EnumContext);
            let mut win_pid: DWORD = 0;
            GetWindowThreadProcessId(hwnd, &mut win_pid);
            if win_pid != ctx.target_pid {
                return 1;
            }

            let owner = GetWindow(hwnd, GW_OWNER);
            let visible = IsWindowVisible(hwnd) != 0;
            if owner.is_null() && visible {
                ctx.visible_unowned.push(hwnd);
            } else if owner.is_null() {
                ctx.fallback_windows.push(hwnd);
            }
            1
        }

        let mut ctx = EnumContext {
            target_pid: pid,
            visible_unowned: Vec::new(),
            fallback_windows: Vec::new(),
        };

        unsafe {
            EnumWindows(enum_proc, (&mut ctx as *mut EnumContext) as LPARAM);
        }

        let targets = if !ctx.visible_unowned.is_empty() {
            &ctx.visible_unowned
        } else {
            &ctx.fallback_windows
        };

        let mut posted = false;
        for &hwnd in targets {
            let ok = unsafe { PostMessageW(hwnd, WM_CLOSE, 0, 0) };
            if ok != 0 {
                posted = true;
            }
        }
        posted
    }

    #[cfg(not(windows))]
    {
        false
    }
}

/// 等待指定进程在 `timeout_ms` 毫秒内退出；已退出返回 `true`，超时仍存活返回 `false`。
pub fn wait_for_process_exit(pid: u32, timeout_ms: u32) -> bool {
    if pid == 0 {
        return true;
    }

    #[cfg(windows)]
    {
        let raw = unsafe { OpenProcess(SYNCHRONIZE, 0, pid) };
        let Some(handle) = OwnedHandle::from_raw(raw) else {
            let err = unsafe { GetLastError() };
            return err != ERROR_ACCESS_DENIED;
        };

        let rc = unsafe { WaitForSingleObject(handle.as_raw(), timeout_ms) };
        rc == win32_ffi::WAIT_OBJECT_0
    }

    #[cfg(not(windows))]
    {
        let _ = timeout_ms;
        true
    }
}

/// 强制结束指定 PID 的整个进程树（优雅关闭超时后的兜底）。
pub fn kill_process_tree(pid: u32) {
    if pid == 0 {
        return;
    }

    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        let status = std::process::Command::new("taskkill.exe")
            .args(["/PID", &pid.to_string(), "/T", "/F"])
            .creation_flags(CREATE_NO_WINDOW)
            .output();

        if status.as_ref().is_ok_and(|o| o.status.success()) {
            return;
        }

        // 回退直接 TerminateProcess
        let raw = unsafe { OpenProcess(PROCESS_TERMINATE, 0, pid) };
        if let Some(handle) = OwnedHandle::from_raw(raw) {
            unsafe {
                TerminateProcess(handle.as_raw(), 1);
            }
        }
    }
}

/// 判断前台窗口所属进程的完整性级别是否高于当前进程（用于 UIPI 提权检测）。
pub fn is_foreground_window_elevated() -> bool {
    #[cfg(windows)]
    {
        use std::sync::OnceLock;
        static CURRENT_LEVEL: OnceLock<i32> = OnceLock::new();

        let current_level = *CURRENT_LEVEL
            .get_or_init(|| unsafe { read_process_integrity_level(GetCurrentProcess()) });
        if current_level < 0 {
            return false;
        }

        let hwnd = unsafe { GetForegroundWindow() };
        if hwnd.is_null() {
            return false;
        }

        let mut pid: DWORD = 0;
        unsafe {
            GetWindowThreadProcessId(hwnd, &mut pid);
        }
        if pid == 0 {
            return false;
        }

        let raw = unsafe { OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid) };
        let Some(process) = OwnedHandle::from_raw(raw) else {
            return false;
        };

        let fg_level = unsafe { read_process_integrity_level(process.as_raw()) };
        fg_level > current_level
    }

    #[cfg(not(windows))]
    {
        false
    }
}

#[cfg(windows)]
unsafe fn read_process_integrity_level(process: win32_ffi::HANDLE) -> i32 {
    let mut token_raw: win32_ffi::HANDLE = std::ptr::null_mut();
    if OpenProcessToken(process, TOKEN_QUERY, &mut token_raw) == 0 {
        return -1;
    }
    let Some(token) = OwnedHandle::from_raw(token_raw) else {
        return -1;
    };

    let mut needed: DWORD = 0;
    GetTokenInformation(
        token.as_raw(),
        TOKEN_INTEGRITY_LEVEL_CLASS,
        std::ptr::null_mut(),
        0,
        &mut needed,
    );
    if needed == 0 {
        return -1;
    }

    let mut buf = vec![0u8; needed as usize];
    if GetTokenInformation(
        token.as_raw(),
        TOKEN_INTEGRITY_LEVEL_CLASS,
        buf.as_mut_ptr().cast::<c_void>(),
        needed,
        &mut needed,
    ) == 0
    {
        return -1;
    }

    if buf.len() < std::mem::size_of::<usize>() {
        return -1;
    }
    let sid = std::ptr::read_unaligned(buf.as_ptr() as *const *mut c_void);
    if sid.is_null() {
        return -1;
    }

    let count_ptr = GetSidSubAuthorityCount(sid);
    if count_ptr.is_null() {
        return -1;
    }
    let count = *count_ptr;
    if count == 0 {
        return -1;
    }

    let rid_ptr = GetSidSubAuthority(sid, (count - 1) as DWORD);
    if rid_ptr.is_null() {
        return -1;
    }

    (*rid_ptr) as i32
}

/// 控制台退出信号守卫：触发 `SetConsoleCtrlHandler` 时置位 `stop_requested`，并在
/// `CTRL_CLOSE_EVENT` / `CTRL_LOGOFF_EVENT` / `CTRL_SHUTDOWN_EVENT` 时短暂等待主循环完成释放与状态清理。
pub struct ConsoleCtrlGuard {
    registered: bool,
}

#[cfg(windows)]
struct CtrlHandlerState {
    stop_requested: std::sync::Arc<std::sync::atomic::AtomicBool>,
    cleanup_done: std::sync::Arc<std::sync::atomic::AtomicBool>,
}

#[cfg(windows)]
static CTRL_STATE: std::sync::Mutex<Option<CtrlHandlerState>> = std::sync::Mutex::new(None);

#[cfg(windows)]
unsafe extern "system" fn console_ctrl_handler(ctrl_type: DWORD) -> BOOL {
    use std::sync::atomic::Ordering;

    match ctrl_type {
        win32_ffi::CTRL_C_EVENT
        | win32_ffi::CTRL_BREAK_EVENT
        | win32_ffi::CTRL_CLOSE_EVENT
        | win32_ffi::CTRL_LOGOFF_EVENT
        | win32_ffi::CTRL_SHUTDOWN_EVENT => {
            let state = CTRL_STATE.lock().ok().and_then(|g| {
                g.as_ref().map(|s| {
                    (s.stop_requested.clone(), s.cleanup_done.clone())
                })
            });

            if let Some((stop_flag, done_flag)) = state {
                stop_flag.store(true, Ordering::SeqCst);
                if ctrl_type == win32_ffi::CTRL_CLOSE_EVENT
                    || ctrl_type == win32_ffi::CTRL_LOGOFF_EVENT
                    || ctrl_type == win32_ffi::CTRL_SHUTDOWN_EVENT
                {
                    let started = std::time::Instant::now();
                    while !done_flag.load(Ordering::Acquire)
                        && started.elapsed() < std::time::Duration::from_millis(2500)
                    {
                        std::thread::sleep(std::time::Duration::from_millis(10));
                    }
                }
            }
            1
        }
        _ => 0,
    }
}

/// 注册 Win32 `SetConsoleCtrlHandler`，在进程收到 Ctrl+C / 控制台关闭 / 关机信号时请求优雅退出。
pub fn install_console_ctrl_handler(
    stop_requested: std::sync::Arc<std::sync::atomic::AtomicBool>,
    cleanup_done: std::sync::Arc<std::sync::atomic::AtomicBool>,
) -> ConsoleCtrlGuard {
    #[cfg(windows)]
    {
        if let Ok(mut guard) = CTRL_STATE.lock() {
            *guard = Some(CtrlHandlerState {
                stop_requested,
                cleanup_done,
            });
        }
        let ok = unsafe { win32_ffi::SetConsoleCtrlHandler(Some(console_ctrl_handler), 1) };
        ConsoleCtrlGuard {
            registered: ok != 0,
        }
    }

    #[cfg(not(windows))]
    {
        let _ = (stop_requested, cleanup_done);
        ConsoleCtrlGuard { registered: false }
    }
}

impl Drop for ConsoleCtrlGuard {
    fn drop(&mut self) {
        #[cfg(windows)]
        if self.registered {
            unsafe {
                win32_ffi::SetConsoleCtrlHandler(Some(console_ctrl_handler), 0);
            }
            if let Ok(mut guard) = CTRL_STATE.lock() {
                *guard = None;
            }
            self.registered = false;
        }
    }
}
