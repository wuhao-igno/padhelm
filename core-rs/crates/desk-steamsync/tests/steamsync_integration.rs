//! `desk-steamsync` 集成测试与行为回归套件。
//!
//! 覆盖：
//! - VDF 带 BOM 文件读取与 AST 往返；
//! - `SteamSyncProfile` 默认配置与 JSON camelCase 序列化对齐；
//! - `Mapped` 与 `BlankPassthrough` 生成、dry-run、原子写入、27-group 全 disabled、零输出 token；
//! - `inspect_current_desktop_layouts` 合成目录与 `configset_<serial>.vdf` 序列号巡检回归；
//! - 本机真实 `Steam\controller_base` 全量只读解析与真实目录只读巡检（零写盘）。

use std::fs;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering};

use desk_steamsync::vdf::{self, VdfNode};
use desk_steamsync::{
    detect_steam_install_dir, detect_steam_install_dir_with, generate_blank_template_vdf,
    generate_triton_template_vdf, inspect_current_desktop_layouts, sync_template_to_steam,
    SteamRegistryHint, SteamSyncError, SteamSyncProfile, SteamTemplateMode, SteamTrackpadMode,
    BINDING_INPUT_NAMES, BLANK_TEMPLATE_FILE_NAME, BLANK_TEMPLATE_TITLE, DEFAULT_TEMPLATE_FILE_NAME,
    DEFAULT_TEMPLATE_TITLE, TRITON_CONTROLLER_TYPE,
};

const LOCAL_STEAM_DIR: &str = r"C:\Program Files (x86)\Steam";

static TEST_DIR_SEQ: AtomicU64 = AtomicU64::new(1);

struct TempDirGuard {
    path: PathBuf,
}

impl TempDirGuard {
    fn new(prefix: &str) -> Self {
        let id = TEST_DIR_SEQ.fetch_add(1, Ordering::Relaxed);
        let base = option_env!("CARGO_TARGET_TMPDIR")
            .map(PathBuf::from)
            .unwrap_or_else(std::env::temp_dir);
        let path = base
            .join("desk-steamsync-tests")
            .join(format!("{prefix}-{}-{id}", std::process::id()));
        fs::create_dir_all(&path).expect("创建临时测试目录失败");
        Self { path }
    }
}

impl Drop for TempDirGuard {
    fn drop(&mut self) {
        let _ = fs::remove_dir_all(&self.path);
    }
}

const EXPECTED_DEFAULTS: &[(&str, &str, &str, &str, &str)] = &[
    ("R1", "MouseButton:Left", "mouse_button LEFT", "switch", "right_bumper"),
    ("L1", "MouseButton:Right", "mouse_button RIGHT", "switch", "left_bumper"),
    ("A", "Key:Return", "key_press RETURN", "button_diamond", "button_a"),
    ("B", "Key:Escape", "key_press ESCAPE", "button_diamond", "button_b"),
    ("X", "Key:RightControl", "key_press RIGHT_CONTROL", "button_diamond", "button_x"),
    ("Y", "MouseButton:Middle", "mouse_button MIDDLE", "button_diamond", "button_y"),
    ("DPadUp", "Key:Up", "key_press UP_ARROW", "dpad", "dpad_north"),
    ("DPadDown", "Key:Down", "key_press DOWN_ARROW", "dpad", "dpad_south"),
    ("DPadLeft", "Key:Left", "key_press LEFT_ARROW", "dpad", "dpad_west"),
    ("DPadRight", "Key:Right", "key_press RIGHT_ARROW", "dpad", "dpad_east"),
];

fn find_default_preset(root: &VdfNode) -> &VdfNode {
    root.find_all("preset")
        .filter(|n| n.is_block())
        .find(|p| p.get_scalar("name") == Some("Default"))
        .or_else(|| {
            root.find_all("preset")
                .filter(|n| n.is_block())
                .find(|p| p.get_scalar("id") == Some("0"))
        })
        .expect("应当存在 Default 预设")
}

fn get_active_group<'a>(root: &'a VdfNode, source: &str) -> &'a VdfNode {
    let preset = find_default_preset(root);
    let gsb = preset
        .find_block("group_source_bindings")
        .expect("Default 预设应当包含 group_source_bindings");
    for child in &gsb.children {
        if let Some(val) = child.value.as_deref() {
            let tokens: Vec<&str> = val.split_whitespace().collect();
            if tokens.len() >= 2
                && tokens[0].eq_ignore_ascii_case(source)
                && tokens[1..].iter().any(|t| t.eq_ignore_ascii_case("active"))
                && !tokens[1..].iter().any(|t| t.eq_ignore_ascii_case("modeshift"))
            {
                return root
                    .find_all("group")
                    .find(|g| g.is_block() && g.get_scalar("id") == Some(child.key.as_str()))
                    .expect("应当找到对应 id 的 group");
            }
        }
    }
    panic!("Default 预设没有激活的 {source} group");
}

fn read_full_press_binding<'a>(root: &'a VdfNode, source: &str, vdf_input: &str) -> &'a str {
    let group = get_active_group(root, source);
    let input = group
        .find_block("inputs")
        .expect("应当存在 inputs 块")
        .find_block(vdf_input)
        .expect("应当存在目标输入口");
    input
        .find_block("activators")
        .expect("应当存在 activators")
        .find_block("Full_Press")
        .expect("应当存在 Full_Press")
        .find_block("bindings")
        .expect("应当存在 bindings")
        .get_scalar("binding")
        .expect("应当存在 binding 值")
}

