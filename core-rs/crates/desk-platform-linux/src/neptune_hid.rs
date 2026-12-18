//! Steam Deck（Neptune `28DE:1205`）原始 `/dev/hidrawX` 输入后端与后台 `0xEA` LRA 触觉反馈。
//!
//! 关键设计：
//! - 桌面模式下 Steam 客户端常驻并持有 `/dev/hidraw2`，本后端以被动读取方式共享打开同一 `hidraw`
//!   接口直接消费 64 字节 `0x09`（`ID_CONTROLLER_DECK_STATE`）硬件报告，**绝不抢占或干扰 Steam**；
//! - 仅当 Steam 未运行且持续收不到 `0x09` 报文时，才向 Neptune 发送 `ID_CLEAR_DIGITAL_MAPPINGS` 关闭
//!   Lizard Mode；退出且 `SteamState::NoSteam` 时再安全恢复 Lizard Mode；
//! - LRA 触觉反馈运行在独立后台线程，复用 `desk_core::input::HapticPendingSlots` 优先级合并槽，
//!   绝不阻塞 125Hz 主轮询循环。

use std::fs;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Condvar, Mutex};
use std::thread::{self, JoinHandle};
use std::time::{Duration, Instant};

use desk_core::config::TrackpadHapticStrength;
use desk_core::input::haptics::{HapticPendingSlots, TrackpadHapticPulse};
use desk_core::input::{
    lizard, ControllerButton, ControllerReleaseReason, ControllerState, IControllerBackend,
    IHapticFeedback, TouchpadState, TrackpadSide,
};

#[cfg(target_os = "linux")]
use crate::linux_ffi::{
    self, EAGAIN, EINTR, EIO, ENODEV, O_CLOEXEC, O_NONBLOCK, O_RDONLY, O_RDWR,
};

/// Steam Deck 物理设备展示名。
pub const NEPTUNE_DEVICE_NAME: &str = "Steam Deck Controller (Neptune)";

/// Neptune `ID_CONTROLLER_DECK_STATE` 报告长度与标识字节。
pub const NEPTUNE_INPUT_REPORT_LEN: usize = 64;
pub const NEPTUNE_REPORT_HEADER_B0: u8 = 0x01;
pub const NEPTUNE_REPORT_HEADER_B1: u8 = 0x00;
pub const NEPTUNE_REPORT_TYPE_DECK_STATE: u8 = 0x09;

/// Neptune `ID_CLEAR_DIGITAL_MAPPINGS`（关闭 Lizard Mode 的 Feature Report 命令字）。
#[cfg(target_os = "linux")]
const ID_CLEAR_DIGITAL_MAPPINGS: u8 = 0x81;
/// 无报文超过该时间后（仅在独立无 Steam 场景）尝试禁用 Lizard Mode。
#[cfg(target_os = "linux")]
const STANDALONE_LIZARD_SILENCE_MS: u64 = 350;
/// 独立无 Steam 场景下喂狗间隔（防止硬件 watchdog 恢复 Lizard Mode）。
#[cfg(target_os = "linux")]
const STANDALONE_WATCHDOG_INTERVAL_MS: u64 = 1500;
/// 未找到设备时的重扫冷却间隔。
#[cfg(target_os = "linux")]
const RECONNECT_SCAN_INTERVAL: Duration = Duration::from_millis(500);

