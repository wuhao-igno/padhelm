//! `desk-core::config` 与 `desk-core::clock` 行为回归测试。

use std::fs;
use std::path::PathBuf;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::Arc;

use desk_core::clock::{
    format_utc_compact_ms, format_utc_iso8601, utc_millis_from_ymdhms, Clock, ManualClock,
};
use desk_core::config::{
    ActionBinding, ActionKind, AppConfig, ConfigStore, ConfigStoreError, ConfigValidator,
    DefaultConfig, SteamCoexistenceMode, SystemActionType, TrackpadHapticStrength,
};
use desk_core::input::{
    ControllerButton, ControllerButtonCatalog, KeyNameCatalog, MouseButtonKind, VirtualKeyCode,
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

#[test]
fn clock_utc_formatting_handles_leap_years_and_midnight_rollover() {
    let ts = utc_millis_from_ymdhms(2026, 2, 3, 4, 5, 6, 78);
    assert_eq!(format_utc_iso8601(ts), "2026-02-03T04:05:06.078Z");
    assert_eq!(format_utc_compact_ms(ts), "20260203T040506078Z");

    let leap = utc_millis_from_ymdhms(2024, 2, 29, 23, 59, 59, 999);
    assert_eq!(format_utc_iso8601(leap), "2024-02-29T23:59:59.999Z");

    let clock = ManualClock::new(leap);
    assert_eq!(clock.now_ms(), 0);
    clock.advance_ms(1);
    assert_eq!(clock.now_ms(), 1);
    assert_eq!(format_utc_iso8601(clock.utc_now_ms()), "2024-03-01T00:00:00.000Z");
}

#[test]
fn default_config_has_12_base_bindings_without_left_trackpad_click() {
    let cfg = DefaultConfig::create();
    assert_eq!(cfg.schema_version, 3);
    assert!(!cfg.auto_start);
    assert_eq!(cfg.steam_coexistence_mode, SteamCoexistenceMode::OffWhileSteam);
    assert_eq!(cfg.mouse_sensitivity, 1200.0);
    assert_eq!(cfg.mouse_deadzone, 0.0005);
    assert_eq!(cfg.scroll_sensitivity, 32.0);
    assert!(!cfg.invert_vertical_scroll);
    assert!(!cfg.invert_horizontal_scroll);
    assert!(cfg.trackpad_haptics_enabled);
    assert_eq!(cfg.trackpad_haptics_strength, TrackpadHapticStrength::Medium);

    assert_eq!(cfg.bindings.len(), 12);
    assert!(!cfg.bindings.contains_key("LeftTrackpadClick"));
    assert_eq!(cfg.bindings["RightShoulder"], ActionBinding::mouse(MouseButtonKind::Left));
    assert_eq!(cfg.bindings["LeftShoulder"], ActionBinding::mouse(MouseButtonKind::Right));
    assert_eq!(cfg.bindings["North"], ActionBinding::mouse(MouseButtonKind::Middle));
    assert_eq!(cfg.bindings["South"], ActionBinding::key(VirtualKeyCode::Return));
    assert_eq!(cfg.bindings["East"], ActionBinding::key(VirtualKeyCode::Escape));
    assert_eq!(
        cfg.bindings["West"],
        ActionBinding::key(DefaultConfig::default_west_key())
    );
    #[cfg(target_os = "macos")]
    assert_eq!(cfg.bindings["West"], ActionBinding::key(VirtualKeyCode::RightAlt));
    #[cfg(not(target_os = "macos"))]
    assert_eq!(cfg.bindings["West"], ActionBinding::key(VirtualKeyCode::RightControl));
    assert_eq!(cfg.bindings["DPadUp"], ActionBinding::key(VirtualKeyCode::Up));
    assert_eq!(cfg.bindings["DPadDown"], ActionBinding::key(VirtualKeyCode::Down));
    assert_eq!(cfg.bindings["DPadLeft"], ActionBinding::key(VirtualKeyCode::Left));
    assert_eq!(cfg.bindings["DPadRight"], ActionBinding::key(VirtualKeyCode::Right));
    assert_eq!(cfg.bindings["RightTrackpadClick"], ActionBinding::mouse(MouseButtonKind::Left));
    assert_eq!(
        cfg.bindings["View"],
        ActionBinding::SystemAction(SystemActionType::ToggleTouchKeyboard)
    );
}

#[test]
fn default_config_has_lt_enabled_with_east_backspace_and_south_space() {
    let cfg = DefaultConfig::create();
    assert!(cfg.left_trigger_hold.enabled);
    assert_eq!(cfg.left_trigger_hold.enter_threshold, 0.65);
    assert_eq!(cfg.left_trigger_hold.exit_threshold, 0.45);
    assert!(cfg.left_trigger_hold.fallthrough_to_base);
    assert_eq!(cfg.left_trigger_hold.bindings.len(), 3);
    assert_eq!(
        cfg.left_trigger_hold.bindings["East"],
        ActionBinding::key(VirtualKeyCode::Backspace)
    );
    assert_eq!(
        cfg.left_trigger_hold.bindings["South"],
        ActionBinding::key(VirtualKeyCode::Space)
    );
    assert_eq!(
        cfg.left_trigger_hold.bindings["North"],
        ActionBinding::key_combo(desk_core::config::KeyCombo::alt_tab())
    );
    assert_eq!(cfg.count_effective_left_trigger_bindings(), 3);
}

#[test]
fn default_config_has_radial_disabled_and_valid() {
    let cfg = DefaultConfig::create();
    assert!(!cfg.right_trigger_hold.enabled);
    assert_eq!(cfg.right_trigger_hold.enter_threshold, 0.65);
    assert_eq!(cfg.right_trigger_hold.exit_threshold, 0.45);
    assert_eq!(cfg.right_trigger_hold.radial_menu.inner_deadzone, 0.35);
    assert_eq!(cfg.right_trigger_hold.radial_menu.deadzone_hysteresis, 0.05);
    assert_eq!(cfg.right_trigger_hold.radial_menu.angular_hysteresis_degrees, 6.0);
    assert_eq!(cfg.right_trigger_hold.radial_menu.rotation_offset_degrees, 0.0);
    assert!(cfg.right_trigger_hold.radial_menu.items.is_empty());
    assert!(ConfigValidator::is_valid(&cfg));
}

#[test]
fn action_binding_parses_mouse_buttons_case_insensitive() {
    let left = ActionBinding::try_parse("MouseButton: Left").unwrap();
    assert_eq!(left.kind(), ActionKind::MouseButton);
    assert_eq!(left.as_mouse_button(), Some(MouseButtonKind::Left));
    assert_eq!(left.to_string(), "MouseButton: Left");

    let right = ActionBinding::try_parse("mousebutton: right").unwrap();
    assert_eq!(right.as_mouse_button(), Some(MouseButtonKind::Right));
    assert_eq!(right.to_string(), "MouseButton: Right");

    let mid = ActionBinding::try_parse("MOUSEBUTTON = MIDDLE").unwrap();
    assert_eq!(mid.as_mouse_button(), Some(MouseButtonKind::Middle));
    assert_eq!(mid.to_string(), "MouseButton: Middle");
}

#[test]
fn action_binding_parses_key_aliases_back_bksp_rctrl_enter_esc_symbols() {
    let rctrl = ActionBinding::try_parse("key: rctrl").unwrap();
    assert_eq!(rctrl, ActionBinding::key(VirtualKeyCode::RightControl));
    assert_eq!(rctrl.value(), "RightControl");
    assert_eq!(VirtualKeyCode::RightControl.as_u16(), 0xA3);

    assert_eq!(
        ActionBinding::try_parse("Key: Back"),
        Some(ActionBinding::key(VirtualKeyCode::Backspace))
    );
    assert_eq!(
        ActionBinding::try_parse("Key: BkSp"),
        Some(ActionBinding::key(VirtualKeyCode::Backspace))
    );
    assert_eq!(
        ActionBinding::try_parse("Key: Enter"),
        Some(ActionBinding::key(VirtualKeyCode::Return))
    );
    assert_eq!(
        ActionBinding::try_parse("Key: Esc"),
        Some(ActionBinding::key(VirtualKeyCode::Escape))
    );
    assert_eq!(
        ActionBinding::try_parse("Key: ="),
        Some(ActionBinding::key(VirtualKeyCode::Equals))
    );
    assert_eq!(
        ActionBinding::try_parse("Key: RightOption"),
        Some(ActionBinding::key(VirtualKeyCode::RightAlt))
    );
    assert_eq!(
        ActionBinding::try_parse("Key: ropt"),
        Some(ActionBinding::key(VirtualKeyCode::RightAlt))
    );
    assert_eq!(
        ActionBinding::try_parse("Key: Option"),
        Some(ActionBinding::key(VirtualKeyCode::LeftAlt))
    );
    assert_eq!(
        ActionBinding::try_parse("Key: Cmd"),
        Some(ActionBinding::key(VirtualKeyCode::LeftWindows))
    );
    let combo = ActionBinding::try_parse("KeyCombo: Option+Tab").unwrap();
    assert_eq!(combo.to_string(), "KeyCombo: LeftAlt+Tab");
    assert_eq!(
        ActionBinding::try_parse("Key: Alt+Tab"),
        Some(combo)
    );
    assert!(ActionBinding::try_parse("KeyCombo: Tab").is_none());
    assert!(ActionBinding::try_parse("KeyCombo: Alt+Alt").is_none());
    assert!(ActionBinding::try_parse("KeyCombo: Alt+NoSuchKey").is_none());
}

#[test]
fn action_binding_parses_equals_separator_and_whitespace() {
    let eq = ActionBinding::try_parse("  Key  =  Return  ").unwrap();
    assert_eq!(eq.as_key(), Some(VirtualKeyCode::Return));
    assert_eq!(eq.to_string(), "Key: Return");

    let none = ActionBinding::try_parse("  none  ").unwrap();
    assert!(none.is_none());
    assert_eq!(none.to_string(), "None");
}

#[test]
fn action_binding_parses_system_action_and_rejects_none_or_numeric() {
    let sys = ActionBinding::try_parse("systemaction: toggletouchkeyboard").unwrap();
    assert_eq!(sys.kind(), ActionKind::SystemAction);
    assert_eq!(
        sys.as_system_action(),
        Some(SystemActionType::ToggleTouchKeyboard)
    );
    assert_eq!(sys.to_string(), "SystemAction: ToggleTouchKeyboard");

    let dual = ActionBinding::try_parse("systemaction: togglekeyboarddualpad").unwrap();
    assert_eq!(
        dual.as_system_action(),
        Some(SystemActionType::ToggleKeyboardDualPad)
    );
    assert_eq!(dual.to_string(), "SystemAction: ToggleKeyboardDualPad");

    assert!(ActionBinding::try_parse("SystemAction: None").is_none());
    assert!(ActionBinding::try_parse("SystemAction: 1").is_none());
    assert!(ActionBinding::try_parse("SystemAction: Unknown").is_none());
    assert!(ActionBinding::system(SystemActionType::None).is_err());
}

#[test]
fn action_binding_rejects_invalid_strings_and_hex_vk_codes() {
    for bad in [
        "Key: NotARealKey",
        "MouseButton: Back",
        "Wat: Key",
        "Key: 7A",
        "",
        "   ",
        "Key:",
        ":Return",
    ] {
        assert!(ActionBinding::try_parse(bad).is_none(), "不应解析成功：{bad}");
        assert!(ActionBinding::parse(bad).is_err());
    }
}

#[test]
fn action_binding_deserializes_legacy_object_variants_key_mouse_kind() {
    let obj_json = r#"{
        "schemaVersion": 3,
        "bindings": {
            "South": { "key": "Return" },
            "West": { "kind": "MouseButton", "value": "Middle" },
            "North": { "mouseButton": "Right" },
            "East": { "kind": "None" },
            "View": { "action": "SystemAction", "value": "ToggleTouchKeyboard" }
        }
    }"#;
    let cfg = AppConfig::from_json_str(obj_json).unwrap();
    assert_eq!(cfg.bindings["South"], ActionBinding::key(VirtualKeyCode::Return));
    assert_eq!(cfg.bindings["West"], ActionBinding::mouse(MouseButtonKind::Middle));
    assert_eq!(cfg.bindings["North"], ActionBinding::mouse(MouseButtonKind::Right));
    assert!(cfg.bindings["East"].is_none());
    assert_eq!(
        cfg.bindings["View"],
        ActionBinding::SystemAction(SystemActionType::ToggleTouchKeyboard)
    );
}

