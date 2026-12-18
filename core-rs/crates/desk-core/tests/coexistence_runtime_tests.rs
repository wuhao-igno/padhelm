//! `desk-core::coexistence` 与 `desk-core::runtime` 离线集成及历史 Bug 回归测试。

use std::collections::BTreeSet;
use std::fs;
use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Arc, Mutex};

use desk_core::clock::{utc_millis_from_ymdhms, ManualClock};
use desk_core::coexistence::{
    SteamProbe, SteamProbeResult, SteamRegValue, SteamState, SteamWatcher,
};
use desk_core::config::{
    ActionBinding, ConfigStore, DefaultConfig, SteamCoexistenceMode, SystemActionType,
    TrackpadHapticStrength,
};
use desk_core::input::radial::NullRadialMenuHost;
use desk_core::input::{
    ControllerButton, ControllerReleaseReason, ControllerState, IControllerBackend,
    IHapticFeedback, IInputBackendInfo, IInputInjector, InputBackendKind, MouseButtonKind,
    TouchpadState, TrackpadSide, VirtualKeyCode,
};
use desk_core::runtime::{
    DeskMouseEngine, DeskMouseEngineOptions, RuntimeState, RuntimeStatus, RuntimeStatusStore,
};

static NEXT_TEMP_ID: AtomicU64 = AtomicU64::new(1);

fn new_temp_dir(prefix: &str) -> PathBuf {
    let id = NEXT_TEMP_ID.fetch_add(1, Ordering::SeqCst);
    let pid = std::process::id();
    let base = option_env!("CARGO_TARGET_TMPDIR")
        .map(PathBuf::from)
        .unwrap_or_else(|| PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("../../target/test-tmp"));
    let dir = base.join(format!("desk-core-{prefix}-{pid}-{id}"));
    fs::create_dir_all(&dir).expect("创建临时测试目录");
    dir
}

#[derive(Clone, Default)]
struct SharedSteamProbe {
    steam_running: Arc<AtomicBool>,
    game_running: Arc<AtomicBool>,
}

impl SharedSteamProbe {
    fn set(&self, steam: bool, game: bool) {
        self.steam_running.store(steam, Ordering::SeqCst);
        self.game_running.store(game, Ordering::SeqCst);
    }
}

impl SteamProbe for SharedSteamProbe {
    fn probe(&mut self) -> SteamProbeResult {
        let steam = self.steam_running.load(Ordering::SeqCst);
        let game = steam && self.game_running.load(Ordering::SeqCst);
        SteamProbeResult::new(steam, game)
    }
}

#[derive(Default)]
struct FakeBackend {
    state: ControllerState,
    last_error: Option<String>,
    poll_count: usize,
    releases: Vec<(ControllerReleaseReason, bool)>,
}

impl IControllerBackend for FakeBackend {
    fn poll(&mut self) -> ControllerState {
        self.poll_count += 1;
        self.state.clone()
    }

    fn release(&mut self, reason: ControllerReleaseReason, restore_lizard_mode: bool) {
        self.releases.push((reason, restore_lizard_mode));
    }

    fn last_error(&self) -> Option<&str> {
        self.last_error.as_deref()
    }
}

#[derive(Default)]
struct FakeInjector {
    pressed_keys: BTreeSet<VirtualKeyCode>,
    pressed_mouse: BTreeSet<MouseButtonKind>,
    key_events: Vec<(VirtualKeyCode, bool)>,
    release_all_count: usize,
    elevated_check_count: Arc<AtomicU64>,
    foreground_elevated: bool,
}

impl IInputInjector for FakeInjector {
    fn move_mouse(&mut self, _dx: i32, _dy: i32) {}

    fn mouse_button(&mut self, btn: MouseButtonKind, down: bool) {
        if down {
            self.pressed_mouse.insert(btn);
        } else {
            self.pressed_mouse.remove(&btn);
        }
    }

    fn mouse_wheel(&mut self, _v: i32, _h: i32) {}

    fn key(&mut self, key: VirtualKeyCode, down: bool) {
        self.key_events.push((key, down));
        if down {
            self.pressed_keys.insert(key);
        } else {
            self.pressed_keys.remove(&key);
        }
    }

