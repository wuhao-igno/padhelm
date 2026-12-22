//! `desk-core::input` 全量行为与历史 Bug 回归测试（不含 VHF）。

use std::collections::BTreeSet;
use std::sync::{Arc, Mutex};

use desk_core::clock::ManualClock;
use desk_core::coexistence::SteamState;
use desk_core::config::{
    ActionBinding, DefaultConfig, RadialMenuOptions, SystemActionType, TrackpadHapticStrength,
};
use desk_core::input::haptics::{
    build_radial_selection_report, build_raw_command_report, build_trackpad_click_report,
    build_trackpad_command_report, build_trackpad_pulse_report, get_command_side, get_gain_db,
    HapticPendingSlots, TrackpadHapticPulse, TrackpadHapticPulseKind, COMMAND_CLICK,
    COMMAND_CLICK_STRONG, COMMAND_SIDE_BOTH_TRACKPADS, COMMAND_SIDE_LEFT_TRACKPAD,
    COMMAND_SIDE_RIGHT_TRACKPAD, HAPTIC_COMMAND_REPORT_ID, HAPTIC_PULSE_REPORT_ID,
    PULSE_SIDE_LEFT_TRACKPAD, PULSE_SIDE_RIGHT_TRACKPAD,
};
use desk_core::input::lizard::{
    create_frames, should_request_restore, should_restore, LOAD_DEFAULT_SETTINGS_COMMAND,
    SET_DEFAULT_DIGITAL_MAPPINGS_COMMAND,
};
use desk_core::input::radial::{IRadialMenuHost, NullRadialMenuHost, RadialMenuStateMachine};
use desk_core::input::sdl_whitelist::{
    is_physical_steam_controller, normalize_stick, normalize_trigger,
    STEAM_VIRTUAL_GAMEPAD_PRODUCT_ID, VALVE_VENDOR_ID,
};
use desk_core::input::{
    ControllerButton, ControllerButtonCatalog, ControllerReleaseReason, ControllerState,
    IHapticFeedback, IInputInjector, InputMapper, LeftPadClickGate, MouseButtonKind,
    TouchpadState, TrackpadSide, VirtualKeyCode,
};

#[derive(Default)]
struct RecordingInjector {
    moves: Vec<(i32, i32)>,
    wheels: Vec<(i32, i32)>,
    mouse_events: Vec<(MouseButtonKind, bool)>,
    key_events: Vec<(VirtualKeyCode, bool)>,
    system_actions: Vec<SystemActionType>,
    pressed_mouse_buttons: BTreeSet<MouseButtonKind>,
    pressed_keys: BTreeSet<VirtualKeyCode>,
    foreground: Option<i64>,
    release_all_count: usize,
}

impl RecordingInjector {
    fn clear_log(&mut self) {
        self.moves.clear();
        self.wheels.clear();
        self.mouse_events.clear();
        self.key_events.clear();
        self.system_actions.clear();
        self.release_all_count = 0;
    }
}

impl IInputInjector for RecordingInjector {
    fn move_mouse(&mut self, dx: i32, dy: i32) {
        self.moves.push((dx, dy));
    }

    fn mouse_button(&mut self, btn: MouseButtonKind, down: bool) {
        self.mouse_events.push((btn, down));
        if down {
            self.pressed_mouse_buttons.insert(btn);
        } else {
            self.pressed_mouse_buttons.remove(&btn);
        }
    }

    fn mouse_wheel(&mut self, vertical_delta: i32, horizontal_delta: i32) {
        self.wheels.push((vertical_delta, horizontal_delta));
    }

    fn key(&mut self, key: VirtualKeyCode, down: bool) {
        self.key_events.push((key, down));
        if down {
            self.pressed_keys.insert(key);
        } else {
            self.pressed_keys.remove(&key);
        }
    }

    fn system_action(&mut self, action: SystemActionType) {
        self.system_actions.push(action);
    }

    fn release_all(&mut self) {
        self.release_all_count += 1;
        self.pressed_keys.clear();
        self.pressed_mouse_buttons.clear();
    }

    fn foreground_id(&self) -> Option<i64> { self.foreground }

    fn is_foreground_elevated(&self) -> bool {
        false
    }
}

#[derive(Default)]
struct RecordingHaptic {
    pulses: Mutex<Vec<(TrackpadSide, TrackpadHapticStrength)>>,
    clicks: Mutex<Vec<(TrackpadSide, TrackpadHapticStrength)>>,
    radial: Mutex<Vec<TrackpadHapticStrength>>,
}

impl RecordingHaptic {
    fn pulse_count(&self) -> usize {
        self.pulses.lock().unwrap().len()
    }
    fn click_count(&self) -> usize {
        self.clicks.lock().unwrap().len()
    }
    fn radial_count(&self) -> usize {
        self.radial.lock().unwrap().len()
    }
}

impl IHapticFeedback for RecordingHaptic {
    fn pulse_trackpad_tick(&self, side: TrackpadSide, strength: TrackpadHapticStrength) {
        self.pulses.lock().unwrap().push((side, strength));
    }

    fn pulse_trackpad_click(&self, side: TrackpadSide, strength: TrackpadHapticStrength) {
        self.clicks.lock().unwrap().push((side, strength));
    }

    fn pulse_radial_selection_changed(&self, strength: TrackpadHapticStrength) {
        self.radial.lock().unwrap().push(strength);
    }
}

#[derive(Default)]
struct RecordingRadialHost {
    cycles: Mutex<Vec<Vec<String>>>,
    dual_pad_events: Mutex<Vec<bool>>,
    opened: Mutex<Vec<(i32, usize)>>,
    selections: Mutex<Vec<(i32, Option<usize>)>>,
    closes: Mutex<Vec<(i32, Option<usize>)>>,
}

impl IRadialMenuHost for RecordingRadialHost {
    fn cycle_microphone(&self, ids: &[String]) {
        self.cycles.lock().unwrap().push(ids.to_vec());
    }
    fn on_keyboard_dual_pad_changed(&self, dual_pad: bool) {
        self.dual_pad_events.lock().unwrap().push(dual_pad);
    }
    fn open(&self, session_id: i32, item_count: usize) {
        self.opened.lock().unwrap().push((session_id, item_count));
    }

    fn update_selection(&self, session_id: i32, selected_index: Option<usize>) {
        self.selections
            .lock()
            .unwrap()
            .push((session_id, selected_index));
    }

    fn close(&self, session_id: i32, selected_index: Option<usize>) {
        self.closes.lock().unwrap().push((session_id, selected_index));
    }
}

fn pad(x: f64, y: f64) -> TouchpadState {
    TouchpadState::new(true, x, y, 1.0)
}

mod keyboard {
    use super::*;
    use desk_core::input::keyboard::KeyboardAction as Action;
    use ControllerButton as B;
    use VirtualKeyCode as K;

    fn start() -> (InputMapper, Arc<ManualClock>, RecordingInjector, ControllerState) {
        start_with_mode(false)
    }

    fn start_with_mode(dual_pad: bool) -> (InputMapper, Arc<ManualClock>, RecordingInjector, ControllerState) {
        let clock = Arc::new(ManualClock::at_2026_epoch());
        let mut config = DefaultConfig::create();
        config.right_trigger_hold.enabled = true;
        config.keyboard_dual_pad = dual_pad;
        let mut m = InputMapper::with_dependencies(config,
            Arc::new(RecordingHaptic::default()), clock.clone(), Arc::new(NullRadialMenuHost));
        m.keyboard.enable();
        let mut inj = RecordingInjector::default();
        let mut s = connected(B::VIEW, pad(0.56,0.5), pad(0.26,0.5));
        s.left_touchpad.pressure = 0.0;
        if dual_pad { s.right_touchpad = TouchpadState::UP; }
        m.process(&s, &mut inj);
        let frame = m.keyboard.event().unwrap();
        assert_eq!(frame.keys.unwrap().len(), 51);
        assert!(frame.view.visible);
        assert_eq!(frame.view.selected, Some(23));
        assert_eq!(frame.view.right_selected, None);
        assert_eq!(frame.view.dual_pad, dual_pad);
        assert!(!frame.view.dock_bottom);
        assert!(inj.system_actions.is_empty());
        m.keyboard_command(1, 1, Action::Ready, &mut inj);
        m.process(&s, &mut inj);
        s.buttons = B::NONE;
        m.process(&s, &mut inj);
        (m, clock, inj, s)
    }

    #[test]
    fn dock_keys_are_reachable_by_both_pads_and_do_not_type_or_move_the_pointer() {
        let (mut m, _, mut inj, mut s) = start_with_mode(true);
        s.right_touchpad = pad(0.33, 0.9);
        m.process(&s, &mut inj);
        let bottom = m.keyboard.event().unwrap();
        assert!(bottom.view.dock_bottom);
        let keys = bottom.keys.unwrap();
        assert_eq!(keys[bottom.view.right_selected.unwrap()].label, "贴底");
        assert_eq!(keys[43].label, "空格");
        assert_eq!(keys[45].label, "-");
        assert_eq!(keys[46].label, "+");
        for x in 0..100 {
            assert_eq!(keys.iter().filter(|k| k.row == 4 && k.x <= x && x < k.x + k.width).count(), 1);
        }
        m.process(&s, &mut inj);
        assert!(m.keyboard.event().is_none());
        s.right_touchpad = TouchpadState::UP;
        s.left_touchpad = pad(0.65, 0.9);
        m.process(&s, &mut inj);
        let top = m.keyboard.event().unwrap();
        assert!(!top.view.dock_bottom);
        assert_eq!(keys[top.view.selected.unwrap()].label, "贴顶");
        assert!(inj.moves.is_empty() && inj.mouse_events.is_empty() && inj.key_events.is_empty());
    }

    #[test]
    fn docking_preserves_layout_and_choice_but_invalidates_stale_clicks() {
        let (mut m, _, mut inj, _) = start();
        m.keyboard_command(1, 1, Action::Key(39), &mut inj);
        m.keyboard_command(1, 2, Action::Key(30), &mut inj);
        let layout = m.keyboard.event().unwrap();
        assert!(!layout.view.dock_bottom);
        let keys = layout.keys.unwrap();
        let bottom = keys.iter().position(|k| k.label == "贴底").unwrap();
        let top = keys.iter().position(|k| k.label == "贴顶").unwrap();
        m.keyboard_command(1, 3, Action::KeyDown(29), &mut inj);
        assert!(m.keyboard.is_repeating());
        inj.clear_log();
        m.keyboard_command(1, 3, Action::Key(bottom), &mut inj);
        assert!(!m.keyboard.is_repeating());
        let moved = m.keyboard.event().unwrap().view;
        assert!(moved.dock_bottom && moved.shift && moved.symbols);
        m.keyboard_command(1, 3, Action::Key(top), &mut inj);
        m.keyboard_command(1, 3, Action::Key(23), &mut inj);
        m.keyboard_command(1, moved.revision, Action::Key(bottom), &mut inj);
        assert!(m.keyboard.event().is_none());
        m.toggle_keyboard();
        m.toggle_keyboard();
        let reopened = m.keyboard.event().unwrap().view;
        assert!(reopened.dock_bottom);
        m.keyboard_command(1, moved.revision, Action::ToggleDock, &mut inj);
        assert!(m.keyboard.event().is_none());
        m.keyboard_command(reopened.session, reopened.revision, Action::Ready, &mut inj);
        m.keyboard_command(reopened.session, reopened.revision, Action::ToggleDock, &mut inj);
        assert!(!m.keyboard.event().unwrap().view.dock_bottom);
        assert!(inj.key_events.is_empty() && inj.system_actions.is_empty());
    }

    #[test]
    fn light_press_latches_once_and_rearms_after_release() {
        let (mut m, _, mut inj, mut s) = start();
        s.left_touchpad.pressure = 0.05;
        m.process(&s, &mut inj);
        assert!(inj.key_events.is_empty());
        s.left_touchpad.pressure = 3201.0 / 32768.0;
        m.process(&s, &mut inj);
        assert!(m.keyboard.event().unwrap().view.pressed);
        s.left_touchpad = pad(0.01, 0.01);
        s.buttons = B::LEFT_TRACKPAD_CLICK;
        m.process(&s, &mut inj);
        s.buttons = B::NONE;
        for pressure in [0.05, 0.09, 0.06] {
            s.left_touchpad.pressure = pressure;
            m.process(&s, &mut inj);
        }
        assert_eq!(inj.key_events, [(K::F,true),(K::F,false)]);
        assert!(inj.wheels.is_empty() && inj.mouse_events.is_empty());
        s.left_touchpad.pressure = 0.0;
        m.process(&s, &mut inj);
        assert_eq!(m.keyboard.event().unwrap().view.selected, Some(0));
        s.buttons = B::LEFT_TRACKPAD_CLICK;
        m.process(&s, &mut inj);
        assert_eq!(&inj.key_events[2..], [(K::Number1,true),(K::Number1,false)]);
    }

