//! 纯逻辑输入映射状态机：右板鼠标 + 18px 点击防误拖 + 左板 1.5x 主轴锁定 2D 滚轮 +
//! `LeftPadClickGate` + LT 修饰层切层防卡键 + R2 8 扇区轮盘 + 引用计数与安全释放。

use std::collections::HashMap;
use std::sync::Arc;

use crate::clock::{Clock, SystemClock};
use crate::config::{AppConfig, KeyCombo};
use super::keyboard::{BackspaceRepeat, Keyboard};
use crate::input::{
    ActionBindingCompat, ControllerButton, ControllerButtonCatalog, ControllerState,
    IHapticFeedback, IInputInjector, IRadialMenuHost, LeftPadClickGate, MouseButtonKind,
    NullHapticFeedback, NullRadialMenuHost, RadialMenuStateMachine, TouchpadState, TrackpadSide,
    VirtualKeyCode,
};

/// 纯逻辑输入映射状态机（不依赖 OS / SDL，可完全离线确定性单测）。
pub struct InputMapper {
    pub keyboard: Keyboard,
    bindings: HashMap<ControllerButton, ActionBindingCompat>,
    left_layer_bindings: HashMap<ControllerButton, ActionBindingCompat>,
    action_refs: HashMap<ActionBindingCompat, usize>,
    held_key_refs: HashMap<VirtualKeyCode, usize>,
    /// LT 修饰层期间因触发 `KeyCombo` 而保持按住的修饰键（退出 LT 层时逆序统一释放）。
    left_layer_held_modifiers: Vec<VirtualKeyCode>,
    haptic_feedback: Arc<dyn IHapticFeedback>,
    clock: Arc<dyn Clock>,
    left_pad_click_gate: LeftPadClickGate,
    radial_menu_host: Arc<dyn IRadialMenuHost>,
    radial_menu: RadialMenuStateMachine,
    wait_for_rt_release: bool,
    screenshot_due_ms: Option<u64>,

    config: AppConfig,
    last_buttons: ControllerButton,
    suppressed_until_release: ControllerButton,
    left_layer_active: bool,
    lt_backspace: BackspaceRepeat,
    lt_foreground: i64,
    language_press: Option<LanguagePress>,

    right_touch_active: bool,
    right_last_x: f64,
    right_last_y: f64,
    right_remainder_x: f64,
    right_remainder_y: f64,
    right_resting: bool,
    right_still_x: f64,
    right_still_y: f64,
    right_still_since_ms: Option<u64>,

    left_touch_active: bool,
    left_last_x: f64,
    left_last_y: f64,
    left_scroll_origin_x: f64,
    left_scroll_origin_y: f64,
    left_remainder_vertical: f64,
    left_remainder_horizontal: f64,

    right_haptic_dx: f64,
    right_haptic_dy: f64,
    last_right_haptic_ms: Option<u64>,
    last_left_haptic_ms: Option<u64>,

    click_dampening_active: bool,
    click_damp_accum_x: f64,
    click_damp_accum_y: f64,
}

struct LanguagePress {
    key: VirtualKeyCode,
    release_ms: u64,
    foreground: Option<i64>,
}

impl InputMapper {
    // 豆包拼音会忽略同一帧内按下又抬起的独立 Shift。
    const LANGUAGE_TAP_MS: u64 = 80;

    /// 右触控板每滑过约 `0.045` 的归一化矢量净位移，发一次触觉 tick。
    const RIGHT_HAPTIC_DISTANCE_THRESHOLD: f64 = 0.045;
    /// 右触控板两次触觉之间的最小间隔（毫秒）。
    const RIGHT_HAPTIC_MIN_INTERVAL_MS: u64 = 18;
    /// 左触控板两次触觉之间的最小间隔（毫秒）。
    const LEFT_HAPTIC_MIN_INTERVAL_MS: u64 = 25;
    /// 右触控板静止防抖锁的脱离半径（归一化欧氏距离，约 0.18mm）：
    /// 仅当 `mouse_deadzone > 0` 时启用，落指或停稳后锁住拇指贴板微颤；若用户设了更大的死区则取较大值。
    pub const RIGHT_REST_BREAK_THRESHOLD: f64 = 0.0055;
    /// 右触控板滑动后判定“已停稳”的观测半径（小于脱离半径形成迟滞，避免慢速瞄准误锁）。
    pub const RIGHT_REST_REARM_RADIUS: f64 = 0.003;
    /// 右触控板持续停在观测半径内达到此时长（毫秒）后自动重新进入静止防抖锁。
    pub const RIGHT_REST_REARM_MS: u64 = 160;
    /// 鼠标按键按下后的点击防误拖阈值（像素）。
    pub const CLICK_DAMPENING_THRESHOLD_PIXELS: f64 = 18.0;
    /// 左触控板主轴锁定比例（1.5x）。
    const SCROLL_DOMINANT_AXIS_RATIO: f64 = 1.5;
    /// 激活左板 120ms 防误按保护窗的归一化位移阈值。
    pub const LEFT_SCROLL_ACTIVITY_THRESHOLD: f64 = 0.06;

    /// 使用默认空触觉、系统时钟与空轮盘主机创建映射器。
    pub fn new(config: AppConfig) -> Self {
        Self::with_dependencies(
            config,
            Arc::new(NullHapticFeedback),
            Arc::new(SystemClock::new()),
            Arc::new(NullRadialMenuHost),
        )
    }

