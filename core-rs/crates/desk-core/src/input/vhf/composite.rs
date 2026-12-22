//! 复合输入注入器：VHF 虚拟 HID 优先 + 零按住延迟降级防跨后端粘键 + 空闲期节流热恢复。

use std::collections::HashSet;
use std::sync::Arc;

use crate::clock::{Clock, SystemClock};
use crate::config::SystemActionType;
use crate::input::vhf::{
    HidUsageMap, KeyboardStateTracker, VhfHidTransport, VhfProtocol, VhfVersionInfo,
};
use crate::input::{
    IInputBackendInfo, IInputInjector, InputBackendKind, MouseButtonKind, VirtualKeyCode,
};

/// 复合输入注入器：优先通过 [`VhfHidTransport`] 注入，故障或未安装时在零按住前提下无缝降级到备用注入器。
/// `SystemAction`（如 `ToggleTouchKeyboard`）和仅属于 Consumer Page 的媒体/浏览器键始终走备用通道。
pub struct CompositeInputInjector<V: VhfHidTransport, F: IInputInjector> {
    vhf_transport: V,
    fallback_injector: F,
    clock: Arc<dyn Clock>,
    reconnect_interval_ms: u64,

    keyboard_tracker: KeyboardStateTracker,
    vhf_pressed_keys: HashSet<VirtualKeyCode>,
    vhf_pressed_mouse_buttons: HashSet<MouseButtonKind>,
    win32_pressed_keys: HashSet<VirtualKeyCode>,
    win32_pressed_mouse_buttons: HashSet<MouseButtonKind>,

    active_backend: InputBackendKind,
    pending_fallback_to_win32: bool,
    fallback_reason: Option<String>,
    driver_version: Option<VhfVersionInfo>,
    driver_version_text: Option<String>,
    last_probe_ms: u64,
    has_probed: bool,
}

impl<V: VhfHidTransport, F: IInputInjector> CompositeInputInjector<V, F> {
    /// 降级状态下自动探测并热恢复 VHF 驱动的默认最小间隔（3 秒）。
    pub const DEFAULT_RECONNECT_INTERVAL_MS: u64 = 3000;

    /// 创建复合输入注入器，并在构造时立即探测一次 VHF 驱动状态。
    pub fn new(vhf_transport: V, fallback_injector: F) -> Self {
        Self::with_options(
            vhf_transport,
            fallback_injector,
            Arc::new(SystemClock::new()),
            Self::DEFAULT_RECONNECT_INTERVAL_MS,
        )
    }

    /// 使用自定义时钟与重连间隔创建复合输入注入器。
    pub fn with_options(
        vhf_transport: V,
        fallback_injector: F,
        clock: Arc<dyn Clock>,
        reconnect_interval_ms: u64,
    ) -> Self {
        let mut injector = Self {
            vhf_transport,
            fallback_injector,
            clock,
            reconnect_interval_ms,
            keyboard_tracker: KeyboardStateTracker::new(),
            vhf_pressed_keys: HashSet::new(),
            vhf_pressed_mouse_buttons: HashSet::new(),
            win32_pressed_keys: HashSet::new(),
            win32_pressed_mouse_buttons: HashSet::new(),
            active_backend: InputBackendKind::Win32SendInput,
            pending_fallback_to_win32: false,
            fallback_reason: None,
            driver_version: None,
            driver_version_text: None,
            last_probe_ms: 0,
            has_probed: false,
        };
        injector.probe_and_switch(true);
        injector
    }

    /// 是否处于“等待旧 VHF 按住键全部松开后再完成降级”的过渡期。
    pub const fn is_pending_fallback(&self) -> bool {
        self.pending_fallback_to_win32
    }

    /// 只读访问底层 VHF 传输（诊断/测试用）。
    pub const fn vhf_transport(&self) -> &V {
        &self.vhf_transport
    }

    /// 可变访问底层 VHF 传输（测试注入故障/状态用）。
    pub fn vhf_transport_mut(&mut self) -> &mut V {
        &mut self.vhf_transport
    }

    /// 只读访问降级注入器（诊断/测试用）。
    pub const fn fallback_injector(&self) -> &F {
        &self.fallback_injector
    }

    /// 可变访问降级注入器。
    pub fn fallback_injector_mut(&mut self) -> &mut F {
        &mut self.fallback_injector
    }

    /// 显式通知传输故障（例如来自驱动事件回调）。
    pub fn notify_transport_fault(&mut self, reason: &str) {
        if self.active_backend == InputBackendKind::VhfVirtualHid {
            self.handle_vhf_fault(reason);
        }
    }