    #[test]
    fn right_pointer_rb_and_click_coexist_with_left_typing() {
        let (mut m, _, mut inj, mut s) = start();
        s.right_touchpad = pad(0.8, 0.7);
        s.left_touchpad = pad(0.75, 0.95);
        m.process(&s, &mut inj);
        assert!(!inj.moves.is_empty());
        assert_eq!(inj.key_events, [(K::Space,true),(K::Space,false)]);
        for button in [B::RIGHT_SHOULDER, B::RIGHT_TRACKPAD_CLICK] {
            s.buttons = button;
            m.process(&s, &mut inj);
            assert!(inj.pressed_mouse_buttons.contains(&MouseButtonKind::Left));
            s.buttons = B::NONE;
            m.process(&s, &mut inj);
            assert!(inj.pressed_mouse_buttons.is_empty());
        }
        assert_eq!(inj.mouse_events.len(), 4);
        assert_eq!(inj.key_events.len(), 2);
        assert!(inj.wheels.is_empty());
    }

    #[test]
    fn view_only_resets_left_scroll_baseline() {
        let (mut m, _, mut inj, mut s) = start();
        s.left_touchpad = TouchpadState::new(true, 0.6, 0.1, 0.0);
        m.process(&s, &mut inj);
        s.buttons = B::VIEW;
        s.right_touchpad = pad(0.65, 0.8);
        s.left_touchpad.y = 0.95;
        m.process(&s, &mut inj);
        assert!(!inj.moves.is_empty() && inj.wheels.is_empty());
        s.buttons = B::NONE;
        s.left_touchpad.y = 0.1;
        m.process(&s, &mut inj);
        assert!(!inj.wheels.is_empty());
        s.buttons = B::VIEW;
        s.left_touchpad.pressure = 0.8;
        m.process(&s, &mut inj);
        m.keyboard.ready(2);
        m.process(&s, &mut inj);
        assert!(inj.key_events.is_empty());
    }

    #[test]
    fn lt_shifts_both_pads_and_pointer_until_release_without_replaying_pressure() {
        let (mut m, _, mut inj, mut s) = start_with_mode(true);
        s.left_trigger = 1.0;
        s.left_touchpad.pressure = 0.8;
        s.right_touchpad = pad(0.96, 0.3);
        m.process(&s, &mut inj);
        let frame = m.keyboard.event().unwrap();
        assert!(frame.view.shift && !frame.view.blocked);
        assert_eq!(frame.keys.unwrap()[0].label, "!");
        s.left_trigger = 0.5;
        m.process(&s, &mut inj);
        m.keyboard_command(1, frame.view.revision, Action::Key(20), &mut inj);
        s.left_trigger = 0.0;
        m.process(&s, &mut inj);
        let next = m.keyboard.event().unwrap();
        assert!(!next.view.shift);
        m.keyboard_command(1, next.view.revision, Action::Key(23), &mut inj);
        assert_eq!(inj.key_events, [
            (K::LeftShift, true), (K::F, true), (K::F, false), (K::LeftShift, false),
            (K::LeftShift, true), (K::P, true), (K::P, false), (K::LeftShift, false),
            (K::LeftShift, true), (K::A, true), (K::A, false), (K::LeftShift, false),
            (K::F, true), (K::F, false),
        ]);
        assert!(inj.pressed_keys.is_empty());
    }

    #[test]
    fn lt_does_not_type_through_window_switch_or_lose_opening_ack() {
        let (mut m, _, mut inj, mut s) = start();
        m.toggle_keyboard();
        m.toggle_keyboard();
        let open = m.keyboard.event().unwrap().view;
        s.left_trigger = 1.0;
        m.process(&s, &mut inj);
        m.keyboard_command(open.session, open.revision, Action::Ready, &mut inj);
        let frame = m.keyboard.event().unwrap().view;
        m.keyboard_command(frame.session, frame.revision, Action::Key(20), &mut inj);
        assert_eq!(inj.key_events.len(), 4);
        s.buttons = B::NORTH;
        s.left_touchpad.pressure = 1.0;
        m.process(&s, &mut inj);
        assert!(m.keyboard.event().unwrap().view.blocked);
        m.keyboard_command(frame.session, frame.revision, Action::Key(20), &mut inj);
        assert_eq!(&inj.key_events[4..], [(K::LeftAlt, true), (K::Tab, true)]);
    }

    #[test]
    fn paging_uses_unmodified_oem_keys_and_shift_still_types_plus() {
        let (mut m, _, mut inj, _) = start();
        m.keyboard_command(1, 1, Action::Key(45), &mut inj);
        m.keyboard_command(1, 1, Action::Key(46), &mut inj);
        assert_eq!(inj.key_events, [(K::Minus, true), (K::Minus, false),
            (K::Equals, true), (K::Equals, false)]);
        m.keyboard_command(1, 1, Action::Key(30), &mut inj);
        m.keyboard_command(1, 2, Action::Key(46), &mut inj);
        assert_eq!(&inj.key_events[4..], [(K::LeftShift, true), (K::Equals, true),
            (K::Equals, false), (K::LeftShift, false)]);
        let keys = m.keyboard.event().unwrap().keys.unwrap();
        assert_eq!((&*keys[45].label, &*keys[46].label), ("-", "+"));
        for row in 0..5 {
            assert_eq!(keys.iter().filter(|k| k.row == row).map(|k| k.width).sum::<u8>(), 100);
        }
    }

    #[test]
    fn language_switch_holds_a_standalone_modifier_and_releases_before_other_input() {
        let (mut m, clock, mut inj, s) = start();
        for rev in [1, 2] {
            for (id, key) in [(40, K::LeftShift), (41, K::LeftControl)] {
                inj.clear_log();
                m.keyboard_command(1, rev, Action::Key(id), &mut inj);
                clock.advance_ms(79);
                m.process(&s, &mut inj);
                assert_eq!(inj.key_events, [(key, true)]);
                clock.advance_ms(1);
                m.process(&s, &mut inj);
                assert_eq!(inj.key_events, [(key, true), (key, false)]);
                assert!(!m.keyboard.event().is_some_and(|e| e.view.shift));
            }
            m.keyboard_command(1, rev, Action::Key(39), &mut inj);
            let keys = m.keyboard.event().unwrap().keys.unwrap();
            assert_eq!((&*keys[40].label, &*keys[41].label), ("⇧切", "Ctrl切"));
        }
        inj.clear_log();
        m.keyboard_command(1, 3, Action::Key(40), &mut inj);
        m.keyboard_command(1, 3, Action::Key(23), &mut inj);
        assert_eq!(inj.key_events, [(K::LeftShift,true), (K::LeftShift,false), (K::F,true), (K::F,false)]);
        m.keyboard_command(1, 3, Action::Key(41), &mut inj);
        m.keyboard_command(1, 3, Action::Dismiss, &mut inj);
        assert!(inj.pressed_keys.is_empty());
    }

    #[test]
    fn physical_click_following_light_pressure_does_not_shorten_the_language_tap() {
        let (mut m, clock, mut inj, mut s) = start();
        s.left_touchpad = pad(0.27, 0.9);
        m.process(&s, &mut inj);
        clock.advance_ms(8);
        s.buttons = B::LEFT_TRACKPAD_CLICK;
        m.process(&s, &mut inj);
        assert_eq!(inj.key_events, [(K::LeftShift, true)]);
        clock.advance_ms(72);
        m.process(&s, &mut inj);
        assert_eq!(inj.key_events, [(K::LeftShift, true), (K::LeftShift, false)]);
    }

    #[test]
    fn dual_pad_keyboard_mode_uses_right_pad_for_typing_and_toggles_via_radial() {
        use desk_core::config::RadialMenuItem;
        let clock = Arc::new(ManualClock::at_2026_epoch());
        let haptics = Arc::new(RecordingHaptic::default());
        let radial_host = Arc::new(RecordingRadialHost::default());
        let mut config = DefaultConfig::create();
        config.right_trigger_hold.enabled = true;
        config.right_trigger_hold.radial_menu.items = vec![
            RadialMenuItem::default(),
            RadialMenuItem::default(),
            RadialMenuItem::default(),
            RadialMenuItem::default(),
            RadialMenuItem {
                id: "launcher".into(),
                label: "全局工具".into(),
                action: ActionBinding::parse("KeyCombo: LeftAlt+Space").unwrap(),
            },
            RadialMenuItem::default(),
            RadialMenuItem {
                id: "keyboard-mode".into(),
                label: "键盘双板模式".into(),
                action: ActionBinding::SystemAction(SystemActionType::ToggleKeyboardDualPad),
            },
        ];

        let mut m = InputMapper::with_dependencies(
            config,
            haptics.clone(),
            clock.clone(),
            radial_host.clone(),
        );
        m.keyboard.enable();
        let mut inj = RecordingInjector::default();

        // 1. 打开软键盘（默认鼠标模式）
        let mut s = connected(B::VIEW, TouchpadState::UP, TouchpadState::UP);
        m.process(&s, &mut inj);
        let open_ev = m.keyboard.event().unwrap();
        assert!(open_ev.view.visible && !open_ev.view.dual_pad);
        m.keyboard_command(open_ev.view.session, open_ev.view.revision, Action::Ready, &mut inj);
        s.buttons = B::NONE;
        m.process(&s, &mut inj);

        // 2. 按住 RT 推向左（扇区 6）松开，切换至双板打字模式
        let (lx, ly) = stick_at(-90.0, 0.9);
        s.right_trigger = 0.9;
        s.right_stick_x = lx;
        s.right_stick_y = ly;
        m.process(&s, &mut inj);
        assert!(!m.keyboard.event().unwrap().view.visible);
        s.right_trigger = 0.0;
        m.process(&s, &mut inj);

        assert!(m.config().keyboard_dual_pad);
        assert_eq!(*radial_host.dual_pad_events.lock().unwrap(), vec![true]);
        let reopen = m.keyboard.event().unwrap();
        assert!(reopen.view.visible && reopen.view.dual_pad);
        m.keyboard_command(reopen.view.session, reopen.view.revision, Action::Ready, &mut inj);
        s.right_stick_x = 0.0;
        s.right_stick_y = 0.0;

        // 3. 双板模式下右板在右半区选键、轻按输入，不移动鼠标、不触发鼠标左键
        inj.clear_log();
        s.right_touchpad = TouchpadState::new(true, 0.95, 0.3, 0.0); // x = 44 + 0.95*56 = 97.2 -> P(19)
        m.process(&s, &mut inj);
        assert!(inj.moves.is_empty());
        let hover_ev = m.keyboard.event().unwrap();
        assert_eq!(hover_ev.view.right_selected, Some(19));
        assert!(!hover_ev.view.right_pressed);

        s.right_touchpad.pressure = 0.12;
        s.buttons = B::RIGHT_TRACKPAD_CLICK;
        m.process(&s, &mut inj);
        assert_eq!(inj.key_events, [(K::P, true), (K::P, false)]);
        assert!(inj.moves.is_empty() && inj.mouse_events.is_empty());

        // 松开右板后再按左板，左右互不干扰
        inj.clear_log();
        s.buttons = B::NONE;
        s.right_touchpad = TouchpadState::UP;
        s.left_touchpad = pad(0.56, 0.5); // F(23)
        m.process(&s, &mut inj);
        assert_eq!(inj.key_events, [(K::F, true), (K::F, false)]);

        // 4. 再次 RT 左向切回右板鼠标模式，右板恢复移动鼠标
        s.left_touchpad = TouchpadState::UP;
        s.right_trigger = 0.9;
        s.right_stick_x = lx;
        s.right_stick_y = ly;
        m.process(&s, &mut inj);
        s.right_trigger = 0.0;
        m.process(&s, &mut inj);
        assert!(!m.config().keyboard_dual_pad);
        assert_eq!(*radial_host.dual_pad_events.lock().unwrap(), vec![true, false]);
        let back_ev = m.keyboard.event().unwrap();
        assert!(back_ev.view.visible && !back_ev.view.dual_pad);
        m.keyboard_command(back_ev.view.session, back_ev.view.revision, Action::Ready, &mut inj);

        inj.clear_log();
        s.right_stick_x = 0.0;
        s.right_stick_y = 0.0;
        s.right_touchpad = TouchpadState::new(true, 0.3, 0.5, 0.0);
        m.process(&s, &mut inj);
        s.right_touchpad = TouchpadState::new(true, 0.6, 0.5, 0.0);
        m.process(&s, &mut inj);
        assert!(!inj.moves.is_empty());

        // 5. RT 下向（扇区 4）触发 LeftAlt+Space（macOS Option+Space / Windows Alt+Space）
        inj.clear_log();
        let (dx, dy) = stick_at(180.0, 0.9);
        s.right_trigger = 0.9;
        s.right_stick_x = dx;
        s.right_stick_y = dy;
        m.process(&s, &mut inj);
        s.right_trigger = 0.0;
        m.process(&s, &mut inj);
        assert_eq!(
            inj.key_events,
            [
                (K::LeftAlt, true),
                (K::Space, true),
                (K::Space, false),
                (K::LeftAlt, false),
            ]
        );
    }