/// 解析一帧 64 字节 Steam Deck Neptune `0x09`（`ID_CONTROLLER_DECK_STATE`）原始报告。
///
/// 字节偏移与位定义已严格对照 Linux 内核 `drivers/hid/hid-steam.c`（`steam_deck_button_mappings` /
/// `steam_deck_axis_mappings`）与 SDL3 `SDL_hidapi_steamdeck.c` / `controller_structs.h`。
pub fn parse_neptune_input_report(data: &[u8]) -> Option<ControllerState> {
    if data.len() < NEPTUNE_INPUT_REPORT_LEN {
        return None;
    }
    if data[0] != NEPTUNE_REPORT_HEADER_B0
        || data[1] != NEPTUNE_REPORT_HEADER_B1
        || data[2] != NEPTUNE_REPORT_TYPE_DECK_STATE
    {
        return None;
    }

    let b8 = data[8];
    let b9 = data[9];
    let b10 = data[10];
    let b13 = data[13];

    let mut buttons = ControllerButton::NONE;
    if (b8 & (1 << 0)) != 0 {
        buttons |= ControllerButton::RIGHT_TRIGGER_CLICK;
    }
    if (b8 & (1 << 1)) != 0 {
        buttons |= ControllerButton::LEFT_TRIGGER_CLICK;
    }
    if (b8 & (1 << 2)) != 0 {
        buttons |= ControllerButton::RIGHT_SHOULDER;
    }
    if (b8 & (1 << 3)) != 0 {
        buttons |= ControllerButton::LEFT_SHOULDER;
    }
    if (b8 & (1 << 4)) != 0 {
        buttons |= ControllerButton::NORTH; // Y
    }
    if (b8 & (1 << 5)) != 0 {
        buttons |= ControllerButton::EAST; // B
    }
    if (b8 & (1 << 6)) != 0 {
        buttons |= ControllerButton::WEST; // X
    }
    if (b8 & (1 << 7)) != 0 {
        buttons |= ControllerButton::SOUTH; // A
    }

    if (b9 & (1 << 0)) != 0 {
        buttons |= ControllerButton::DPAD_UP;
    }
    if (b9 & (1 << 1)) != 0 {
        buttons |= ControllerButton::DPAD_RIGHT;
    }
    if (b9 & (1 << 2)) != 0 {
        buttons |= ControllerButton::DPAD_LEFT;
    }
    if (b9 & (1 << 3)) != 0 {
        buttons |= ControllerButton::DPAD_DOWN;
    }
    if (b9 & (1 << 4)) != 0 {
        buttons |= ControllerButton::VIEW;
    }
    if (b9 & (1 << 5)) != 0 {
        buttons |= ControllerButton::STEAM;
    }
    if (b9 & (1 << 6)) != 0 {
        buttons |= ControllerButton::MENU;
    }
    if (b9 & (1 << 7)) != 0 {
        buttons |= ControllerButton::L5;
    }

    if (b10 & (1 << 0)) != 0 {
        buttons |= ControllerButton::R5;
    }
    if (b10 & (1 << 1)) != 0 {
        buttons |= ControllerButton::LEFT_TRACKPAD_CLICK;
    }
    if (b10 & (1 << 2)) != 0 {
        buttons |= ControllerButton::RIGHT_TRACKPAD_CLICK;
    }

    if (b13 & (1 << 1)) != 0 {
        buttons |= ControllerButton::L4;
    }
    if (b13 & (1 << 2)) != 0 {
        buttons |= ControllerButton::R4;
    }

    let left_touched = (b10 & (1 << 3)) != 0;
    let right_touched = (b10 & (1 << 4)) != 0;

    let lpad_x_raw = read_i16_le(data, 16);
    let lpad_y_raw = read_i16_le(data, 18);
    let rpad_x_raw = read_i16_le(data, 20);
    let rpad_y_raw = read_i16_le(data, 22);

    let ltrigger_raw = read_u16_le(data, 44);
    let rtrigger_raw = read_u16_le(data, 46);

    let rstick_x_raw = read_i16_le(data, 52);
    let rstick_y_raw = read_i16_le(data, 54);

    let lpad_pressure_raw = read_u16_le(data, 56);
    let rpad_pressure_raw = read_u16_le(data, 58);

    // 坐标系对齐 SDL3 归一化 0..1（原点左上角，Y 向下为正；硬件 Y 向上为正故取反）。
    let left_touchpad = if left_touched {
        TouchpadState::new(
            true,
            ((lpad_x_raw as f64) / 65536.0 + 0.5).clamp(0.0, 1.0),
            (-(lpad_y_raw as f64) / 65536.0 + 0.5).clamp(0.0, 1.0),
            ((lpad_pressure_raw as f64) / 32768.0).clamp(0.0, 1.0),
        )
    } else {
        TouchpadState::UP
    };

    let right_touchpad = if right_touched {
        TouchpadState::new(
            true,
            ((rpad_x_raw as f64) / 65536.0 + 0.5).clamp(0.0, 1.0),
            (-(rpad_y_raw as f64) / 65536.0 + 0.5).clamp(0.0, 1.0),
            ((rpad_pressure_raw as f64) / 32768.0).clamp(0.0, 1.0),
        )
    } else {
        TouchpadState::UP
    };

    let left_trigger = ((ltrigger_raw as f64) / 32767.0).clamp(0.0, 1.0);
    let right_trigger = ((rtrigger_raw as f64) / 32767.0).clamp(0.0, 1.0);
    let right_stick_x = ((rstick_x_raw as f64) / 32767.0).clamp(-1.0, 1.0);
    // 硬件右摇杆向上为正，ControllerState 约定向下为正
    let right_stick_y = (-(rstick_y_raw as f64) / 32767.0).clamp(-1.0, 1.0);

    Some(ControllerState {
        connected: true,
        device_name: NEPTUNE_DEVICE_NAME.to_string(),
        buttons,
        left_touchpad,
        right_touchpad,
        left_trigger,
        right_trigger,
        right_stick_x,
        right_stick_y,
        raw_sdl_button_mask: 0,
    })
}

