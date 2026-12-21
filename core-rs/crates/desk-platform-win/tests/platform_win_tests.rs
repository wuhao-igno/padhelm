//! `desk-platform-win` 离线集成测试（临时目录隔离 + Mock 注入，不修改真实系统）。

use std::cell::RefCell;
use std::collections::VecDeque;
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use desk_core::config::TrackpadHapticStrength;
use desk_core::input::vhf::VhfHidTransport;
use desk_core::input::{
    ControllerButton, ControllerReleaseReason, ControllerState, IControllerBackend,
    IHapticFeedback, TouchpadState, TrackpadSide, VirtualKeyCode,
};
use desk_platform_win::autostart::{xml_escape, ScheduledTaskAutoStart, SchtasksOutput, SchtasksRunner};
use desk_platform_win::hid_triton::{TritonHidHandle, TritonHidHapticFeedback, TritonHidOpener};
use desk_platform_win::paths::{
    default_config_path, default_status_path, normalize_absolute_path, status_path_for_config,
};
use desk_platform_win::process::is_pid_alive;
use desk_platform_win::sdl3::{probe_controllers_with_backend, Sdl3ControllerBackend};
use desk_platform_win::timer::HighResolutionTimerGuard;
use desk_platform_win::vhf_client::WinVhfHidClient;
use desk_platform_win::win32_injector::{Win32InputInjector, WHEEL_DELTA};

static TEST_DIR_SEQ: AtomicU64 = AtomicU64::new(1);

struct TempDirGuard {
    path: PathBuf,
}

impl TempDirGuard {
    fn new(prefix: &str) -> Self {
        let seq = TEST_DIR_SEQ.fetch_add(1, Ordering::Relaxed);
        let base = option_env!("CARGO_TARGET_TMPDIR")
            .map(PathBuf::from)
            .unwrap_or_else(|| {
                PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("../../target/test-tmp")
            });
        let dir = base.join(format!(
            "deskmouse-pw-test-{prefix}-{}-{seq}",
            std::process::id()
        ));
        fs::create_dir_all(&dir).expect("创建临时测试目录失败");
        Self { path: dir }
    }

    fn path(&self) -> &Path {
        &self.path
    }
}

impl Drop for TempDirGuard {
    fn drop(&mut self) {
        let _ = fs::remove_dir_all(&self.path);
    }
}

// ---------------------------------------------------------------------------
// 1. Task Scheduler XML 生成、转义与 Mock schtasks 测试
// ---------------------------------------------------------------------------

struct MockSchtasksRunner {
    calls: RefCell<Vec<Vec<String>>>,
    captured_xml_utf8: RefCell<Option<String>>,
    responses: RefCell<VecDeque<Result<SchtasksOutput, String>>>,
}

impl MockSchtasksRunner {
    fn new(responses: Vec<Result<SchtasksOutput, String>>) -> Self {
        Self {
            calls: RefCell::new(Vec::new()),
            captured_xml_utf8: RefCell::new(None),
            responses: RefCell::new(VecDeque::from(responses)),
        }
    }
}

impl SchtasksRunner for MockSchtasksRunner {
    fn run(&self, args: &[&str]) -> Result<SchtasksOutput, String> {
        let owned: Vec<String> = args.iter().map(|s| (*s).to_string()).collect();
        if let Some(pos) = owned.iter().position(|a| a == "/XML") {
            if let Some(xml_path) = owned.get(pos + 1) {
                let bytes = fs::read(xml_path).expect("enable 期间临时 XML 文件必须存在");
                assert!(
                    bytes.len() >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE,
                    "临时 XML 必须带 UTF-16 LE BOM"
                );
                let units: Vec<u16> = bytes[2..]
                    .chunks_exact(2)
                    .map(|p| u16::from_le_bytes([p[0], p[1]]))
                    .collect();
                let decoded = String::from_utf16(&units).expect("UTF-16 解码失败");
                *self.captured_xml_utf8.borrow_mut() = Some(decoded);
            }
        }
        self.calls.borrow_mut().push(owned);
        self.responses
            .borrow_mut()
            .pop_front()
            .unwrap_or_else(|| {
                Ok(SchtasksOutput {
                    exit_code: 0,
                    stdout: String::new(),
                    stderr: String::new(),
                })
            })
    }
}

