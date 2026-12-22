//! `desk-daemon` 离线集成测试（CLI 全子命令 JSON 契约、退出码、`--status` 覆盖、`--control-stdin` NDJSON 协议、文件热重载监控）。

use std::cell::RefCell;
use std::fs;
use std::io::{self, Cursor, Read};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::Arc;
use std::time::{Duration, Instant};

use desk_core::coexistence::{SteamProbeResult, SteamState};
use desk_core::config::{ActionBinding, ConfigStore, RadialMenuItem};
use desk_core::input::vhf::VhfVersionInfo;
use desk_core::input::{IRadialMenuHost, InputBackendKind, TouchpadState, VirtualKeyCode};
use desk_core::runtime::{RuntimeState, RuntimeStatus, RuntimeStatusStore};
use desk_daemon::cli::{CliEnv, CliRunner, TOOL_NAME, TOOL_VERSION};
use desk_daemon::config_sync_adapter::adapt_config;
use desk_daemon::control::{
    parse_control_command_line, serialize_control_event, spawn_control_reader, ControlChannelMsg,
    ControlCommand, ControlEvent, LogLevel, NdjsonEventSink, NdjsonRadialMenuHost,
    RadialEventAction,
};
use desk_daemon::daemon::{ConfigFileWatcher, DaemonOptions};
use desk_daemon::platform::{
    build_autostart_xml, ControllerProbeResult, VhfInterfaceProbeResult, AUTOSTART_TASK_NAME,
};
use desk_steamsync::SteamRegistryHint;
use serde_json::Value;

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
            "deskmouse-daemon-test-{prefix}-{}-{seq}",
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

struct MockCliEnv {
    steam_probe: SteamProbeResult,
    steam_hint: SteamRegistryHint,
    vhf_probe: VhfInterfaceProbeResult,
    alive_pids: Vec<u32>,
    autostart_enabled: RefCell<bool>,
    is_admin: bool,
    default_exe: PathBuf,
    probe_result: ControllerProbeResult,
}

impl Default for MockCliEnv {
    fn default() -> Self {
        Self {
            steam_probe: SteamProbeResult::NONE,
            steam_hint: SteamRegistryHint::default(),
            vhf_probe: VhfInterfaceProbeResult {
                interface_present: false,
                device_path: None,
                can_open_control: false,
                access_denied: false,
                version: None,
                error_message: Some("未检测到 VHF 驱动（测试环境）".to_string()),
            },
            alive_pids: Vec::new(),
            autostart_enabled: RefCell::new(false),
            is_admin: false,
            default_exe: PathBuf::from(r"C:\DeskMouse\desk-daemon.exe"),
            probe_result: ControllerProbeResult {
                seconds: 0.02,
                poll_count: 1,
                connected: true,
                device_name: "Steam Controller (Mock)".to_string(),
                buttons: vec!["RightShoulder".to_string()],
                raw_sdl_buttons: vec![10],
                left_touchpad: TouchpadState::UP,
                right_touchpad: TouchpadState::new(true, 0.5, 0.5, 0.9),
                left_touchpad_max_pressure: 0.0,
                right_touchpad_max_pressure: 0.9,
                last_error: None,
            },
        }
    }
}

impl CliEnv for MockCliEnv {
    fn probe_steam(&self) -> Result<SteamProbeResult, String> {
        Ok(self.steam_probe)
    }

    fn read_steam_registry_hint(&self) -> SteamRegistryHint {
        self.steam_hint.clone()
    }

    fn probe_virtual_hid(&self) -> Result<VhfInterfaceProbeResult, String> {
        Ok(self.vhf_probe.clone())
    }

    fn is_pid_alive(&self, pid: u32) -> bool {
        self.alive_pids.contains(&pid)
    }

    fn is_autostart_enabled(&self, _exe_path: &Path) -> Result<bool, String> {
        Ok(*self.autostart_enabled.borrow())
    }

    fn build_autostart_xml(&self, exe_path: &Path) -> Result<String, String> {
        build_autostart_xml(exe_path)
    }

    fn enable_autostart(&self, _exe_path: &Path) -> Result<(), String> {
        *self.autostart_enabled.borrow_mut() = true;
        Ok(())
    }

    fn disable_autostart(&self, _exe_path: &Path) -> Result<(), String> {
        *self.autostart_enabled.borrow_mut() = false;
        Ok(())
    }