    fn system_action(&mut self, _action: SystemActionType) {}

    fn release_all(&mut self) {
        self.release_all_count += 1;
        self.pressed_keys.clear();
        self.pressed_mouse.clear();
    }

    fn is_foreground_elevated(&self) -> bool {
        self.elevated_check_count.fetch_add(1, Ordering::SeqCst);
        self.foreground_elevated
    }

    fn backend_info(&self) -> Option<&dyn IInputBackendInfo> {
        Some(self)
    }
}

impl IInputBackendInfo for FakeInjector {
    fn backend_kind(&self) -> InputBackendKind {
        InputBackendKind::Win32SendInput
    }

    fn backend_name(&self) -> &str {
        "Win32 SendInput"
    }

    fn backend_description(&self) -> String {
        "Win32 SendInput 测试通道".to_string()
    }
}

#[derive(Default)]
struct MockHaptic {
    pulses: Mutex<Vec<(TrackpadSide, TrackpadHapticStrength)>>,
}

impl IHapticFeedback for MockHaptic {
    fn pulse_trackpad_tick(&self, side: TrackpadSide, strength: TrackpadHapticStrength) {
        self.pulses.lock().unwrap().push((side, strength));
    }

    fn pulse_trackpad_click(&self, _side: TrackpadSide, _strength: TrackpadHapticStrength) {}
    fn pulse_radial_selection_changed(&self, _strength: TrackpadHapticStrength) {}
}

fn pad(x: f64, y: f64) -> TouchpadState {
    TouchpadState::new(true, x, y, 1.0)
}

fn connected_buttons(buttons: ControllerButton) -> ControllerState {
    ControllerState::connected("Steam Controller", buttons, TouchpadState::UP, TouchpadState::UP)
}

fn make_engine(
    dir: &std::path::Path,
    clock: Arc<ManualClock>,
    probe: SharedSteamProbe,
    haptic: Arc<MockHaptic>,
    resume_ms: u64,
    reclaim_ms: u64,
) -> DeskMouseEngine<FakeBackend, FakeInjector, SharedSteamProbe> {
    let config_store = ConfigStore::with_clock(dir.join("config.json"), clock.clone());
    let status_store = RuntimeStatusStore::new(dir.join("runtime-status.json"));
    let watcher = SteamWatcher::with_options(
        probe,
        clock.clone(),
        SteamCoexistenceMode::OffWhileSteam,
        resume_ms,
        reclaim_ms,
    );
    let backend = FakeBackend {
        state: connected_buttons(ControllerButton::NONE),
        ..Default::default()
    };
    DeskMouseEngine::new(
        config_store,
        backend,
        FakeInjector::default(),
        watcher,
        Some(status_store),
        DeskMouseEngineOptions::default(),
        clock,
        haptic,
        Arc::new(NullRadialMenuHost),
    )
    .unwrap()
}

// ------------------------------------------------------------------
// SteamWatcher 独立测试
// ------------------------------------------------------------------

#[test]
fn steam_watcher_off_while_steam_yields_immediately_and_debounces_6s() {
    let clock = Arc::new(ManualClock::at_2026_epoch());
    let probe = SharedSteamProbe::default();
    let mut watcher = SteamWatcher::with_options(
        probe.clone(),
        clock.clone(),
        SteamCoexistenceMode::OffWhileSteam,
        6000,
        400,
    );

    assert_eq!(watcher.poll(), SteamState::NoSteam);
    assert!(!watcher.should_yield());

    probe.set(true, false);
    assert_eq!(watcher.poll(), SteamState::SteamIdle);
    assert!(watcher.should_yield());

    probe.set(false, false);
    assert_eq!(watcher.poll(), SteamState::NoSteam);
    assert!(watcher.should_yield());
    assert!(watcher.remaining_grace_ms().is_some_and(|ms| ms <= 6000));

    clock.advance_ms(5999);
    watcher.poll();
    assert!(watcher.should_yield());
    clock.advance_ms(1);
    watcher.poll();
    assert!(!watcher.should_yield());
    assert_eq!(watcher.remaining_grace_ms(), None);
}