#[test]
fn autostart_xml_escapes_special_chars_and_includes_required_elements() {
    let task = ScheduledTaskAutoStart::with_options(
        r"C:\Program Files\A&B <Desk>\desk-daemon.exe",
        ScheduledTaskAutoStart::DEFAULT_TASK_NAME,
        r#"--minimized --tag="a&b""#,
        MockSchtasksRunner::new(vec![]),
    )
    .expect("构造 ScheduledTaskAutoStart 失败");

    let xml = task.build_task_xml();
    assert!(xml.starts_with("<?xml version=\"1.0\" encoding=\"UTF-16\"?>"));
    assert!(xml.contains("<GroupId>S-1-5-32-544</GroupId>"));
    assert!(xml.contains("<RunLevel>HighestAvailable</RunLevel>"));
    assert!(xml.contains("<LogonTrigger>"));
    assert!(xml.contains("<Delay>PT3S</Delay>"));
    assert!(xml.contains("<Command>C:\\Program Files\\A&amp;B &lt;Desk&gt;\\desk-daemon.exe</Command>"));
    assert!(xml.contains("<Arguments>--minimized --tag=&quot;a&amp;b&quot;</Arguments>"));
    assert!(xml.contains("<WorkingDirectory>C:\\Program Files\\A&amp;B &lt;Desk&gt;</WorkingDirectory>"));
    assert_eq!(xml_escape("a&b<c>'d\"e>"), "a&amp;b&lt;c&gt;&apos;d&quot;e&gt;");
}

#[test]
fn autostart_rejects_empty_exe_or_task_name() {
    assert!(ScheduledTaskAutoStart::new("   ").is_err());
    assert!(ScheduledTaskAutoStart::with_options(
        r"C:\desk-daemon.exe",
        "   ",
        "--minimized",
        MockSchtasksRunner::new(vec![])
    )
    .is_err());
}

#[test]
fn autostart_enable_disable_and_status_work_with_mock_runner_and_clean_temp_xml() {
    let runner = MockSchtasksRunner::new(vec![
        // is_enabled -> false
        Ok(SchtasksOutput {
            exit_code: 1,
            stdout: String::new(),
            stderr: "not found".to_string(),
        }),
        // enable -> 0
        Ok(SchtasksOutput {
            exit_code: 0,
            stdout: "SUCCESS".to_string(),
            stderr: String::new(),
        }),
        // disable: first /Query -> 0 (exists)
        Ok(SchtasksOutput {
            exit_code: 0,
            stdout: String::new(),
            stderr: String::new(),
        }),
        // disable: /Delete -> 0
        Ok(SchtasksOutput {
            exit_code: 0,
            stdout: "SUCCESS".to_string(),
            stderr: String::new(),
        }),
    ]);

    let temp = TempDirGuard::new("autostart-xml");
    let task = ScheduledTaskAutoStart::with_options(
        r"C:\DeskMouse\desk-daemon.exe",
        ScheduledTaskAutoStart::DEFAULT_TASK_NAME,
        ScheduledTaskAutoStart::DEFAULT_ARGUMENTS,
        runner,
    )
    .unwrap()
    .with_temp_dir(temp.path());

    assert!(!task.is_enabled().unwrap());
    task.enable().unwrap();
    task.disable().unwrap();

    let calls = task.runner().calls.borrow();
    assert_eq!(calls.len(), 4);
    assert_eq!(calls[0], vec!["/Query", "/TN", r"\SteamControllerDesk\AutoStart"]);
    assert_eq!(calls[1][0], "/Create");
    assert_eq!(calls[1][2], r"\SteamControllerDesk\AutoStart");
    assert_eq!(calls[1][3], "/XML");
    // 验证临时 XML 文件在 enable 返回后已被清理
    assert!(!Path::new(&calls[1][4]).exists());
    assert_eq!(calls[1][5], "/F");
    assert_eq!(calls[3], vec!["/Delete", "/TN", r"\SteamControllerDesk\AutoStart", "/F"]);

    let captured = task.runner().captured_xml_utf8.borrow();
    let xml = captured.as_ref().expect("应当读取到临时 XML 内容");
    assert!(xml.contains("--minimized"));
    assert!(xml.contains("HighestAvailable"));
}

