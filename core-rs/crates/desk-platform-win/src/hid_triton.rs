//! Triton 触控板 LRA 原生 HID 触觉反馈（`0x82` 后台发送）与 SetupAPI/`HidD_SetFeature` Lizard Mode 恢复。
//! 与 C# `TritonHidHapticFeedback.cs` 与 `TritonLizardModeRestore.cs` 协议字节级对齐。

use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Arc, Condvar, Mutex};
use std::thread::{self, JoinHandle};
use std::time::{Duration, Instant};

use desk_core::config::TrackpadHapticStrength;
use desk_core::input::lizard;
use desk_core::input::{
    is_physical_steam_controller, HapticPendingSlots, IHapticFeedback, TrackpadHapticPulse,
    TrackpadSide,
};

#[cfg(windows)]
use std::ffi::c_void;

#[cfg(windows)]
use crate::win32_ffi::{
    self, CreateFileW, HidD_FreePreparsedData, HidD_GetAttributes, HidD_GetHidGuid,
    HidD_GetPreparsedData, HidD_SetFeature, HidP_GetCaps, OwnedHandle, WriteFile,
    FILE_ATTRIBUTE_NORMAL, FILE_SHARE_READ, FILE_SHARE_WRITE, GENERIC_READ, GENERIC_WRITE, GUID,
    HIDD_ATTRIBUTES, HIDP_CAPS, OPEN_EXISTING,
};

const DETACH_WAIT: Duration = Duration::from_millis(250);
const DISPOSE_WAIT: Duration = Duration::from_millis(1000);

/// 枚举到的物理 Valve Steam Controller / Triton HID 接口信息。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct TritonHidDeviceInfo {
    pub path: String,
    pub vendor_id: u16,
    pub product_id: u16,
    pub version_number: u16,
    pub usage_page: u16,
    pub usage: u16,
    pub output_report_length: u16,
    pub feature_report_length: u16,
}

/// 后台触觉线程使用的抽象 HID 句柄（便于接入 `SDL_hid_*` 或 Win32 HID，同时支持离线 Mock 单测）。
pub trait TritonHidHandle: Send {
    /// 发送输出报告（如 4 字节 `0x82` LRA 帧）；返回是否写入成功。
    fn write_output(&mut self, report: &[u8]) -> bool;
}

/// 打开指定 HID 路径句柄的工厂抽象。
pub trait TritonHidOpener: Send + Sync {
    /// 尝试打开指定 HID 路径；失败返回 `None`。
    fn open_path(&self, path: &str) -> Option<Box<dyn TritonHidHandle>>;
}

/// 默认 Win32 HID 打开器（`CreateFileW` + `HidP_GetCaps` + `WriteFile`）。
#[derive(Debug, Default)]
pub struct Win32TritonHidOpener;

impl TritonHidOpener for Win32TritonHidOpener {
    fn open_path(&self, path: &str) -> Option<Box<dyn TritonHidHandle>> {
        #[cfg(windows)]
        {
            let handle = open_hid_handle(path, GENERIC_READ | GENERIC_WRITE)?;
            let caps = query_hid_caps(&handle).unwrap_or_default();
            Some(Box::new(Win32HidHandle {
                handle,
                output_len: usize::from(caps.output_report_byte_length),
            }))
        }

        #[cfg(not(windows))]
        {
            let _ = path;
            None
        }
    }
}

#[cfg(windows)]
struct Win32HidHandle {
    handle: OwnedHandle,
    output_len: usize,
}

#[cfg(windows)]
impl TritonHidHandle for Win32HidHandle {
    fn write_output(&mut self, report: &[u8]) -> bool {
        if report.is_empty() {
            return false;
        }
        let target_len = self.output_len.max(report.len());
        let mut buf = vec![0u8; target_len];
        buf[..report.len()].copy_from_slice(report);

        let mut written: u32 = 0;
        let ok = unsafe {
            WriteFile(
                self.handle.as_raw(),
                buf.as_ptr(),
                buf.len() as u32,
                &mut written,
                std::ptr::null_mut(),
            )
        };
        ok != 0 && (written as usize) >= report.len()
    }
}