    #[test]
    fn mouse_sessions_layout_and_fallback() {
        let (mut m,clock,mut inj,mut s) = start();
        m.keyboard_command(1,1,Action::Key(30),&mut inj);
        m.keyboard_command(1,1,Action::Key(23),&mut inj);
        m.keyboard_command(1,2,Action::Key(usize::MAX),&mut inj);
        assert!(inj.key_events.is_empty());
        m.keyboard_command(1,2,Action::Key(23),&mut inj);
        assert_eq!(inj.key_events,[(K::LeftShift,true),(K::F,true),(K::F,false),(K::LeftShift,false)]);
        m.keyboard_command(1,3,Action::Key(39),&mut inj);
        m.keyboard_command(1,4,Action::Key(1),&mut inj);
        assert_eq!(inj.key_events[5],(K::Number2,true));
        m.reset_and_release(&mut inj);
        assert!(!m.keyboard.event().unwrap().view.visible);
        inj.clear_log();
        m.keyboard_command(1,4,Action::Key(1),&mut inj);
        assert!(inj.key_events.is_empty());
        s.buttons = B::VIEW;
        m.process(&s,&mut inj);
        clock.advance_ms(1501);
        m.process(&s,&mut inj);
        assert_eq!(inj.system_actions,[SystemActionType::ToggleTouchKeyboard]);
    }

    #[test]
    fn radial_suspend_disconnect_and_close_while_pressed() {
        let (mut m,clock,mut inj,mut s) = start();
        clock.advance_ms(210);
        m.process(&s,&mut inj);
        s.right_trigger = 1.0;
        m.process(&s,&mut inj);
        assert!(!m.keyboard.event().unwrap().view.visible);
        s.right_trigger = 0.0;
        m.process(&s,&mut inj);
        let v = m.keyboard.event().unwrap().view;
        assert!(v.visible && v.session > 1);
        m.keyboard.ready(v.session);
        s.buttons = B::LEFT_TRACKPAD_CLICK;
        m.process(&s,&mut inj);
        s.buttons |= B::VIEW;
        m.process(&s,&mut inj);
        assert!(!m.keyboard.event().unwrap().view.visible);
        m.process(&s,&mut inj);
        assert!(inj.mouse_events.is_empty());
        m.process(&ControllerState::disconnected(),&mut inj);
        assert!(!m.has_active_state());
    }

    #[test]
    fn backspace_key_down_repeats_in_core_and_stops_on_cancel_lt_or_disconnect() {
        let (mut m, clock, mut inj, mut s) = start();
        // 行 2 最后一个键（索引 29）是「退格」
        m.keyboard_command(1, 1, Action::KeyDown(29), &mut inj);
        assert_eq!(inj.key_events, [(K::Backspace, true), (K::Backspace, false)]);
        assert!(m.keyboard.is_repeating());

        // 399ms 内不应重复触发
        clock.advance_ms(399);
        m.process(&s, &mut inj);
        assert_eq!(inj.key_events.len(), 2);

        // 达到 400ms 触发第一次连删
        clock.advance_ms(1);
        m.process(&s, &mut inj);
        assert_eq!(inj.key_events.len(), 4);

        // 随后每 60ms 连删一次
        clock.advance_ms(60);
        m.process(&s, &mut inj);
        assert_eq!(inj.key_events.len(), 6);

        // 收到 CancelPress 后立即停止连删
        m.keyboard_command(1, 1, Action::CancelPress, &mut inj);
        assert!(!m.keyboard.is_repeating());
        clock.advance_ms(200);
        m.process(&s, &mut inj);
        assert_eq!(inj.key_events.len(), 6);

        // 普通键（索引 23 = F）KeyDown 不触发也不启动连发
        m.keyboard_command(1, 1, Action::KeyDown(23), &mut inj);
        assert!(!m.keyboard.is_repeating());
        assert_eq!(inj.key_events.len(), 6);

        // LT 改变键帽布局，取消原来的指针按压
        m.keyboard_command(1, 1, Action::KeyDown(29), &mut inj);
        assert!(m.keyboard.is_repeating());
        s.left_trigger = 1.0;
        m.process(&s, &mut inj);
        assert!(!m.keyboard.is_repeating());
        s.left_trigger = 0.0;
        clock.advance_ms(500);
        m.process(&s, &mut inj);
        assert_eq!(inj.key_events.len(), 8);

        // 断连时立刻关闭并停止连删
        m.keyboard_command(1, 3, Action::KeyDown(29), &mut inj);
        assert!(m.keyboard.is_repeating());
        m.process(&ControllerState::disconnected(), &mut inj);
        assert!(!m.keyboard.is_repeating());
        assert!(!m.has_active_state());
    }

    #[test]
    fn manual_toggle_keyboard_opens_and_closes_like_view() {
        let (mut m, _, mut inj, s) = start();
        // 已打开时切换应关闭
        m.toggle_keyboard();
        assert!(!m.keyboard.event().unwrap().view.visible);
        // 再次切换应重新打开并下发 51 个键帽
        m.toggle_keyboard();
        let frame = m.keyboard.event().unwrap();
        assert!(frame.view.visible);
        assert_eq!(frame.keys.unwrap().len(), 51);
        m.keyboard.ready(frame.view.session);
        m.process(&s, &mut inj);
        assert!(m.has_active_state());
    }
}

fn pad_up(x: f64, y: f64) -> TouchpadState {
    TouchpadState::new(false, x, y, 0.0)
}

fn connected(
    buttons: ControllerButton,
    left: TouchpadState,
    right: TouchpadState,
) -> ControllerState {
    ControllerState::connected("Steam Controller", buttons, left, right)
}

fn analog(
    lt: f64,
    rt: f64,
    rx: f64,
    ry: f64,
    buttons: ControllerButton,
) -> ControllerState {
    ControllerState {
        connected: true,
        device_name: "Steam Controller".to_string(),
        buttons,
        left_trigger: lt,
        right_trigger: rt,
        right_stick_x: rx,
        right_stick_y: ry,
        ..Default::default()
    }
}

fn stick_at(angle_deg: f64, mag: f64) -> (f64, f64) {
    let rad = angle_deg.to_radians();
    (rad.sin() * mag, -rad.cos() * mag)
}

// ------------------------------------------------------------------
// 2. 右触摸板鼠标与点击防误拖
// ------------------------------------------------------------------

#[test]
fn right_touchpad_first_down_records_baseline_without_jump() {
    let mut cfg = DefaultConfig::create();
    cfg.mouse_sensitivity = 100.0;
    cfg.mouse_deadzone = 0.0;
    let mut mapper = InputMapper::new(cfg);
    let mut inj = RecordingInjector::default();

    mapper.process(&connected(ControllerButton::NONE, TouchpadState::UP, pad(0.5, 0.5)), &mut inj);
    assert!(inj.moves.is_empty());
    mapper.process(&connected(ControllerButton::NONE, TouchpadState::UP, pad(0.5, 0.5)), &mut inj);
    assert!(inj.moves.is_empty());
}

#[test]
fn right_touchpad_subpixel_remainder_accumulates_and_resets_on_lift() {
    let mut cfg = DefaultConfig::create();
    cfg.mouse_sensitivity = 100.0;
    cfg.mouse_deadzone = 0.0;
    let mut mapper = InputMapper::new(cfg);
    let mut inj = RecordingInjector::default();

    mapper.process(&connected(ControllerButton::NONE, TouchpadState::UP, pad(0.5, 0.5)), &mut inj);
    mapper.process(&connected(ControllerButton::NONE, TouchpadState::UP, pad(0.5625, 0.5)), &mut inj);
    assert_eq!(inj.moves, vec![(6, 0)]);

    mapper.process(&connected(ControllerButton::NONE, TouchpadState::UP, pad(0.578125, 0.5)), &mut inj);
    assert_eq!(inj.moves.last(), Some(&(1, 0)));
    mapper.process(&connected(ControllerButton::NONE, TouchpadState::UP, pad(0.59375, 0.5)), &mut inj);
    assert_eq!(inj.moves.last(), Some(&(2, 0)));
    mapper.process(&connected(ControllerButton::NONE, TouchpadState::UP, pad(0.609375, 0.5)), &mut inj);
    assert_eq!(inj.moves.last(), Some(&(1, 0)));

    mapper.process(&connected(ControllerButton::NONE, TouchpadState::UP, pad_up(0.609375, 0.5)), &mut inj);
    mapper.process(&connected(ControllerButton::NONE, TouchpadState::UP, pad(0.1, 0.1)), &mut inj);
    let before = inj.moves.len();
    mapper.process(&connected(ControllerButton::NONE, TouchpadState::UP, pad(0.115625, 0.1)), &mut inj);
    assert_eq!(inj.moves.len(), before + 1);
    assert_eq!(inj.moves.last(), Some(&(1, 0)));
}

#[test]
fn right_touchpad_deadzone_ignores_jitter_without_advancing_baseline() {
    let mut cfg = DefaultConfig::create();
    cfg.mouse_sensitivity = 100.0;
    cfg.mouse_deadzone = 0.01;
    let mut mapper = InputMapper::new(cfg);
    let mut inj = RecordingInjector::default();

    mapper.process(&connected(ControllerButton::NONE, TouchpadState::UP, pad(0.5, 0.5)), &mut inj);
    mapper.process(&connected(ControllerButton::NONE, TouchpadState::UP, pad(0.5078125, 0.5)), &mut inj);
    assert!(inj.moves.is_empty());

    mapper.process(&connected(ControllerButton::NONE, TouchpadState::UP, pad(0.515625, 0.5)), &mut inj);
    assert_eq!(inj.moves, vec![(1, 0)]);
}

#[test]
fn click_dampening_18px_locks_left_button_via_r1_and_right_pad_click() {
    for btn in [ControllerButton::RIGHT_SHOULDER, ControllerButton::RIGHT_TRACKPAD_CLICK] {
        let mut cfg = DefaultConfig::create();
        cfg.mouse_sensitivity = 1000.0;
        cfg.mouse_deadzone = 0.0;
        let mut mapper = InputMapper::new(cfg);
        let mut inj = RecordingInjector::default();

        mapper.process(&connected(ControllerButton::NONE, TouchpadState::UP, pad(0.5, 0.5)), &mut inj);
        mapper.process(&connected(btn, TouchpadState::UP, pad(0.5, 0.5)), &mut inj);
        mapper.process(&connected(btn, TouchpadState::UP, pad(0.51, 0.5)), &mut inj);
        assert!(inj.moves.is_empty());
        mapper.process(&connected(btn, TouchpadState::UP, pad(0.525, 0.5)), &mut inj);
        assert_eq!(inj.moves, vec![(25, 0)]);
    }
}