    fn is_administrator(&self) -> bool {
        self.is_admin
    }

    fn default_exe_path(&self) -> Result<PathBuf, String> {
        Ok(self.default_exe.clone())
    }

    fn probe_controllers(&self, _seconds: f64) -> ControllerProbeResult {
        self.probe_result.clone()
    }

    fn run_daemon(&self, _options: DaemonOptions) -> Result<(), String> {
        Ok(())
    }
}

fn run_cli(env: &MockCliEnv, args: &[&str]) -> (i32, String, String) {
    let owned: Vec<String> = args.iter().map(|s| (*s).to_string()).collect();
    let mut out = Vec::new();
    let mut err = Vec::new();
    let code = {
        let mut runner = CliRunner::new(&mut out, &mut err, env);
        runner.run(&owned)
    };
    (
        code,
        String::from_utf8_lossy(&out).into_owned(),
        String::from_utf8_lossy(&err).into_owned(),
    )
}

fn parse_json(text: &str) -> Value {
    serde_json::from_str(text).unwrap_or_else(|e| panic!("JSON 解析失败 ({e})，原文：\n{text}"))
}

// ---------------------------------------------------------------------------
// 1. schema / help / version 测试
// ---------------------------------------------------------------------------

#[test]
fn cli_schema_reports_desk_daemon_v2_and_control_protocol() {
    let env = MockCliEnv::default();
    let (code, stdout, stderr) = run_cli(&env, &["schema", "--json"]);
    assert_eq!(code, 0, "stderr: {stderr}");
    assert!(stderr.is_empty());

    let v = parse_json(&stdout);
    assert_eq!(v["tool"], TOOL_NAME);
    assert_eq!(v["version"], TOOL_VERSION);
    assert_eq!(v["tool"], "desk-daemon");
    assert_eq!(v["version"], "2.4.3");
    assert!(v["configFieldNames"].as_array().unwrap().len() >= 10);
    assert!(v["commands"]
        .as_array()
        .unwrap()
        .iter()
        .any(|c| c["name"] == "daemon"));
    assert_eq!(v["controlProtocol"]["flag"], "--control-stdin");

    let (v_code, v_out, _) = run_cli(&env, &["--version"]);
    assert_eq!(v_code, 0);
    assert!(v_out.contains("desk-daemon 2.4.3"));

    let (h_code, h_out, _) = run_cli(&env, &["--help"]);
    assert_eq!(h_code, 0);
    assert!(h_out.contains("desk-daemon"));
}

// ---------------------------------------------------------------------------
// 2. config path|get|set|bind|reset 隔离测试
// ---------------------------------------------------------------------------

#[test]
fn radial_and_mic_cli_roundtrip_preserves_sparse_slots_and_rejects_invalid_changes() {
    let env = MockCliEnv::default();
    let tmp = TempDirGuard::new("radial");
    let path = tmp.path().join("config.json");
    let run = |args: &[&str]| {
        let mut all = vec!["--config", path.to_str().unwrap(), "--json"];
        all.extend_from_slice(args);
        run_cli(&env, &all)
    };
    for args in [
        vec!["radial", "on"],
        vec!["radial", "set", "2", "screenshot"],
        vec!["radial", "set", "6", "copy"],
        vec!["radial", "set", "7", "Key: F5", "刷新"],
        vec!["mic", "select", "usb", "无线 2"],
        vec!["radial", "set", "6", "none"],
        vec!["radial", "off"],
    ] {
        let (code, _, err) = run(&args);
        assert_eq!(code, 0, "{err}");
    }
    let before = std::fs::read(&path).unwrap();
    for args in [vec!["radial", "set", "8", "mic"], vec!["mic", "select", "x", "x"],
                 vec!["radial", "set", "1", "unknown"]] {
        assert_ne!(run(&args).0, 0);
        assert_eq!(std::fs::read(&path).unwrap(), before);
    }
    let value = parse_json(&run(&["config", "get"]).1);
    let rt = &value["rightTriggerHold"];
    assert_eq!(rt["enabled"], false);
    let menu = &rt["radialMenu"];
    assert_eq!(menu["microphoneIds"], serde_json::json!(["usb", "无线 2"]));
    assert_eq!(menu["items"][0]["action"], "SystemAction: CycleMicrophone");
    assert_eq!(menu["items"][2]["label"], "截图");
    assert_eq!(menu["items"][2]["action"], if cfg!(target_os = "macos") {
        "KeyCombo: LeftControl+LeftWindows+A"
    } else {
        "KeyCombo: LeftControl+LeftAlt+A"
    });
    assert_eq!(menu["items"][6]["action"], "None");
    assert_eq!(menu["items"][7]["label"], "刷新");
}