// ---------------------------------------------------------------------------
// 2. 路径解析、进程存活、定时器与无硬件降级测试
// ---------------------------------------------------------------------------

#[test]
fn paths_resolve_defaults_and_config_sibling_status_path() {
    let cfg_default = default_config_path();
    let st_default = default_status_path();
    assert!(cfg_default.ends_with(r"SteamControllerDesk\config.json"));
    assert!(st_default.ends_with(r"SteamControllerDesk\runtime-status.json"));

    let custom_cfg = Path::new(r"C:\Temp\Isolate\my-config.json");
    let sibling_st = status_path_for_config(custom_cfg);
    assert_eq!(sibling_st, PathBuf::from(r"C:\Temp\Isolate\runtime-status.json"));

    let norm = normalize_absolute_path(Path::new(r"C:\Foo\Bar\..\Baz\.\file.json"));
    assert_eq!(norm, PathBuf::from(r"C:\Foo\Baz\file.json"));
}

#[test]
fn process_liveness_checks_zero_self_and_dead_pid() {
    assert!(!is_pid_alive(0));
    assert!(is_pid_alive(std::process::id()));
    assert!(!is_pid_alive(0x7FFF_FFFC));
}

#[test]
fn vhf_client_and_timer_and_win32_injector_degrade_cleanly_without_hardware() {
    let mut vhf = WinVhfHidClient::new();
    assert!(!vhf.is_connected());
    assert!(vhf.driver_version().is_none());
    assert!(!vhf.submit_keyboard_report(&[0u8; 2]));
    assert!(vhf.last_error().is_some());
    assert!(!vhf.submit_mouse_report(&[0u8; 2]));
    assert!(vhf.last_error().is_some());

    let guard = HighResolutionTimerGuard::begin_1ms();
    if let Some(g) = guard {
        assert_eq!(g.period_ms(), 1);
    }

    assert!(Win32InputInjector::uses_scan_code_injection(VirtualKeyCode::Return));
    assert!(Win32InputInjector::uses_scan_code_injection(VirtualKeyCode::RightControl));
    assert!(!Win32InputInjector::uses_scan_code_injection(VirtualKeyCode::VolumeUp));
    let payload = Win32InputInjector::create_keyboard_input_payload(VirtualKeyCode::RightControl, true);
    assert_eq!(payload.virtual_key, 0);
    assert_ne!(payload.flags & 0x0001, 0); // KEYEVENTF_EXTENDEDKEY
    assert_ne!(payload.flags & 0x0008, 0); // KEYEVENTF_SCANCODE
    assert_eq!(WHEEL_DELTA, 120);
}

struct MockProbeBackend {
    polls: usize,
    released_reason: Option<ControllerReleaseReason>,
    released_restore: Option<bool>,
}

impl IControllerBackend for MockProbeBackend {
    fn poll(&mut self) -> ControllerState {
        self.polls += 1;
        let mut state = ControllerState::connected(
            "Steam Controller (Mock)",
            ControllerButton::RIGHT_SHOULDER | ControllerButton::LEFT_TRACKPAD_CLICK,
            TouchpadState::new(true, 0.25, 0.75, 0.85),
            TouchpadState::new(true, 0.50, 0.50, 0.42),
        );
        state.raw_sdl_button_mask = (1 << 10) | (1 << 20);
        state
    }

    fn release(&mut self, reason: ControllerReleaseReason, restore_lizard_mode: bool) {
        self.released_reason = Some(reason);
        self.released_restore = Some(restore_lizard_mode);
    }

    fn last_error(&self) -> Option<&str> {
        None
    }
}