#[test]
fn click_dampening_18px_locks_right_button_via_l1_and_left_pad_click() {
    let mut cfg = DefaultConfig::create();
    cfg.mouse_sensitivity = 1000.0;
    cfg.mouse_deadzone = 0.0;
    cfg.bindings.insert(
        "LeftTrackpadClick".to_string(),
        ActionBinding::mouse(MouseButtonKind::Right),
    );
    for btn in [ControllerButton::LEFT_SHOULDER, ControllerButton::LEFT_TRACKPAD_CLICK] {
        let mut mapper = InputMapper::new(cfg.clone());
        let mut inj = RecordingInjector::default();

        mapper.process(&connected(ControllerButton::NONE, TouchpadState::UP, pad(0.5, 0.5)), &mut inj);
        mapper.process(&connected(btn, TouchpadState::UP, pad(0.5, 0.5)), &mut inj);
        assert!(inj.pressed_mouse_buttons.contains(&MouseButtonKind::Right));
        mapper.process(&connected(btn, TouchpadState::UP, pad(0.515, 0.5)), &mut inj);
        assert!(inj.moves.is_empty());
        mapper.process(&connected(ControllerButton::NONE, TouchpadState::UP, pad(0.515, 0.5)), &mut inj);
        assert!(inj.moves.is_empty());
    }
}

#[test]
fn click_dampening_18px_locks_middle_button_via_y_and_unlocks_drag() {
    let mut cfg = DefaultConfig::create();
    cfg.mouse_sensitivity = 1000.0;
    cfg.mouse_deadzone = 0.0;
    let mut mapper = InputMapper::new(cfg);
    let mut inj = RecordingInjector::default();

    mapper.process(&connected(ControllerButton::NONE, TouchpadState::UP, pad(0.5, 0.5)), &mut inj);
    mapper.process(&connected(ControllerButton::NORTH, TouchpadState::UP, pad(0.5, 0.5)), &mut inj);
    assert!(inj.pressed_mouse_buttons.contains(&MouseButtonKind::Middle));
    mapper.process(&connected(ControllerButton::NORTH, TouchpadState::UP, pad(0.512, 0.512)), &mut inj);
    assert!(inj.moves.is_empty()); // sqrt(12^2 + 12^2) = 16.97 < 18
    mapper.process(&connected(ControllerButton::NORTH, TouchpadState::UP, pad(0.514, 0.514)), &mut inj);
    assert_eq!(inj.moves, vec![(14, 14)]);
}

#[test]
fn right_touchpad_haptics_diagonal_euclidean_threshold_and_18ms_throttle() {
    let clock = Arc::new(ManualClock::at_2026_epoch());
    let haptic = Arc::new(RecordingHaptic::default());
    let mut cfg = DefaultConfig::create();
    cfg.mouse_sensitivity = 100.0;
    cfg.mouse_deadzone = 0.0;
    cfg.trackpad_haptics_strength = TrackpadHapticStrength::High;

    let mut mapper = InputMapper::with_dependencies(
        cfg,
        haptic.clone(),
        clock.clone(),
        Arc::new(NullRadialMenuHost),
    );
    let mut inj = RecordingInjector::default();

    mapper.process(&connected(ControllerButton::NONE, TouchpadState::UP, pad(0.5, 0.5)), &mut inj);
    assert_eq!(haptic.pulse_count(), 0);
    mapper.process(&connected(ControllerButton::NONE, TouchpadState::UP, pad(0.532, 0.532)), &mut inj);
    assert_eq!(haptic.pulse_count(), 1);
    assert_eq!(haptic.pulses.lock().unwrap()[0], (TrackpadSide::Right, TrackpadHapticStrength::High));

    clock.advance_ms(17);
    mapper.process(&connected(ControllerButton::NONE, TouchpadState::UP, pad(0.582, 0.532)), &mut inj);
    assert_eq!(haptic.pulse_count(), 1);

    clock.advance_ms(1);
    mapper.process(&connected(ControllerButton::NONE, TouchpadState::UP, pad(0.592, 0.532)), &mut inj);
    assert_eq!(haptic.pulse_count(), 2);
}

#[test]
fn right_touchpad_haptics_disabled_silences_pulses_without_blocking_moves() {
    let clock = Arc::new(ManualClock::at_2026_epoch());
    let haptic = Arc::new(RecordingHaptic::default());
    let mut cfg = DefaultConfig::create();
    cfg.mouse_sensitivity = 100.0;
    cfg.mouse_deadzone = 0.0;
    cfg.trackpad_haptics_enabled = false;

    let mut mapper = InputMapper::with_dependencies(
        cfg,
        haptic.clone(),
        clock,
        Arc::new(NullRadialMenuHost),
    );
    let mut inj = RecordingInjector::default();
    mapper.process(&connected(ControllerButton::NONE, TouchpadState::UP, pad(0.5, 0.5)), &mut inj);
    mapper.process(&connected(ControllerButton::NONE, TouchpadState::UP, pad(0.65, 0.5)), &mut inj);
    assert_eq!(haptic.pulse_count(), 0);
    assert!(!inj.moves.is_empty());
}

#[test]
fn right_touchpad_rest_lock_suppresses_micro_jitter_and_smoothly_breaks_on_intent() {
    let clock = Arc::new(ManualClock::at_2026_epoch());
    let haptic = Arc::new(RecordingHaptic::default());
    let mut cfg = DefaultConfig::create();
    cfg.mouse_sensitivity = 1200.0;
    cfg.mouse_deadzone = 0.0005;
    cfg.trackpad_haptics_enabled = true;

    let mut mapper = InputMapper::with_dependencies(
        cfg,
        haptic.clone(),
        clock.clone(),
        Arc::new(NullRadialMenuHost),
    );
    let mut inj = RecordingInjector::default();

    // 落指后围绕落点 ±0.004 来回抖动 80 帧：静止锁应完全吞掉抖动且零震动
    mapper.process(&connected(ControllerButton::NONE, TouchpadState::UP, pad(0.5, 0.5)), &mut inj);
    for i in 0..80 {
        clock.advance_ms(8);
        let offset = if i % 2 == 0 { 0.0038 } else { -0.0038 };
        mapper.process(
            &connected(ControllerButton::NONE, TouchpadState::UP, pad(0.5 + offset, 0.5 - offset * 0.5)),
            &mut inj,
        );
    }
    assert!(inj.moves.is_empty(), "静止贴板微抖不应产生任何鼠标位移：{:?}", inj.moves);
    assert_eq!(haptic.pulse_count(), 0, "静止贴板微抖不应触发触觉反馈");

    // 有意滑过静止锁脱离半径（0.0055）：首帧扣除额外静止半径平滑起手，不突跳 7px
    clock.advance_ms(8);
    mapper.process(&connected(ControllerButton::NONE, TouchpadState::UP, pad(0.5065, 0.5)), &mut inj);
    assert_eq!(inj.moves, vec![(1, 0)]);

    // 解锁后进入高精度滑动态：0.0015 小步精细移动立即跟手
    clock.advance_ms(8);
    mapper.process(&connected(ControllerButton::NONE, TouchpadState::UP, pad(0.5080, 0.5)), &mut inj);
    assert_eq!(inj.moves.last(), Some(&(2, 0)));
}

#[test]
fn right_touchpad_rest_lock_rearms_after_stopping_without_blocking_slow_aim() {
    let clock = Arc::new(ManualClock::at_2026_epoch());
    let haptic = Arc::new(RecordingHaptic::default());
    let mut cfg = DefaultConfig::create();
    cfg.mouse_sensitivity = 1200.0;
    cfg.mouse_deadzone = 0.0005;
    cfg.trackpad_haptics_enabled = true;

    let mut mapper = InputMapper::with_dependencies(
        cfg,
        haptic.clone(),
        clock.clone(),
        Arc::new(NullRadialMenuHost),
    );
    let mut inj = RecordingInjector::default();

    // 落指并解锁
    mapper.process(&connected(ControllerButton::NONE, TouchpadState::UP, pad(0.5, 0.5)), &mut inj);
    clock.advance_ms(8);
    mapper.process(&connected(ControllerButton::NONE, TouchpadState::UP, pad(0.52, 0.5)), &mut inj);
    assert!(!inj.moves.is_empty());

    // 慢速瞄准（每 40ms 稳定推 0.001，160ms 走 0.004 > 0.003）：不应被误锁，持续平滑输出
    let mut cur_x = 0.52;
    let before_slow = inj.moves.len();
    for _ in 0..8 {
        clock.advance_ms(40);
        cur_x += 0.001;
        mapper.process(&connected(ControllerButton::NONE, TouchpadState::UP, pad(cur_x, 0.5)), &mut inj);
    }
    assert_eq!(
        inj.moves.len() - before_slow,
        8,
        "慢速连续瞄准不应被静止锁误拦截"
    );

    // 停稳在 cur_x 附近 ±0.0015 微抖超过 160ms：应自动重新进入静止防抖锁
    for i in 0..25 {
        clock.advance_ms(8);
        let jitter = if i % 2 == 0 { 0.0015 } else { -0.0015 };
        mapper.process(
            &connected(ControllerButton::NONE, TouchpadState::UP, pad(cur_x + jitter, 0.5)),
            &mut inj,
        );
    }

    // 重锁后，即使抖到 ±0.004 也不应再产生位移或震动
    let moves_after_rearm = inj.moves.len();
    let haptics_after_rearm = haptic.pulse_count();
    for i in 0..20 {
        clock.advance_ms(8);
        let jitter = if i % 2 == 0 { 0.004 } else { -0.004 };
        mapper.process(
            &connected(ControllerButton::NONE, TouchpadState::UP, pad(cur_x + jitter, 0.5)),
            &mut inj,
        );
    }
    assert_eq!(inj.moves.len(), moves_after_rearm, "停稳重锁后应彻底屏蔽微抖");
    assert_eq!(haptic.pulse_count(), haptics_after_rearm, "停稳重锁后不应再触发触觉震动");
}

#[test]
fn right_touchpad_haptics_vector_accumulation_prevents_oscillation_feedback_loop() {
    let clock = Arc::new(ManualClock::at_2026_epoch());
    let haptic = Arc::new(RecordingHaptic::default());
    let mut cfg = DefaultConfig::create();
    cfg.mouse_sensitivity = 1200.0;
    cfg.mouse_deadzone = 0.0;
    cfg.trackpad_haptics_enabled = true;

    let mut mapper = InputMapper::with_dependencies(
        cfg,
        haptic.clone(),
        clock.clone(),
        Arc::new(NullRadialMenuHost),
    );
    let mut inj = RecordingInjector::default();

    // 即使在 deadzone=0 下原地来回抖动 100 帧（标量路程 0.30 >> 0.045），矢量净位移始终极小，绝不误震
    mapper.process(&connected(ControllerButton::NONE, TouchpadState::UP, pad(0.5, 0.5)), &mut inj);
    for i in 0..100 {
        clock.advance_ms(8);
        let x = if i % 2 == 0 { 0.503 } else { 0.5 };
        mapper.process(&connected(ControllerButton::NONE, TouchpadState::UP, pad(x, 0.5)), &mut inj);
    }
    assert_eq!(haptic.pulse_count(), 0, "原地正反抖动不应累加触发 LRA 震动");

    // 真实单向滑动超过 0.045 后应立刻触发触觉 tick
    clock.advance_ms(8);
    mapper.process(&connected(ControllerButton::NONE, TouchpadState::UP, pad(0.55, 0.5)), &mut inj);
    assert_eq!(haptic.pulse_count(), 1);
}

// ------------------------------------------------------------------
// 3. 左触摸板 2D 滚轮与 LeftPadClickGate
// ------------------------------------------------------------------

#[test]
fn left_touchpad_first_down_no_scroll_and_subpixel_remainder() {
    let mut cfg = DefaultConfig::create();
    cfg.scroll_sensitivity = 10.0;
    cfg.mouse_deadzone = 0.0;
    let mut mapper = InputMapper::new(cfg);
    let mut inj = RecordingInjector::default();

    mapper.process(&connected(ControllerButton::NONE, pad(0.5, 0.5), TouchpadState::UP), &mut inj);
    assert!(inj.wheels.is_empty());

    mapper.process(&connected(ControllerButton::NONE, pad(0.5, 0.55), TouchpadState::UP), &mut inj);
    assert!(inj.wheels.is_empty()); // -0.5 格不足 1 格
    mapper.process(&connected(ControllerButton::NONE, pad(0.5, 0.61), TouchpadState::UP), &mut inj);
    assert_eq!(inj.wheels, vec![(-1, 0)]);

    // 抬手清余量
    mapper.process(&connected(ControllerButton::NONE, pad_up(0.5, 0.61), TouchpadState::UP), &mut inj);
    mapper.process(&connected(ControllerButton::NONE, pad(0.2, 0.2), TouchpadState::UP), &mut inj);
    mapper.process(&connected(ControllerButton::NONE, pad(0.23125, 0.2), TouchpadState::UP), &mut inj);
    assert_eq!(inj.wheels.len(), 1);
}