#[test]
fn cli_config_full_lifecycle_set_all_fields_bind_and_reset() {
    let temp = TempDirGuard::new("cli-config");
    let cfg_path = temp.path().join("config.json");
    let cfg_str = cfg_path.to_string_lossy().into_owned();
    let env = MockCliEnv::default();

    let (code, out, _) = run_cli(&env, &["config", "path", "--config", &cfg_str, "--json"]);
    assert_eq!(code, 0);
    let v = parse_json(&out);
    assert_eq!(v["ok"], true);
    assert_eq!(v["configPath"], cfg_str);

    // 首次 config get 自动写出默认配置
    let (code, out, _) = run_cli(&env, &["config", "get", "--config", &cfg_str, "--json"]);
    assert_eq!(code, 0);
    let cfg = parse_json(&out);
    assert_eq!(cfg["schemaVersion"], 3);
    assert_eq!(cfg["leftTriggerHold"]["enabled"], true);

    // 测试全部 10 个 config set 字段
    let cases: &[(&str, &str, Value)] = &[
        ("mouseSensitivity", "1500", serde_json::json!(1500.0)),
        ("mouseDeadzone", "0.002", serde_json::json!(0.002)),
        ("scrollSensitivity", "40", serde_json::json!(40.0)),
        ("invertVerticalScroll", "true", serde_json::json!(true)),
        ("invertHorizontalScroll", "true", serde_json::json!(true)),
        ("trackpadHapticsEnabled", "false", serde_json::json!(false)),
        ("trackpadHapticsStrength", "High", serde_json::json!("High")),
        ("steamCoexistenceMode", "OffOnlyInGame", serde_json::json!("OffOnlyInGame")),
        ("autoStart", "true", serde_json::json!(true)),
        ("leftTriggerHold.enabled", "false", serde_json::json!(false)),
    ];

    for (key, raw_val, expected_json) in cases {
        let (code, out, err) = run_cli(
            &env,
            &["config", "set", key, raw_val, "--config", &cfg_str, "--json"],
        );
        assert_eq!(code, 0, "设置 {key}={raw_val} 失败：{err}");
        let res = parse_json(&out);
        assert_eq!(res["ok"], true);
        assert_eq!(res["key"], *key);
        assert_eq!(res["value"], *expected_json);
        assert_eq!(res["hotReload"], true);
    }

    // 非法值必须返回退出码 2 且 stdout 输出 ok=false JSON
    let (code, out, err) = run_cli(
        &env,
        &[
            "config",
            "set",
            "mouseSensitivity",
            "-5",
            "--config",
            &cfg_str,
            "--json",
        ],
    );
    assert_eq!(code, 2);
    assert!(!err.is_empty());
    let err_json = parse_json(&out);
    assert_eq!(err_json["ok"], false);
    assert_eq!(err_json["errorCode"], "config_validation_failed");

    // config bind base + leftTrigger/lt 别名
    let (code, out, _) = run_cli(
        &env,
        &[
            "config",
            "bind",
            "X",
            "Key: rctrl",
            "--config",
            &cfg_str,
            "--json",
        ],
    );
    assert_eq!(code, 0);
    let b1 = parse_json(&out);
    assert_eq!(b1["button"], "West");
    assert_eq!(b1["action"], "Key: RightControl");

    let (code, out, _) = run_cli(
        &env,
        &[
            "config",
            "bind",
            "L4",
            "Key: back",
            "--layer",
            "lt",
            "--config",
            &cfg_str,
            "--json",
        ],
    );
    assert_eq!(code, 0);
    let b2 = parse_json(&out);
    assert_eq!(b2["layer"], "leftTrigger");
    assert_eq!(b2["button"], "L4");
    assert_eq!(b2["action"], "Key: Backspace");
    assert_eq!(b2["leftTriggerBindingsCount"], 4);

    // leftTrigger 层设 None 移除条目
    let (code, out, _) = run_cli(
        &env,
        &[
            "config",
            "bind",
            "L4",
            "None",
            "--layer=leftTrigger",
            "--config",
            &cfg_str,
            "--json",
        ],
    );
    assert_eq!(code, 0);
    let b3 = parse_json(&out);
    assert_eq!(b3["isNone"], true);
    assert_eq!(b3["leftTriggerBindingsCount"], 3);

    // 验证 KeyCombo 与 macOS Option 别名规范化
    let (code, out, _) = run_cli(
        &env,
        &[
            "config",
            "bind",
            "Y",
            "KeyCombo: Option+Tab",
            "--layer=lt",
            "--config",
            &cfg_str,
            "--json",
        ],
    );
    assert_eq!(code, 0);
    let b4 = parse_json(&out);
    assert_eq!(b4["button"], "North");
    assert_eq!(b4["action"], "KeyCombo: LeftAlt+Tab");

    // config reset 恢复默认 12 条基础绑定
    let (code, out, _) = run_cli(&env, &["config", "reset", "--config", &cfg_str, "--json"]);
    assert_eq!(code, 0);
    let rst = parse_json(&out);
    assert_eq!(rst["bindingsCount"], 12);
}