    /// 注入自定义触觉反馈、单调时钟与轮盘主机创建映射器。
    pub fn with_dependencies(
        config: AppConfig,
        haptic_feedback: Arc<dyn IHapticFeedback>,
        clock: Arc<dyn Clock>,
        radial_menu_host: Arc<dyn IRadialMenuHost>,
    ) -> Self {
        let left_pad_click_gate = LeftPadClickGate::new(clock.clone());
        let radial_menu = RadialMenuStateMachine::new(
            config.right_trigger_hold.radial_menu.clone(),
            if config.trackpad_haptics_enabled {
                haptic_feedback.clone()
            } else {
                Arc::new(NullHapticFeedback)
            },
            config.right_trigger_hold.enter_threshold,
            config.right_trigger_hold.exit_threshold,
        );

        let mut mapper = Self {
            keyboard: Keyboard::default(),
            bindings: HashMap::new(),
            left_layer_bindings: HashMap::new(),
            action_refs: HashMap::new(),
            held_key_refs: HashMap::new(),
            left_layer_held_modifiers: Vec::new(),
            haptic_feedback,
            clock,
            left_pad_click_gate,
            radial_menu_host,
            radial_menu,
            wait_for_rt_release: false,
            screenshot_due_ms: None,
            config,
            last_buttons: ControllerButton::NONE,
            suppressed_until_release: ControllerButton::NONE,
            left_layer_active: false,
            lt_backspace: BackspaceRepeat::default(),
            lt_foreground: 0,
            language_press: None,
            right_touch_active: false,
            right_last_x: 0.0,
            right_last_y: 0.0,
            right_remainder_x: 0.0,
            right_remainder_y: 0.0,
            right_resting: false,
            right_still_x: 0.0,
            right_still_y: 0.0,
            right_still_since_ms: None,
            left_touch_active: false,
            left_last_x: 0.0,
            left_last_y: 0.0,
            left_scroll_origin_x: 0.0,
            left_scroll_origin_y: 0.0,
            left_remainder_vertical: 0.0,
            left_remainder_horizontal: 0.0,
            right_haptic_dx: 0.0,
            right_haptic_dy: 0.0,
            last_right_haptic_ms: None,
            last_left_haptic_ms: None,
            click_dampening_active: false,
            click_damp_accum_x: 0.0,
            click_damp_accum_y: 0.0,
        };
        mapper.keyboard.set_dual_pad(mapper.config.keyboard_dual_pad);
        mapper.rebuild_bindings();
        mapper
    }

    /// 当前生效配置引用。
    pub const fn config(&self) -> &AppConfig {
        &self.config
    }

    /// 是否还有被按住的映射动作或处于按下状态的触控板。
    pub fn has_active_state(&self) -> bool {
        !self.action_refs.is_empty()
            || !self.held_key_refs.is_empty()
            || !self.left_layer_held_modifiers.is_empty()
            || self.radial_menu.is_open()
            || self.keyboard.open
            || self.screenshot_due_ms.is_some()
            || self.right_touch_active
            || self.left_touch_active
    }

    /// 左扳机修饰层当前是否生效。
    pub const fn is_left_trigger_layer_active(&self) -> bool {
        self.left_layer_active
    }

    /// 右扳机轮盘状态机只读访问。
    pub const fn radial_menu(&self) -> &RadialMenuStateMachine {
        &self.radial_menu
    }

    /// 左触摸板按压门控只读访问。
    pub const fn left_pad_click_gate(&self) -> &LeftPadClickGate {
        &self.left_pad_click_gate
    }

    /// 当前处于按下状态的键盘键列表。
    pub fn pressed_keys(&self) -> Vec<VirtualKeyCode> {
        self.held_key_refs
            .iter()
            .filter_map(|(&vk, &count)| (count > 0).then_some(vk))
            .collect()
    }

    /// 当前处于按下状态的鼠标键列表。
    pub fn pressed_mouse_buttons(&self) -> Vec<MouseButtonKind> {
        self.action_refs
            .iter()
            .filter_map(|(binding, &count)| {
                if count > 0 {
                    binding.as_mouse_button()
                } else {
                    None
                }
            })
            .collect()
    }

    /// 切换配置：先 [`Self::reset_and_release`] 释放旧配置下仍按住的全部按键，再应用新配置。
    pub fn apply_config(&mut self, config: AppConfig, injector: &mut dyn IInputInjector) {
        self.reset_and_release(injector);
        self.config = config;
        self.keyboard.set_dual_pad(self.config.keyboard_dual_pad);
        self.rebuild_bindings();
    }