#[test]
fn action_binding_json_roundtrips_and_rejects_invalid_key_name() {
    let cfg = DefaultConfig::create();
    let json = cfg.to_json_pretty().unwrap();
    assert!(json.contains("\"schemaVersion\": 3"));
    assert!(json.contains("\"steamCoexistenceMode\": \"OffWhileSteam\""));
    assert!(json.contains("\"RightShoulder\": \"MouseButton: Left\""));
    let expected_west = format!(
        "\"West\": \"Key: {}\"",
        KeyNameCatalog::get_canonical_name(DefaultConfig::default_west_key())
    );
    assert!(json.contains(&expected_west));
    assert!(json.contains("\"North\": \"KeyCombo: LeftAlt+Tab\""));
    assert!(json.contains("\"View\": \"SystemAction: ToggleTouchKeyboard\""));

    let round_trip = AppConfig::from_json_str(&json).unwrap();
    assert_eq!(round_trip, cfg);

    assert!(AppConfig::from_json_str(r#"{"schemaVersion":1,"bindings":{"South":"Key: NoSuchKey"}}"#).is_err());
}

#[test]
fn key_catalog_extended_keys_and_friendly_button_names() {
    assert_eq!(ControllerButtonCatalog::all().len(), 21);
    assert_eq!(ControllerButtonCatalog::canonical_names().len(), 21);
    assert_eq!(ControllerButton::A, ControllerButton::SOUTH);
    assert_eq!(ControllerButton::B, ControllerButton::EAST);
    assert_eq!(ControllerButton::X, ControllerButton::WEST);
    assert_eq!(ControllerButton::Y, ControllerButton::NORTH);
    assert_eq!(ControllerButton::L1, ControllerButton::LEFT_SHOULDER);
    assert_eq!(ControllerButton::R1, ControllerButton::RIGHT_SHOULDER);
    assert_eq!(ControllerButton::L2_CLICK, ControllerButton::LEFT_TRIGGER_CLICK);
    assert_eq!(ControllerButton::R2_CLICK, ControllerButton::RIGHT_TRIGGER_CLICK);
    assert_eq!(ControllerButtonCatalog::get_friendly_name(ControllerButton::RIGHT_SHOULDER), "R1");
    assert_eq!(ControllerButtonCatalog::get_friendly_name(ControllerButton::LEFT_TRACKPAD_CLICK), "左板按压");
    assert_eq!(ControllerButtonCatalog::get_friendly_name(ControllerButton::RIGHT_TRACKPAD_CLICK), "右板按压");

    assert!(KeyNameCatalog::is_extended_key(VirtualKeyCode::RightControl));
    assert!(!KeyNameCatalog::is_extended_key(VirtualKeyCode::LeftControl));
    assert!(KeyNameCatalog::is_extended_key(VirtualKeyCode::Up));
    assert!(KeyNameCatalog::is_extended_key(VirtualKeyCode::Delete));
    assert!(KeyNameCatalog::is_extended_key(VirtualKeyCode::RightAlt));
    assert!(!KeyNameCatalog::is_extended_key(VirtualKeyCode::LeftAlt));
    assert_eq!(KeyNameCatalog::try_normalize("rctrl"), Some("RightControl"));
    assert_eq!(KeyNameCatalog::try_normalize("esc"), Some("Escape"));
    assert_eq!(KeyNameCatalog::try_normalize("back"), Some("Backspace"));
    assert!(!KeyNameCatalog::is_valid_key_name("Ctrl+Q"));
}

#[test]
fn missing_optional_fields_in_json_preserve_defaults() {
    let legacy_json = r#"{
        "schemaVersion": 3,
        "mouseSensitivity": 1400,
        "bindings": { "RightShoulder": "MouseButton: Left" }
    }"#;
    let cfg = AppConfig::from_json_str(legacy_json).unwrap();
    assert!(cfg.trackpad_haptics_enabled);
    assert_eq!(cfg.trackpad_haptics_strength, TrackpadHapticStrength::Medium);
    assert!(!cfg.keyboard_dual_pad);
    assert!(ConfigValidator::is_valid(&cfg));
}

#[test]
fn v1_to_v2_to_v3_preserves_custom_sensitivity_scroll_and_steam_mode() {
    let dir = new_temp_dir("v1-mig-params");
    let path = dir.join("config.json");
    let v1_json = r#"{
        "schemaVersion": 1,
        "autoStart": true,
        "steamCoexistenceMode": "Manual",
        "mouseSensitivity": 2345.5,
        "mouseDeadzone": 0.003,
        "scrollSensitivity": 17.25,
        "invertVerticalScroll": true,
        "invertHorizontalScroll": true,
        "trackpadHapticsEnabled": false,
        "trackpadHapticsStrength": "High",
        "bindings": {
            "RightShoulder": "Key: F13",
            "LeftShoulder": "MouseButton: Middle",
            "South": "Key: Return",
            "L4": "Key: Backspace"
        }
    }"#;
    fs::write(&path, v1_json).unwrap();

    let store = ConfigStore::new(&path);
    let result = store.load_with_result().unwrap();
    assert!(result.loaded_from_disk && result.migrated_from_v1 && !result.migrated_from_v2);

    let m = &result.config;
    assert_eq!(m.schema_version, 3);
    assert_eq!(m.steam_coexistence_mode, SteamCoexistenceMode::Manual);
    assert_eq!(m.mouse_sensitivity, 2345.5);
    assert_eq!(m.mouse_deadzone, 0.003);
    assert_eq!(m.scroll_sensitivity, 17.25);
    assert!(m.invert_vertical_scroll);
    assert!(m.invert_horizontal_scroll);
    assert!(!m.trackpad_haptics_enabled);
    assert_eq!(m.trackpad_haptics_strength, TrackpadHapticStrength::High);
    assert!(m.auto_start);
    assert_eq!(m.bindings.len(), 6);
    assert_eq!(m.bindings["RightTrackpadClick"], ActionBinding::mouse(MouseButtonKind::Left));
    assert!(!m.bindings.contains_key("LeftTrackpadClick"));
    assert_eq!(
        m.bindings["View"],
        ActionBinding::SystemAction(SystemActionType::ToggleTouchKeyboard)
    );
    assert!(m.left_trigger_hold.enabled);
    assert_eq!(m.left_trigger_hold.bindings["East"], ActionBinding::key(VirtualKeyCode::Backspace));
    assert_eq!(m.left_trigger_hold.bindings["South"], ActionBinding::key(VirtualKeyCode::Space));

    let _ = fs::remove_dir_all(&dir);
}