#[test]
fn left_touchpad_dominant_axis_1_5x_locks_vertical_and_horizontal() {
    let mut cfg = DefaultConfig::create();
    cfg.scroll_sensitivity = 20.0;
    cfg.mouse_deadzone = 0.0;
    let mut mapper = InputMapper::new(cfg);
    let mut inj = RecordingInjector::default();

    mapper.process(&connected(ControllerButton::NONE, pad(0.5, 0.5), TouchpadState::UP), &mut inj);
    mapper.process(&connected(ControllerButton::NONE, pad(0.55, 0.65), TouchpadState::UP), &mut inj);
    assert_eq!(inj.wheels, vec![(-3, 0)]);

    mapper.process(&connected(ControllerButton::NONE, pad_up(0.55, 0.65), TouchpadState::UP), &mut inj);
    mapper.process(&connected(ControllerButton::NONE, pad(0.5, 0.5), TouchpadState::UP), &mut inj);
    mapper.process(&connected(ControllerButton::NONE, pad(0.625, 0.525), TouchpadState::UP), &mut inj);
    assert_eq!(inj.wheels.last(), Some(&(0, 2)));
}

#[test]
fn left_touchpad_independent_vertical_and_horizontal_invert() {
    let mut cfg = DefaultConfig::create();
    cfg.scroll_sensitivity = 10.0;
    cfg.mouse_deadzone = 0.0;
    cfg.invert_vertical_scroll = true;
    cfg.invert_horizontal_scroll = false;

    let mut mapper = InputMapper::new(cfg.clone());
    let mut inj = RecordingInjector::default();
    mapper.process(&connected(ControllerButton::NONE, pad(0.5, 0.5), TouchpadState::UP), &mut inj);
    mapper.process(&connected(ControllerButton::NONE, pad(0.5, 0.625), TouchpadState::UP), &mut inj);
    assert_eq!(inj.wheels.last(), Some(&(1, 0)));
    mapper.process(&connected(ControllerButton::NONE, pad(0.75, 0.625), TouchpadState::UP), &mut inj);
    assert_eq!(inj.wheels.last(), Some(&(0, 2)));

    cfg.invert_vertical_scroll = false;
    cfg.invert_horizontal_scroll = true;
    mapper.apply_config(cfg, &mut inj);
    inj.clear_log();
    mapper.process(&connected(ControllerButton::NONE, pad(0.5, 0.5), TouchpadState::UP), &mut inj);
    mapper.process(&connected(ControllerButton::NONE, pad(0.5, 0.625), TouchpadState::UP), &mut inj);
    assert_eq!(inj.wheels.last(), Some(&(-1, 0)));
    mapper.process(&connected(ControllerButton::NONE, pad(0.75, 0.625), TouchpadState::UP), &mut inj);
    assert_eq!(inj.wheels.last(), Some(&(0, -2)));
}

#[test]
fn left_touchpad_haptics_only_on_wheel_ticks_with_25ms_throttle() {
    let clock = Arc::new(ManualClock::at_2026_epoch());
    let haptic = Arc::new(RecordingHaptic::default());
    let mut cfg = DefaultConfig::create();
    cfg.scroll_sensitivity = 10.0;
    cfg.mouse_deadzone = 0.0;

    let mut mapper = InputMapper::with_dependencies(
        cfg,
        haptic.clone(),
        clock.clone(),
        Arc::new(NullRadialMenuHost),
    );
    let mut inj = RecordingInjector::default();

    mapper.process(&connected(ControllerButton::NONE, pad(0.5, 0.5), TouchpadState::UP), &mut inj);
    mapper.process(&connected(ControllerButton::NONE, pad(0.5, 0.51), TouchpadState::UP), &mut inj);
    assert_eq!(haptic.pulse_count(), 0);

    mapper.process(&connected(ControllerButton::NONE, pad(0.5, 0.625), TouchpadState::UP), &mut inj);
    assert_eq!(haptic.pulse_count(), 1);
    assert_eq!(haptic.pulses.lock().unwrap()[0].0, TrackpadSide::Left);

    clock.advance_ms(24);
    mapper.process(&connected(ControllerButton::NONE, pad(0.5, 0.75), TouchpadState::UP), &mut inj);
    assert_eq!(inj.wheels.len(), 2);
    assert_eq!(haptic.pulse_count(), 1);

    clock.advance_ms(1);
    mapper.process(&connected(ControllerButton::NONE, pad(0.5, 0.875), TouchpadState::UP), &mut inj);
    assert_eq!(haptic.pulse_count(), 2);
}

#[test]
fn left_pad_click_gate_accepts_idle_press_and_pauses_scroll() {
    let clock = Arc::new(ManualClock::at_2026_epoch());
    let mut gate = LeftPadClickGate::new(clock);
    assert!(gate.on_press_down());
    assert!(gate.is_accepted_press_held() && gate.is_scroll_paused());
    assert!(!gate.on_press_down());
    assert!(gate.on_press_up());
    assert!(!gate.is_scroll_paused() && !gate.is_accepted_press_held());
    assert!(!gate.on_press_up());
}

#[test]
fn left_pad_click_gate_120ms_guard_suppresses_until_release() {
    let clock = Arc::new(ManualClock::at_2026_epoch());
    let mut gate = LeftPadClickGate::new(clock.clone());
    gate.register_scroll_activity();
    clock.advance_ms(119);
    assert!(!gate.on_press_down());
    assert!(gate.is_suppressed_until_release());
    assert!(!gate.on_press_up());
    clock.advance_ms(1);
    assert!(gate.on_press_down());
    assert!(gate.on_press_up());
}

#[test]
fn left_pad_click_gate_75ms_debounce_suppresses_bounce() {
    let clock = Arc::new(ManualClock::at_2026_epoch());
    let mut gate = LeftPadClickGate::new(clock.clone());
    assert!(gate.on_press_down());
    assert!(gate.on_press_up());
    clock.advance_ms(74);
    assert!(!gate.on_press_down());
    assert!(!gate.on_press_up());
    clock.advance_ms(1);
    assert!(gate.on_press_down());
    assert!(gate.on_press_up());
}

#[test]
fn left_pad_click_gate_reset_clears_guard_and_bounce() {
    let clock = Arc::new(ManualClock::at_2026_epoch());
    let mut gate = LeftPadClickGate::new(clock);
    gate.register_scroll_activity();
    assert!(!gate.on_press_down());
    gate.reset();
    assert!(!gate.is_suppressed_until_release() && !gate.is_scroll_paused());
    assert!(gate.on_press_down());
}

#[test]
fn left_pad_micro_jitter_0_01_to_0_03_never_blocks_click() {
    let clock = Arc::new(ManualClock::at_2026_epoch());
    let mut cfg = DefaultConfig::create();
    cfg.bindings.insert(
        "LeftTrackpadClick".to_string(),
        ActionBinding::mouse(MouseButtonKind::Right),
    );
    let haptic = Arc::new(RecordingHaptic::default());
    let mut mapper = InputMapper::with_dependencies(
        cfg,
        haptic.clone(),
        clock.clone(),
        Arc::new(NullRadialMenuHost),
    );
    let mut inj = RecordingInjector::default();

    mapper.process(&connected(ControllerButton::NONE, pad(0.500, 0.500), TouchpadState::UP), &mut inj);
    clock.advance_ms(8);
    mapper.process(&connected(ControllerButton::NONE, pad(0.506, 0.515), TouchpadState::UP), &mut inj);
    clock.advance_ms(8);
    mapper.process(&connected(ControllerButton::NONE, pad(0.510, 0.525), TouchpadState::UP), &mut inj);
    assert!(inj.wheels.is_empty());

    clock.advance_ms(10);
    mapper.process(
        &connected(ControllerButton::LEFT_TRACKPAD_CLICK, pad(0.510, 0.525), TouchpadState::UP),
        &mut inj,
    );
    assert!(inj.pressed_mouse_buttons.contains(&MouseButtonKind::Right));
    assert_eq!(haptic.click_count(), 1);
}

#[test]
fn left_pad_displacement_0_06_activates_120ms_guard_even_without_tick() {
    let clock = Arc::new(ManualClock::at_2026_epoch());
    let mut cfg = DefaultConfig::create();
    cfg.scroll_sensitivity = 10.0;
    cfg.mouse_deadzone = 0.0;
    cfg.bindings.insert(
        "LeftTrackpadClick".to_string(),
        ActionBinding::mouse(MouseButtonKind::Right),
    );
    let mut mapper = InputMapper::with_dependencies(
        cfg,
        Arc::new(RecordingHaptic::default()),
        clock.clone(),
        Arc::new(NullRadialMenuHost),
    );
    let mut inj = RecordingInjector::default();

    mapper.process(&connected(ControllerButton::NONE, pad(0.5, 0.5), TouchpadState::UP), &mut inj);
    mapper.process(&connected(ControllerButton::NONE, pad(0.5, 0.5625), TouchpadState::UP), &mut inj);
    assert!(inj.wheels.is_empty());

    mapper.process(
        &connected(ControllerButton::LEFT_TRACKPAD_CLICK, pad(0.5, 0.5625), TouchpadState::UP),
        &mut inj,
    );
    assert!(!inj.pressed_mouse_buttons.contains(&MouseButtonKind::Right));
}

#[test]
fn left_pad_accepted_hold_pauses_scroll_and_clears_remainder_on_up() {
    let clock = Arc::new(ManualClock::at_2026_epoch());
    let mut cfg = DefaultConfig::create();
    cfg.scroll_sensitivity = 10.0;
    cfg.mouse_deadzone = 0.0;
    cfg.bindings.insert(
        "LeftTrackpadClick".to_string(),
        ActionBinding::mouse(MouseButtonKind::Right),
    );
    let mut mapper = InputMapper::with_dependencies(
        cfg,
        Arc::new(RecordingHaptic::default()),
        clock,
        Arc::new(NullRadialMenuHost),
    );
    let mut inj = RecordingInjector::default();

    mapper.process(&connected(ControllerButton::NONE, pad(0.5, 0.5), TouchpadState::UP), &mut inj);
    mapper.process(
        &connected(ControllerButton::LEFT_TRACKPAD_CLICK, pad(0.5, 0.5), TouchpadState::UP),
        &mut inj,
    );
    assert!(inj.pressed_mouse_buttons.contains(&MouseButtonKind::Right));

    mapper.process(
        &connected(ControllerButton::LEFT_TRACKPAD_CLICK, pad(0.5, 0.7), TouchpadState::UP),
        &mut inj,
    );
    assert!(inj.wheels.is_empty());

    mapper.process(&connected(ControllerButton::NONE, pad(0.5, 0.7), TouchpadState::UP), &mut inj);
    assert!(inj.wheels.is_empty());
    assert!(!inj.pressed_mouse_buttons.contains(&MouseButtonKind::Right));

    mapper.process(&connected(ControllerButton::NONE, pad(0.5, 0.85), TouchpadState::UP), &mut inj);
    assert_eq!(inj.wheels.len(), 1);
}

// ------------------------------------------------------------------
// 4. 按键映射、引用计数、系统动作与状态释放
// ------------------------------------------------------------------

#[test]
fn button_edges_no_repeat_on_hold_and_ref_count_shared_action() {
    let mut cfg = DefaultConfig::create();
    cfg.bindings.insert("East".to_string(), ActionBinding::key(VirtualKeyCode::Return));
    let mut mapper = InputMapper::new(cfg);
    let mut inj = RecordingInjector::default();

    mapper.process(&connected(ControllerButton::SOUTH, TouchpadState::UP, TouchpadState::UP), &mut inj);
    mapper.process(&connected(ControllerButton::SOUTH, TouchpadState::UP, TouchpadState::UP), &mut inj);
    assert_eq!(inj.key_events.len(), 1);

    mapper.process(
        &connected(ControllerButton::SOUTH | ControllerButton::EAST, TouchpadState::UP, TouchpadState::UP),
        &mut inj,
    );
    assert_eq!(inj.key_events.len(), 1);

    mapper.process(&connected(ControllerButton::EAST, TouchpadState::UP, TouchpadState::UP), &mut inj);
    assert!(inj.pressed_keys.contains(&VirtualKeyCode::Return));

    mapper.process(&connected(ControllerButton::NONE, TouchpadState::UP, TouchpadState::UP), &mut inj);
    assert!(inj.pressed_keys.is_empty());
    assert_eq!(inj.key_events.len(), 2);
}