    /// 处理一帧手柄快照。`connected == false` 时自动释放所有已按下按键。
    ///
    /// 当 `Steam`（Guide）键未在基础层或 LT 层显式绑定且当前处于按住状态时，
    /// 自动静默暂停映射并释放已按动作，避免与 Steam Guide Chord（如 `Steam+X` 虚拟键盘、
    /// `Steam+R1` 截图、`Steam+方向键` 调亮度）双触发冲突。
    pub fn process(&mut self, state: &ControllerState, injector: &mut dyn IInputInjector) {
        if !state.connected {
            if self.has_active_state() || !self.last_buttons.is_empty() {
                self.reset_and_release(injector);
            } else {
                self.reset_touchpads();
            }
            return;
        }

        let steam_chord_active = state.buttons.contains(ControllerButton::STEAM)
            && !self.bindings.contains_key(&ControllerButton::STEAM)
            && !self.left_layer_bindings.contains_key(&ControllerButton::STEAM);
        if steam_chord_active {
            if self.has_active_state() || !self.last_buttons.is_empty() {
                self.reset_and_release(injector);
            } else {
                self.reset_touchpads();
            }
            return;
        }

        // 让桌面界面先收到 commit 并隐藏轮盘。等待期间保持轮询，重开轮盘则取消旧请求。
        if let Some(due) = self.screenshot_due_ms {
            let now = self.clock.now_ms();
            if state.right_trigger >= self.config.right_trigger_hold.enter_threshold {
                self.screenshot_due_ms = None;
            } else if now < due {
                self.last_buttons = state.buttons;
                self.suppressed_until_release = state.buttons;
                return;
            } else {
                self.screenshot_due_ms = None;
                // 从长时间卡顿恢复时不补发过期按键。
                if now - due < 500 {
                    let action = ActionBindingCompat::KeyCombo(KeyCombo::screenshot());
                    self.emit_down(action, injector);
                    self.emit_up(action, injector);
                }
            }
        }
        if self.language_press.as_ref().is_some_and(|press| {
            !self.keyboard.open || self.clock.now_ms() >= press.release_ms
                || injector.foreground_id() != press.foreground
        }) {
            self.release_language_key(injector);
        }
        self.process_layers(state, injector);
        if self.radial_menu.is_open() || self.screenshot_due_ms.is_some() {
            self.keyboard.suspend();
            self.reset_touchpads();
            return;
        }
        self.process_buttons(state.buttons, injector);
        self.tick_lt_backspace(state, injector);
        let dual_pad_typing = self.keyboard.open && self.config.keyboard_dual_pad;
        if !dual_pad_typing {
            self.process_right_touchpad(state.right_touchpad, injector);
        }
        if self.keyboard.open {
            self.process_keyboard(state, injector);
        } else {
            self.process_left_touchpad(state.left_touchpad, injector);
        }
    }

    /// 安全释放：对所有仍按住的键盘键和鼠标键各发一次 up，清空状态并调用 `injector.release_all()`。
    pub fn reset_and_release(&mut self, injector: &mut dyn IInputInjector) {
        self.keyboard.close();
        self.screenshot_due_ms = None;
        self.release_held_actions_only(injector);
        self.last_buttons = ControllerButton::NONE;
        self.suppressed_until_release = ControllerButton::NONE;
        self.left_layer_active = false;
        self.left_pad_click_gate.reset();
        self.close_radial_menu_if_open();
        self.reset_touchpads();
        injector.release_all();
    }

    fn rebuild_bindings(&mut self) {
        self.bindings.clear();
        self.left_layer_bindings.clear();

        for (name, binding) in &self.config.left_trigger_hold.bindings {
            if let Some(button) = ControllerButtonCatalog::try_parse_name(name) {
                if binding.is_valid() {
                    self.left_layer_bindings.insert(button, *binding);
                }
            }
        }

        self.radial_menu = RadialMenuStateMachine::new(
            self.config.right_trigger_hold.radial_menu.clone(),
            if self.config.trackpad_haptics_enabled {
                self.haptic_feedback.clone()
            } else {
                Arc::new(NullHapticFeedback)
            },
            self.config.right_trigger_hold.enter_threshold,
            self.config.right_trigger_hold.exit_threshold,
        );

        for (name, binding) in &self.config.bindings {
            if let Some(button) = ControllerButtonCatalog::try_parse_name(name) {
                if !binding.is_none() && binding.is_valid() {
                    self.bindings.insert(button, *binding);
                }
            }
        }
    }

    fn process_layers(&mut self, state: &ControllerState, injector: &mut dyn IInputInjector) {
        if state.right_trigger <= 0.0 || state.right_trigger < self.config.right_trigger_hold.exit_threshold {
            self.wait_for_rt_release = false;
        }
        if self.config.right_trigger_hold.enabled && !self.wait_for_rt_release {
            let update = self.radial_menu.update(
                state.right_trigger,
                state.right_stick_x,
                state.right_stick_y,
                self.config.trackpad_haptics_strength,
            );

            if update.session_opened {
                // 轮盘打开优先于 LeftTriggerHold：旧层按住的动作先抬起并重播种。
                self.left_layer_active = false;
                self.flush_for_layer_switch(state.buttons, injector);
                self.radial_menu_host
                    .open_menu(update.session_id, &self.config.right_trigger_hold.radial_menu);
            }

            if update.selection_changed {
                self.radial_menu_host
                    .update_selection(update.session_id, update.selected_index);
            }

            if update.session_closed {
                self.flush_for_layer_switch(state.buttons, injector);
                let selection = update.selected_index.and_then(|index| {
                    let item = self.config.right_trigger_hold.radial_menu.items.get(index)?;
                    (item.action != ActionBindingCompat::None).then_some((index, item.action))
                });
                self.radial_menu_host.close(update.session_id, selection.map(|s| s.0));
                if let Some((_, action)) = selection {
                    if action == ActionBindingCompat::KeyCombo(KeyCombo::screenshot()) {
                        self.screenshot_due_ms = Some(self.clock.now_ms().saturating_add(100));
                        return;
                    }
                    self.emit_down(action, injector);
                    self.emit_up(action, injector);
                }
            }
        } else if self.radial_menu.is_open() {
            self.close_radial_menu_if_open();
        }

        let lt = &self.config.left_trigger_hold;
        let desired_layer = if !lt.enabled || self.radial_menu.is_open() {
            false
        } else if self.left_layer_active {
            state.left_trigger >= lt.exit_threshold
        } else {
            state.left_trigger >= lt.enter_threshold
        };

        if desired_layer != self.left_layer_active {
            self.left_layer_active = desired_layer;
            self.flush_for_layer_switch(state.buttons, injector);
        }
    }