fn read_click_binding(group: &VdfNode) -> &str {
    let click = group
        .find_block("inputs")
        .unwrap()
        .find_block("click")
        .unwrap();
    let activators = click.find_block("activators").unwrap();
    activators
        .find_block("Full_Press")
        .or_else(|| activators.find_block("Soft_Press"))
        .unwrap()
        .find_block("bindings")
        .unwrap()
        .get_scalar("binding")
        .unwrap()
}

fn collect_vdf_files_recursive(dir: &Path, out: &mut Vec<PathBuf>) {
    let entries = fs::read_dir(dir).expect("读取目录失败");
    for entry in entries.flatten() {
        let path = entry.path();
        if path.is_dir() {
            collect_vdf_files_recursive(&path, out);
        } else if path
            .extension()
            .and_then(|e| e.to_str())
            .is_some_and(|e| e.eq_ignore_ascii_case("vdf"))
        {
            out.push(path);
        }
    }
}

fn snapshot_files(root: &Path) -> Vec<String> {
    let mut files = Vec::new();
    fn walk(dir: &Path, out: &mut Vec<PathBuf>) {
        if let Ok(entries) = fs::read_dir(dir) {
            for entry in entries.flatten() {
                let path = entry.path();
                if path.is_dir() {
                    walk(&path, out);
                } else if path.is_file() {
                    out.push(path);
                }
            }
        }
    }
    walk(root, &mut files);
    files.sort_by(|a, b| {
        a.to_string_lossy()
            .to_ascii_lowercase()
            .cmp(&b.to_string_lossy().to_ascii_lowercase())
    });
    files
        .into_iter()
        .map(|p| {
            let meta = fs::metadata(&p).unwrap();
            let modified = meta
                .modified()
                .ok()
                .and_then(|t| t.duration_since(std::time::UNIX_EPOCH).ok())
                .map(|d| d.as_nanos())
                .unwrap_or(0);
            format!("{}|{}|{modified}", p.display(), meta.len())
        })
        .collect()
}

/// 构造一个带 27 个 group 和 action_layers/gameactions 的合成完整基线（离线无 Steam 时也可验证 27-group 清零逻辑）。
fn build_synthetic_27_group_baseline() -> VdfNode {
    let mut root = desk_steamsync::builtin_baseline::create();
    // 补充额外 17 个 group（共 27 个），其中包含 settings 与 gameactions 块以及 action_layers。
    for idx in 100..117 {
        let mut g = VdfNode::block("group");
        g.add_scalar("id", idx.to_string());
        g.add_scalar("mode", "joystick_move");
        g.add_scalar("name", "");
        g.add_scalar("description", "");
        g.add_block("inputs")
            .add_block("edge")
            .add_block("activators")
            .add_block("Full_Press")
            .add_block("bindings")
            .add_scalar("binding", "xinput_button A");
        g.add_block("settings").add_scalar("deadzone", "100");
        g.add_block("gameactions").add_scalar("action", "Move");
        root.add(g);
    }
    if let Some(layers) = root.find_block_mut("action_layers") {
        layers.add_block("layer_1").add_scalar("title", "Layer1");
    }
    root
}

#[test]
fn vdf_parse_file_handles_utf8_bom() {
    let temp = TempDirGuard::new("bom");
    let bom_file = temp.path.join("bom-test.vdf");
    let mut bytes = vec![0xEF, 0xBB, 0xBF];
    bytes.extend_from_slice("\"root\"\n{\n\t\"k\"\t\t\"v\"\n}\n".as_bytes());
    fs::write(&bom_file, &bytes).unwrap();

    let parsed = vdf::parse_file(&bom_file).expect("应当成功解析带 UTF-8 BOM 的 VDF 文件");
    assert_eq!(parsed.get_scalar("k"), Some("v"));
}

#[test]
fn profile_defaults_and_json_camel_case_serialization() {
    let profile = SteamSyncProfile::create_default();
    assert_eq!(profile.template_title, DEFAULT_TEMPLATE_TITLE);
    assert_eq!(profile.controller_type, TRITON_CONTROLLER_TYPE);
    assert_eq!(profile.bindings.len(), 10);
    assert_eq!(
        BINDING_INPUT_NAMES.join(","),
        "R1,L1,A,B,X,Y,DPadUp,DPadDown,DPadLeft,DPadRight"
    );

    for &(input, action, _, _, _) in EXPECTED_DEFAULTS {
        assert_eq!(profile.bindings.get(input).map(String::as_str), Some(action));
    }
    assert_eq!(profile.left_trackpad_mode, SteamTrackpadMode::ScrollWheel2D);
    assert_eq!(profile.right_trackpad_mode, SteamTrackpadMode::Mouse);

    let json = serde_json::to_value(&profile).unwrap();
    assert_eq!(json["templateTitle"], DEFAULT_TEMPLATE_TITLE);
    assert_eq!(json["controllerType"], TRITON_CONTROLLER_TYPE);
    assert_eq!(json["leftTrackpadMode"], "ScrollWheel2D");
    assert_eq!(json["rightTrackpadMode"], "Mouse");
}