#[derive(Default)]
struct SharedHapticState {
    desired_path: Option<String>,
    opener: Option<Arc<dyn TritonHidOpener>>,
    pending: HapticPendingSlots,
    retry_requested: bool,
    request_version: u64,
    completed_version: u64,
    open: bool,
    disposed: bool,
}

/// 2026 款 Steam Controller（Triton）双触控板 LRA 原生 HID 触觉反馈。
///
/// 主轮询线程仅持短锁向 [`HapticPendingSlots`] 入队并唤醒后台工作线程，绝不阻塞 125Hz 主循环。
pub struct TritonHidHapticFeedback {
    state: Arc<(Mutex<SharedHapticState>, Condvar)>,
    worker: Mutex<Option<JoinHandle<()>>>,
    write_count: Arc<AtomicU64>,
    write_failure_count: Arc<AtomicU64>,
    is_attached: AtomicBool,
}

impl Default for TritonHidHapticFeedback {
    fn default() -> Self {
        Self::new()
    }
}

impl TritonHidHapticFeedback {
    /// 创建触觉反馈控制器（首次 `attach` 时惰性启动后台线程）。
    pub fn new() -> Self {
        Self {
            state: Arc::new((Mutex::new(SharedHapticState::default()), Condvar::new())),
            worker: Mutex::new(None),
            write_count: Arc::new(AtomicU64::new(0)),
            write_failure_count: Arc::new(AtomicU64::new(0)),
            is_attached: AtomicBool::new(false),
        }
    }

    /// 后台线程当前是否已成功打开 HID 句柄。
    pub fn is_open(&self) -> bool {
        self.state
            .0
            .lock()
            .map(|guard| guard.open)
            .unwrap_or(false)
    }

    /// 成功写入 `0x82` 报告的次数。
    pub fn write_count(&self) -> u64 {
        self.write_count.load(Ordering::Relaxed)
    }

    /// 写入失败的次数。
    pub fn write_failure_count(&self) -> u64 {
        self.write_failure_count.load(Ordering::Relaxed)
    }

    /// 绑定当前手柄的精确 HID 路径（使用默认 Win32 HID 打开器）；传 `None` 或空白等价于 [`Self::detach`]。
    pub fn attach(&self, gamepad_path: Option<&str>) {
        self.attach_with_opener(gamepad_path, Arc::new(Win32TritonHidOpener));
    }

    /// 绑定当前手柄路径并指定 HID 打开器（例如 SDL3 `SDL_hid_open_path` 适配器或测试 Mock）。
    pub fn attach_with_opener(&self, gamepad_path: Option<&str>, opener: Arc<dyn TritonHidOpener>) {
        let Some(clean_path) = gamepad_path.map(str::trim).filter(|s| !s.is_empty()) else {
            self.detach();
            return;
        };

        self.ensure_worker_started();

        let (lock, cv) = &*self.state;
        if let Ok(mut guard) = lock.lock() {
            if guard.disposed {
                return;
            }
            guard.desired_path = Some(clean_path.to_string());
            guard.opener = Some(opener);
            guard.pending.clear();
            guard.retry_requested = true;
            guard.request_version = guard.request_version.saturating_add(1);
            self.is_attached.store(true, Ordering::Release);
            cv.notify_all();
        }
    }