// ---------------------------------------------------------------------------
// 3. status（含 staleStatusFile 与 --status 覆盖）测试
// ---------------------------------------------------------------------------

#[test]
fn cli_status_detects_missing_stale_live_and_corrupt_status_files() {
    let temp = TempDirGuard::new("cli-status");
    let cfg_path = temp.path().join("config.json");
    let custom_status = temp.path().join("custom-runtime.json");
    let cfg_str = cfg_path.to_string_lossy().into_owned();
    let status_str = custom_status.to_string_lossy().into_owned();

    let env = MockCliEnv {
        steam_probe: SteamProbeResult::new(true, false),
        vhf_probe: VhfInterfaceProbeResult {
            interface_present: true,
            device_path: Some(r"\\?\hid#vhf".to_string()),
            can_open_control: true,
            access_denied: false,
            version: Some(VhfVersionInfo {
                struct_size: 16,
                protocol_version: 1,
                driver_major: 1,
                driver_minor: 4,
                driver_patch: 0,
                reserved: 0,
            }),
            error_message: None,
        },
        alive_pids: vec![8888],
        ..Default::default()
    };

    // 1) 无状态文件
    let (code, out, _) = run_cli(
        &env,
        &["status", "--config", &cfg_str, "--status", &status_str, "--json"],
    );
    assert_eq!(code, 0);
    let s1 = parse_json(&out);
    assert_eq!(s1["engineRunning"], false);
    assert_eq!(s1["staleStatusFile"], false);
    assert_eq!(s1["statusFileExists"], false);
    assert_eq!(s1["steamState"], "SteamIdle");
    #[cfg(windows)]
    assert_eq!(s1["inputBackend"], "VhfVirtualHid");
    #[cfg(target_os = "linux")]
    assert_eq!(s1["inputBackend"], "LinuxUinput");
    #[cfg(target_os = "macos")]
    assert_eq!(s1["inputBackend"], "MacCoreGraphics");
    assert_eq!(s1["virtualHidReady"], true);
    assert_eq!(s1["virtualHidVersion"], "1.4.0");
    // 只读 status 不得自动创建 config.json
    assert!(!cfg_path.exists());

    // 2) 过期状态文件（PID 已退出）
    let store = RuntimeStatusStore::new(&custom_status);
    store
        .write(&RuntimeStatus {
            pid: 12345,
            updated_at_utc: "2026-12-17T10:00:00.000Z".to_string(),
            state: RuntimeState::Active,
            steam_state: SteamState::NoSteam,
            controller_name: "Steam Controller".to_string(),
            foreground_elevated: false,
            config_path: cfg_str.clone(),
            bindings_count: 12,
            input_backend: InputBackendKind::VhfVirtualHid,
            input_backend_name: "DeskMouse VHF".to_string(),
            virtual_hid_ready: true,
            virtual_hid_version: Some("1.4.0".to_string()),
            fallback_reason: None,
            last_message: None,
        })
        .unwrap();

    let (code, out, _) = run_cli(
        &env,
        &["status", "--config", &cfg_str, "--status", &status_str, "--json"],
    );
    assert_eq!(code, 0);
    let s2 = parse_json(&out);
    assert_eq!(s2["engineRunning"], false);
    assert_eq!(s2["staleStatusFile"], true);
    assert_eq!(s2["statusFileReadable"], true);

    // 3) 存活 PID 状态文件
    store
        .write(&RuntimeStatus {
            pid: 8888,
            updated_at_utc: "2026-12-17T10:05:00.000Z".to_string(),
            state: RuntimeState::Active,
            steam_state: SteamState::SteamIdle,
            controller_name: "Steam Controller (Triton)".to_string(),
            foreground_elevated: false,
            config_path: cfg_str.clone(),
            bindings_count: 12,
            input_backend: InputBackendKind::VhfVirtualHid,
            input_backend_name: "DeskMouse VHF".to_string(),
            virtual_hid_ready: true,
            virtual_hid_version: Some("1.4.0".to_string()),
            fallback_reason: None,
            last_message: None,
        })
        .unwrap();

    let (code, out, _) = run_cli(
        &env,
        &["status", "--config", &cfg_str, "--status", &status_str, "--json"],
    );
    assert_eq!(code, 0);
    let s3 = parse_json(&out);
    assert_eq!(s3["engineRunning"], true);
    assert_eq!(s3["staleStatusFile"], false);
    assert_eq!(s3["runtimeStatus"]["controllerName"], "Steam Controller (Triton)");

    // 4) 损坏状态文件
    fs::write(&custom_status, "{not-valid-json").unwrap();
    let (code, out, _) = run_cli(
        &env,
        &["status", "--config", &cfg_str, "--status", &status_str, "--json"],
    );
    assert_eq!(code, 0);
    let s4 = parse_json(&out);
    assert_eq!(s4["statusFileExists"], true);
    assert_eq!(s4["statusFileReadable"], false);
    assert!(s4["statusError"].is_string());
}