#[test]
fn generate_triton_template_mapped_fallback_and_validation() {
    let temp = TempDirGuard::new("mapped-fallback");
    let profile = SteamSyncProfile::create_default();
    let missing_path = temp.path.join("missing-baseline.vdf");

    let text = generate_triton_template_vdf(&profile, Some(&missing_path)).unwrap();
    assert!(!missing_path.exists());
    assert!(text.len() > 1000);
    assert!(text.ends_with("}\n"));

    let root = vdf::parse(&text).unwrap();
    assert_eq!(root.key, "controller_mappings");
    assert_eq!(root.get_scalar("controller_type"), Some("controller_triton"));
    assert_eq!(root.get_scalar("title"), Some(DEFAULT_TEMPLATE_TITLE));
    assert_eq!(root.find_all("group").count(), 10);
    assert_eq!(root.find_all("preset").count(), 2);

    for &(input, _, binding, source, vdf_input) in EXPECTED_DEFAULTS {
        assert_eq!(
            read_full_press_binding(&root, source, vdf_input),
            binding,
            "槽位 {input} 映射不正确"
        );
    }

    assert_eq!(
        get_active_group(&root, "left_trackpad").get_scalar("mode"),
        Some("scrollwheel")
    );
    assert_eq!(
        get_active_group(&root, "right_trackpad").get_scalar("mode"),
        Some("absolute_mouse")
    );

    // 交换触摸板模式
    let mut swapped = profile.clone();
    swapped.left_trackpad_mode = SteamTrackpadMode::Mouse;
    swapped.right_trackpad_mode = SteamTrackpadMode::ScrollWheel2D;
    let swapped_root =
        vdf::parse(&generate_triton_template_vdf(&swapped, Some(&missing_path)).unwrap()).unwrap();
    let left_group = get_active_group(&swapped_root, "left_trackpad");
    let right_group = get_active_group(&swapped_root, "right_trackpad");
    assert_eq!(left_group.get_scalar("mode"), Some("absolute_mouse"));
    assert_eq!(right_group.get_scalar("mode"), Some("scrollwheel"));
    assert_eq!(read_click_binding(left_group), "mouse_button LEFT");
    assert_eq!(
        right_group
            .find_block("inputs")
            .unwrap()
            .find_block("scroll_clockwise")
            .unwrap()
            .find_block("activators")
            .unwrap()
            .find_block("Full_Press")
            .unwrap()
            .find_block("bindings")
            .unwrap()
            .get_scalar("binding"),
        Some("mouse_wheel SCROLL_DOWN")
    );

    // Disabled 触摸板模式
    let mut disabled = profile.clone();
    disabled.left_trackpad_mode = SteamTrackpadMode::Disabled;
    disabled.right_trackpad_mode = SteamTrackpadMode::Disabled;
    let disabled_root =
        vdf::parse(&generate_triton_template_vdf(&disabled, Some(&missing_path)).unwrap()).unwrap();
    assert_eq!(
        get_active_group(&disabled_root, "left_trackpad").get_scalar("mode"),
        Some("disabled")
    );
    assert_eq!(
        get_active_group(&disabled_root, "right_trackpad").get_scalar("mode"),
        Some("disabled")
    );

    // 非法配置拒绝
    let mut guessed = profile.clone();
    guessed
        .bindings
        .insert("X".to_string(), "Key:RightCtrl".to_string());
    assert!(matches!(
        generate_triton_template_vdf(&guessed, Some(&missing_path)),
        Err(SteamSyncError::InvalidArgument(_))
    ));

    let mut missing_slot = profile.clone();
    missing_slot.bindings.remove("Y");
    assert!(matches!(
        generate_triton_template_vdf(&missing_slot, Some(&missing_path)),
        Err(SteamSyncError::InvalidArgument(_))
    ));

    let mut unknown_slot = profile.clone();
    unknown_slot
        .bindings
        .insert("R2".to_string(), "Key:F1".to_string());
    assert!(matches!(
        generate_triton_template_vdf(&unknown_slot, Some(&missing_path)),
        Err(SteamSyncError::InvalidArgument(_))
    ));

    let mut dup_case = profile.clone();
    dup_case
        .bindings
        .insert("a".to_string(), "Key:Tab".to_string());
    assert!(matches!(
        generate_triton_template_vdf(&dup_case, Some(&missing_path)),
        Err(SteamSyncError::InvalidArgument(_))
    ));

    let mut empty_title = profile.clone();
    empty_title.template_title = "   ".to_string();
    assert!(matches!(
        generate_triton_template_vdf(&empty_title, Some(&missing_path)),
        Err(SteamSyncError::InvalidArgument(_))
    ));

    let mut wrong_ct = profile.clone();
    wrong_ct.controller_type = "controller_neptune".to_string();
    assert!(matches!(
        generate_triton_template_vdf(&wrong_ct, Some(&missing_path)),
        Err(SteamSyncError::InvalidArgument(_))
    ));
}