    fn close_radial_menu_if_open(&mut self) {
        if !self.radial_menu.cancel() {
            return;
        }
        self.wait_for_rt_release = true;
        let session_id = self.radial_menu.session_id();
        self.radial_menu_host.close(session_id, None);
    }

    fn flush_for_layer_switch(
        &mut self,
        current_buttons: ControllerButton,
        injector: &mut dyn IInputInjector,
    ) {
        self.release_held_actions_only(injector);
        self.last_buttons = current_buttons;
        self.suppressed_until_release = current_buttons;
    }

    fn release_held_actions_only(&mut self, injector: &mut dyn IInputInjector) {
        self.lt_backspace.cancel();
        self.release_language_key(injector);
        let held: Vec<(ActionBindingCompat, usize)> =
            self.action_refs.iter().map(|(&b, &c)| (b, c)).collect();
        let layer_mods: Vec<VirtualKeyCode> = std::mem::take(&mut self.left_layer_held_modifiers);

        // 1. 先释放所有普通按键、组合键主键与鼠标按键（确保在松开修饰键之前抬起主键）
        for (binding, count) in &held {
            if *count == 0 {
                continue;
            }
            if let Some(key) = binding.as_key() {
                self.release_key(key, injector);
            } else if let Some(combo) = binding.as_key_combo() {
                self.release_key(combo.key(), injector);
            } else if let Some(btn) = binding.as_mouse_button() {
                injector.mouse_button(btn, false);
            }
        }

        // 2. 再逆序释放 LT 层挂起保持的修饰键（例如按住 LT 切窗口后松开 LT 才释放 LeftAlt）
        for m in layer_mods.into_iter().rev() {
            self.release_key(m, injector);
        }

        // 3. 兜底释放其余仍在按住的键（例如基础层 KeyCombo 的修饰键）
        let remaining: Vec<VirtualKeyCode> = self
            .held_key_refs
            .drain()
            .filter_map(|(vk, count)| (count > 0).then_some(vk))
            .collect();
        for vk in remaining {
            injector.key(vk, false);
        }

        self.action_refs.clear();
        self.reset_click_dampening();
    }

    fn press_key(&mut self, key: VirtualKeyCode, injector: &mut dyn IInputInjector) {
        let count = self.held_key_refs.get(&key).copied().unwrap_or(0);
        if count == 0 {
            injector.key(key, true);
        }
        self.held_key_refs.insert(key, count + 1);
    }

    fn release_key(&mut self, key: VirtualKeyCode, injector: &mut dyn IInputInjector) {
        let Some(&count) = self.held_key_refs.get(&key) else {
            return;
        };
        if count <= 1 {
            self.held_key_refs.remove(&key);
            if count == 1 {
                injector.key(key, false);
            }
        } else {
            self.held_key_refs.insert(key, count - 1);
        }
    }

    pub fn toggle_keyboard(&mut self) {
        if self.keyboard.enabled && !self.radial_menu.is_open() {
            self.lt_backspace.cancel();
            self.keyboard.toggle(self.clock.now_ms());
            self.reset_left_touchpad();
            if self.config.keyboard_dual_pad {
                self.reset_right_touchpad();
            }
        }
    }

    pub fn cancel_keyboard_repeat(&mut self) {
        self.keyboard.cancel_repeat();
    }

    pub fn keyboard_command(
        &mut self, session: u64, revision: u32, action: super::keyboard::KeyboardAction,
        injector: &mut dyn IInputInjector,
    ) {
        use super::keyboard::KeyboardAction;
        if action == KeyboardAction::CancelPress {
            if self.keyboard.view.session == session {
                self.keyboard.cancel_repeat();
            }
            return;
        }
        // LT 可在浮层首次绘制时改变布局。就绪只确认会话，点击仍严格校验布局。
        if action == KeyboardAction::Ready {
            self.keyboard.ready(session);
            return;
        }
        if !self.keyboard.accepts(session, revision) {
            return;
        }
        match action {
            KeyboardAction::Dismiss | KeyboardAction::Fallback => {
                self.release_language_key(injector);
                self.lt_backspace.cancel();
                self.keyboard.close();
                self.reset_left_touchpad();
                if self.config.keyboard_dual_pad {
                    self.reset_right_touchpad();
                }
                if action == KeyboardAction::Fallback {
                    injector.system_action(crate::config::SystemActionType::ToggleTouchKeyboard);
                }
            }
            KeyboardAction::ToggleDock => {
                self.keyboard.set_dock_bottom(!self.keyboard.view.dock_bottom);
            }
            KeyboardAction::Key(id) => {
                self.keyboard.cancel_repeat();
                self.type_key(id, injector);
            }
            KeyboardAction::KeyDown(id) => {
                if let Some((key, shift)) = self.keyboard.begin_key_down(id, self.clock.now_ms()) {
                    self.lt_backspace.cancel();
                    self.emit_keyboard_stroke(key, shift, injector);
                }
            }
            KeyboardAction::Ready | KeyboardAction::CancelPress => unreachable!(),
        }
    }

    fn release_language_key(&mut self, injector: &mut dyn IInputInjector) {
        if let Some(press) = self.language_press.take() {
            self.release_key(press.key, injector);
        }
    }