// ---------------------------------------------------------------------------
// 4. sync-steam --dry-run / autostart / probe 测试
// ---------------------------------------------------------------------------

#[test]
fn cli_sync_steam_dry_run_and_config_sync_adapter_work() {
    let temp = TempDirGuard::new("cli-sync");
    let cfg_path = temp.path().join("config.json");
    let steam_dir = temp.path().join("FakeSteam");
    let base_dir = steam_dir.join("controller_base");
    fs::create_dir_all(&base_dir).unwrap();
    // 生成最小合法 desktop_neptune.vdf 供 mapped / blank dry-run 测试
    let neptune_vdf = desk_steamsync::generate_triton_template_vdf(
        &desk_steamsync::SteamSyncProfile::create_default(),
        Some(&temp.path().join("missing-baseline.vdf")),
    )
    .unwrap();
    fs::write(base_dir.join("desktop_neptune.vdf"), neptune_vdf).unwrap();

    let cfg_str = cfg_path.to_string_lossy().into_owned();
    let steam_str = steam_dir.to_string_lossy().into_owned();
    let env = MockCliEnv::default();

    let (code, out, err) = run_cli(
        &env,
        &[
            "sync-steam",
            "--dry-run",
            "--steam-dir",
            &steam_str,
            "--config",
            &cfg_str,
            "--json",
        ],
    );
    assert_eq!(code, 0, "stderr: {err}");
    let v = parse_json(&out);
    assert_eq!(v["ok"], true);
    assert_eq!(v["dryRun"], true);
    assert_eq!(v["written"], false);
    assert_eq!(v["verified"], true);
    assert_eq!(v["mappedBindingCount"], 10);
    assert!(!steam_dir
        .join("controller_base/templates/controller_triton_desk_mouse.vdf")
        .exists());

    // blank dry-run
    let (code, out, err) = run_cli(
        &env,
        &[
            "sync-steam",
            "--dry-run",
            "--mode",
            "blank",
            "--steam-dir",
            &steam_str,
            "--config",
            &cfg_str,
            "--json",
        ],
    );
    assert_eq!(code, 0, "stderr: {err}");
    let vb = parse_json(&out);
    assert_eq!(vb["templateMode"], "BlankPassthrough");
    assert_eq!(vb["dryRun"], true);
    assert_eq!(vb["written"], false);

    // ConfigSyncAdapter 对 None 和不支持动作应安全回退并发出告警
    let store = ConfigStore::new(&cfg_path);
    let mut cfg = store.load().unwrap();
    cfg.bindings.insert("RightShoulder".to_string(), ActionBinding::None);
    cfg.bindings
        .insert("South".to_string(), ActionBinding::Key(VirtualKeyCode::Pause));
    let adaptation = adapt_config(&cfg);
    assert_eq!(adaptation.mapped_count(), 8);
    assert!(adaptation.warnings.len() >= 2);
}