#[test]
fn sync_template_mapped_dry_run_and_atomic_write() {
    let temp = TempDirGuard::new("sync-mapped");
    let steam_root = temp.path.join("sync-steam");
    fs::create_dir_all(&steam_root).unwrap();

    let profile = SteamSyncProfile::create_default();
    let template_dir = steam_root.join("controller_base").join("templates");
    let expected_target = template_dir.join(DEFAULT_TEMPLATE_FILE_NAME);

    // dry-run：不建目录、不写盘
    let dry = sync_template_to_steam(
        &profile,
        true,
        Some(&steam_root),
        None,
        SteamTemplateMode::Mapped,
    )
    .unwrap();
    assert!(dry.dry_run);
    assert!(!dry.written);
    assert!(dry.verified);
    assert_eq!(Path::new(&dry.target_path), expected_target);
    assert!(dry.generated_vdf.contains("controller_mappings"));
    assert!(dry.diff_summary.contains("RIGHT_CONTROL"));
    assert!(dry.diff_summary.contains("mouse_button LEFT"));
    assert!(dry.baseline_source.contains("内置最小合法基线"));
    assert!(dry.warnings.iter().any(|w| w.contains("内置最小合法基线")));
    assert_eq!(dry.applied_bindings.len(), 10);
    assert_eq!(dry.applied_trackpad_modes.len(), 2);
    assert!(!expected_target.exists());
    assert!(!steam_root.join("controller_base").exists());

    // 校验 JSON camelCase 与 enum PascalCase 输出
    let dry_json = serde_json::to_value(&dry).unwrap();
    assert_eq!(dry_json["templateMode"], "Mapped");
    assert_eq!(dry_json["dryRun"], true);
    assert_eq!(dry_json["written"], false);
    assert!(dry_json["appliedBindings"][0]["location"]
        .as_str()
        .unwrap()
        .starts_with("Default/group["));

    // 正式原子写入
    let write = sync_template_to_steam(
        &profile,
        false,
        Some(&steam_root),
        None,
        SteamTemplateMode::Mapped,
    )
    .unwrap();
    assert!(write.written);
    assert!(!write.dry_run);
    assert!(write.verified);
    assert!(expected_target.is_file());

    let bytes = fs::read(&expected_target).unwrap();
    assert!(!bytes.starts_with(&[0xEF, 0xBB, 0xBF]), "应当无 BOM 写入");
    assert_eq!(String::from_utf8(bytes).unwrap(), write.generated_vdf);

    let files_after: Vec<_> = fs::read_dir(&template_dir)
        .unwrap()
        .flatten()
        .map(|e| e.file_name().to_string_lossy().into_owned())
        .collect();
    assert_eq!(files_after, vec![DEFAULT_TEMPLATE_FILE_NAME.to_string()]);

    // dry-run 不覆盖已有文件
    let mut preview_only = profile.clone();
    preview_only.template_title = "不得写入的预览标题".to_string();
    let before_bytes = fs::read(&expected_target).unwrap();
    let dry_existing = sync_template_to_steam(
        &preview_only,
        true,
        Some(&steam_root),
        None,
        SteamTemplateMode::Mapped,
    )
    .unwrap();
    assert!(dry_existing.generated_vdf.contains("不得写入的预览标题"));
    assert!(!dry_existing.written);
    assert_eq!(fs::read(&expected_target).unwrap(), before_bytes);

    // 二次覆盖写入 + 自定义文件名 + 自动补 .vdf + 拒绝越权路径
    let mut overwrite_profile = profile.clone();
    overwrite_profile.template_title = "Steam Controller 桌面鼠标（二次写入）".to_string();
    let overwrite = sync_template_to_steam(
        &overwrite_profile,
        false,
        Some(&steam_root),
        None,
        SteamTemplateMode::Mapped,
    )
    .unwrap();
    assert!(overwrite.written && overwrite.verified);
    assert_eq!(
        vdf::parse_file(&expected_target)
            .unwrap()
            .get_scalar("title"),
        Some("Steam Controller 桌面鼠标（二次写入）")
    );

    let no_ext = sync_template_to_steam(
        &profile,
        true,
        Some(&steam_root),
        Some("no_ext_name"),
        SteamTemplateMode::Mapped,
    )
    .unwrap();
    assert!(no_ext.target_path.ends_with("no_ext_name.vdf"));

    assert!(matches!(
        sync_template_to_steam(
            &profile,
            true,
            Some(&steam_root),
            Some(r"..\escape.vdf"),
            SteamTemplateMode::Mapped
        ),
        Err(SteamSyncError::InvalidArgument(_))
    ));
    assert!(matches!(
        sync_template_to_steam(
            &profile,
            true,
            Some(&steam_root),
            Some("sub/evil.vdf"),
            SteamTemplateMode::Mapped
        ),
        Err(SteamSyncError::InvalidArgument(_))
    ));
    assert!(matches!(
        sync_template_to_steam(
            &profile,
            true,
            Some(&temp.path.join("不存在-steam")),
            None,
            SteamTemplateMode::Mapped
        ),
        Err(SteamSyncError::SteamDirNotFound(_))
    ));
}