/// 判断一帧 Neptune 原始报告中 QAM（`...` 快捷菜单键，`data[14] bit 2`）是否按下。
pub fn is_neptune_qam_pressed(data: &[u8]) -> bool {
    data.len() >= NEPTUNE_INPUT_REPORT_LEN
        && data[0] == NEPTUNE_REPORT_HEADER_B0
        && data[1] == NEPTUNE_REPORT_HEADER_B1
        && data[2] == NEPTUNE_REPORT_TYPE_DECK_STATE
        && (data[14] & (1 << 2)) != 0
}

/// 解析 `/sys/class/hidraw/hidraw*/device/uevent` 内容，判断是否为 Steam Deck Neptune 供应商控制接口（`input2`）。
pub fn is_neptune_vendor_hidraw_uevent(uevent_text: &str) -> bool {
    let mut is_neptune_id = false;
    let mut is_vendor_iface = false;

    for line in uevent_text.lines() {
        let trimmed = line.trim();
        if let Some(val) = trimmed.strip_prefix("HID_ID=") {
            // 格式如 0003:000028DE:00001205
            let upper = val.to_ascii_uppercase();
            if upper.ends_with(":000028DE:00001205") {
                is_neptune_id = true;
            }
        } else if let Some(val) = trimmed.strip_prefix("HID_PHYS=") {
            // input0=键盘、input1=鼠标、input2=Neptune 供应商 HID 接口
            if val.trim_end().ends_with("/input2") {
                is_vendor_iface = true;
            }
        }
    }

    is_neptune_id && is_vendor_iface
}

/// 扫描 `/sys/class/hidraw` 找到 Steam Deck Neptune 的 `/dev/hidrawX` 路径。
pub fn find_neptune_hidraw_path() -> Option<PathBuf> {
    let sys_dir = Path::new("/sys/class/hidraw");
    let entries = fs::read_dir(sys_dir).ok()?;
    let mut names: Vec<String> = entries
        .filter_map(|e| e.ok())
        .filter_map(|e| e.file_name().into_string().ok())
        .collect();
    names.sort();

    for name in names {
        let uevent_path = sys_dir.join(&name).join("device").join("uevent");
        let Ok(content) = fs::read_to_string(&uevent_path) else {
            continue;
        };
        if is_neptune_vendor_hidraw_uevent(&content) {
            return Some(PathBuf::from("/dev").join(name));
        }
    }
    None
}

/// 构造 Neptune 65 字节 `HIDIOCSFEATURE` 命令帧（Report ID `0x00` + cmd + len=0）。
pub fn build_neptune_simple_feature_cmd(cmd: u8) -> [u8; 65] {
    let mut buf = [0u8; 65];
    buf[0] = 0x00;
    buf[1] = cmd;
    buf[2] = 0x00;
    buf
}