#[test]
fn cli_autostart_and_probe_json_contracts() {
    let env = MockCliEnv {
        is_admin: false,
        ..Default::default()
    };

    // autostart xml
    let (code, out, _) = run_cli(
        &env,
        &[
            "autostart",
            "xml",
            "--exe",
            r"C:\DeskMouse\desk-daemon.exe",
            "--json",
        ],
    );
    assert_eq!(code, 0);
    let x = parse_json(&out);
    assert_eq!(x["ok"], true);
    assert_eq!(x["taskName"], AUTOSTART_TASK_NAME);
    #[cfg(windows)]
    assert!(x["xml"].as_str().unwrap().contains("HighestAvailable"));
    #[cfg(target_os = "linux")]
    assert!(x["xml"]
        .as_str()
        .unwrap()
        .contains("plasma-workspace.target"));
    #[cfg(target_os = "macos")]
    assert!(x["xml"]
        .as_str()
        .unwrap()
        .contains("io.github.wuhao-igno.deskmouse"));

    // autostart on without admin -> exit 1 + permission_denied
    let (code, out, _) = run_cli(&env, &["autostart", "on", "--json"]);
    assert_eq!(code, 1);
    let denied = parse_json(&out);
    assert_eq!(denied["ok"], false);
    assert_eq!(denied["errorCode"], "permission_denied");

    // probe
    let (code, out, _) = run_cli(&env, &["probe", "--seconds", "0.02", "--json"]);
    assert_eq!(code, 0);
    let pr = parse_json(&out);
    assert_eq!(pr["ok"], true);
    assert_eq!(pr["connected"], true);
    assert_eq!(pr["deviceName"], "Steam Controller (Mock)");
    assert_eq!(pr["rawSdlButtons"], serde_json::json!([10]));
}

// ---------------------------------------------------------------------------
// 5. --control-stdin NDJSON 协议解析、事件序列化、EOF 退出与热重载监控测试
// ---------------------------------------------------------------------------