#[test]
fn blank_passthrough_requires_real_baseline_and_zeros_all_27_groups() {
    let temp = TempDirGuard::new("blank-mode");
    let profile = SteamSyncProfile::create_default();

    // 1) 显式基线不存在：fail-closed 报错
    let missing_baseline = temp.path.join("missing-desktop_neptune.vdf");
    assert!(matches!(
        generate_blank_template_vdf(Some(&missing_baseline)),
        Err(SteamSyncError::BaselineNotFound(_))
    ));

    // 2) Steam 目录缺少 desktop_neptune.vdf：绝不用内置骨架，写入零文件
    let no_baseline_steam = temp.path.join("blank-no-baseline");
    fs::create_dir_all(&no_baseline_steam).unwrap();
    assert!(matches!(
        sync_template_to_steam(
            &profile,
            true,
            Some(&no_baseline_steam),
            None,
            SteamTemplateMode::BlankPassthrough
        ),
        Err(SteamSyncError::BaselineNotFound(_))
    ));
    assert_eq!(snapshot_files(&no_baseline_steam).len(), 0);

    // 3) 合成完整 27-group 基线验证清零逻辑（不依赖本机 Steam 安装也能完整跑通）
    let synth_steam = temp.path.join("blank-synth-steam");
    let synth_base = synth_steam.join("controller_base");
    fs::create_dir_all(&synth_base).unwrap();
    let synth_baseline_path = synth_base.join("desktop_neptune.vdf");
    let synth_baseline_ast = build_synthetic_27_group_baseline();
    fs::write(&synth_baseline_path, vdf::serialize(&synth_baseline_ast)).unwrap();

    let blank_text = generate_blank_template_vdf(Some(&synth_baseline_path)).unwrap();
    let blank_root = vdf::parse(&blank_text).unwrap();
    assert_eq!(blank_root.get_scalar("title"), Some(BLANK_TEMPLATE_TITLE));
    assert_eq!(
        blank_root.get_scalar("controller_type"),
        Some(TRITON_CONTROLLER_TYPE)
    );

    let groups: Vec<&VdfNode> = blank_root
        .find_all("group")
        .filter(|n| n.is_block())
        .collect();
    assert_eq!(groups.len(), 27);
    assert!(groups
        .iter()
        .all(|g| g.get_scalar("mode") == Some("disabled")));
    assert!(groups.iter().all(|g| {
        g.find_block("inputs").is_none()
            && g.find_block("settings").is_none()
            && g.find_block("gameactions").is_none()
    }));

    let tokens = [
        "key_press",
        "mouse_button",
        "mouse_wheel",
        "xinput_button",
        "controller_action",
    ];
    for desc in blank_root.descendants() {
        assert_ne!(desc.key, "binding", "全树不应残留 binding 节点");
    }
    for token in tokens {
        assert!(
            !blank_text.to_ascii_lowercase().contains(token),
            "清零文本不应包含 {token}"
        );
    }

    let action_layers = blank_root.find_block("action_layers").unwrap();
    assert!(action_layers.children.is_empty());
    let settings = blank_root.find_block("settings").unwrap();
    assert_eq!(settings.get_scalar("left_trackpad_mode"), Some("0"));
    assert_eq!(settings.get_scalar("right_trackpad_mode"), Some("0"));

    // dry-run & 正式写入
    let dry = sync_template_to_steam(
        &profile,
        true,
        Some(&synth_steam),
        None,
        SteamTemplateMode::BlankPassthrough,
    )
    .unwrap();
    assert!(dry.dry_run && !dry.written && dry.verified);
    assert_eq!(dry.template_mode, SteamTemplateMode::BlankPassthrough);
    assert!(dry.target_path.ends_with(BLANK_TEMPLATE_FILE_NAME));
    assert!(dry.warnings.is_empty());
    assert!(dry.applied_bindings.is_empty());
    assert!(dry.applied_trackpad_modes.is_empty());
    assert!(dry.diff_summary.contains("disabled") && dry.diff_summary.contains("27"));
    assert!(dry.next_step_guide.iter().any(|s| s.contains("OffOnlyInGame")));
    assert!(!synth_base.join("templates").exists());

    let write = sync_template_to_steam(
        &profile,
        false,
        Some(&synth_steam),
        None,
        SteamTemplateMode::BlankPassthrough,
    )
    .unwrap();
    assert!(write.written && write.verified);
    assert_eq!(
        fs::read_to_string(&write.target_path).unwrap(),
        dry.generated_vdf
    );

    // 验证 JSON 枚举序列化
    let write_json = serde_json::to_value(&write).unwrap();
    assert_eq!(write_json["templateMode"], "BlankPassthrough");
}