#[test]
fn default_all_12_bindings_map_end_to_end() {
    let cfg = DefaultConfig::create();
    for (name, binding) in &cfg.bindings {
        let btn = ControllerButtonCatalog::try_parse_name(name).unwrap();
        let mut mapper = InputMapper::new(cfg.clone());
        let mut inj = RecordingInjector::default();
        mapper.process(&connected(btn, TouchpadState::UP, TouchpadState::UP), &mut inj);
        if let Some(k) = binding.as_key() {
            assert!(inj.pressed_keys.contains(&k));
        } else if let Some(m) = binding.as_mouse_button() {
            assert!(inj.pressed_mouse_buttons.contains(&m));
        } else if let Some(s) = binding.as_system_action() {
            assert_eq!(inj.system_actions, vec![s]);
        }
        mapper.process(&connected(ControllerButton::NONE, TouchpadState::UP, TouchpadState::UP), &mut inj);
        assert!(inj.pressed_keys.is_empty() && inj.pressed_mouse_buttons.is_empty());
    }
}

#[test]
fn system_action_fires_once_on_down_and_never_emits_up() {
    let mut mapper = InputMapper::new(DefaultConfig::create());
    let mut inj = RecordingInjector::default();

    mapper.process(&connected(ControllerButton::VIEW, TouchpadState::UP, TouchpadState::UP), &mut inj);
    mapper.process(&connected(ControllerButton::VIEW, TouchpadState::UP, TouchpadState::UP), &mut inj);
    mapper.process(&connected(ControllerButton::NONE, TouchpadState::UP, TouchpadState::UP), &mut inj);
    assert_eq!(inj.system_actions, vec![SystemActionType::ToggleTouchKeyboard]);
    assert!(inj.key_events.is_empty());
}

#[test]
fn reset_and_release_and_apply_config_release_all_held_actions() {
    let mut mapper = InputMapper::new(DefaultConfig::create());
    let mut inj = RecordingInjector::default();

    mapper.process(
        &connected(ControllerButton::RIGHT_SHOULDER | ControllerButton::WEST, TouchpadState::UP, TouchpadState::UP),
        &mut inj,
    );
    assert!(inj.pressed_mouse_buttons.contains(&MouseButtonKind::Left));
    assert!(inj.pressed_keys.contains(&DefaultConfig::default_west_key()));

    let mut next = DefaultConfig::create();
    next.bindings.insert("RightShoulder".to_string(), ActionBinding::key(VirtualKeyCode::F13));
    mapper.apply_config(next, &mut inj);
    assert!(inj.pressed_keys.is_empty() && inj.pressed_mouse_buttons.is_empty());
    assert!(inj.release_all_count >= 1);

    mapper.process(&connected(ControllerButton::RIGHT_SHOULDER, TouchpadState::UP, TouchpadState::UP), &mut inj);
    assert!(inj.pressed_keys.contains(&VirtualKeyCode::F13));
}

#[test]
fn disconnect_releases_held_inputs_once_and_resets_touchpads() {
    let mut mapper = InputMapper::new(DefaultConfig::create());
    let mut inj = RecordingInjector::default();

    mapper.process(
        &connected(ControllerButton::WEST, TouchpadState::UP, pad(0.5, 0.5)),
        &mut inj,
    );
    mapper.process(&ControllerState::disconnected(), &mut inj);
    assert!(inj.pressed_keys.is_empty());
    assert_eq!(inj.release_all_count, 1);

    inj.clear_log();
    mapper.process(&ControllerState::disconnected(), &mut inj);
    assert_eq!(inj.release_all_count, 0);

    mapper.process(&connected(ControllerButton::NONE, TouchpadState::UP, pad(0.9, 0.9)), &mut inj);
    assert!(inj.moves.is_empty());
}

// ------------------------------------------------------------------
// 5. LT 修饰层与 R2 8 扇区轮盘
// ------------------------------------------------------------------

#[test]
fn two_voice_hotkey_taps_release_the_modifier_before_paste() {
    use ControllerButton as B;
    use VirtualKeyCode as K;
    let mut cfg = DefaultConfig::create();
    cfg.bindings.insert("West".into(), ActionBinding::Key(K::RightAlt));
    cfg.bindings.insert("L4".into(), ActionBinding::parse("KeyCombo: LeftWindows+V").unwrap());
    let mut m = InputMapper::new(cfg);
    let mut inj = RecordingInjector::default();
    let mut s = ControllerState { connected: true, ..Default::default() };
    for _ in 0..2 {
        s.buttons = B::WEST;
        m.process(&s, &mut inj);
        m.process(&s, &mut inj);
        s.buttons = B::NONE;
        m.process(&s, &mut inj);
        assert!(m.pressed_keys().is_empty() && inj.pressed_keys.is_empty());
    }
    s.buttons = B::L4;
    m.process(&s, &mut inj);
    s.buttons = B::NONE;
    m.process(&s, &mut inj);
    assert_eq!(inj.key_events, [
        (K::RightAlt, true), (K::RightAlt, false), (K::RightAlt, true), (K::RightAlt, false),
        (K::LeftWindows, true), (K::V, true), (K::V, false), (K::LeftWindows, false),
    ]);
}

#[test]
fn lt_layer_hysteresis_enter_0_65_and_exit_0_45_stability() {
    let mut mapper = InputMapper::new(DefaultConfig::create());
    let mut inj = RecordingInjector::default();

    mapper.process(&analog(0.649, 0.0, 0.0, 0.0, ControllerButton::NONE), &mut inj);
    assert!(!mapper.is_left_trigger_layer_active());
    mapper.process(&analog(0.65, 0.0, 0.0, 0.0, ControllerButton::NONE), &mut inj);
    assert!(mapper.is_left_trigger_layer_active());

    for lt in [0.55, 0.45, 0.60, 0.45] {
        mapper.process(&analog(lt, 0.0, 0.0, 0.0, ControllerButton::NONE), &mut inj);
        assert!(mapper.is_left_trigger_layer_active());
    }

    mapper.process(&analog(0.449, 0.0, 0.0, 0.0, ControllerButton::NONE), &mut inj);
    assert!(!mapper.is_left_trigger_layer_active());
}

#[test]
fn lt_layer_default_east_backspace_and_south_space() {
    let mut mapper = InputMapper::new(DefaultConfig::create());
    let mut inj = RecordingInjector::default();

    mapper.process(&analog(0.7, 0.0, 0.0, 0.0, ControllerButton::NONE), &mut inj);
    mapper.process(&analog(0.7, 0.0, 0.0, 0.0, ControllerButton::EAST), &mut inj);
    assert!(inj.pressed_keys.contains(&VirtualKeyCode::Backspace));
    mapper.process(&analog(0.7, 0.0, 0.0, 0.0, ControllerButton::SOUTH), &mut inj);
    assert!(inj.pressed_keys.contains(&VirtualKeyCode::Space));
    assert!(!inj.pressed_keys.contains(&VirtualKeyCode::Backspace));
}

#[test]
fn lt_backspace_repeats_only_while_held_in_the_original_foreground() {
    use ControllerButton as B;
    use VirtualKeyCode::Backspace;
    for stop in ["button", "trigger", "focus", "disconnect", "stall", "radial", "reload"] {
        let clock = Arc::new(ManualClock::at_2026_epoch());
        let mut cfg = DefaultConfig::create();
        cfg.right_trigger_hold.enabled = true;
        let mut m = InputMapper::with_dependencies(cfg.clone(), Arc::new(RecordingHaptic::default()),
            clock.clone(), Arc::new(NullRadialMenuHost));
        let mut inj = RecordingInjector { foreground: Some(1), ..Default::default() };
        let mut s = analog(1.0, 0.0, 0.0, 0.0, B::NONE);
        m.process(&s, &mut inj);
        s.buttons = B::EAST;
        for (ms, count) in [(0, 1), (399, 1), (1, 2), (59, 2), (1, 3)] {
            clock.advance_ms(ms);
            m.process(&s, &mut inj);
            assert_eq!(inj.key_events, [(Backspace, true), (Backspace, false)].repeat(count));
        }
        match stop {
            "button" => s.buttons = B::NONE,
            "trigger" => s.left_trigger = 0.0,
            "focus" => inj.foreground = Some(2),
            "disconnect" => s.connected = false,
            "stall" => clock.advance_ms(500),
            "radial" => s.right_trigger = 1.0,
            _ => m.apply_config(cfg, &mut inj),
        }
        clock.advance_ms(60);
        m.process(&s, &mut inj);
        clock.advance_ms(400);
        inj.foreground = Some(1);
        m.process(&s, &mut inj);
        assert_eq!(inj.key_events.len(), 6, "{stop}");
        assert!(inj.pressed_keys.is_empty());
    }
}

#[test]
fn lt_layer_switch_reseeds_held_buttons_in_both_directions() {
    let mut cfg = DefaultConfig::create();
    cfg.left_trigger_hold.bindings.insert(
        "RightShoulder".to_string(),
        ActionBinding::key(VirtualKeyCode::F13),
    );
    let mut mapper = InputMapper::new(cfg);
    let mut inj = RecordingInjector::default();

    // 基础层按住 R1(Left) -> 进入 LT 层：立即抬起 Left，不触发 F13
    mapper.process(&analog(0.0, 0.0, 0.0, 0.0, ControllerButton::RIGHT_SHOULDER), &mut inj);
    assert!(inj.pressed_mouse_buttons.contains(&MouseButtonKind::Left));
    mapper.process(&analog(0.7, 0.0, 0.0, 0.0, ControllerButton::RIGHT_SHOULDER), &mut inj);
    assert!(inj.pressed_mouse_buttons.is_empty());
    assert!(!inj.pressed_keys.contains(&VirtualKeyCode::F13));

    // 松开再按 R1 -> 触发 F13；然后保持按住 F13 时松开 LT -> 立即抬起 F13，不触发 Left
    mapper.process(&analog(0.7, 0.0, 0.0, 0.0, ControllerButton::NONE), &mut inj);
    mapper.process(&analog(0.7, 0.0, 0.0, 0.0, ControllerButton::RIGHT_SHOULDER), &mut inj);
    assert!(inj.pressed_keys.contains(&VirtualKeyCode::F13));
    mapper.process(&analog(0.3, 0.0, 0.0, 0.0, ControllerButton::RIGHT_SHOULDER), &mut inj);
    assert!(inj.pressed_keys.is_empty());
    assert!(inj.pressed_mouse_buttons.is_empty());
}

#[test]
fn lt_layer_fallthrough_vs_explicit_none_vs_strict() {
    let mut cfg = DefaultConfig::create();
    cfg.left_trigger_hold
        .bindings
        .insert("DPadDown".to_string(), ActionBinding::None);
    let mut mapper = InputMapper::new(cfg.clone());
    let mut inj = RecordingInjector::default();

    mapper.process(&analog(0.7, 0.0, 0.0, 0.0, ControllerButton::NONE), &mut inj);
    mapper.process(&analog(0.7, 0.0, 0.0, 0.0, ControllerButton::DPAD_UP), &mut inj);
    assert!(inj.pressed_keys.contains(&VirtualKeyCode::Up));

    mapper.process(&analog(0.7, 0.0, 0.0, 0.0, ControllerButton::DPAD_DOWN), &mut inj);
    assert!(inj.pressed_keys.is_empty(), "显式 None 必须吞掉基础绑定");

    cfg.left_trigger_hold.fallthrough_to_base = false;
    mapper.apply_config(cfg, &mut inj);
    mapper.process(&analog(0.7, 0.0, 0.0, 0.0, ControllerButton::NONE), &mut inj);
    mapper.process(&analog(0.7, 0.0, 0.0, 0.0, ControllerButton::DPAD_UP), &mut inj);
    assert!(inj.pressed_keys.is_empty());
}