#[test]
fn sdl3_missing_dll_degrades_gracefully_and_probe_collects_and_releases() {
    let mut missing_sdl = Sdl3ControllerBackend::new(Some(PathBuf::from(
        r"C:\__NonExistent_SDL3_Dir__\SDL3.dll",
    )));
    let state = missing_sdl.poll();
    assert!(!state.connected);
    assert!(!missing_sdl.is_open());
    assert!(missing_sdl.last_error().is_some());

    let mut mock = MockProbeBackend {
        polls: 0,
        released_reason: None,
        released_restore: None,
    };
    let result = probe_controllers_with_backend(&mut mock, 0.02);
    assert!(result.connected);
    assert!(result.poll_count >= 1);
    assert_eq!(result.device_name, "Steam Controller (Mock)");
    assert!(result.buttons.contains(&"RightShoulder".to_string()));
    assert!(result.buttons.contains(&"LeftTrackpadClick".to_string()));
    assert_eq!(result.raw_sdl_buttons, vec![10, 20]);
    assert!((result.left_touchpad_max_pressure - 0.85).abs() < 1e-6);
    assert_eq!(mock.released_reason, Some(ControllerReleaseReason::YieldToSteam));
    assert_eq!(mock.released_restore, Some(false));

    // NaN 秒数也必须安全钳制，不能 panic
    let mut mock_nan = MockProbeBackend {
        polls: 0,
        released_reason: None,
        released_restore: None,
    };
    let res_nan = probe_controllers_with_backend(&mut mock_nan, f64::NAN);
    assert!(res_nan.poll_count >= 1);
}

struct MockHidHandle {
    reports: Arc<Mutex<Vec<Vec<u8>>>>,
}

impl TritonHidHandle for MockHidHandle {
    fn write_output(&mut self, report: &[u8]) -> bool {
        self.reports.lock().unwrap().push(report.to_vec());
        true
    }
}

struct MockHidOpener {
    reports: Arc<Mutex<Vec<Vec<u8>>>>,
}

impl TritonHidOpener for MockHidOpener {
    fn open_path(&self, _path: &str) -> Option<Box<dyn TritonHidHandle>> {
        Some(Box::new(MockHidHandle {
            reports: self.reports.clone(),
        }))
    }
}

#[test]
fn triton_haptic_worker_sends_0x82_frames_and_detaches_cleanly() {
    let reports = Arc::new(Mutex::new(Vec::<Vec<u8>>::new()));
    let feedback = TritonHidHapticFeedback::new();
    feedback.attach_with_opener(
        Some(r"\\?\hid#mock_triton"),
        Arc::new(MockHidOpener {
            reports: reports.clone(),
        }),
    );

    feedback.pulse_trackpad_click(TrackpadSide::Right, TrackpadHapticStrength::High);

    let deadline = Instant::now() + Duration::from_secs(2);
    while feedback.write_count() == 0 && Instant::now() < deadline {
        std::thread::sleep(Duration::from_millis(10));
    }

    assert!(feedback.write_count() >= 1);
    let sent = reports.lock().unwrap();
    assert!(!sent.is_empty());
    assert_eq!(sent[0][0], 0x82);

    feedback.detach();
    assert!(!feedback.is_open());
}

struct FlakyOpener {
    attempts: AtomicU64,
    unavailable: u64,
    fail_first_write: bool,
    reports: Arc<Mutex<Vec<Vec<u8>>>>,
}

struct BrokenHandle;

impl TritonHidHandle for BrokenHandle {
    fn write_output(&mut self, _: &[u8]) -> bool {
        false
    }
}

impl TritonHidOpener for FlakyOpener {
    fn open_path(&self, _: &str) -> Option<Box<dyn TritonHidHandle>> {
        let attempt = self.attempts.fetch_add(1, Ordering::Relaxed);
        if attempt < self.unavailable {
            return None;
        }
        if self.fail_first_write && attempt == self.unavailable {
            return Some(Box::new(BrokenHandle));
        }
        Some(Box::new(MockHidHandle {
            reports: self.reports.clone(),
        }))
    }
}

fn wait_for_hid(condition: impl Fn() -> bool) {
    let deadline = Instant::now() + Duration::from_secs(3);
    while !condition() {
        assert!(Instant::now() < deadline, "等待触觉线程超时");
        std::thread::sleep(Duration::from_millis(5));
    }
}