#[test]
fn inspect_synthetic_steam_dir_and_is_effectively_blank() {
    let temp = TempDirGuard::new("inspect-synth");
    let inspect_steam = temp.path.join("inspect-steam");
    let config_dir = inspect_steam
        .join("steamapps")
        .join("common")
        .join("Steam Controller Configs")
        .join("42")
        .join("config");
    let app_dir = config_dir.join("413080");
    fs::create_dir_all(&app_dir).unwrap();
    fs::create_dir_all(inspect_steam.join("config")).unwrap();

    // 生成一个 controller_neptune 布局且故意写入不支持的 controller_action SHOW_KEYBOARD + UTF-8 BOM
    let profile = SteamSyncProfile::create_default();
    let base_text =
        generate_triton_template_vdf(&profile, Some(&temp.path.join("not-exist.vdf"))).unwrap();
    let mut layout_root = vdf::parse(&base_text).unwrap();
    layout_root.set_scalar("controller_type", "controller_neptune");
    layout_root.set_scalar("title", "旧 Neptune 桌面（诊断用）");
    // 修改 group 0 的 button_x
    if let Some(group0) = layout_root
        .children
        .iter_mut()
        .find(|n| n.key == "group" && n.get_scalar("id") == Some("0"))
    {
        let bindings = group0
            .find_block_mut("inputs")
            .unwrap()
            .find_block_mut("button_x")
            .unwrap()
            .find_block_mut("activators")
            .unwrap()
            .find_block_mut("Full_Press")
            .unwrap()
            .find_block_mut("bindings")
            .unwrap();
        bindings.children.clear();
        bindings.add_scalar("binding", "controller_action SHOW_KEYBOARD");
    }
    let layout_text = vdf::serialize(&layout_root);
    let mut bom_bytes = vec![0xEF, 0xBB, 0xBF];
    bom_bytes.extend_from_slice(layout_text.as_bytes());
    let layout_path = app_dir.join("controller_neptune.vdf");
    fs::write(&layout_path, &bom_bytes).unwrap();

    let triton_cs = "\"controller_config\"\n{\n\t\"1145350\"\n\t{\n\t\t\"autosave\"\t\t\"1\"\n\t}\n\t\"413080\"\n\t{\n\t\t\"autosave\"\t\t\"1\"\n\t}\n}\n";
    let neptune_cs = "\"controller_config\"\n{\n\t\"413080\"\n\t{\n\t\t\"autosave\"\t\t\"1\"\n\t}\n}\n";
    let login_users = "\"users\"\n{\n\t\"76561197960265770\"\n\t{\n\t\t\"AccountName\"\t\t\"tester\"\n\t\t\"AutoLogin\"\t\t\"1\"\n\t}\n}\n";

    fs::write(config_dir.join("configset_controller_triton.vdf"), triton_cs).unwrap();
    fs::write(config_dir.join("configset_controller_neptune.vdf"), neptune_cs).unwrap();
    fs::write(inspect_steam.join("config").join("loginusers.vdf"), login_users).unwrap();

    let report = inspect_current_desktop_layouts(Some(&inspect_steam));
    assert!(report.steam_directory_exists);
    assert_eq!(report.account_ids, vec!["42"]);
    assert_eq!(report.current_account_id.as_deref(), Some("42"));
    assert_eq!(report.current_account_name.as_deref(), Some("tester"));
    assert!(report.triton_config_set_present);
    assert_eq!(report.triton_config_set_entry_count, 2);
    assert!(report.triton_config_set_has_413080_entry);
    assert_eq!(report.config_sets.len(), 2);
    assert_eq!(report.layouts.len(), 1);
    assert_eq!(
        report.actual_controller_type.as_deref(),
        Some("controller_neptune")
    );
    assert!(!report.effective_layout_is_triton);
    assert!(!report.effective_layout_is_blank);
    assert_eq!(report.key_summaries.len(), 10);
    assert!(report
        .unsupported_items
        .iter()
        .any(|s| s.contains("button_x")));
    assert!(report
        .unsupported_items
        .iter()
        .any(|s| s.contains("controller_type 不匹配")));
    assert!(report
        .warnings
        .iter()
        .any(|s| s.contains("没有 controller_triton 桌面布局")));

    // 校验 JSON 字段命名（has413080Entry / entry413080Summary / isMapped）
    let report_json = serde_json::to_value(&report).unwrap();
    assert_eq!(report_json["tritonConfigSetHas413080Entry"], true);
    assert_eq!(report_json["configSets"][1]["has413080Entry"], true);
    assert_eq!(report_json["configSets"][1]["entry413080Summary"], "autosave=1");

    // 校验 IsEffectivelyBlank：全部 group disabled 但残留 binding 时必须为 false
    let synth_baseline_path = temp.path.join("synth-baseline.vdf");
    fs::write(
        &synth_baseline_path,
        vdf::serialize(&build_synthetic_27_group_baseline()),
    )
    .unwrap();
    let blank_text = generate_blank_template_vdf(Some(&synth_baseline_path)).unwrap();
    let triton_layout_path = app_dir.join("controller_triton.vdf");
    fs::write(&triton_layout_path, &blank_text).unwrap();

    let blank_report = inspect_current_desktop_layouts(Some(&inspect_steam));
    assert!(blank_report.effective_layout_is_triton);
    assert!(blank_report.effective_layout_is_blank);
    let triton_scan = blank_report
        .layouts
        .iter()
        .find(|l| l.file_name == "controller_triton.vdf")
        .unwrap();
    assert!(triton_scan.is_effectively_blank);
    assert_eq!(triton_scan.enabled_group_count, 0);
    assert!(triton_scan.non_disabled_groups.is_empty());

    let mut leftover = vdf::parse(&blank_text).unwrap();
    leftover.add_scalar("binding", "key_press A");
    fs::write(&triton_layout_path, vdf::serialize(&leftover)).unwrap();
    let leftover_report = inspect_current_desktop_layouts(Some(&inspect_steam));
    let leftover_scan = leftover_report
        .layouts
        .iter()
        .find(|l| l.file_name == "controller_triton.vdf")
        .unwrap();
    assert_eq!(leftover_scan.enabled_group_count, 0);
    assert!(!leftover_scan.is_effectively_blank);
    assert!(!leftover_report.effective_layout_is_blank);

    // 不存在目录不应 panic
    let missing = inspect_current_desktop_layouts(Some(&temp.path.join("no-such-steam")));
    assert!(!missing.steam_directory_exists);
    assert!(!missing.warnings.is_empty());
}

#[test]
fn inspect_serial_configset_detects_missing_and_present_serial_layout() {
    let temp = TempDirGuard::new("serial-inspect");
    let serial_steam = temp.path.join("serial-steam");
    let config_dir = serial_steam
        .join("steamapps")
        .join("common")
        .join("Steam Controller Configs")
        .join("42")
        .join("config");
    let app_dir = config_dir.join("413080");
    fs::create_dir_all(&app_dir).unwrap();
    fs::create_dir_all(serial_steam.join("config")).unwrap();

    fs::write(
        serial_steam.join("config").join("loginusers.vdf"),
        "\"users\"\n{\n\t\"76561197960265770\"\n\t{\n\t\t\"AccountName\"\t\t\"tester\"\n\t\t\"AutoLogin\"\t\t\"1\"\n\t}\n}\n",
    )
    .unwrap();
    fs::write(
        config_dir.join("configset_TST0000000001.vdf"),
        "\"controller_config\"\n{\n\t\"413080\"\n\t{\n\t\t\"autosave\"\t\t\"1\"\n\t}\n}\n",
    )
    .unwrap();

    let profile = SteamSyncProfile::create_default();
    let mapped_vdf =
        generate_triton_template_vdf(&profile, Some(&temp.path.join("missing.vdf"))).unwrap();
    fs::write(app_dir.join("controller_triton.vdf"), &mapped_vdf).unwrap();

    // 1) 缺少 413080\TST0000000001.vdf：必须告警提示 Steam 会回退到内置 steamdesktop.vdf
    let missing_report = inspect_current_desktop_layouts(Some(&serial_steam));
    let serial_scan = missing_report
        .config_sets
        .iter()
        .find(|s| s.file_name == "configset_TST0000000001.vdf")
        .expect("应当扫描到 configset_TST0000000001.vdf");
    assert_eq!(
        serial_scan.serial_number_hint.as_deref(),
        Some("TST0000000001")
    );
    assert_eq!(serial_scan.controller_type_hint, None);
    assert!(serial_scan.has_413080_entry);
    assert!(
        missing_report.warnings.iter().any(|w| {
            w.contains("configset_TST0000000001.vdf")
                && w.contains(r"413080\TST0000000001.vdf")
                && w.contains("steamdesktop.vdf")
        }),
        "缺少序列号布局时必须发出回退 steamdesktop.vdf 警告，实际 warnings: {:?}",
        missing_report.warnings
    );

    // 2) 补齐 413080\TST0000000001.vdf（controller_triton）：优先作为有效布局识别，且不再告警
    let serial_layout_path = app_dir.join("TST0000000001.vdf");
    fs::write(&serial_layout_path, &mapped_vdf).unwrap();

    let matched_report = inspect_current_desktop_layouts(Some(&serial_steam));
    assert_eq!(
        matched_report.effective_layout_path.as_deref(),
        Some(serial_layout_path.to_string_lossy().as_ref())
    );
    assert!(matched_report.effective_layout_is_triton);
    assert_eq!(
        matched_report.actual_controller_type.as_deref(),
        Some("controller_triton")
    );
    assert!(
        !matched_report
            .warnings
            .iter()
            .any(|w| w.contains("steamdesktop.vdf")),
        "补齐序列号布局后不应再报 steamdesktop.vdf 回退警告"
    );
    assert!(
        !matched_report
            .warnings
            .iter()
            .any(|w| w.contains("未找到 configset_controller_triton.vdf")),
        "序列号 Triton 布局命中时不应误报缺少 configset_controller_triton.vdf"
    );
}