#[test]
fn steam_watcher_off_while_steam_restart_resets_6s_timer() {
    let clock = Arc::new(ManualClock::at_2026_epoch());
    let probe = SharedSteamProbe::default();
    let mut watcher = SteamWatcher::with_options(
        probe.clone(),
        clock.clone(),
        SteamCoexistenceMode::OffWhileSteam,
        6000,
        400,
    );

    probe.set(true, false);
    watcher.poll();
    probe.set(false, false);
    watcher.poll();
    clock.advance_ms(4000);
    watcher.poll();
    assert!(watcher.should_yield());

    probe.set(true, false);
    watcher.poll();
    probe.set(false, false);
    watcher.poll();
    clock.advance_ms(5999);
    watcher.poll();
    assert!(watcher.should_yield());
    clock.advance_ms(1);
    watcher.poll();
    assert!(!watcher.should_yield());
}

#[test]
fn steam_watcher_manual_mode_ignores_steam_and_honors_manual_yield() {
    let clock = Arc::new(ManualClock::at_2026_epoch());
    let probe = SharedSteamProbe::default();
    probe.set(true, true);
    let mut watcher =
        SteamWatcher::with_options(probe, clock, SteamCoexistenceMode::Manual, 6000, 400);

    assert_eq!(watcher.poll(), SteamState::InGame);
    assert!(!watcher.should_yield());

    watcher.set_manual_yield(true);
    assert!(watcher.should_yield());
    watcher.poll();
    assert!(watcher.should_yield());

    watcher.set_manual_yield(false);
    assert!(!watcher.should_yield());
}

#[test]
fn steam_watcher_off_only_in_game_allows_steam_idle_and_yields_in_game() {
    let clock = Arc::new(ManualClock::at_2026_epoch());
    let probe = SharedSteamProbe::default();
    let mut watcher = SteamWatcher::with_options(
        probe.clone(),
        clock,
        SteamCoexistenceMode::OffOnlyInGame,
        6000,
        400,
    );

    probe.set(true, false);
    assert_eq!(watcher.poll(), SteamState::SteamIdle);
    assert!(!watcher.should_yield());

    probe.set(true, true);
    assert_eq!(watcher.poll(), SteamState::InGame);
    assert!(watcher.should_yield());
}

#[test]
fn steam_watcher_off_only_in_game_debounces_400ms_on_game_exit() {
    let clock = Arc::new(ManualClock::at_2026_epoch());
    let probe = SharedSteamProbe::default();
    let mut watcher = SteamWatcher::with_options(
        probe.clone(),
        clock.clone(),
        SteamCoexistenceMode::OffOnlyInGame,
        6000,
        400,
    );

    probe.set(true, true);
    watcher.poll();
    probe.set(true, false);
    assert_eq!(watcher.poll(), SteamState::SteamIdle);
    assert!(watcher.should_yield());
    assert!(watcher.remaining_grace_ms().is_some_and(|g| g > 0 && g <= 400));

    clock.advance_ms(399);
    watcher.poll();
    assert!(watcher.should_yield());
    clock.advance_ms(1);
    watcher.poll();
    assert!(!watcher.should_yield());
}

#[test]
fn steam_watcher_off_only_in_game_uses_6s_when_steam_exits_completely() {
    let clock = Arc::new(ManualClock::at_2026_epoch());
    let probe = SharedSteamProbe::default();
    let mut watcher = SteamWatcher::with_options(
        probe.clone(),
        clock.clone(),
        SteamCoexistenceMode::OffOnlyInGame,
        6000,
        400,
    );

    probe.set(true, true);
    watcher.poll();
    probe.set(false, false);
    assert_eq!(watcher.poll(), SteamState::NoSteam);
    clock.advance_ms(400);
    watcher.poll();
    assert!(watcher.should_yield(), "整个 Steam 退出绝不能走 400ms 短去抖");
    clock.advance_ms(5600);
    watcher.poll();
    assert!(!watcher.should_yield());
}