    /// 在零按住输入时主动探测一次后端状态或执行空闲热恢复。
    pub fn refresh_backend_if_idle_internal(&mut self, force: bool) {
        self.drain_transport_fault();
        if self.has_any_held_inputs() {
            return;
        }

        if self.active_backend == InputBackendKind::Win32SendInput {
            self.probe_and_switch(force);
        } else if !self.vhf_transport.is_connected() {
            let reason = self
                .vhf_transport
                .last_error()
                .unwrap_or("VHF 驱动连接已断开")
                .to_string();
            self.handle_vhf_fault(&reason);
        }
    }

    fn drain_transport_fault(&mut self) {
        if let Some(reason) = self.vhf_transport.take_fault() {
            if self.active_backend == InputBackendKind::VhfVirtualHid {
                self.handle_vhf_fault(&reason);
            }
        }
    }

    fn handle_win32_key(&mut self, key: VirtualKeyCode, down: bool) {
        if down {
            if !self.win32_pressed_keys.insert(key) {
                return;
            }
        } else if !self.win32_pressed_keys.remove(&key) {
            return;
        }

        self.fallback_injector.key(key, down);
    }

    fn submit_current_keyboard_state(&mut self) -> bool {
        let report = self.keyboard_tracker.to_report_bytes();
        self.vhf_transport.submit_keyboard_report(&report)
    }

    fn submit_current_mouse_state(
        &mut self,
        dx: i32,
        dy: i32,
        v_wheel: i32,
        h_wheel: i32,
    ) -> bool {
        let report = VhfProtocol::build_mouse_report(
            self.get_vhf_mouse_buttons_mask(),
            dx,
            dy,
            v_wheel,
            h_wheel,
        );
        self.vhf_transport.submit_mouse_report(&report)
    }

    fn get_vhf_mouse_buttons_mask(&self) -> u8 {
        let mut mask = 0u8;
        for &btn in &self.vhf_pressed_mouse_buttons {
            mask |= VhfProtocol::get_mouse_button_mask(btn);
        }
        mask
    }

    fn maybe_hot_recover_before_new_action(&mut self) {
        if self.active_backend != InputBackendKind::Win32SendInput || self.has_any_held_inputs() {
            return;
        }
        self.probe_and_switch(false);
    }

    fn probe_and_switch(&mut self, force: bool) {
        let now = self.clock.now_ms();
        if !force
            && self.has_probed
            && now.saturating_sub(self.last_probe_ms) < self.reconnect_interval_ms
        {
            return;
        }

        self.last_probe_ms = now;
        self.has_probed = true;

        if self.vhf_transport.try_ensure_connected() {
            self.active_backend = InputBackendKind::VhfVirtualHid;
            self.pending_fallback_to_win32 = false;
            self.driver_version = self.vhf_transport.driver_version();
            self.driver_version_text = self.driver_version.map(|v| v.version_text());
            self.fallback_reason = None;
        } else {
            self.active_backend = InputBackendKind::Win32SendInput;
            self.pending_fallback_to_win32 = false;
            self.driver_version = None;
            self.driver_version_text = None;
            self.fallback_reason = Some(
                self.vhf_transport
                    .last_error()
                    .unwrap_or("未检测到 DeskMouse VHF 虚拟 HID 驱动")
                    .to_string(),
            );
        }
    }

    fn handle_vhf_fault(&mut self, reason: &str) {
        let effective = if reason.trim().is_empty() {
            "VHF 虚拟 HID 传输故障".to_string()
        } else {
            reason.to_string()
        };
        self.fallback_reason = Some(effective);
        self.driver_version = None;
        self.driver_version_text = None;

        if self.vhf_transport.is_connected() {
            let _ = self.vhf_transport.release_all();
            self.vhf_transport.disconnect();
        }

        self.keyboard_tracker.release_all();

        if self.has_held_vhf_inputs() {
            // 仍有 VHF 按键/鼠键按住：延迟降级至全部松开后，绝不向降级通道发送孤立 up。
            self.pending_fallback_to_win32 = true;
            return;
        }

        self.complete_fallback_to_win32();
    }

    fn try_finalize_pending_fallback(&mut self) {
        if self.pending_fallback_to_win32 && !self.has_held_vhf_inputs() {
            self.complete_fallback_to_win32();
        }
    }