    fn emit_keyboard_stroke(&mut self, key: VirtualKeyCode, shift: bool, injector: &mut dyn IInputInjector) {
        self.release_language_key(injector);
        if matches!(key, VirtualKeyCode::LeftShift | VirtualKeyCode::LeftControl) {
            self.press_key(key, injector);
            self.language_press = Some(LanguagePress {
                key,
                release_ms: self.clock.now_ms().saturating_add(Self::LANGUAGE_TAP_MS),
                foreground: injector.foreground_id(),
            });
            return;
        }
        if shift { self.press_key(VirtualKeyCode::LeftShift, injector); }
        self.press_key(key, injector);
        self.release_key(key, injector);
        if shift { self.release_key(VirtualKeyCode::LeftShift, injector); }
    }

    fn type_key(&mut self, id: usize, injector: &mut dyn IInputInjector) {
        if let Some((key, shift)) = self.keyboard.activate(id) {
            self.emit_keyboard_stroke(key, shift, injector);
        }
    }

    fn process_keyboard(&mut self, state: &ControllerState, injector: &mut dyn IInputInjector) {
        let before = self.keyboard.view;
        let now = self.clock.now_ms();
        if self.keyboard.timed_out(now) {
            self.keyboard_command(before.session, before.revision, super::keyboard::KeyboardAction::Fallback, injector);
            return;
        }
        // LT 本身只改变键帽，LT+Y 等快捷键实际持有修饰键时才阻塞打字。
        let blocked = !self.left_layer_held_modifiers.is_empty();
        self.keyboard.set_trigger_shift(self.left_layer_active);
        if let Some((key, shift)) = self.keyboard.tick_repeat(now, blocked) {
            self.emit_keyboard_stroke(key, shift, injector);
        }
        let (left_hit, right_hit) = self.keyboard.update(state, now, blocked);
        let view = self.keyboard.view;
        if let Some(id) = left_hit {
            self.pulse_trackpad_click_haptic(TrackpadSide::Left);
            self.type_key(id, injector);
        } else if view.selected.is_some()
            && before.selected != view.selected
            && self.config.trackpad_haptics_enabled
        {
            self.haptic_feedback
                .pulse_trackpad_tick(TrackpadSide::Left, self.config.trackpad_haptics_strength);
        }
        if let Some(id) = right_hit {
            self.pulse_trackpad_click_haptic(TrackpadSide::Right);
            self.type_key(id, injector);
        } else if view.right_selected.is_some()
            && before.right_selected != view.right_selected
            && self.config.trackpad_haptics_enabled
        {
            self.haptic_feedback
                .pulse_trackpad_tick(TrackpadSide::Right, self.config.trackpad_haptics_strength);
        }
    }

    fn process_buttons(&mut self, buttons: ControllerButton, injector: &mut dyn IInputInjector) {
        let was_open = self.keyboard.open;
        for &button in ControllerButtonCatalog::all() {
            let was_down = self.last_buttons.contains(button);
            let is_down = buttons.contains(button);
            if was_down == is_down {
                continue;
            }

            if is_down {
                if (was_open || self.keyboard.open) && button == ControllerButton::LEFT_TRACKPAD_CLICK {
                    self.suppressed_until_release |= button;
                    continue;
                }
                if (was_open || self.keyboard.open)
                    && self.config.keyboard_dual_pad
                    && button == ControllerButton::RIGHT_TRACKPAD_CLICK
                {
                    self.suppressed_until_release |= button;
                    continue;
                }
                if self.suppressed_until_release.contains(button) {
                    continue;
                }

                if button == ControllerButton::LEFT_TRACKPAD_CLICK {
                    if !self.left_pad_click_gate.on_press_down() {
                        continue;
                    }
                    self.clear_left_scroll_remainder();
                    self.handle_button_down(button, injector);
                    self.pulse_trackpad_click_haptic(TrackpadSide::Left);
                    continue;
                }

                if button == ControllerButton::RIGHT_TRACKPAD_CLICK {
                    self.handle_button_down(button, injector);
                    self.pulse_trackpad_click_haptic(TrackpadSide::Right);
                    continue;
                }

                self.handle_button_down(button, injector);
            } else {
                let suppressed = self.suppressed_until_release.contains(button);
                if suppressed {
                    self.suppressed_until_release &= !button;
                }

                if button == ControllerButton::LEFT_TRACKPAD_CLICK {
                    let accepted = self.left_pad_click_gate.on_press_up();
                    if accepted {
                        self.clear_left_scroll_remainder();
                    }
                    if !suppressed && accepted {
                        self.handle_button_up(button, injector);
                    }
                    continue;
                }

                if !suppressed {
                    self.handle_button_up(button, injector);
                }
            }
        }

        self.last_buttons = buttons;
    }

    fn tick_lt_backspace(&mut self, state: &ControllerState, injector: &mut dyn IInputInjector) {
        if !self.lt_backspace.active() {
            return;
        }
        if !state.is_pressed(ControllerButton::EAST)
            || !self.held_key_refs.is_empty()
            || injector.foreground_id() != Some(self.lt_foreground)
        {
            self.lt_backspace.cancel();
        } else if self.lt_backspace.tick(self.clock.now_ms()) {
            self.emit_keyboard_stroke(VirtualKeyCode::Backspace, false, injector);
        }
    }