#[test]
fn control_protocol_parses_commands_and_serializes_events_and_radial_host() {
    assert_eq!(
        parse_control_command_line(r#"{"cmd":"pause"}"#).unwrap(),
        ControlCommand::Pause
    );
    assert_eq!(
        parse_control_command_line(r#"{"cmd":"resume"}"#).unwrap(),
        ControlCommand::Resume
    );
    assert_eq!(
        parse_control_command_line(r#"{"cmd":"reload"}"#).unwrap(),
        ControlCommand::Reload
    );
    assert_eq!(
        parse_control_command_line(r#"{"cmd":"yield","active":true}"#).unwrap(),
        ControlCommand::Yield { active: true }
    );
    assert_eq!(
        parse_control_command_line(r#"{"cmd":"shutdown"}"#).unwrap(),
        ControlCommand::Shutdown
    );
    assert!(parse_control_command_line(r#"{"cmd":"unknown"}"#).is_err());

    assert_eq!(
        parse_control_command_line(r#"{"cmd":"keyboard","session":2,"revision":4,"action":{"key":20},"foreground":32}"#).unwrap(),
        ControlCommand::Keyboard {
            session: 2, revision: 4, action: desk_core::input::keyboard::KeyboardAction::Key(20), foreground: 32,
        }
    );
    assert!(parse_control_command_line(r#"{"cmd":"keyboard","session":1,"revision":1,"action":{"text":"abc"}}"#).is_err());
    let ready_json = serialize_control_event(&ControlEvent::Ready {
        pid: 42,
        version: "2.4.3".to_string(),
    })
    .unwrap();
    let ready_v = parse_json(&ready_json);
    assert_eq!(ready_v["event"], "ready");
    assert_eq!(ready_v["pid"], 42);
    assert_eq!(ready_v["version"], "2.4.3");

    let status_json = serialize_control_event(&ControlEvent::Status {
        status: RuntimeStatus::default(),
    })
    .unwrap();
    let status_v = parse_json(&status_json);
    assert_eq!(status_v["event"], "status");
    assert!(status_v["status"].is_object());

    let log_json = serialize_control_event(&ControlEvent::Log {
        level: LogLevel::Warn,
        message: "测试日志".to_string(),
    })
    .unwrap();
    let log_v = parse_json(&log_json);
    assert_eq!(log_v["event"], "log");
    assert_eq!(log_v["level"], "warn");
    assert_eq!(log_v["message"], "测试日志");

    // 验证 NdjsonRadialMenuHost 输出 open / update / commit / cancel
    let sink = Arc::new(NdjsonEventSink::new(Vec::<u8>::new()));
    let items = vec![RadialMenuItem {
        id: "item0".to_string(),
        label: "复制".to_string(),
        action: ActionBinding::Key(VirtualKeyCode::C),
    }];
    let host = NdjsonRadialMenuHost::new(sink.clone(), items);
    host.open(7, 1);
    host.update_selection(7, Some(3));
    host.close(7, Some(3));
    host.open(8, 1);
    host.close(8, None);

    drop(host);
    let raw_bytes = Arc::try_unwrap(sink)
        .ok()
        .expect("sink 应当已无其他强引用")
        .into_inner()
        .unwrap();
    let text = String::from_utf8(raw_bytes).unwrap();
    let lines: Vec<Value> = text.lines().map(parse_json).collect();
    assert_eq!(lines.len(), 5);
    assert_eq!(lines[0]["event"], "radial");
    assert_eq!(lines[0]["action"], "open");
    assert_eq!(lines[0]["sessionId"], 7);
    assert_eq!(lines[0]["activeIndex"], -1);
    assert_eq!(lines[0]["items"][0]["label"], "复制");
    assert_eq!(lines[1]["action"], "update");
    assert_eq!(lines[1]["activeIndex"], 3);
    assert_eq!(lines[2]["action"], "commit");
    assert_eq!(lines[2]["activeIndex"], 3);
    assert_eq!(lines[3]["action"], "open");
    assert_eq!(lines[3]["sessionId"], 8);
    assert_eq!(lines[4]["action"], "cancel");
    assert_eq!(lines[4]["activeIndex"], -1);
    let _ = RadialEventAction::Commit;
}

#[test]
fn control_stdin_reader_delivers_commands_and_emits_eof_on_stream_close() {
    let input = concat!(
        "{\"cmd\":\"pause\"}\n",
        "\n",
        "{\"cmd\":\"yield\",\"active\":true}\n",
        "not-json\n",
        "{\"cmd\":\"resume\"}\n"
    );
    let rx = spawn_control_reader(Cursor::new(input.as_bytes().to_vec()));

    let mut received = Vec::new();
    let deadline = Instant::now() + Duration::from_secs(2);
    while Instant::now() < deadline {
        match rx.recv_timeout(Duration::from_millis(200)) {
            Ok(msg) => {
                let is_eof = matches!(msg, ControlChannelMsg::Eof);
                received.push(msg);
                if is_eof {
                    break;
                }
            }
            Err(_) => break,
        }
    }

    assert_eq!(received.len(), 5);
    assert_eq!(received[0], ControlChannelMsg::Command(ControlCommand::Pause));
    assert_eq!(
        received[1],
        ControlChannelMsg::Command(ControlCommand::Yield { active: true })
    );
    assert!(matches!(received[2], ControlChannelMsg::InvalidLine(_)));
    assert_eq!(received[3], ControlChannelMsg::Command(ControlCommand::Resume));
    assert_eq!(received[4], ControlChannelMsg::Eof);

    // 验证空流/错误流也会立刻触发 EOF
    struct FailingReader;
    impl Read for FailingReader {
        fn read(&mut self, _buf: &mut [u8]) -> io::Result<usize> {
            Err(io::Error::new(io::ErrorKind::BrokenPipe, "pipe closed"))
        }
    }
    let rx_err = spawn_control_reader(FailingReader);
    assert_eq!(
        rx_err.recv_timeout(Duration::from_secs(1)).unwrap(),
        ControlChannelMsg::Eof
    );
}

#[test]
fn config_file_watcher_debounces_changes_before_triggering_reload() {
    let temp = TempDirGuard::new("cfg-watch");
    let cfg_path = temp.path().join("config.json");
    fs::write(&cfg_path, r#"{"schemaVersion":3,"mouseSensitivity":1200}"#).unwrap();

    let mut watcher = ConfigFileWatcher::new(
        &cfg_path,
        Duration::from_millis(10),
        Duration::from_millis(50),
    );
    let t0 = Instant::now();
    assert!(!watcher.poll_should_reload(t0));

    // 修改文件后在防抖期内不应立即触发
    fs::write(&cfg_path, r#"{"schemaVersion":3,"mouseSensitivity":1800}"#).unwrap();
    let t1 = t0 + Duration::from_millis(20);
    assert!(!watcher.poll_should_reload(t1));

    // 防抖窗口结束后应触发一次重载，且后续稳定时不再重复触发
    let t2 = t1 + Duration::from_millis(60);
    assert!(watcher.poll_should_reload(t2));
    assert!(!watcher.poll_should_reload(t2 + Duration::from_millis(30)));
}

#[test]
fn control_protocol_parses_keyboard_toggle_keydown_and_cancel_press() {
    use desk_core::input::keyboard::KeyboardAction;
    assert!(matches!(
        parse_control_command_line(
            r#"{"cmd":"keyboard","session":2,"revision":3,"action":"toggleDock"}"#
        ).unwrap(),
        ControlCommand::Keyboard { action: KeyboardAction::ToggleDock, .. }
    ));

    assert_eq!(
        parse_control_command_line(r#"{"cmd":"keyboardToggle"}"#).unwrap(),
        ControlCommand::KeyboardToggle
    );
    assert_eq!(
        parse_control_command_line(
            r#"{"cmd":"keyboard","session":2,"revision":3,"action":{"keyDown":29},"foreground":1234}"#
        )
        .unwrap(),
        ControlCommand::Keyboard {
            session: 2,
            revision: 3,
            action: KeyboardAction::KeyDown(29),
            foreground: 1234,
        }
    );
    assert_eq!(
        parse_control_command_line(
            r#"{"cmd":"keyboard","session":2,"revision":3,"action":"cancelPress","foreground":0}"#
        )
        .unwrap(),
        ControlCommand::Keyboard {
            session: 2,
            revision: 3,
            action: KeyboardAction::CancelPress,
            foreground: 0,
        }
    );
}

#[test]
fn cli_supports_keyboard_dual_pad_config_radial_presets_and_mode_event() {
    let env = MockCliEnv::default();
    let tmp = TempDirGuard::new("kbd-dual-pad");
    let cfg = tmp.path.join("config.json");
    let cfg_s = cfg.to_string_lossy().to_string();

    let (code, out, err) = run_cli(
        &env,
        &[
            "--config",
            &cfg_s,
            "config",
            "set",
            "keyboardDualPad",
            "true",
            "--json",
        ],
    );
    assert_eq!(code, 0, "stderr={err}");
    let v: Value = serde_json::from_str(&out).unwrap();
    assert_eq!(v["ok"], true);
    assert_eq!(v["value"], true);
    assert_eq!(v["config"]["keyboardDualPad"], true);

    let (code, out, err) = run_cli(&env, &["--config", &cfg_s, "radial", "set", "6", "keyboard-mode"]);
    assert_eq!(code, 0, "stderr={err}");
    let v: Value = serde_json::from_str(&out).unwrap();
    assert_eq!(
        v["config"]["rightTriggerHold"]["radialMenu"]["items"][6]["action"],
        "SystemAction: ToggleKeyboardDualPad"
    );

    let (code, out, err) = run_cli(&env, &["--config", &cfg_s, "radial", "set", "4", "launcher"]);
    assert_eq!(code, 0, "stderr={err}");
    let v: Value = serde_json::from_str(&out).unwrap();
    assert_eq!(
        v["config"]["rightTriggerHold"]["radialMenu"]["items"][4]["action"],
        "KeyCombo: LeftAlt+Space"
    );

    let sink = Arc::new(NdjsonEventSink::new(Vec::<u8>::new()));
    let host = NdjsonRadialMenuHost::new(sink.clone(), Vec::new());
    host.on_keyboard_dual_pad_changed(true);
    host.on_keyboard_dual_pad_changed(false);
    drop(host);
    let raw = String::from_utf8(Arc::try_unwrap(sink).ok().unwrap().into_inner().unwrap()).unwrap();
    let lines: Vec<Value> = raw
        .lines()
        .map(|l| serde_json::from_str(l).unwrap())
        .collect();
    assert_eq!(lines.len(), 2);
    assert_eq!(lines[0]["event"], "keyboardMode");
    assert_eq!(lines[0]["dualPad"], true);
    assert_eq!(lines[1]["event"], "keyboardMode");
    assert_eq!(lines[1]["dualPad"], false);
}