    fn complete_fallback_to_win32(&mut self) {
        self.pending_fallback_to_win32 = false;
        self.active_backend = InputBackendKind::Win32SendInput;
        self.driver_version = None;
        self.driver_version_text = None;
        self.last_probe_ms = self.clock.now_ms();
        self.has_probed = true;
    }

    fn has_held_vhf_inputs(&self) -> bool {
        !self.vhf_pressed_keys.is_empty() || !self.vhf_pressed_mouse_buttons.is_empty()
    }

    fn has_any_held_inputs(&self) -> bool {
        !self.vhf_pressed_keys.is_empty()
            || !self.vhf_pressed_mouse_buttons.is_empty()
            || !self.win32_pressed_keys.is_empty()
            || !self.win32_pressed_mouse_buttons.is_empty()
    }
}

impl<V: VhfHidTransport, F: IInputInjector> IInputBackendInfo for CompositeInputInjector<V, F> {
    fn backend_kind(&self) -> InputBackendKind {
        self.active_backend
    }

    fn backend_name(&self) -> &str {
        if self.active_backend == InputBackendKind::VhfVirtualHid {
            "VHF 虚拟 HID（穿透豆包 & UAC）"
        } else {
            "Win32 SendInput（降级）"
        }
    }

    fn backend_description(&self) -> String {
        if self.active_backend == InputBackendKind::VhfVirtualHid {
            let ver = self
                .driver_version_text
                .as_deref()
                .map(|v| format!(" v{v}"))
                .unwrap_or_default();
            format!(
                "VHF 复合虚拟 HID 驱动{ver}（键盘 + 相对鼠标 + 2D 滚轮，绕过 LLKHF_INJECTED 与 UIPI）。"
            )
        } else {
            match self.fallback_reason.as_deref() {
                Some(reason) if !reason.trim().is_empty() => {
                    format!("Win32 SendInput 降级通道（{reason}）。")
                }
                _ => "Win32 SendInput 降级通道。".to_string(),
            }
        }
    }

    fn virtual_hid_ready(&self) -> bool {
        self.active_backend == InputBackendKind::VhfVirtualHid
            && !self.pending_fallback_to_win32
            && self.vhf_transport.is_connected()
    }

    fn virtual_hid_version(&self) -> Option<&str> {
        if self.virtual_hid_ready() {
            self.driver_version_text.as_deref()
        } else {
            None
        }
    }

    fn fallback_reason(&self) -> Option<&str> {
        if self.active_backend == InputBackendKind::VhfVirtualHid && !self.pending_fallback_to_win32
        {
            None
        } else {
            self.fallback_reason.as_deref()
        }
    }
}

impl<V: VhfHidTransport, F: IInputInjector> IInputInjector for CompositeInputInjector<V, F> {
    fn move_mouse(&mut self, dx: i32, dy: i32) {
        if dx == 0 && dy == 0 {
            return;
        }

        self.drain_transport_fault();
        self.maybe_hot_recover_before_new_action();

        if self.active_backend == InputBackendKind::VhfVirtualHid && !self.pending_fallback_to_win32
        {
            if self.submit_current_mouse_state(dx, dy, 0, 0) {
                return;
            }

            let reason = self
                .vhf_transport
                .last_error()
                .unwrap_or("提交 VHF 鼠标移动报告失败")
                .to_string();
            self.handle_vhf_fault(&reason);
            if self.active_backend != InputBackendKind::Win32SendInput {
                return;
            }
        }

        if self.active_backend == InputBackendKind::Win32SendInput {
            self.fallback_injector.move_mouse(dx, dy);
        }
    }

    fn mouse_button(&mut self, btn: MouseButtonKind, down: bool) {
        self.drain_transport_fault();
        if down {
            self.maybe_hot_recover_before_new_action();
        }

        if self.active_backend == InputBackendKind::VhfVirtualHid {
            if !down && self.win32_pressed_mouse_buttons.remove(&btn) {
                self.fallback_injector.mouse_button(btn, false);
                return;
            }

            if self.pending_fallback_to_win32 {
                if !down {
                    self.vhf_pressed_mouse_buttons.remove(&btn);
                    self.try_finalize_pending_fallback();
                }
                return;
            }

            if down {
                if !self.vhf_pressed_mouse_buttons.insert(btn) {
                    return;
                }
                if !self.submit_current_mouse_state(0, 0, 0, 0) {
                    let reason = self
                        .vhf_transport
                        .last_error()
                        .unwrap_or("提交 VHF 鼠标按下报告失败")
                        .to_string();
                    self.handle_vhf_fault(&reason);
                }
                return;
            }

            if !self.vhf_pressed_mouse_buttons.remove(&btn) {
                return;
            }
            if !self.submit_current_mouse_state(0, 0, 0, 0) {
                let reason = self
                    .vhf_transport
                    .last_error()
                    .unwrap_or("提交 VHF 鼠标抬起报告失败")
                    .to_string();
                self.handle_vhf_fault(&reason);
            }
            return;
        }

        // Win32SendInput 模式
        if !down && self.vhf_pressed_mouse_buttons.remove(&btn) {
            return;
        }

        if down {
            if !self.win32_pressed_mouse_buttons.insert(btn) {
                return;
            }
        } else if !self.win32_pressed_mouse_buttons.remove(&btn) {
            return;
        }

        self.fallback_injector.mouse_button(btn, down);
    }