    fn handle_button_down(&mut self, button: ControllerButton, injector: &mut dyn IInputInjector) {
        let binding = self.resolve_binding(button);
        // 已知前台时由核心逐次点按，避免平台自动重复与软件连删叠加。
        if self.left_layer_active
            && button == ControllerButton::EAST
            && binding.as_key() == Some(VirtualKeyCode::Backspace)
        {
            if let Some(target) = injector.foreground_id() {
                self.suppressed_until_release |= button;
                self.keyboard.cancel_repeat();
                if target != 0 {
                    self.emit_keyboard_stroke(VirtualKeyCode::Backspace, false, injector);
                    self.lt_foreground = target;
                    self.lt_backspace.start(self.clock.now_ms());
                }
                return;
            }
        }
        if binding.is_none() {
            return;
        }

        let count = self.action_refs.get(&binding).copied().unwrap_or(0);
        if count == 0 {
            self.emit_down(binding, injector);
        }
        self.action_refs.insert(binding, count + 1);
    }

    fn handle_button_up(&mut self, button: ControllerButton, injector: &mut dyn IInputInjector) {
        let binding = self.resolve_binding(button);
        if binding.is_none() {
            return;
        }

        let Some(&count) = self.action_refs.get(&binding) else {
            return;
        };
        if count == 0 {
            return;
        }

        if count > 1 {
            self.action_refs.insert(binding, count - 1);
            return;
        }

        self.action_refs.remove(&binding);
        self.emit_up(binding, injector);
    }

    fn resolve_binding(&self, button: ControllerButton) -> ActionBindingCompat {
        if self.left_layer_active {
            if let Some(&layer_binding) = self.left_layer_bindings.get(&button) {
                return layer_binding;
            }
            if !self.config.left_trigger_hold.fallthrough_to_base {
                return ActionBindingCompat::None;
            }
        }

        self.bindings
            .get(&button)
            .copied()
            .unwrap_or(ActionBindingCompat::None)
    }

    fn emit_down(&mut self, binding: ActionBindingCompat, injector: &mut dyn IInputInjector) {
        // 只在确实要发下一个动作时提前松键，触控板轻压后补报的实体点击不算新动作。
        self.release_language_key(injector);
        if let Some(key) = binding.as_key() {
            self.press_key(key, injector);
        } else if let Some(combo) = binding.as_key_combo() {
            if self.left_layer_active {
                // LT 修饰层期间：修饰键随层保持按住，允许按住 LT 连续点按主键（如 LT+Y 连续 Alt+Tab 切窗口），
                // 松开 LT 退出层时统一释放修饰键确认选择。
                for m in combo.modifiers() {
                    if !self.left_layer_held_modifiers.contains(&m) {
                        self.left_layer_held_modifiers.push(m);
                        self.press_key(m, injector);
                    }
                }
                self.press_key(combo.key(), injector);
            } else {
                for m in combo.modifiers() {
                    self.press_key(m, injector);
                }
                self.press_key(combo.key(), injector);
            }
        } else if let Some(btn) = binding.as_mouse_button() {
            injector.mouse_button(btn, true);
            // 鼠标任意键（Left/Right/Middle）按下瞬间开启 18px 点击防误拖锁。
            self.click_dampening_active = true;
            self.click_damp_accum_x = 0.0;
            self.click_damp_accum_y = 0.0;
        } else if let Some(action) = binding.as_system_action() {
            if action == crate::config::SystemActionType::ToggleTouchKeyboard && self.keyboard.enabled {
                self.toggle_keyboard();
            } else if action == crate::config::SystemActionType::ToggleKeyboardDualPad {
                let next = !self.config.keyboard_dual_pad;
                self.config.keyboard_dual_pad = next;
                self.keyboard.set_dual_pad(next);
                self.reset_right_touchpad();
                self.radial_menu_host.on_keyboard_dual_pad_changed(next);
            } else if action == crate::config::SystemActionType::CycleMicrophone {
                self.radial_menu_host.cycle_microphone(
                    &self.config.right_trigger_hold.radial_menu.microphone_ids,
                );
            } else {
                injector.system_action(action);
            }
        }
    }

    fn emit_up(&mut self, binding: ActionBindingCompat, injector: &mut dyn IInputInjector) {
        if let Some(key) = binding.as_key() {
            self.release_key(key, injector);
        } else if let Some(combo) = binding.as_key_combo() {
            self.release_key(combo.key(), injector);
            if !self.left_layer_active {
                for m in combo.modifiers().into_iter().rev() {
                    self.release_key(m, injector);
                }
            }
        } else if let Some(btn) = binding.as_mouse_button() {
            injector.mouse_button(btn, false);
            if !self.has_any_pressed_mouse_button() {
                self.reset_click_dampening();
            }
        }
    }

    fn pulse_trackpad_click_haptic(&self, side: TrackpadSide) {
        if !self.config.trackpad_haptics_enabled {
            return;
        }
        self.haptic_feedback
            .pulse_trackpad_click(side, self.config.trackpad_haptics_strength);
    }

    fn clear_left_scroll_remainder(&mut self) {
        self.left_remainder_vertical = 0.0;
        self.left_remainder_horizontal = 0.0;
        if self.left_touch_active {
            self.left_scroll_origin_x = self.left_last_x;
            self.left_scroll_origin_y = self.left_last_y;
        }
    }

    fn has_any_pressed_mouse_button(&self) -> bool {
        self.action_refs
            .iter()
            .any(|(binding, &count)| count > 0 && binding.as_mouse_button().is_some())
    }