#[test]
fn steam_watcher_mode_switch_clears_stale_yield_immediately() {
    let clock = Arc::new(ManualClock::at_2026_epoch());
    let probe = SharedSteamProbe::default();
    probe.set(true, false);
    let mut watcher = SteamWatcher::with_options(
        probe,
        clock,
        SteamCoexistenceMode::OffWhileSteam,
        6000,
        400,
    );

    watcher.poll();
    assert!(watcher.should_yield());
    watcher.set_mode(SteamCoexistenceMode::OffOnlyInGame);
    assert!(!watcher.should_yield());
}

#[test]
fn steam_game_running_only_reads_running_app_id_ignores_apps_residue() {
    let mut read_names = Vec::new();
    let false_positive = SteamWatcher::<SharedSteamProbe>::is_steam_game_running_from(|name| {
        read_names.push(name.to_string());
        if name == "RunningAppID" {
            Some(SteamRegValue::Integer(0))
        } else {
            Some(SteamRegValue::Integer(1))
        }
    });
    assert!(!false_positive);
    assert_eq!(read_names, vec!["RunningAppID".to_string()]);
    assert!(SteamWatcher::<SharedSteamProbe>::is_steam_game_running_from(
        |_| Some(SteamRegValue::Integer(1088850))
    ));
    assert!(SteamWatcher::<SharedSteamProbe>::is_steam_game_running_from(
        |_| Some(SteamRegValue::Text("1".to_string()))
    ));
    assert!(!SteamWatcher::<SharedSteamProbe>::is_steam_game_running_from(
        |_| None
    ));
    assert!(!SteamWatcher::<SharedSteamProbe>::is_steam_game_running_from(
        |_| Some(SteamRegValue::Text("NaN".to_string()))
    ));
}

// ------------------------------------------------------------------
// RuntimeStatusStore 独立测试
// ------------------------------------------------------------------

#[test]
fn runtime_status_store_writes_all_required_camel_case_fields() {
    let dir = new_temp_dir("status-fields");
    let path = dir.join("runtime-status.json");
    let store = RuntimeStatusStore::new(&path);

    let status = RuntimeStatus {
        pid: 4321,
        updated_at_utc: "2026-03-04T05:06:07.000Z".to_string(),
        state: RuntimeState::YieldedToSteam,
        steam_state: SteamState::InGame,
        controller_name: "Steam Controller 2026".to_string(),
        foreground_elevated: true,
        config_path: dir.join("config.json").to_string_lossy().into_owned(),
        bindings_count: 12,
        input_backend: InputBackendKind::VhfVirtualHid,
        input_backend_name: "VHF 虚拟 HID（测试）".to_string(),
        virtual_hid_ready: true,
        virtual_hid_version: Some("1.3.0".to_string()),
        fallback_reason: None,
        last_message: Some("检测到 Steam 运行，已让出控制权".to_string()),
    };

    store.write(&status).unwrap();
    assert!(!dir.join("runtime-status.json.tmp").exists());

    let raw = fs::read_to_string(&path).unwrap();
    let val: serde_json::Value = serde_json::from_str(&raw).unwrap();
    let obj = val.as_object().unwrap();
    for field in [
        "pid",
        "updatedAtUtc",
        "state",
        "steamState",
        "controllerName",
        "foregroundElevated",
        "configPath",
        "bindingsCount",
        "inputBackend",
        "inputBackendName",
        "virtualHidReady",
        "virtualHidVersion",
        "fallbackReason",
        "lastMessage",
    ] {
        assert!(obj.contains_key(field), "缺少字段 {field}");
    }
    assert_eq!(obj["state"], "YieldedToSteam");
    assert_eq!(obj["steamState"], "InGame");
    assert_eq!(obj["inputBackend"], "VhfVirtualHid");
    assert_eq!(store.read().unwrap(), status);

    let _ = fs::remove_dir_all(&dir);
}