    fn mouse_wheel(&mut self, vertical_delta: i32, horizontal_delta: i32) {
        if vertical_delta == 0 && horizontal_delta == 0 {
            return;
        }

        self.drain_transport_fault();
        self.maybe_hot_recover_before_new_action();

        if self.active_backend == InputBackendKind::VhfVirtualHid && !self.pending_fallback_to_win32
        {
            if self.submit_current_mouse_state(0, 0, vertical_delta, horizontal_delta) {
                return;
            }

            let reason = self
                .vhf_transport
                .last_error()
                .unwrap_or("提交 VHF 滚轮报告失败")
                .to_string();
            self.handle_vhf_fault(&reason);
            if self.active_backend != InputBackendKind::Win32SendInput {
                return;
            }
        }

        if self.active_backend == InputBackendKind::Win32SendInput {
            self.fallback_injector
                .mouse_wheel(vertical_delta, horizontal_delta);
        }
    }

    fn key(&mut self, key: VirtualKeyCode, down: bool) {
        self.drain_transport_fault();

        if HidUsageMap::try_map(key).is_none() {
            self.handle_win32_key(key, down);
            return;
        }

        if down {
            self.maybe_hot_recover_before_new_action();
        }

        if self.active_backend == InputBackendKind::VhfVirtualHid {
            if !down && self.win32_pressed_keys.remove(&key) {
                self.fallback_injector.key(key, false);
                return;
            }

            if self.pending_fallback_to_win32 {
                if !down {
                    self.vhf_pressed_keys.remove(&key);
                    self.keyboard_tracker.key_up(key);
                    self.try_finalize_pending_fallback();
                }
                return;
            }

            if down {
                if !self.vhf_pressed_keys.insert(key) {
                    return;
                }
                self.keyboard_tracker.key_down(key);
                if !self.submit_current_keyboard_state() {
                    let reason = self
                        .vhf_transport
                        .last_error()
                        .unwrap_or("提交 VHF 键盘按下报告失败")
                        .to_string();
                    self.handle_vhf_fault(&reason);
                }
                return;
            }

            if !self.vhf_pressed_keys.remove(&key) {
                return;
            }
            self.keyboard_tracker.key_up(key);
            if !self.submit_current_keyboard_state() {
                let reason = self
                    .vhf_transport
                    .last_error()
                    .unwrap_or("提交 VHF 键盘抬起报告失败")
                    .to_string();
                self.handle_vhf_fault(&reason);
            }
            return;
        }

        // Win32SendInput 模式
        if !down && self.vhf_pressed_keys.remove(&key) {
            self.keyboard_tracker.key_up(key);
            return;
        }

        self.handle_win32_key(key, down);
    }

    fn system_action(&mut self, action: SystemActionType) {
        self.fallback_injector.system_action(action);
    }

    fn release_all(&mut self) {
        if self.vhf_transport.is_connected() {
            let _ = self.vhf_transport.release_all();
        }
        self.keyboard_tracker.release_all();
        self.vhf_pressed_keys.clear();
        self.vhf_pressed_mouse_buttons.clear();

        self.fallback_injector.release_all();
        self.win32_pressed_keys.clear();
        self.win32_pressed_mouse_buttons.clear();

        if self.pending_fallback_to_win32 {
            self.complete_fallback_to_win32();
        }
    }

    fn foreground_id(&self) -> Option<i64> {
        self.fallback_injector.foreground_id()
    }

    fn is_foreground_elevated(&self) -> bool {
        self.fallback_injector.is_foreground_elevated()
    }

    fn backend_info(&self) -> Option<&dyn IInputBackendInfo> {
        Some(self)
    }

    fn refresh_backend_if_idle(&mut self) {
        self.refresh_backend_if_idle_internal(false);
    }
}