#[test]
fn radial_menu_geometry_wrap_sector_index_and_rotation_offset() {
    assert_eq!(RadialMenuStateMachine::wrap_degrees(0.0), 0.0);
    assert_eq!(RadialMenuStateMachine::wrap_degrees(180.0), -180.0);
    assert_eq!(RadialMenuStateMachine::wrap_degrees(540.0), -180.0);
    assert_eq!(RadialMenuStateMachine::get_sector_index(0.0), 0);
    assert_eq!(RadialMenuStateMachine::get_sector_index(45.0), 1);
    assert_eq!(RadialMenuStateMachine::get_sector_index(90.0), 2);
    assert_eq!(RadialMenuStateMachine::get_sector_index(135.0), 3);
    assert_eq!(RadialMenuStateMachine::get_sector_index(180.0), 4);
    assert_eq!(RadialMenuStateMachine::get_sector_index(-135.0), 5);
    assert_eq!(RadialMenuStateMachine::get_sector_index(-90.0), 6);
    assert_eq!(RadialMenuStateMachine::get_sector_index(-45.0), 7);

    let opts = RadialMenuOptions {
        rotation_offset_degrees: 45.0,
        ..Default::default()
    };
    let mut rm = RadialMenuStateMachine::new(opts, Arc::new(RecordingHaptic::default()), 0.65, 0.45);
    let u = rm.update(0.7, 0.0, -1.0, TrackpadHapticStrength::Medium);
    assert_eq!(u.selected_index, Some(7));
}

#[test]
fn radial_menu_angular_hysteresis_6_deg_normal_and_7_to_0_boundary() {
    let haptic = Arc::new(RecordingHaptic::default());
    let mut rm = RadialMenuStateMachine::new(RadialMenuOptions::default(), haptic.clone(), 0.65, 0.45);

    rm.update(0.7, 0.0, -1.0, TrackpadHapticStrength::Medium);
    assert_eq!(rm.selected_index(), Some(0));

    // 7 ↔ 0 边界 (-22.5°) ±6° 迟滞
    let (x1, y1) = stick_at(-28.4, 1.0);
    assert_eq!(rm.update(0.7, x1, y1, TrackpadHapticStrength::Medium).selected_index, Some(0));
    let (x2, y2) = stick_at(-28.6, 1.0);
    assert_eq!(rm.update(0.7, x2, y2, TrackpadHapticStrength::Medium).selected_index, Some(7));
    let (x3, y3) = stick_at(-16.6, 1.0);
    assert_eq!(rm.update(0.7, x3, y3, TrackpadHapticStrength::Medium).selected_index, Some(7));
    let (x4, y4) = stick_at(-16.4, 1.0);
    assert_eq!(rm.update(0.7, x4, y4, TrackpadHapticStrength::Medium).selected_index, Some(0));
}

#[test]
fn radial_menu_deadzone_hysteresis_0_35_exit_0_30_and_session_id() {
    let haptic = Arc::new(RecordingHaptic::default());
    let mut rm = RadialMenuStateMachine::new(RadialMenuOptions::default(), haptic.clone(), 0.65, 0.45);

    assert!(!rm.update(0.64, 0.0, -1.0, TrackpadHapticStrength::Medium).session_opened);
    let open1 = rm.update(0.65, 0.0, -1.0, TrackpadHapticStrength::High);
    assert!(open1.session_opened && rm.session_id() == 1);
    assert_eq!(haptic.radial_count(), 1);

    assert_eq!(rm.update(0.7, 0.0, -0.30, TrackpadHapticStrength::Medium).selected_index, Some(0));
    assert_eq!(rm.update(0.7, 0.0, -0.299, TrackpadHapticStrength::Medium).selected_index, None);
    assert_eq!(rm.update(0.7, 0.0, -0.349, TrackpadHapticStrength::Medium).selected_index, None);
    assert_eq!(rm.update(0.7, 0.0, -0.35, TrackpadHapticStrength::Medium).selected_index, Some(0));

    assert!(rm.update(0.449, 0.0, -1.0, TrackpadHapticStrength::Medium).session_closed);
    assert!(rm.update(0.7, 0.0, -1.0, TrackpadHapticStrength::Medium).session_opened);
    assert_eq!(rm.session_id(), 2);
}

#[test]
fn radial_release_commits_once_and_cancels_on_center_empty_disconnect_or_reload() {
    use desk_core::config::RadialMenuItem;
    let host = Arc::new(RecordingRadialHost::default());
    let mut cfg = DefaultConfig::create();
    cfg.right_trigger_hold.enabled = true;
    let menu = &mut cfg.right_trigger_hold.radial_menu;
    menu.microphone_ids = vec!["usb".into(), "wireless".into()];
    menu.items = vec![
        RadialMenuItem { action: ActionBinding::SystemAction(SystemActionType::CycleMicrophone), ..Default::default() },
        RadialMenuItem::default(),
        RadialMenuItem { action: ActionBinding::try_parse("KeyCombo: LeftControl+C").unwrap(), ..Default::default() },
    ];
    let mut mapper = InputMapper::with_dependencies(cfg.clone(), Arc::new(RecordingHaptic::default()),
        Arc::new(ManualClock::at_2026_epoch()), host.clone());
    let mut inj = RecordingInjector::default();
    let up = analog(0.0, 0.9, 0.0, -1.0, ControllerButton::NONE);
    let release = analog(0.0, 0.0, 0.0, -1.0, ControllerButton::NONE);
    mapper.process(&up, &mut inj);
    mapper.process(&analog(0.0, 0.7, 0.0, -1.0, ControllerButton::SOUTH), &mut inj);
    assert!(inj.key_events.is_empty());
    assert!(host.cycles.lock().unwrap().is_empty());
    mapper.process(&release, &mut inj);
    mapper.process(&release, &mut inj);
    for (x, y) in [(0.0, 0.0), (0.8, -0.8), (-1.0, 0.0)] {
        mapper.process(&up, &mut inj);
        mapper.process(&analog(0.0, 0.0, x, y, ControllerButton::NONE), &mut inj);
    }
    mapper.process(&up, &mut inj);
    mapper.process(&ControllerState::default(), &mut inj);
    mapper.process(&up, &mut inj);
    mapper.process(&release, &mut inj);
    mapper.process(&up, &mut inj);
    mapper.apply_config(cfg, &mut inj);
    mapper.process(&up, &mut inj);
    mapper.process(&release, &mut inj);
    assert_eq!(*host.cycles.lock().unwrap(), vec![vec!["usb", "wireless"]]);
    assert_eq!(host.closes.lock().unwrap().iter().map(|e| e.1).collect::<Vec<_>>(),
        vec![Some(0), None, None, None, None, None]);

    mapper.process(&analog(0.0, 0.8, 1.0, 0.0, ControllerButton::NONE), &mut inj);
    mapper.process(&analog(0.0, 0.0, 1.0, 0.0, ControllerButton::NONE), &mut inj);
    assert_eq!(inj.key_events, vec![
        (VirtualKeyCode::LeftControl, true), (VirtualKeyCode::C, true),
        (VirtualKeyCode::C, false), (VirtualKeyCode::LeftControl, false),
    ]);
    assert!(inj.pressed_keys.is_empty());
}

#[test]
fn radial_screenshot_waits_for_overlay_and_releases_all_keys_even_with_lt() {
    use desk_core::config::{KeyCombo, RadialMenuItem};
    let clock = Arc::new(ManualClock::at_2026_epoch());
    let host = Arc::new(RecordingRadialHost::default());
    let mut cfg = DefaultConfig::create();
    cfg.right_trigger_hold.enabled = true;
    let items = &mut cfg.right_trigger_hold.radial_menu.items;
    items.resize(3, RadialMenuItem::default());
    items[2].action = ActionBinding::KeyCombo(KeyCombo::screenshot());
    let mut mapper = InputMapper::with_dependencies(cfg, Arc::new(RecordingHaptic::default()),
        clock.clone(), host.clone());
    let mut inj = RecordingInjector::default();
    let open = analog(0.9, 0.9, 1.0, 0.0, ControllerButton::NONE);
    let release = analog(0.9, 0.0, 1.0, 0.0, ControllerButton::NONE);
    mapper.process(&open, &mut inj);
    mapper.process(&release, &mut inj);
    assert_eq!(*host.closes.lock().unwrap(), vec![(1, Some(2))]);
    clock.advance_ms(99);
    mapper.process(&release, &mut inj);
    assert!(inj.key_events.is_empty());
    clock.advance_ms(1);
    mapper.process(&release, &mut inj);
    mapper.process(&release, &mut inj);
    let second = if cfg!(target_os = "macos") { VirtualKeyCode::LeftWindows } else { VirtualKeyCode::LeftAlt };
    assert_eq!(inj.key_events, vec![
        (VirtualKeyCode::LeftControl, true), (second, true), (VirtualKeyCode::A, true),
        (VirtualKeyCode::A, false), (second, false), (VirtualKeyCode::LeftControl, false),
    ]);
    assert!(inj.pressed_keys.is_empty());
    inj.clear_log();
    mapper.process(&open, &mut inj);
    mapper.process(&release, &mut inj);
    mapper.process(&ControllerState::default(), &mut inj);
    clock.advance_ms(120);
    mapper.process(&release, &mut inj);
    assert!(inj.key_events.is_empty());
}

#[test]
fn radial_menu_overrides_lt_and_notifies_host_and_cancel_on_reset() {
    let clock = Arc::new(ManualClock::at_2026_epoch());
    let haptic = Arc::new(RecordingHaptic::default());
    let host = Arc::new(RecordingRadialHost::default());

    let mut cfg = DefaultConfig::create();
    cfg.right_trigger_hold.enabled = true;
    cfg.left_trigger_hold.enabled = true;
    cfg.left_trigger_hold
        .bindings
        .insert("RightShoulder".to_string(), ActionBinding::key(VirtualKeyCode::F13));

    let mut mapper = InputMapper::with_dependencies(cfg, haptic, clock, host.clone());
    let mut inj = RecordingInjector::default();

    mapper.process(&analog(0.8, 0.0, 0.0, 0.0, ControllerButton::NONE), &mut inj);
    mapper.process(&analog(0.8, 0.0, 0.0, 0.0, ControllerButton::RIGHT_SHOULDER), &mut inj);
    assert!(inj.pressed_keys.contains(&VirtualKeyCode::F13));

    mapper.process(&analog(0.8, 0.7, 0.0, -1.0, ControllerButton::RIGHT_SHOULDER), &mut inj);
    assert!(mapper.radial_menu().is_open());
    assert!(!mapper.is_left_trigger_layer_active());
    assert!(inj.pressed_keys.is_empty());
    assert_eq!(*host.opened.lock().unwrap(), vec![(1, 0)]);

    mapper.reset_and_release(&mut inj);
    assert!(!mapper.radial_menu().is_open());
    assert_eq!(*host.closes.lock().unwrap(), vec![(1, None)]);
}

// ------------------------------------------------------------------
// 6. Triton 触觉、HapticPendingSlots、Lizard Mode 与 SDL 白名单
// ------------------------------------------------------------------

#[test]
fn triton_haptics_0x82_and_0x81_frames_and_gain_db() {
    assert_eq!(HAPTIC_COMMAND_REPORT_ID, 0x82);
    assert_eq!(HAPTIC_PULSE_REPORT_ID, 0x81);
    assert_eq!(COMMAND_SIDE_LEFT_TRACKPAD, 0x00);
    assert_eq!(COMMAND_SIDE_RIGHT_TRACKPAD, 0x01);
    assert_eq!(COMMAND_SIDE_BOTH_TRACKPADS, 0x02);
    assert_eq!(PULSE_SIDE_RIGHT_TRACKPAD, 0x00);
    assert_eq!(PULSE_SIDE_LEFT_TRACKPAD, 0x01);
    assert_eq!(COMMAND_CLICK, 0x01);
    assert_eq!(COMMAND_CLICK_STRONG, 0x02);
    assert_eq!(get_gain_db(TrackpadHapticStrength::Low), -6);
    assert_eq!(get_gain_db(TrackpadHapticStrength::Medium), -3);
    assert_eq!(get_gain_db(TrackpadHapticStrength::High), 0);
    assert_eq!(get_command_side(TrackpadSide::Left), 0);
    assert_eq!(get_command_side(TrackpadSide::Right), 1);

    assert_eq!(
        build_trackpad_command_report(TrackpadSide::Right, TrackpadHapticStrength::Medium),
        [0x82, 0x01, 0x01, 0xFD]
    );
    assert_eq!(
        build_trackpad_click_report(TrackpadSide::Left, TrackpadHapticStrength::High),
        [0x82, 0x00, 0x02, 0x00]
    );
    assert_eq!(
        build_radial_selection_report(TrackpadHapticStrength::Low),
        [0x82, 0x02, 0x01, 0xFA]
    );
    assert_eq!(build_raw_command_report(0x02, 0x02, -3), [0x82, 0x02, 0x02, 0xFD]);
    assert_eq!(
        build_trackpad_pulse_report(PULSE_SIDE_LEFT_TRACKPAD, 0x1234, 0xABCD, 0x0102),
        [0x81, 0x01, 0x34, 0x12, 0xCD, 0xAB, 0x02, 0x01]
    );
}