#[test]
fn runtime_status_store_handles_corrupt_missing_and_delete() {
    let dir = new_temp_dir("status-corrupt");
    let path = dir.join("runtime-status.json");
    let store = RuntimeStatusStore::new(&path);

    assert!(store.read().is_none());
    assert!(store.try_read().is_err());

    fs::write(&path, "{ 损坏截断").unwrap();
    assert!(store.read().is_none());
    assert!(store.try_read().is_err());

    store.delete().unwrap();
    assert!(!path.exists());
    store.delete().unwrap();

    let _ = fs::remove_dir_all(&dir);
}

// ------------------------------------------------------------------
// DeskMouseEngine 释放原因与端到端测试
// ------------------------------------------------------------------

#[test]
fn engine_release_reason_pause_and_suspend_restore_only_on_no_steam() {
    let dir = new_temp_dir("engine-pause-restore");
    let clock = Arc::new(ManualClock::new(utc_millis_from_ymdhms(2026, 3, 4, 5, 6, 7, 0)));
    let probe = SharedSteamProbe::default();
    let mut engine = make_engine(&dir, clock, probe, Arc::new(MockHaptic::default()), 80, 20);

    engine.start().unwrap();
    engine.tick();
    engine.pause();
    engine.tick();
    assert_eq!(engine.snapshot().state, RuntimeState::Paused);
    assert_eq!(
        engine.backend().releases.last(),
        Some(&(ControllerReleaseReason::PauseOrSuspend, true))
    );

    engine.resume();
    engine.tick();
    engine.notify_power_suspend();
    engine.tick();
    assert_eq!(
        engine.backend().releases.last(),
        Some(&(ControllerReleaseReason::PauseOrSuspend, true))
    );

    let _ = fs::remove_dir_all(&dir);
}

#[test]
fn engine_release_reason_yield_to_steam_never_restores_lizard_mode() {
    let dir = new_temp_dir("engine-yield-restore");
    let clock = Arc::new(ManualClock::new(utc_millis_from_ymdhms(2026, 3, 4, 5, 6, 7, 0)));
    let probe = SharedSteamProbe::default();
    let mut engine = make_engine(&dir, clock, probe.clone(), Arc::new(MockHaptic::default()), 80, 20);

    engine.start().unwrap();
    engine.tick();
    probe.set(true, false);
    engine.tick();
    assert_eq!(engine.snapshot().state, RuntimeState::YieldedToSteam);
    assert_eq!(
        engine.backend().releases.last(),
        Some(&(ControllerReleaseReason::YieldToSteam, false))
    );

    let _ = fs::remove_dir_all(&dir);
}

#[test]
fn engine_release_reason_disconnect_never_restores_lizard_mode() {
    let dir = new_temp_dir("engine-disc-restore");
    let clock = Arc::new(ManualClock::new(utc_millis_from_ymdhms(2026, 3, 4, 5, 6, 7, 0)));
    let probe = SharedSteamProbe::default();
    let mut engine = make_engine(&dir, clock, probe, Arc::new(MockHaptic::default()), 80, 20);

    engine.start().unwrap();
    engine.tick();
    engine.backend_mut().state = ControllerState::disconnected();
    engine.tick();
    assert_eq!(engine.snapshot().state, RuntimeState::NoController);
    assert_eq!(
        engine.backend().releases.last(),
        Some(&(ControllerReleaseReason::DisconnectOrError, false))
    );

    let _ = fs::remove_dir_all(&dir);
}

#[test]
fn engine_release_reason_process_exit_respects_steam_state() {
    let dir = new_temp_dir("engine-exit-restore");
    let clock = Arc::new(ManualClock::new(utc_millis_from_ymdhms(2026, 3, 4, 5, 6, 7, 0)));
    let probe = SharedSteamProbe::default();
    let mut engine = make_engine(&dir, clock, probe.clone(), Arc::new(MockHaptic::default()), 80, 20);

    engine.start().unwrap();
    engine.tick();
    engine.stop();
    assert_eq!(
        engine.backend().releases.last(),
        Some(&(ControllerReleaseReason::ProcessExit, true))
    );

    engine.start().unwrap();
    engine.tick();
    probe.set(true, true);
    engine.tick();
    engine.stop();
    assert_eq!(
        engine.backend().releases.last(),
        Some(&(ControllerReleaseReason::ProcessExit, false))
    );

    let _ = fs::remove_dir_all(&dir);
}