#[test]
fn triton_haptic_recovers_without_reattach_or_replaying_old_pulses() {
    for (unavailable, fail_first_write) in [(2, false), (0, true)] {
        let opener = Arc::new(FlakyOpener {
            attempts: AtomicU64::new(0),
            unavailable,
            fail_first_write,
            reports: Arc::default(),
        });
        let feedback = TritonHidHapticFeedback::new();
        feedback.attach_with_opener(Some("mock"), opener.clone());
        feedback.pulse_trackpad_click(TrackpadSide::Left, TrackpadHapticStrength::High);
        let failures = u64::from(fail_first_write);
        wait_for_hid(|| {
            opener.attempts.load(Ordering::Relaxed) > unavailable + failures && feedback.is_open()
        });
        feedback.pulse_radial_selection_changed(TrackpadHapticStrength::Medium);
        wait_for_hid(|| feedback.write_count() > 0);
        feedback.detach();
        assert_eq!(feedback.write_failure_count(), failures);
        assert_eq!(opener.reports.lock().unwrap().len(), 1);
    }
}

#[test]
fn triton_haptic_backoff_ignores_pulses_and_stops_on_detach() {
    let opener = Arc::new(FlakyOpener {
        attempts: AtomicU64::new(0),
        unavailable: u64::MAX,
        fail_first_write: false,
        reports: Arc::default(),
    });
    let feedback = TritonHidHapticFeedback::new();
    feedback.attach_with_opener(Some("mock"), opener.clone());
    wait_for_hid(|| opener.attempts.load(Ordering::Relaxed) > 0);
    for _ in 0..500 {
        feedback.pulse_trackpad_tick(TrackpadSide::Right, TrackpadHapticStrength::Medium);
    }
    std::thread::sleep(Duration::from_millis(160));
    feedback.detach();
    let attempts = opener.attempts.load(Ordering::Relaxed);
    assert!((1..=3).contains(&attempts));
    std::thread::sleep(Duration::from_millis(350));
    assert_eq!(opener.attempts.load(Ordering::Relaxed), attempts);
    assert!(!feedback.is_open());
}

#[test]
fn triton_haptic_same_path_reattach_replaces_an_in_flight_open() {
    struct DelayedOpener {
        entered: std::sync::mpsc::Sender<()>,
        release: Mutex<std::sync::mpsc::Receiver<()>>,
        reports: Arc<Mutex<Vec<Vec<u8>>>>,
    }

    impl TritonHidOpener for DelayedOpener {
        fn open_path(&self, _: &str) -> Option<Box<dyn TritonHidHandle>> {
            self.entered.send(()).unwrap();
            self.release.lock().unwrap().recv_timeout(Duration::from_secs(3)).ok()?;
            Some(Box::new(MockHidHandle {
                reports: self.reports.clone(),
            }))
        }
    }

    let feedback = TritonHidHapticFeedback::new();
    let (entered, started) = std::sync::mpsc::channel();
    let (release, resume) = std::sync::mpsc::channel();
    let old = Arc::new(Mutex::new(Vec::new()));
    let new = Arc::new(Mutex::new(Vec::new()));
    feedback.attach_with_opener(
        Some("mock"),
        Arc::new(DelayedOpener {
            entered,
            release: Mutex::new(resume),
            reports: old.clone(),
        }),
    );
    started.recv_timeout(Duration::from_secs(3)).unwrap();
    feedback.pulse_trackpad_tick(TrackpadSide::Left, TrackpadHapticStrength::Medium);
    feedback.attach_with_opener(Some("mock"), Arc::new(MockHidOpener { reports: new.clone() }));
    feedback.pulse_trackpad_click(TrackpadSide::Right, TrackpadHapticStrength::High);
    release.send(()).unwrap();
    wait_for_hid(|| feedback.write_count() == 1);
    feedback.detach();
    assert!(old.lock().unwrap().is_empty());
    assert_eq!(new.lock().unwrap().len(), 1);
}