fn read_i16_le(data: &[u8], offset: usize) -> i16 {
    i16::from_le_bytes([data[offset], data[offset + 1]])
}

fn read_u16_le(data: &[u8], offset: usize) -> u16 {
    u16::from_le_bytes([data[offset], data[offset + 1]])
}

// -------------------------------------------------------------------------
// 后台 LRA 触觉发送器（独立线程 + HapticPendingSlots）
// -------------------------------------------------------------------------

struct HapticWorkerShared {
    slots: Mutex<HapticPendingSlots>,
    cv: Condvar,
    stop: AtomicBool,
    enabled: AtomicBool,
    device_path: Mutex<Option<PathBuf>>,
}

/// Steam Deck Neptune 独立后台线程触觉反馈实现。
pub struct NeptuneHidHapticFeedback {
    shared: Arc<HapticWorkerShared>,
    worker: Mutex<Option<JoinHandle<()>>>,
}

impl NeptuneHidHapticFeedback {
    /// 创建触觉反馈器并启动后台发送线程。
    pub fn new() -> Arc<Self> {
        let shared = Arc::new(HapticWorkerShared {
            slots: Mutex::new(HapticPendingSlots::new()),
            cv: Condvar::new(),
            stop: AtomicBool::new(false),
            enabled: AtomicBool::new(false),
            device_path: Mutex::new(None),
        });

        let worker_shared = shared.clone();
        let handle = thread::Builder::new()
            .name("desk-neptune-haptics".to_string())
            .spawn(move || run_haptic_worker(worker_shared))
            .ok();

        Arc::new(Self {
            shared,
            worker: Mutex::new(handle),
        })
    }

    /// 启用触觉并绑定当前 Neptune `hidraw` 路径。
    pub fn attach_device(&self, path: PathBuf) {
        if let Ok(mut guard) = self.shared.device_path.lock() {
            *guard = Some(path);
        }
        self.shared.enabled.store(true, Ordering::Release);
    }