#[test]
fn engine_hot_reload_releases_old_keys_and_updates_bindings_count() {
    let dir = new_temp_dir("engine-reload");
    let clock = Arc::new(ManualClock::new(utc_millis_from_ymdhms(2026, 3, 4, 5, 6, 7, 0)));
    let probe = SharedSteamProbe::default();
    let mut engine = make_engine(&dir, clock, probe, Arc::new(MockHaptic::default()), 250, 20);

    engine.start().unwrap();
    engine.backend_mut().state = connected_buttons(ControllerButton::RIGHT_SHOULDER);
    engine.tick();
    assert!(engine.injector().pressed_mouse.contains(&MouseButtonKind::Left));

    let mut changed = DefaultConfig::create();
    changed.mouse_sensitivity = 2222.0;
    changed.bindings.remove("North");
    changed
        .bindings
        .insert("RightShoulder".to_string(), ActionBinding::key(VirtualKeyCode::F13));
    engine.config_store().save(&changed).unwrap();
    engine.reload_config();
    engine.tick();

    assert_eq!(engine.current_config().mouse_sensitivity, 2222.0);
    assert_eq!(engine.snapshot().bindings_count, 11);
    assert!(!engine.injector().pressed_mouse.contains(&MouseButtonKind::Left));
    assert!(engine.injector().pressed_keys.contains(&VirtualKeyCode::F13));

    let _ = fs::remove_dir_all(&dir);
}

#[test]
fn engine_lifecycle_haptics_yield_reclaim_and_status_callback() {
    let dir = new_temp_dir("engine-lifecycle");
    let clock = Arc::new(ManualClock::new(utc_millis_from_ymdhms(2026, 3, 4, 5, 6, 7, 0)));
    let probe = SharedSteamProbe::default();
    let haptic = Arc::new(MockHaptic::default());
    let mut engine = make_engine(&dir, clock.clone(), probe.clone(), haptic.clone(), 250, 20);

    let callback_states = Arc::new(Mutex::new(Vec::<RuntimeState>::new()));
    let cb_clone = callback_states.clone();
    engine.set_status_changed_callback(move |s: &RuntimeStatus| {
        cb_clone.lock().unwrap().push(s.state);
    });

    engine.start().unwrap();
    engine.backend_mut().state = ControllerState::connected(
        "Steam Controller",
        ControllerButton::NONE,
        TouchpadState::UP,
        pad(0.5, 0.5),
    );
    engine.tick();
    engine.backend_mut().state = ControllerState::connected(
        "Steam Controller",
        ControllerButton::NONE,
        TouchpadState::UP,
        pad(0.6, 0.5),
    );
    engine.tick();
    assert_eq!(haptic.pulses.lock().unwrap().len(), 1);

    // 礼让期间暂停轮询手柄
    engine.backend_mut().state = connected_buttons(ControllerButton::WEST);
    engine.tick();
    assert!(engine.injector().pressed_keys.contains(&DefaultConfig::default_west_key()));

    let polls = engine.backend().poll_count;
    probe.set(true, false);
    engine.tick();
    assert_eq!(engine.snapshot().state, RuntimeState::YieldedToSteam);
    assert!(engine.injector().pressed_keys.is_empty());
    engine.tick();
    assert_eq!(engine.backend().poll_count, polls);

    // 满 250ms 去抖后恢复 Active
    probe.set(false, false);
    engine.tick();
    clock.advance_ms(250);
    engine.tick();
    assert_eq!(engine.snapshot().state, RuntimeState::Active);
    assert!(engine.injector().pressed_keys.contains(&DefaultConfig::default_west_key()));

    engine.stop();
    assert!(!engine.is_running());
    assert!(engine.status_store().unwrap().read().is_none());
    let states = callback_states.lock().unwrap();
    assert!(states.contains(&RuntimeState::Active));
    assert!(states.contains(&RuntimeState::YieldedToSteam));

    let _ = fs::remove_dir_all(&dir);
}