#[test]
fn v1_to_v2_to_v3_preserves_explicit_view_none_and_custom_bindings() {
    let dir = new_temp_dir("v1-mig-custom");
    let path = dir.join("custom.json");
    fs::write(
        &path,
        r#"{
            "schemaVersion": 1,
            "bindings": {
                "LeftTrackpadClick": "Key: F14",
                "View": "None",
                "South": "None"
            }
        }"#,
    )
    .unwrap();

    let res = ConfigStore::new(&path).load_with_result().unwrap();
    assert!(res.migrated_from_v1);
    assert_eq!(res.config.bindings["LeftTrackpadClick"], ActionBinding::key(VirtualKeyCode::F14));
    assert!(res.config.bindings["View"].is_none(), "显式 View=None 不得被覆盖");
    assert!(res.config.bindings["South"].is_none());
    assert_eq!(
        res.config.bindings["RightTrackpadClick"],
        ActionBinding::mouse(MouseButtonKind::Left)
    );

    let _ = fs::remove_dir_all(&dir);
}

#[test]
fn v2_to_v3_fills_blank_or_null_lt_and_preserves_custom_lt() {
    let dir = new_temp_dir("v2-mig");

    // 1) 空白占位 LT -> 启用并补齐默认
    let blank_path = dir.join("v2-blank.json");
    fs::write(
        &blank_path,
        r#"{
            "schemaVersion": 2,
            "steamCoexistenceMode": "OffOnlyInGame",
            "mouseSensitivity": 1850,
            "bindings": { "RightShoulder": "Key: F14" },
            "leftTriggerHold": { "enabled": false, "bindings": {} }
        }"#,
    )
    .unwrap();
    let blank_res = ConfigStore::new(&blank_path).load_with_result().unwrap();
    assert!(blank_res.migrated_from_v2 && blank_res.migrated());
    assert!(blank_res.config.left_trigger_hold.enabled);
    assert_eq!(blank_res.config.left_trigger_hold.bindings.len(), 3);
    assert_eq!(blank_res.config.mouse_sensitivity, 1850.0);

    // 2) leftTriggerHold: null -> 启用并补齐默认
    let null_path = dir.join("v2-null.json");
    fs::write(
        &null_path,
        r#"{"schemaVersion": 2, "bindings": {"RightShoulder": "MouseButton: Left"}, "leftTriggerHold": null}"#,
    )
    .unwrap();
    let null_res = ConfigStore::new(&null_path).load_with_result().unwrap();
    assert!(null_res.config.left_trigger_hold.enabled);
    assert_eq!(null_res.config.left_trigger_hold.bindings.len(), 3);

    // 3) 用户已启用并自定义 LT -> 原样保留
    let custom_enabled = dir.join("v2-custom-en.json");
    fs::write(
        &custom_enabled,
        r#"{
            "schemaVersion": 2,
            "bindings": { "RightShoulder": "MouseButton: Left" },
            "leftTriggerHold": {
                "enabled": true,
                "enterThreshold": 0.75,
                "exitThreshold": 0.50,
                "fallthroughToBase": false,
                "bindings": { "RightShoulder": "Key: F13" }
            }
        }"#,
    )
    .unwrap();
    let en_res = ConfigStore::new(&custom_enabled).load_with_result().unwrap();
    assert_eq!(en_res.config.left_trigger_hold.enter_threshold, 0.75);
    assert!(!en_res.config.left_trigger_hold.fallthrough_to_base);
    assert_eq!(en_res.config.left_trigger_hold.bindings.len(), 1);
    assert_eq!(
        en_res.config.left_trigger_hold.bindings["RightShoulder"],
        ActionBinding::key(VirtualKeyCode::F13)
    );

    // 4) 用户未开启但已有绑定 -> 原样保持关闭与原绑定
    let custom_disabled = dir.join("v2-custom-dis.json");
    fs::write(
        &custom_disabled,
        r#"{
            "schemaVersion": 2,
            "bindings": { "RightShoulder": "MouseButton: Left" },
            "leftTriggerHold": {
                "enabled": false,
                "bindings": { "West": "Key: Tab" }
            }
        }"#,
    )
    .unwrap();
    let dis_res = ConfigStore::new(&custom_disabled).load_with_result().unwrap();
    assert!(!dis_res.config.left_trigger_hold.enabled);
    assert_eq!(dis_res.config.left_trigger_hold.bindings.len(), 1);

    let _ = fs::remove_dir_all(&dir);
}