#[test]
fn haptic_pending_slots_click_strong_never_overwritten_by_tick() {
    let mut slots = HapticPendingSlots::new();
    slots.enqueue(TrackpadHapticPulse::tick(TrackpadSide::Right, TrackpadHapticStrength::Medium));
    slots.enqueue(TrackpadHapticPulse::click_strong(TrackpadSide::Left, TrackpadHapticStrength::High));
    slots.enqueue(TrackpadHapticPulse::radial_selection(TrackpadHapticStrength::Medium));
    slots.enqueue(TrackpadHapticPulse::tick(TrackpadSide::Right, TrackpadHapticStrength::Low));

    assert_eq!(slots.count(), 3);
    assert_eq!(slots.try_dequeue().unwrap().kind, TrackpadHapticPulseKind::ClickStrong);
    assert_eq!(slots.try_dequeue().unwrap().kind, TrackpadHapticPulseKind::RadialSelection);
    let last = slots.try_dequeue().unwrap();
    assert_eq!(last.kind, TrackpadHapticPulseKind::Tick);
    assert_eq!(last.strength, TrackpadHapticStrength::Low);
    assert!(slots.try_dequeue().is_none());
}

#[test]
fn lizard_mode_frames_and_yield_to_steam_never_restores() {
    let frames = create_frames();
    assert_eq!(frames[0][0], 0x01);
    assert_eq!(frames[0][1], SET_DEFAULT_DIGITAL_MAPPINGS_COMMAND);
    assert!(frames[0][2..].iter().all(|&b| b == 0));
    assert_eq!(frames[1][0], 0x01);
    assert_eq!(frames[1][1], LOAD_DEFAULT_SETTINGS_COMMAND);
    assert!(frames[1][2..].iter().all(|&b| b == 0));

    assert!(should_restore(ControllerReleaseReason::PauseOrSuspend, true));
    assert!(should_restore(ControllerReleaseReason::ProcessExit, true));
    assert!(!should_restore(ControllerReleaseReason::YieldToSteam, true));
    assert!(!should_restore(ControllerReleaseReason::DisconnectOrError, true));

    assert!(should_request_restore(ControllerReleaseReason::PauseOrSuspend, SteamState::NoSteam));
    assert!(should_request_restore(ControllerReleaseReason::ProcessExit, SteamState::NoSteam));
    assert!(!should_request_restore(ControllerReleaseReason::PauseOrSuspend, SteamState::SteamIdle));
    assert!(!should_request_restore(ControllerReleaseReason::ProcessExit, SteamState::InGame));
    assert!(!should_request_restore(ControllerReleaseReason::YieldToSteam, SteamState::NoSteam));
    assert!(!should_request_restore(ControllerReleaseReason::YieldToSteam, SteamState::InGame));
}

#[test]
fn sdl_physical_controller_whitelist_excludes_0x11ff_and_virtual_gamepad() {
    for pid in [0x1102u16, 0x1142, 0x1302, 0x1303, 0x1304, 0x1305] {
        assert!(is_physical_steam_controller(VALVE_VENDOR_ID, pid, Some("Steam Controller")));
    }

    assert!(!is_physical_steam_controller(
        VALVE_VENDOR_ID,
        STEAM_VIRTUAL_GAMEPAD_PRODUCT_ID,
        Some("Steam Controller")
    ));
    assert!(!is_physical_steam_controller(
        VALVE_VENDOR_ID,
        0x1304,
        Some("Steam Virtual Gamepad")
    ));
    assert!(!is_physical_steam_controller(0x045E, 0x1304, Some("Xbox")));
    assert_eq!(normalize_trigger(0), 0.0);
    assert_eq!(normalize_trigger(i16::MAX), 1.0);
    assert_eq!(normalize_stick(i16::MIN), -1.0);
}

#[test]
fn neptune_haptic_feature_report_and_steam_chord_guard() {
    use desk_core::input::{
        is_physical_steam_deck, TrackpadHapticPulse, NEPTUNE_HAPTIC_COMMAND_ID,
        NEPTUNE_HAPTIC_FEATURE_REPORT_LENGTH, NEPTUNE_HAPTIC_PAYLOAD_LENGTH,
        NEPTUNE_SIDE_BOTH_TRACKPADS, NEPTUNE_SIDE_LEFT_TRACKPAD, NEPTUNE_SIDE_RIGHT_TRACKPAD,
        STEAM_DECK_PRODUCT_ID,
    };

    assert!(is_physical_steam_deck(VALVE_VENDOR_ID, STEAM_DECK_PRODUCT_ID));
    assert!(!is_physical_steam_deck(VALVE_VENDOR_ID, 0x1304));

    let tick_l = TrackpadHapticPulse::tick(TrackpadSide::Left, TrackpadHapticStrength::Medium)
        .to_neptune_feature_report();
    assert_eq!(tick_l.len(), NEPTUNE_HAPTIC_FEATURE_REPORT_LENGTH);
    assert_eq!(tick_l[0], 0x00);
    assert_eq!(tick_l[1], NEPTUNE_HAPTIC_COMMAND_ID);
    assert_eq!(tick_l[2], NEPTUNE_HAPTIC_PAYLOAD_LENGTH);
    assert_eq!(tick_l[3], NEPTUNE_SIDE_LEFT_TRACKPAD);
    assert_eq!(tick_l[4], 0x01); // TICK
    assert_eq!(tick_l[6], (-3i8) as u8);

    let click_r =
        TrackpadHapticPulse::click_strong(TrackpadSide::Right, TrackpadHapticStrength::High)
            .to_neptune_feature_report();
    assert_eq!(click_r[3], NEPTUNE_SIDE_RIGHT_TRACKPAD);
    assert_eq!(click_r[4], 0x02); // CLICK
    assert_eq!(click_r[6], 0u8);

    let radial =
        TrackpadHapticPulse::radial_selection(TrackpadHapticStrength::Low).to_neptune_feature_report();
    assert_eq!(radial[3], NEPTUNE_SIDE_BOTH_TRACKPADS);
    assert_eq!(radial[4], 0x01);
    assert_eq!(radial[6], (-6i8) as u8);

    // 验证未绑定 Steam 键时，按住 Steam + X（Guide Chord）不会触发 X 键映射且会安全释放已按动作
    let mut mapper = InputMapper::new(DefaultConfig::create());
    let mut injector = RecordingInjector::default();

    mapper.process(
        &connected(ControllerButton::A, TouchpadState::UP, TouchpadState::UP),
        &mut injector,
    );
    assert!(mapper.pressed_keys().contains(&VirtualKeyCode::Return));

    mapper.process(
        &connected(
            ControllerButton::STEAM | ControllerButton::X,
            TouchpadState::UP,
            TouchpadState::UP,
        ),
        &mut injector,
    );
    assert!(mapper.pressed_keys().is_empty());
    assert!(
        !injector
            .key_events
            .iter()
            .any(|&(vk, down)| vk == DefaultConfig::default_west_key() && down),
        "按住 Steam 组合键时不应注入 X 键映射"
    );
}

#[test]
fn lt_hold_plus_north_triggers_alt_tab_keeps_alt_held_across_repeated_y_taps_and_releases_on_lt_up() {
    let mut mapper = InputMapper::new(DefaultConfig::create());
    let mut inj = RecordingInjector::default();

    // 1. 拉住 LT 进入修饰层，尚未按 Y 时不应发任何键
    mapper.process(&analog(0.85, 0.0, 0.0, 0.0, ControllerButton::NONE), &mut inj);
    assert!(mapper.is_left_trigger_layer_active());
    assert!(inj.key_events.is_empty());

    // 2. 保持 LT，连续点按 Y 三次：LeftAlt 仅按下一次并全程保持，Tab 连续按放三次
    for _ in 0..3 {
        mapper.process(&analog(0.85, 0.0, 0.0, 0.0, ControllerButton::NORTH), &mut inj);
        mapper.process(&analog(0.85, 0.0, 0.0, 0.0, ControllerButton::NONE), &mut inj);
    }
    assert!(inj.pressed_keys.contains(&VirtualKeyCode::LeftAlt));
    assert!(!inj.pressed_keys.contains(&VirtualKeyCode::Tab));

    // 3. 松开 LT 退出修饰层：释放 LeftAlt 确认切换窗口
    mapper.process(&analog(0.10, 0.0, 0.0, 0.0, ControllerButton::NONE), &mut inj);
    assert!(!mapper.is_left_trigger_layer_active());
    assert!(inj.pressed_keys.is_empty());
    assert_eq!(
        inj.key_events,
        vec![
            (VirtualKeyCode::LeftAlt, true),
            (VirtualKeyCode::Tab, true),
            (VirtualKeyCode::Tab, false),
            (VirtualKeyCode::Tab, true),
            (VirtualKeyCode::Tab, false),
            (VirtualKeyCode::Tab, true),
            (VirtualKeyCode::Tab, false),
            (VirtualKeyCode::LeftAlt, false),
        ]
    );
}

#[test]
fn lt_release_while_y_still_held_releases_tab_before_alt_with_zero_stuck_keys() {
    let mut mapper = InputMapper::new(DefaultConfig::create());
    let mut inj = RecordingInjector::default();

    mapper.process(&analog(0.85, 0.0, 0.0, 0.0, ControllerButton::NONE), &mut inj);
    mapper.process(&analog(0.85, 0.0, 0.0, 0.0, ControllerButton::NORTH), &mut inj);
    // 先松开 LT（Y 仍按着）：应先松 Tab 再松 LeftAlt，且抑制基础层中键直到 Y 松开
    mapper.process(&analog(0.10, 0.0, 0.0, 0.0, ControllerButton::NORTH), &mut inj);
    assert!(inj.pressed_keys.is_empty());
    assert!(inj.pressed_mouse_buttons.is_empty());
    assert_eq!(
        inj.key_events,
        vec![
            (VirtualKeyCode::LeftAlt, true),
            (VirtualKeyCode::Tab, true),
            (VirtualKeyCode::Tab, false),
            (VirtualKeyCode::LeftAlt, false),
        ]
    );

    // 随后松开 Y：不误触发任何新按键
    mapper.process(&analog(0.10, 0.0, 0.0, 0.0, ControllerButton::NONE), &mut inj);
    assert!(inj.pressed_keys.is_empty());
    assert!(inj.pressed_mouse_buttons.is_empty());
}

#[test]
fn base_layer_key_combo_presses_and_releases_modifiers_with_button() {
    let mut cfg = DefaultConfig::create();
    cfg.bindings.insert(
        "North".to_string(),
        ActionBinding::parse("KeyCombo: LeftAlt+Tab").unwrap(),
    );
    let mut mapper = InputMapper::new(cfg);
    let mut inj = RecordingInjector::default();

    mapper.process(
        &connected(ControllerButton::NORTH, TouchpadState::UP, TouchpadState::UP),
        &mut inj,
    );
    mapper.process(
        &connected(ControllerButton::NONE, TouchpadState::UP, TouchpadState::UP),
        &mut inj,
    );
    assert!(inj.pressed_keys.is_empty());
    assert_eq!(
        inj.key_events,
        vec![
            (VirtualKeyCode::LeftAlt, true),
            (VirtualKeyCode::Tab, true),
            (VirtualKeyCode::Tab, false),
            (VirtualKeyCode::LeftAlt, false),
        ]
    );
}