#[test]
fn detect_steam_install_dir_accepts_injected_registry_hint() {
    let temp = TempDirGuard::new("registry-probe");
    let custom_steam = temp.path.join("MySteam");
    fs::create_dir_all(&custom_steam).unwrap();

    let forward_slashed = custom_steam.to_string_lossy().replace('\\', "/");
    let detected = detect_steam_install_dir_with(|| SteamRegistryHint {
        steam_path: Some(forward_slashed),
        steam_exe: None,
    });
    assert_eq!(detected.as_deref(), Some(custom_steam.as_path()));

    let exe_path = custom_steam.join("steam.exe").to_string_lossy().into_owned();
    let detected_from_exe = detect_steam_install_dir_with(|| SteamRegistryHint {
        steam_path: None,
        steam_exe: Some(exe_path),
    });
    assert_eq!(detected_from_exe.as_deref(), Some(custom_steam.as_path()));
}

#[test]
fn readonly_local_steam_controller_base_and_desktop_inspection() {
    let controller_base = Path::new(LOCAL_STEAM_DIR).join("controller_base");
    if !controller_base.is_dir() {
        return;
    }

    // 1) 只读解析 desktop_neptune.vdf 与全部 *.vdf 样本
    let baseline_path = controller_base.join("desktop_neptune.vdf");
    if baseline_path.is_file() {
        let root = vdf::parse_file(&baseline_path).expect("解析本机 desktop_neptune.vdf 失败");
        assert_eq!(root.key, "controller_mappings");
        assert_eq!(root.find_all("group").count(), 27);
        assert_eq!(root.find_all("preset").count(), 2);
        assert_eq!(
            root.descendants()
                .iter()
                .filter(|n| n.key == "binding")
                .count(),
            58
        );
        assert_eq!(
            root.descendants()
                .iter()
                .filter(|n| n.key == "Full_Press")
                .count(),
            45
        );
        assert_eq!(
            root.get_scalar("controller_type"),
            Some("controller_neptune")
        );

        let roundtripped = vdf::parse(&vdf::serialize(&root)).unwrap();
        assert!(roundtripped.deep_equals(&root));

        // 基于真实 desktop_neptune.vdf 生成 Mapped 模板并验证 Gamepad 动作集与无关组原样保留
        let profile = SteamSyncProfile::create_default();
        let mapped_text = generate_triton_template_vdf(&profile, Some(&baseline_path)).unwrap();
        assert_eq!(
            generate_triton_template_vdf(&profile, None).unwrap(),
            mapped_text,
            "baseline 为 None 时应当优先读取本机 desktop_neptune.vdf"
        );
        let mapped_root = vdf::parse(&mapped_text).unwrap();
        assert_eq!(mapped_root.find_all("group").count(), 27);
        assert_eq!(mapped_root.find_all("preset").count(), 2);
        assert_eq!(
            mapped_root
                .descendants()
                .iter()
                .filter(|n| n.key == "binding")
                .count(),
            58
        );
        assert_eq!(
            mapped_root
                .descendants()
                .iter()
                .filter(|n| n.key == "Full_Press")
                .count(),
            45
        );
        assert!(mapped_root
            .find_block("actions")
            .unwrap()
            .deep_equals(root.find_block("actions").unwrap()));
        assert!(mapped_root
            .find_block("settings")
            .unwrap()
            .deep_equals(root.find_block("settings").unwrap()));
        for &(input, _, binding, source, vdf_input) in EXPECTED_DEFAULTS {
            assert_eq!(
                read_full_press_binding(&mapped_root, source, vdf_input),
                binding,
                "真实基线 Mapped 槽位 {input} 应为 {binding}"
            );
        }
        assert_eq!(read_full_press_binding(&mapped_root, "switch", "button_escape"), "key_press ESCAPE");
        assert_eq!(read_full_press_binding(&mapped_root, "switch", "button_menu"), "key_press TAB");

        // 基于真实 desktop_neptune.vdf 生成 BlankPassthrough 验证 27 group 全清零且骨架深层等价
        let blank_text = generate_blank_template_vdf(Some(&baseline_path)).unwrap();
        let blank_root = vdf::parse(&blank_text).unwrap();
        let groups: Vec<&VdfNode> = blank_root
            .find_all("group")
            .filter(|n| n.is_block())
            .collect();
        assert_eq!(groups.len(), 27);
        assert!(groups
            .iter()
            .all(|g| g.get_scalar("mode") == Some("disabled") && g.children.len() == 4));
        assert!(blank_root
            .find_block("actions")
            .unwrap()
            .deep_equals(root.find_block("actions").unwrap()));
        let blank_presets: Vec<&VdfNode> = blank_root.find_all("preset").filter(|n| n.is_block()).collect();
        let base_presets: Vec<&VdfNode> = root.find_all("preset").filter(|n| n.is_block()).collect();
        assert_eq!(blank_presets.len(), base_presets.len());
        assert!(blank_presets
            .iter()
            .zip(base_presets.iter())
            .all(|(a, b)| a.deep_equals(b)));
    }

    let mut vdf_files = Vec::new();
    collect_vdf_files_recursive(&controller_base, &mut vdf_files);
    assert!(
        vdf_files.len() >= 50,
        "controller_base 下样本过少：{}",
        vdf_files.len()
    );
    for file in &vdf_files {
        let parsed = vdf::parse_file(file)
            .unwrap_or_else(|e| panic!("只读解析真实 VDF 失败 ({}): {e}", file.display()));
        assert!(!parsed.key.is_empty());
    }

    // 2) 本机 Steam 目录默认探测与只读巡检（校验零文件修改）
    let detected = detect_steam_install_dir();
    assert!(detected.is_some());
    let steam_root = Path::new(LOCAL_STEAM_DIR);
    let configs_root = steam_root
        .join("steamapps")
        .join("common")
        .join("Steam Controller Configs");
    if configs_root.is_dir() {
        let before = snapshot_files(&configs_root);
        let report = inspect_current_desktop_layouts(Some(steam_root));
        let after = snapshot_files(&configs_root);

        assert_eq!(before, after, "只读巡检绝不能改动真实 Steam 目录中的任何文件");
        assert!(report.steam_directory_exists);
        assert!(report.current_account_id.is_some());
        assert!(!report.layouts.is_empty());
        assert!(
            report.effective_layout_is_blank,
            "期望本机当前桌面布局为清零状态 (effective_layout_is_blank=true)，实际 report warnings: {:?}",
            report.warnings
        );
    }
}