    /// 断开并关闭当前手柄的 HID 句柄（有限等待最多 250ms，绝不无限阻塞轮询线程）。
    pub fn detach(&self) {
        let (lock, cv) = &*self.state;
        let target_version = {
            let Ok(mut guard) = lock.lock() else {
                return;
            };
            if guard.disposed || (guard.desired_path.is_none() && !guard.open) {
                self.is_attached.store(false, Ordering::Release);
                return;
            }
            guard.desired_path = None;
            guard.pending.clear();
            guard.retry_requested = false;
            guard.request_version = guard.request_version.saturating_add(1);
            self.is_attached.store(false, Ordering::Release);
            cv.notify_all();
            guard.request_version
        };

        let has_worker = self
            .worker
            .lock()
            .map(|w| w.is_some())
            .unwrap_or(false);
        if !has_worker {
            return;
        }

        let deadline = Instant::now() + DETACH_WAIT;
        if let Ok(mut guard) = lock.lock() {
            while guard.completed_version < target_version && !guard.disposed {
                let Some(rem) = deadline.checked_duration_since(Instant::now()) else {
                    break;
                };
                let wait_step = rem.min(Duration::from_millis(50));
                let (next_guard, _) = match cv.wait_timeout(guard, wait_step) {
                    Ok(res) => res,
                    Err(poisoned) => poisoned.into_inner(),
                };
                guard = next_guard;
            }
        }
    }

    fn enqueue(&self, pulse: TrackpadHapticPulse) {
        if !self.is_attached.load(Ordering::Acquire) {
            return;
        }

        let (lock, cv) = &*self.state;
        if let Ok(mut guard) = lock.lock() {
            if guard.disposed || guard.desired_path.is_none() {
                return;
            }
            guard.pending.enqueue(pulse);
            cv.notify_all();
        }
    }

    fn ensure_worker_started(&self) {
        let Ok(mut worker_guard) = self.worker.lock() else {
            return;
        };
        if worker_guard.is_some() {
            return;
        }

        let state_ref = self.state.clone();
        let write_count = self.write_count.clone();
        let write_failure_count = self.write_failure_count.clone();

        if let Ok(handle) = thread::Builder::new()
            .name("DeskMouse Triton 触觉写入".to_string())
            .spawn(move || {
                haptic_worker_loop(state_ref, write_count, write_failure_count);
            })
        {
            *worker_guard = Some(handle);
        }
    }
}

impl Drop for TritonHidHapticFeedback {
    fn drop(&mut self) {
        let (lock, cv) = &*self.state;
        if let Ok(mut guard) = lock.lock() {
            guard.disposed = true;
            guard.desired_path = None;
            guard.pending.clear();
            guard.request_version = guard.request_version.saturating_add(1);
            self.is_attached.store(false, Ordering::Release);
            cv.notify_all();
        }

        if let Ok(mut worker_guard) = self.worker.lock() {
            if let Some(handle) = worker_guard.take() {
                let start = Instant::now();
                while !handle.is_finished() && start.elapsed() < DISPOSE_WAIT {
                    thread::sleep(Duration::from_millis(10));
                }
                if handle.is_finished() {
                    let _ = handle.join();
                }
            }
        }
    }
}