#[test]
fn validator_rejects_schema_version_above_3_and_below_3() {
    let mut cfg = DefaultConfig::create();
    cfg.schema_version = 4;
    let errs = ConfigValidator::validate(&cfg);
    assert!(errs.iter().any(|e| e.contains("schemaVersion")));

    cfg.schema_version = 2;
    assert!(!ConfigValidator::is_valid(&cfg));
}

#[test]
fn validator_rejects_non_finite_or_out_of_range_sensitivities_and_deadzone() {
    let base = DefaultConfig::create();

    for sens in [0.0, -5.0, f64::NAN, f64::INFINITY] {
        let mut c = base.clone();
        c.mouse_sensitivity = sens;
        assert!(!ConfigValidator::is_valid(&c));
        let mut c2 = base.clone();
        c2.scroll_sensitivity = sens;
        assert!(!ConfigValidator::is_valid(&c2));
    }

    for dz in [-0.01, 1.0, 1.5, f64::NAN] {
        let mut c = base.clone();
        c.mouse_deadzone = dz;
        assert!(!ConfigValidator::is_valid(&c));
    }
}

#[test]
fn validator_rejects_duplicate_aliases_like_r1_and_right_shoulder() {
    let mut cfg = DefaultConfig::create();
    cfg.bindings
        .insert("R1".to_string(), ActionBinding::key(VirtualKeyCode::Return));
    let errs = ConfigValidator::validate(&cfg);
    assert!(errs.iter().any(|e| e.contains("重复")));

    let mut bad_name = DefaultConfig::create();
    bad_name
        .bindings
        .insert("NotAButton".to_string(), ActionBinding::key(VirtualKeyCode::Return));
    assert!(ConfigValidator::validate(&bad_name)
        .iter()
        .any(|e| e.contains("NotAButton")));
}