    /// 停用触觉、清空待发槽并通知后台线程关闭设备句柄（礼让 Steam / 暂停 / 断开时调用）。
    pub fn detach_device(&self) {
        self.shared.enabled.store(false, Ordering::Release);
        if let Ok(mut guard) = self.shared.device_path.lock() {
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

impl Default for NeptuneHidHapticFeedback {
    fn default() -> Self {
        let shared = Arc::new(HapticWorkerShared {
            slots: Mutex::new(HapticPendingSlots::new()),
            cv: Condvar::new(),
            stop: AtomicBool::new(false),
            enabled: AtomicBool::new(false),
            device_path: Mutex::new(None),
        });
        Self {
            shared,
            worker: Mutex::new(None),
        }
    }
}

impl IHapticFeedback for NeptuneHidHapticFeedback {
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

impl Drop for NeptuneHidHapticFeedback {
    fn drop(&mut self) {
        self.shared.stop.store(true, Ordering::Release);
        self.shared.enabled.store(false, Ordering::Release);
        self.shared.cv.notify_all();
        if let Ok(mut handle) = self.worker.lock() {
            if let Some(join) = handle.take() {
                let _ = join.join();
            }
        }
    }
}

#[cfg(target_os = "linux")]
fn run_haptic_worker(shared: Arc<HapticWorkerShared>) {
    let mut open_fd: Option<(PathBuf, std::ffi::c_int)> = None;

    'outer: loop {
        let pulse = {
            let Ok(mut guard) = shared.slots.lock() else {
                break 'outer;
            };
            while !guard.has_pending() && !shared.stop.load(Ordering::Acquire) {
                if !shared.enabled.load(Ordering::Acquire) {
                    if let Some((_, fd)) = open_fd.take() {
                        linux_ffi::close_fd(fd);
                    }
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
            if let Some((_, fd)) = open_fd.take() {
                linux_ffi::close_fd(fd);
            }
            continue;
        }

        let Some(pulse) = pulse else {
            continue;
        };

        let target_path = shared.device_path.lock().ok().and_then(|g| g.clone());
        let Some(path) = target_path else {
            if let Some((_, fd)) = open_fd.take() {
                linux_ffi::close_fd(fd);
            }
            continue;
        };

        let need_reopen = open_fd
            .as_ref()
            .is_none_or(|(opened_path, _)| opened_path != &path);
        if need_reopen {
            if let Some((_, fd)) = open_fd.take() {
                linux_ffi::close_fd(fd);
            }
            if let Ok(fd) = linux_ffi::open_path(&path, O_RDWR | O_NONBLOCK | O_CLOEXEC) {
                open_fd = Some((path, fd));
            } else {
                continue;
            }
        }

        if let Some((_, fd)) = open_fd {
            let mut report = pulse.to_neptune_feature_report();
            if linux_ffi::hid_send_feature_report_65(fd, &mut report).is_err() {
                if let Some((_, bad_fd)) = open_fd.take() {
                    linux_ffi::close_fd(bad_fd);
                }
            }
        }
    }

    if let Some((_, fd)) = open_fd.take() {
        linux_ffi::close_fd(fd);
    }
}

#[cfg(not(target_os = "linux"))]
fn run_haptic_worker(shared: Arc<HapticWorkerShared>) {
    while !shared.stop.load(Ordering::Acquire) {
        let Ok(guard) = shared.slots.lock() else {
            break;
        };
        let _ = shared.cv.wait_timeout(guard, Duration::from_millis(200));
    }
}

// -------------------------------------------------------------------------
// Neptune HID 后端实现（IControllerBackend）
// -------------------------------------------------------------------------

/// 基于 Linux `/dev/hidrawX` 的 Steam Deck Neptune 输入后端。
pub struct NeptuneHidBackend {
    haptics: Arc<NeptuneHidHapticFeedback>,
    #[cfg(target_os = "linux")]
    fd: Option<std::ffi::c_int>,
    #[cfg(target_os = "linux")]
    writable: bool,
    device_path: Option<PathBuf>,
    last_state: Option<ControllerState>,
    last_error: Option<String>,
    last_scan_at: Option<Instant>,
    #[cfg(target_os = "linux")]
    opened_at: Option<Instant>,
    #[cfg(target_os = "linux")]
    last_packet_at: Option<Instant>,
    #[cfg(target_os = "linux")]
    standalone_lizard_disabled: bool,
    #[cfg(target_os = "linux")]
    last_watchdog_at: Option<Instant>,
}

impl NeptuneHidBackend {
    /// 创建 Neptune HID 后端实例。
    pub fn new() -> Self {
        Self {
            haptics: NeptuneHidHapticFeedback::new(),
            #[cfg(target_os = "linux")]
            fd: None,
            #[cfg(target_os = "linux")]
            writable: false,
            device_path: None,
            last_state: None,
            last_error: None,
            last_scan_at: None,
            #[cfg(target_os = "linux")]
            opened_at: None,
            #[cfg(target_os = "linux")]
            last_packet_at: None,
            #[cfg(target_os = "linux")]
            standalone_lizard_disabled: false,
            #[cfg(target_os = "linux")]
            last_watchdog_at: None,
        }
    }

    /// 供 `DeskMouseEngine` 注入的触觉反馈 Trait 句柄。
    pub fn haptic_feedback_trait(&self) -> Arc<dyn IHapticFeedback> {
        self.haptics.clone()
    }

    /// 返回当前打开的 `/dev/hidrawX` 路径（诊断用）。
    pub fn device_path(&self) -> Option<&Path> {
        self.device_path.as_deref()
    }

    #[cfg(target_os = "linux")]
    fn ensure_open(&mut self) -> bool {
        if self.fd.is_some() {
            return true;
        }
        let now = Instant::now();
        if self
            .last_scan_at
            .is_some_and(|t| now.duration_since(t) < RECONNECT_SCAN_INTERVAL)
        {
            return false;
        }
        self.last_scan_at = Some(now);

        let Some(path) = find_neptune_hidraw_path() else {
            self.last_error = None;
            return false;
        };

        let (fd, writable) = match linux_ffi::open_path(&path, O_RDWR | O_NONBLOCK | O_CLOEXEC) {
            Ok(fd) => (fd, true),
            Err(_) => match linux_ffi::open_path(&path, O_RDONLY | O_NONBLOCK | O_CLOEXEC) {
                Ok(fd) => (fd, false),
                Err(err) => {
                    self.last_error = Some(format!("无法打开 {}：{err}", path.display()));
                    return false;
                }
            },
        };

        self.fd = Some(fd);
        self.writable = writable;
        self.device_path = Some(path.clone());
        self.opened_at = Some(now);
        self.last_packet_at = None;
        self.standalone_lizard_disabled = false;
        self.last_watchdog_at = None;
        self.last_error = None;
        if writable {
            self.haptics.attach_device(path);
        }
        true
    }

    #[cfg(target_os = "linux")]
    fn close_handle(&mut self) {
        self.haptics.detach_device();
        if let Some(fd) = self.fd.take() {
            linux_ffi::close_fd(fd);
        }
        self.writable = false;
        self.device_path = None;
        self.last_state = None;
        self.opened_at = None;
        self.last_packet_at = None;
        self.standalone_lizard_disabled = false;
        self.last_watchdog_at = None;
    }

    #[cfg(target_os = "linux")]
    fn maybe_manage_standalone_lizard(&mut self, now: Instant) {
        if !self.writable {
            return;
        }
        let Some(fd) = self.fd else {
            return;
        };

        // 如果 Steam 正在运行，hidraw2 持续每 4ms 推送 0x09 报文，绝不干预 Lizard Mode。
        if !self.standalone_lizard_disabled {
            let reference = self.last_packet_at.or(self.opened_at);
            if reference.is_some_and(|t| {
                now.duration_since(t) >= Duration::from_millis(STANDALONE_LIZARD_SILENCE_MS)
            }) {
                let mut cmd = build_neptune_simple_feature_cmd(ID_CLEAR_DIGITAL_MAPPINGS);
                if linux_ffi::hid_send_feature_report_65(fd, &mut cmd).is_ok() {
                    self.standalone_lizard_disabled = true;
                    self.last_watchdog_at = Some(now);
                }
            }
        } else if self.last_watchdog_at.is_none_or(|t| {
            now.duration_since(t) >= Duration::from_millis(STANDALONE_WATCHDOG_INTERVAL_MS)
        }) {
            let mut cmd = build_neptune_simple_feature_cmd(ID_CLEAR_DIGITAL_MAPPINGS);
            let _ = linux_ffi::hid_send_feature_report_65(fd, &mut cmd);
            self.last_watchdog_at = Some(now);
        }
    }
}

impl Default for NeptuneHidBackend {
    fn default() -> Self {
        Self::new()
    }
}

impl IControllerBackend for NeptuneHidBackend {
    fn poll(&mut self) -> ControllerState {
        #[cfg(target_os = "linux")]
        {
            if !self.ensure_open() {
                return ControllerState::disconnected();
            }

            let fd = self.fd.expect("ensure_open 返回 true 后 fd 必存在");
            let mut buf = [0u8; 64];
            let mut got_packet = false;
            let mut latest_qam = false;

            // 排空内核环形缓冲，始终取最新一帧，避免 250Hz 积压导致鼠标拖尾。
            for _ in 0..64 {
                let n = unsafe {
                    linux_ffi::read(fd, buf.as_mut_ptr().cast(), buf.len())
                };
                if n > 0 {
                    let slice = &buf[..(n as usize)];
                    if let Some(state) = parse_neptune_input_report(slice) {
                        got_packet = true;
                        latest_qam = is_neptune_qam_pressed(slice);
                        self.last_state = Some(state);
                    }
                    continue;
                }
                if n == 0 {
                    break;
                }
                let err = std::io::Error::last_os_error();
                let code = err.raw_os_error().unwrap_or(0);
                if code == EAGAIN || code == EINTR {
                    break;
                }
                if code == ENODEV || code == EIO {
                    self.last_error = Some(format!("读取 Steam Deck 手柄中断（{err}），等待重连"));
                    self.close_handle();
                    return ControllerState::disconnected();
                }
                break;
            }

            let now = Instant::now();
            if got_packet {
                self.last_packet_at = Some(now);
            } else {
                self.maybe_manage_standalone_lizard(now);
            }

            if let Some(mut state) = self.last_state.clone() {
                // QAM（...）键按住时同样视同系统快捷键，避免误触桌面输入
                if latest_qam {
                    state.buttons |= ControllerButton::STEAM;
                }
                return state;
            }

            // 刚打开设备尚未收到首帧时，先回报已连接空状态以保持状态机平稳
            ControllerState {
                connected: true,
                device_name: NEPTUNE_DEVICE_NAME.to_string(),
                ..ControllerState::default()
            }
        }
        #[cfg(not(target_os = "linux"))]
        {
            let _ = self.last_scan_at;
            self.last_state
                .clone()
                .unwrap_or_else(ControllerState::disconnected)
        }
    }

    fn release(&mut self, reason: ControllerReleaseReason, restore_lizard_mode: bool) {
        #[cfg(target_os = "linux")]
        {
            let should_restore = self.writable
                && self.standalone_lizard_disabled
                && lizard::should_restore(reason, restore_lizard_mode);
            if should_restore {
                if let Some(fd) = self.fd {
                    let mut restore_map = build_neptune_simple_feature_cmd(0x85);
                    let mut restore_cfg = build_neptune_simple_feature_cmd(0x8E);
                    let _ = linux_ffi::hid_send_feature_report_65(fd, &mut restore_map);
                    let _ = linux_ffi::hid_send_feature_report_65(fd, &mut restore_cfg);
                }
            }
            self.close_handle();
        }
        #[cfg(not(target_os = "linux"))]
        {
            let _ = (reason, restore_lizard_mode, lizard::should_restore);
            self.haptics.detach_device();
            self.last_state = None;
        }
    }

    fn last_error(&self) -> Option<&str> {
        self.last_error.as_deref()
    }
}

impl Drop for NeptuneHidBackend {
    fn drop(&mut self) {
        self.release(ControllerReleaseReason::ProcessExit, false);
    }
}

// -------------------------------------------------------------------------
// 手柄探测命令（与 CLI `probe --seconds N --json` 契约完全对齐）
// -------------------------------------------------------------------------

/// `probe` 子命令的采样结果（字段对齐 Windows 端 `ControllerProbeResult`）。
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

/// 在指定秒数内（约 50ms 步长）探测 Steam Deck Neptune 手柄状态。
pub fn probe_controllers(seconds: f64) -> ControllerProbeResult {
    let mut backend = NeptuneHidBackend::new();
    let clamped = seconds.clamp(0.1, 30.0);
    let deadline = Instant::now() + Duration::from_secs_f64(clamped);

    let mut poll_count = 0usize;
    let mut connected = false;
    let mut device_name = String::new();
    let mut seen_buttons = ControllerButton::NONE;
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
        thread::sleep(Duration::from_millis(50));
    }

    let last_error = backend.last_error().map(str::to_string);
    // 绝不发送 Lizard 恢复帧，保持完全被动无干扰
    backend.release(ControllerReleaseReason::YieldToSteam, false);

    let buttons = desk_core::input::ControllerButtonCatalog::all()
        .iter()
        .copied()
        .filter(|b| seen_buttons.contains(*b))
        .map(|b| desk_core::input::ControllerButtonCatalog::get_canonical_name(b).to_string())
        .collect();

    ControllerProbeResult {
        seconds: clamped,
        poll_count,
        connected,
        device_name,
        buttons,
        raw_sdl_buttons: Vec::new(),
        left_touchpad: left_tp,
        right_touchpad: right_tp,
        left_touchpad_max_pressure: left_max_p,
        right_touchpad_max_pressure: right_max_p,
        last_error,
    }
}