#[test]
fn neptune_blank_template_disables_all_except_view_show_keyboard() {
    use desk_steamsync::{
        generate_neptune_blank_template_vdf, sync_template_to_steam, SteamSyncProfile,
        SteamTemplateMode, NEPTUNE_BLANK_TEMPLATE_FILE_NAME, NEPTUNE_BLANK_TEMPLATE_TITLE,
        NEPTUNE_CONTROLLER_TYPE,
    };

    let tmp = TempDirGuard::new("neptune-blank");
    let controller_base = tmp.path.join("controller_base");
    fs::create_dir_all(&controller_base).unwrap();
    let baseline_path = controller_base.join("desktop_neptune.vdf");

    // 复用内置最小合法基线作为测试用真实基线样本（包含 group 7 switch active）
    let sample = desk_steamsync::builtin_baseline::create();
    fs::write(&baseline_path, vdf::serialize(&sample)).unwrap();

    let vdf_text = generate_neptune_blank_template_vdf(Some(&baseline_path))
        .expect("应成功生成 Steam Deck 清零模板");
    let parsed = vdf::parse(&vdf_text).unwrap();
    assert_eq!(parsed.get_scalar("controller_type"), Some(NEPTUNE_CONTROLLER_TYPE));
    assert_eq!(parsed.get_scalar("title"), Some(NEPTUNE_BLANK_TEMPLATE_TITLE));

    // 通过 sync_template_to_steam 写入并回读校验
    let result = sync_template_to_steam(
        &SteamSyncProfile::default(),
        false,
        Some(&tmp.path),
        None,
        SteamTemplateMode::BlankNeptuneViewKeyboard,
    )
    .expect("sync_template_to_steam(BlankNeptuneViewKeyboard) 应成功");
    assert!(result.written);
    assert!(result.verified);
    assert!(result.target_path.ends_with(NEPTUNE_BLANK_TEMPLATE_FILE_NAME));
    assert_eq!(result.applied_bindings.len(), 1);
    assert_eq!(result.applied_bindings[0].input, "View");
    assert_eq!(
        result.applied_bindings[0].binding_text,
        "controller_action SHOW_KEYBOARD"
    );
}

#[test]
fn macos_steam_app_bundle_controller_base_path_splitting() {
    use desk_steamsync::{
        resolve_controller_base_dir, sync_template_to_steam, SteamSyncProfile, SteamTemplateMode,
        BLANK_TEMPLATE_FILE_NAME,
    };

    let tmp = TempDirGuard::new("macos-app-bundle");
    // 模拟 macOS 真实目录拆分：数据根在 Steam/，controller_base 在 Steam.AppBundle/Steam/Contents/MacOS/controller_base
    let bundle_cb = tmp
        .path
        .join("Steam.AppBundle")
        .join("Steam")
        .join("Contents")
        .join("MacOS")
        .join("controller_base");
    fs::create_dir_all(&bundle_cb).unwrap();
    let sample = desk_steamsync::builtin_baseline::create();
    fs::write(bundle_cb.join("desktop_neptune.vdf"), vdf::serialize(&sample)).unwrap();

    assert_eq!(resolve_controller_base_dir(&tmp.path), bundle_cb);

    let result = sync_template_to_steam(
        &SteamSyncProfile::default(),
        false,
        Some(&tmp.path),
        None,
        SteamTemplateMode::BlankPassthrough,
    )
    .expect("macOS Steam.AppBundle 路径下生成 Blank 模板应成功");

    assert!(result.written);
    assert!(result.verified);
    assert!(result.target_path.contains("Steam.AppBundle"));
    assert!(result.target_path.ends_with(BLANK_TEMPLATE_FILE_NAME));
}