#[test]
fn validator_rejects_invalid_trigger_hysteresis_and_radial_params() {
    let mut bad_lt = DefaultConfig::create();
    bad_lt.left_trigger_hold.enter_threshold = 0.45;
    bad_lt.left_trigger_hold.exit_threshold = 0.45;
    assert!(!ConfigValidator::is_valid(&bad_lt));

    let mut bad_radial_dz = DefaultConfig::create();
    bad_radial_dz.right_trigger_hold.radial_menu.inner_deadzone = 0.2;
    bad_radial_dz.right_trigger_hold.radial_menu.deadzone_hysteresis = 0.25;
    assert!(!ConfigValidator::is_valid(&bad_radial_dz));

    let mut bad_radial_ang = DefaultConfig::create();
    bad_radial_ang.right_trigger_hold.radial_menu.angular_hysteresis_degrees = 45.0;
    assert!(!ConfigValidator::is_valid(&bad_radial_ang));
}

#[test]
fn legacy_unknown_fields_are_ignored_on_load() {
    let legacy_json = r#"{
        "schemaVersion": 3,
        "mouseSensitivity": 1500,
        "audioHaptics": {
            "executablePath": "C:\\Tools\\legacy.exe",
            "disableLizardRescue": true
        },
        "bindings": { "RightShoulder": "MouseButton: Left" }
    }"#;
    let cfg = AppConfig::from_json_str(legacy_json).unwrap();
    assert_eq!(cfg.mouse_sensitivity, 1500.0);
    assert!(ConfigValidator::is_valid(&cfg));
    let serialized = cfg.to_json_pretty().unwrap();
    assert!(!serialized.contains("audioHaptics"));
}