impl IHapticFeedback for TritonHidHapticFeedback {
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

fn haptic_worker_loop(
    state: Arc<(Mutex<SharedHapticState>, Condvar)>,
    write_count: Arc<AtomicU64>,
    write_failure_count: Arc<AtomicU64>,
) {
    let mut open_handle: Option<Box<dyn TritonHidHandle>> = None;
    let mut open_path: Option<String> = None;
    let mut failed_path: Option<String> = None;
    let (lock, cv) = &*state;

    loop {
        let (desired_path, opener, version, retry) = {
            let mut guard = match lock.lock() {
                Ok(g) => g,
                Err(poisoned) => poisoned.into_inner(),
            };
            if guard.disposed {
                break;
            }
            let desired = guard.desired_path.clone();
            let opener = guard.opener.clone();
            let version = guard.request_version;
            let retry = guard.retry_requested;
            guard.retry_requested = false;
            (desired, opener, version, retry)
        };

        if retry {
            failed_path = None;
        }

        if desired_path != open_path {
            open_handle = None;
            open_path = None;
            if let Ok(mut guard) = lock.lock() {
                guard.open = false;
            }

            if let (Some(ref target), Some(ref op)) = (&desired_path, &opener) {
                if failed_path.as_deref() != Some(target.as_str()) {
                    if let Some(h) = op.open_path(target) {
                        open_handle = Some(h);
                        open_path = Some(target.clone());
                        if let Ok(mut guard) = lock.lock() {
                            guard.open = true;
                        }
                    } else {
                        failed_path = Some(target.clone());
                    }
                }
            }
        }

        let pulse = {
            let mut guard = match lock.lock() {
                Ok(g) => g,
                Err(poisoned) => poisoned.into_inner(),
            };
            if guard.completed_version < version {
                guard.completed_version = version;
                cv.notify_all();
            }

            loop {
                if guard.disposed {
                    break None;
                }
                if guard.request_version != version || guard.desired_path != open_path {
                    break None;
                }
                if let Some(next) = guard.pending.try_dequeue() {
                    break Some(next);
                }
                guard = match cv.wait(guard) {
                    Ok(g) => g,
                    Err(poisoned) => poisoned.into_inner(),
                };
            }
        };

        let Some(pulse) = pulse else {
            continue;
        };

        if let (Some(handle), Some(cur_path), Some(des_path)) =
            (open_handle.as_mut(), open_path.as_ref(), desired_path.as_ref())
        {
            if cur_path == des_path {
                let report = pulse.to_report();
                if handle.write_output(&report) {
                    write_count.fetch_add(1, Ordering::Relaxed);
                } else {
                    write_failure_count.fetch_add(1, Ordering::Relaxed);
                    failed_path = Some(cur_path.clone());
                    open_handle = None;
                    open_path = None;
                    if let Ok(mut guard) = lock.lock() {
                        guard.open = false;
                    }
                }
            }
        }
    }

    if let Ok(mut guard) = lock.lock() {
        guard.open = false;
        guard.completed_version = guard.request_version;
        cv.notify_all();
    }
}

/// 通过 SetupAPI + `CreateFileW` + `HidD_GetAttributes` 查找所有物理 Valve Steam Controller / Triton HID 接口。
/// 显式排除 `0x11FF` 虚拟手柄。
pub fn enumerate_triton_hid_interfaces() -> Vec<TritonHidDeviceInfo> {
    #[cfg(not(windows))]
    {
        Vec::new()
    }

    #[cfg(windows)]
    {
        let mut hid_guid = GUID {
            data1: 0,
            data2: 0,
            data3: 0,
            data4: [0; 8],
        };
        unsafe {
            HidD_GetHidGuid(&mut hid_guid);
        }

        let Ok(paths) = win32_ffi::enumerate_device_interface_paths(&hid_guid) else {
            return Vec::new();
        };

        let mut devices = Vec::new();
        for path in paths {
            let Some(handle) = open_hid_handle_with_fallback(&path) else {
                continue;
            };
            let Some(attrs) = query_hid_attributes(&handle) else {
                continue;
            };

            if !is_physical_steam_controller(attrs.vendor_id, attrs.product_id, None) {
                continue;
            }

            let caps = query_hid_caps(&handle).unwrap_or_default();
            devices.push(TritonHidDeviceInfo {
                path,
                vendor_id: attrs.vendor_id,
                product_id: attrs.product_id,
                version_number: attrs.version_number,
                usage_page: caps.usage_page,
                usage: caps.usage,
                output_report_length: caps.output_report_byte_length,
                feature_report_length: caps.feature_report_byte_length,
            });
        }
        devices
    }
}

/// 通过 Win32 `CreateFileW` + `HidD_SetFeature` 发送 Triton 64 字节 Lizard Mode 恢复帧（`0x85` 与 `0x8E`）。
///
/// 若 `preferred_path` 为 `Some`，优先直接操作该路径；否则使用 SetupAPI + `HidD_GetAttributes` 枚举
/// 物理 Valve HID 特征接口发送。返回成功发送的帧数（`0..=2`）。
pub fn send_lizard_mode_restore_via_hid_feature(preferred_path: Option<&str>) -> usize {
    #[cfg(not(windows))]
    {
        let _ = preferred_path;
        0
    }

    #[cfg(windows)]
    {
        let frames = lizard::create_frames();

        if let Some(path) = preferred_path.map(str::trim).filter(|s| !s.is_empty()) {
            let sent = send_feature_frames_to_path(path, &frames);
            if sent > 0 {
                return sent;
            }
        }

        // 回退 SetupAPI 枚举物理 Valve HID 接口，优先匹配 vendor-defined (0xFF00) 或 feature_report_length >= 64 的接口。
        let mut candidates = enumerate_triton_hid_interfaces();
        candidates.sort_by_key(|d| {
            let vendor_page_rank = if d.usage_page == 0xFF00 { 0 } else { 1 };
            let feature_rank = if d.feature_report_length >= lizard::REPORT_LENGTH as u16 {
                0
            } else {
                1
            };
            (vendor_page_rank, feature_rank)
        });

        for dev in candidates {
            let sent = send_feature_frames_to_path(&dev.path, &frames);
            if sent > 0 {
                return sent;
            }
        }

        0
    }
}

#[cfg(windows)]
fn send_feature_frames_to_path(path: &str, frames: &[[u8; lizard::REPORT_LENGTH]; 2]) -> usize {
    let Some(handle) = open_hid_handle_with_fallback(path) else {
        return 0;
    };
    let caps = query_hid_caps(&handle).unwrap_or_default();
    let buf_len = usize::from(caps.feature_report_byte_length).max(lizard::REPORT_LENGTH);

    let mut sent = 0usize;
    for frame in frames {
        let mut report = vec![0u8; buf_len];
        report[..lizard::REPORT_LENGTH].copy_from_slice(frame);
        let ok = unsafe { HidD_SetFeature(handle.as_raw(), report.as_ptr(), report.len() as u32) };
        if ok != 0 {
            sent += 1;
        }
    }
    sent
}

#[cfg(windows)]
fn open_hid_handle(path: &str, desired_access: u32) -> Option<OwnedHandle> {
    let wide = win32_ffi::to_wide_null(path);
    let raw = unsafe {
        CreateFileW(
            wide.as_ptr(),
            desired_access,
            FILE_SHARE_READ | FILE_SHARE_WRITE,
            std::ptr::null(),
            OPEN_EXISTING,
            FILE_ATTRIBUTE_NORMAL,
            std::ptr::null_mut(),
        )
    };
    OwnedHandle::from_raw(raw)
}

#[cfg(windows)]
fn open_hid_handle_with_fallback(path: &str) -> Option<OwnedHandle> {
    open_hid_handle(path, GENERIC_READ | GENERIC_WRITE).or_else(|| open_hid_handle(path, 0))
}

#[cfg(windows)]
fn query_hid_attributes(handle: &OwnedHandle) -> Option<HIDD_ATTRIBUTES> {
    let mut attrs = HIDD_ATTRIBUTES {
        size: std::mem::size_of::<HIDD_ATTRIBUTES>() as u32,
        vendor_id: 0,
        product_id: 0,
        version_number: 0,
    };
    let ok = unsafe { HidD_GetAttributes(handle.as_raw(), &mut attrs) };
    (ok != 0).then_some(attrs)
}

#[cfg(windows)]
fn query_hid_caps(handle: &OwnedHandle) -> Option<HIDP_CAPS> {
    let mut preparsed: *mut c_void = std::ptr::null_mut();
    if unsafe { HidD_GetPreparsedData(handle.as_raw(), &mut preparsed) } == 0 || preparsed.is_null() {
        return None;
    }

    let mut caps = HIDP_CAPS::default();
    let status = unsafe { HidP_GetCaps(preparsed, &mut caps) };
    unsafe {
        HidD_FreePreparsedData(preparsed);
    }

    // HIDP_STATUS_SUCCESS == 0x0011_0000
    if status >= 0 {
        Some(caps)
    } else {
        None
    }
}