    fn reset_click_dampening(&mut self) {
        self.click_dampening_active = false;
        self.click_damp_accum_x = 0.0;
        self.click_damp_accum_y = 0.0;
    }

    fn process_right_touchpad(
        &mut self,
        pad: TouchpadState,
        injector: &mut dyn IInputInjector,
    ) {
        if !pad.down {
            if self.right_touch_active {
                self.reset_right_touchpad();
            }
            return;
        }

        let now = self.clock.now_ms();
        let rest_lock_enabled = self.config.mouse_deadzone > 0.0;

        if !self.right_touch_active {
            // 首次按下（false -> true）只记录基准点，不产生位移；死区 > 0 时默认进入静止防抖锁。
            self.right_touch_active = true;
            self.right_last_x = pad.x;
            self.right_last_y = pad.y;
            self.right_remainder_x = 0.0;
            self.right_remainder_y = 0.0;
            self.right_resting = rest_lock_enabled;
            self.right_still_x = pad.x;
            self.right_still_y = pad.y;
            self.right_still_since_ms = Some(now);
            return;
        }

        let dx = pad.x - self.right_last_x;
        let dy = pad.y - self.right_last_y;
        let mut move_dx = dx;
        let mut move_dy = dy;

        if rest_lock_enabled {
            let rest_break = self
                .config
                .mouse_deadzone
                .max(Self::RIGHT_REST_BREAK_THRESHOLD);
            let rest_rearm = self
                .config
                .mouse_deadzone
                .max(Self::RIGHT_REST_REARM_RADIUS);

            if self.right_resting {
                let dist = dx.hypot(dy);
                if dist < rest_break {
                    return;
                }
                // 有意滑动挣脱静止锁：扣除超出用户死区的额外静止半径，避免起步瞬间突跳。
                self.right_resting = false;
                let rest_extra = (rest_break - self.config.mouse_deadzone).max(0.0);
                if rest_extra > 0.0 && dist > 0.0 {
                    let scale = ((dist - rest_extra) / dist).max(0.0);
                    move_dx = dx * scale;
                    move_dy = dy * scale;
                }
                self.right_still_x = pad.x;
                self.right_still_y = pad.y;
                self.right_still_since_ms = Some(now);
            } else {
                let still_dist = (pad.x - self.right_still_x).hypot(pad.y - self.right_still_y);
                if still_dist > rest_rearm {
                    self.right_still_x = pad.x;
                    self.right_still_y = pad.y;
                    self.right_still_since_ms = Some(now);
                } else if let Some(since) = self.right_still_since_ms {
                    if now.saturating_sub(since) >= Self::RIGHT_REST_REARM_MS {
                        self.right_resting = true;
                        self.right_last_x = pad.x;
                        self.right_last_y = pad.y;
                        self.right_remainder_x = 0.0;
                        self.right_remainder_y = 0.0;
                        self.right_haptic_dx = 0.0;
                        self.right_haptic_dy = 0.0;
                        return;
                    }
                } else {
                    self.right_still_since_ms = Some(now);
                }

                if dx.abs() < self.config.mouse_deadzone && dy.abs() < self.config.mouse_deadzone {
                    return;
                }
            }
        } else if dx.abs() < self.config.mouse_deadzone && dy.abs() < self.config.mouse_deadzone {
            return;
        }

        self.right_last_x = pad.x;
        self.right_last_y = pad.y;

        let mut delta_px_x = move_dx * self.config.mouse_sensitivity;
        let mut delta_px_y = move_dy * self.config.mouse_sensitivity;

        if self.click_dampening_active {
            if !self.has_any_pressed_mouse_button() {
                self.reset_click_dampening();
            } else {
                self.click_damp_accum_x += delta_px_x;
                self.click_damp_accum_y += delta_px_y;
                let accum_dist =
                    (self.click_damp_accum_x.powi(2) + self.click_damp_accum_y.powi(2)).sqrt();
                if accum_dist < Self::CLICK_DAMPENING_THRESHOLD_PIXELS {
                    return;
                }

                delta_px_x = self.click_damp_accum_x;
                delta_px_y = self.click_damp_accum_y;
                self.reset_click_dampening();
            }
        }

        self.accumulate_right_haptic(move_dx, move_dy);

        let total_x = self.right_remainder_x + delta_px_x;
        let total_y = self.right_remainder_y + delta_px_y;
        let pixels_x = total_x.trunc() as i32;
        let pixels_y = total_y.trunc() as i32;
        self.right_remainder_x = total_x - (pixels_x as f64);
        self.right_remainder_y = total_y - (pixels_y as f64);

        if pixels_x != 0 || pixels_y != 0 {
            injector.move_mouse(pixels_x, pixels_y);
        }
    }