#[test]
fn app_config_rejects_explicit_null_sections_in_v3() {
    assert!(AppConfig::from_json_str(r#"{"schemaVersion":3,"leftTriggerHold":null}"#).is_err());
    assert!(AppConfig::from_json_str(r#"{"schemaVersion":3,"bindings":null}"#).is_err());
}

#[test]
fn config_store_creates_default_on_first_run_without_tmp_leftover() {
    let dir = new_temp_dir("store-first");
    let path = dir.join("config.json");
    let store = ConfigStore::new(&path);

    let first = store.load_with_result().unwrap();
    assert!(first.created_default_file && !first.loaded_from_disk);
    assert!(path.exists());
    assert!(!dir.join("config.json.tmp").exists());
    assert_eq!(first.config.bindings.len(), 12);

    let second = store.load_with_result().unwrap();
    assert!(second.loaded_from_disk && !second.created_default_file);

    let _ = fs::remove_dir_all(&dir);
}

#[test]
fn config_store_atomic_overwrite_and_validation_reject_preserves_disk() {
    let dir = new_temp_dir("store-save");
    let path = dir.join("config.json");
    let store = ConfigStore::new(&path);
    store.save(&DefaultConfig::create()).unwrap();
    let before = fs::read_to_string(&path).unwrap();

    let mut bad = DefaultConfig::create();
    bad.mouse_sensitivity = -1.0;
    let err = store.save(&bad).unwrap_err();
    assert!(matches!(err, ConfigStoreError::Validation(_)));
    assert_eq!(fs::read_to_string(&path).unwrap(), before);
    assert!(!dir.join("config.json.tmp").exists());

    let mut custom = DefaultConfig::create();
    custom.mouse_sensitivity = 777.5;
    custom.bindings.remove("North");
    store.save(&custom).unwrap();
    let reloaded = store.load().unwrap();
    assert_eq!(reloaded.mouse_sensitivity, 777.5);
    assert_eq!(reloaded.bindings.len(), 11);

    let _ = fs::remove_dir_all(&dir);
}

#[test]
fn config_store_corrupt_json_and_semantic_errors_create_unique_bad_backups() {
    let dir = new_temp_dir("store-corrupt");
    let path = dir.join("config.json");
    let clock = Arc::new(ManualClock::new(utc_millis_from_ymdhms(2026, 2, 3, 4, 5, 6, 0)));
    let store = ConfigStore::with_clock(&path, clock);

    let bad_json = "{ 这不是合法的 JSON";
    fs::write(&path, bad_json).unwrap();
    let rec1 = store.load_with_result().unwrap();
    assert!(rec1.recovered_from_corrupt_file && rec1.created_default_file);
    let b1 = rec1.backup_path.unwrap();
    assert!(b1.file_name().unwrap().to_string_lossy().contains(".bad-20260203T040506000Z"));
    assert_eq!(fs::read_to_string(&b1).unwrap(), bad_json);

    // 语义错误或未来版本同样备份且生成不冲突备份名
    fs::write(&path, r#"{"schemaVersion": 99}"#).unwrap();
    let rec2 = store.load_with_result().unwrap();
    assert!(rec2.recovered_from_corrupt_file);
    let b2 = rec2.backup_path.unwrap();
    assert_ne!(b1, b2);
    assert_eq!(rec2.config.schema_version, 3);

    let _ = fs::remove_dir_all(&dir);
}

#[test]
fn config_store_supports_comments_and_trailing_commas() {
    let dir = new_temp_dir("store-comments");
    let path = dir.join("config.json");
    fs::write(
        &path,
        "{\n// 注释\n/* 块注释 */\n\"schemaVersion\": 3,\n\"mouseSensitivity\": 999,\n}",
    )
    .unwrap();
    let res = ConfigStore::new(&path).load_with_result().unwrap();
    assert!(res.loaded_from_disk);
    assert_eq!(res.config.mouse_sensitivity, 999.0);
    let _ = fs::remove_dir_all(&dir);
}