    fn process_left_touchpad(
        &mut self,
        pad: TouchpadState,
        injector: &mut dyn IInputInjector,
    ) {
        if !pad.down {
            if self.left_touch_active {
                self.reset_left_touchpad();
            }
            return;
        }

        if !self.left_touch_active {
            self.left_touch_active = true;
            self.left_last_x = pad.x;
            self.left_last_y = pad.y;
            self.left_scroll_origin_x = pad.x;
            self.left_scroll_origin_y = pad.y;
            self.left_remainder_vertical = 0.0;
            self.left_remainder_horizontal = 0.0;
            return;
        }

        let mut dx = pad.x - self.left_last_x;
        let mut dy = pad.y - self.left_last_y;
        if dx.abs() < self.config.mouse_deadzone && dy.abs() < self.config.mouse_deadzone {
            return;
        }

        if dx == 0.0 && dy == 0.0 {
            return;
        }

        self.left_last_x = pad.x;
        self.left_last_y = pad.y;

        if self.left_pad_click_gate.is_scroll_paused() {
            self.left_scroll_origin_x = pad.x;
            self.left_scroll_origin_y = pad.y;
            return;
        }

        // 1.5x 主轴锁定防串扰
        let abs_dx = dx.abs();
        let abs_dy = dy.abs();
        if abs_dy >= abs_dx * Self::SCROLL_DOMINANT_AXIS_RATIO {
            dx = 0.0;
        } else if abs_dx >= abs_dy * Self::SCROLL_DOMINANT_AXIS_RATIO {
            dy = 0.0;
        }

        let mut vertical = -dy * self.config.scroll_sensitivity;
        if self.config.invert_vertical_scroll {
            vertical = -vertical;
        }

        let mut horizontal = dx * self.config.scroll_sensitivity;
        if self.config.invert_horizontal_scroll {
            horizontal = -horizontal;
        }

        let total_vertical = self.left_remainder_vertical + vertical;
        let total_horizontal = self.left_remainder_horizontal + horizontal;
        let vertical_ticks = total_vertical.trunc() as i32;
        let horizontal_ticks = total_horizontal.trunc() as i32;
        self.left_remainder_vertical = total_vertical - (vertical_ticks as f64);
        self.left_remainder_horizontal = total_horizontal - (horizontal_ticks as f64);

        let origin_dx = pad.x - self.left_scroll_origin_x;
        let origin_dy = pad.y - self.left_scroll_origin_y;
        let scroll_dist_from_origin = (origin_dx * origin_dx + origin_dy * origin_dy).sqrt();

        if vertical_ticks != 0
            || horizontal_ticks != 0
            || scroll_dist_from_origin >= Self::LEFT_SCROLL_ACTIVITY_THRESHOLD
        {
            self.left_pad_click_gate.register_scroll_activity();
            self.left_scroll_origin_x = pad.x;
            self.left_scroll_origin_y = pad.y;
        }

        if vertical_ticks != 0 || horizontal_ticks != 0 {
            injector.mouse_wheel(vertical_ticks, horizontal_ticks);
            self.pulse_left_haptic();
        }
    }

    fn accumulate_right_haptic(&mut self, dx: f64, dy: f64) {
        if !self.config.trackpad_haptics_enabled {
            self.right_haptic_dx = 0.0;
            self.right_haptic_dy = 0.0;
            return;
        }

        // 按矢量净位移累积而非标量路程：正反原地微颤会相互抵消，阻断“微抖 -> 震动 -> 更抖”的正反馈循环。
        self.right_haptic_dx += dx;
        self.right_haptic_dy += dy;
        let dist = self.right_haptic_dx.hypot(self.right_haptic_dy);
        if dist < Self::RIGHT_HAPTIC_DISTANCE_THRESHOLD {
            return;
        }

        let now = self.clock.now_ms();
        if let Some(last) = self.last_right_haptic_ms {
            if now.saturating_sub(last) < Self::RIGHT_HAPTIC_MIN_INTERVAL_MS {
                let scale = Self::RIGHT_HAPTIC_DISTANCE_THRESHOLD / dist;
                self.right_haptic_dx *= scale;
                self.right_haptic_dy *= scale;
                return;
            }
        }

        let remainder =
            (dist - Self::RIGHT_HAPTIC_DISTANCE_THRESHOLD).min(Self::RIGHT_HAPTIC_DISTANCE_THRESHOLD);
        let scale = remainder / dist;
        self.right_haptic_dx *= scale;
        self.right_haptic_dy *= scale;

        self.last_right_haptic_ms = Some(now);
        self.haptic_feedback
            .pulse_trackpad_tick(TrackpadSide::Right, self.config.trackpad_haptics_strength);
    }

    fn pulse_left_haptic(&mut self) {
        if !self.config.trackpad_haptics_enabled {
            return;
        }

        let now = self.clock.now_ms();
        if let Some(last) = self.last_left_haptic_ms {
            if now.saturating_sub(last) < Self::LEFT_HAPTIC_MIN_INTERVAL_MS {
                return;
            }
        }

        self.last_left_haptic_ms = Some(now);
        self.haptic_feedback
            .pulse_trackpad_tick(TrackpadSide::Left, self.config.trackpad_haptics_strength);
    }

    fn reset_right_touchpad(&mut self) {
        self.right_touch_active = false;
        self.right_last_x = 0.0;
        self.right_last_y = 0.0;
        self.right_remainder_x = 0.0;
        self.right_remainder_y = 0.0;
        self.right_resting = false;
        self.right_still_x = 0.0;
        self.right_still_y = 0.0;
        self.right_still_since_ms = None;
        self.right_haptic_dx = 0.0;
        self.right_haptic_dy = 0.0;
    }

    fn reset_left_touchpad(&mut self) {
        self.left_touch_active = false;
        self.left_last_x = 0.0;
        self.left_last_y = 0.0;
        self.left_scroll_origin_x = 0.0;
        self.left_scroll_origin_y = 0.0;
        self.left_remainder_vertical = 0.0;
        self.left_remainder_horizontal = 0.0;
    }

    fn reset_touchpads(&mut self) {
        self.reset_right_touchpad();
        self.reset_left_touchpad();
        self.reset_click_dampening();
        self.last_right_haptic_ms = None;
        self.last_left_haptic_ms = None;
    }
}
