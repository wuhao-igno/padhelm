//! Steam Desktop Layout VDF 同步服务：只读巡检、基于基线生成 `triton` 模板、原子写入并回读校验。
//!
//! 所有 Steam 目录操作在 `dry_run=true` 模式下均为纯只读；正式写入只落在
//! `<Steam>\controller_base\templates\` 下，绝不触碰 `413080` 的云同步 autosave。

use std::collections::{BTreeMap, HashMap, HashSet};
use std::env;
use std::fs::{self, OpenOptions};
use std::io::Write;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering};

use crate::builtin_baseline::{self, create_activator_input};
use crate::error::SteamSyncError;
use crate::key_token_map;
use crate::models::{
    AppliedBinding, AppliedTrackpadMode, SteamConfigSetScan, SteamDesktopLayoutReport,
    SteamDesktopLayoutScan, SteamKeyBindingSummary, SteamRegistryHint, SteamSyncProfile,
    SteamSyncResult, SteamTemplateMode, SteamTrackpadMode, BINDING_INPUT_NAMES,
    BLANK_TEMPLATE_TITLE, NEPTUNE_BLANK_TEMPLATE_TITLE, NEPTUNE_CONTROLLER_TYPE,
    TRITON_CONTROLLER_TYPE,
};
use crate::vdf::{self, VdfNode};

/// 默认输出文件名：`<Steam>\controller_base\templates\controller_triton_desk_mouse.vdf`。
pub const DEFAULT_TEMPLATE_FILE_NAME: &str = "controller_triton_desk_mouse.vdf";

/// 清零模板的默认输出文件名：`<Steam>\controller_base\templates\controller_triton_desk_mouse_blank.vdf`。
pub const BLANK_TEMPLATE_FILE_NAME: &str = "controller_triton_desk_mouse_blank.vdf";

/// Steam Deck 专用清零模板的默认输出文件名：`<Steam>/controller_base/templates/controller_neptune_desk_mouse_blank.vdf`。
pub const NEPTUNE_BLANK_TEMPLATE_FILE_NAME: &str = "controller_neptune_desk_mouse_blank.vdf";

/// Steam Controller 桌面配置的 appid。
pub const DESKTOP_APP_ID: &str = "413080";

const STEAM_ID64_BASE: i64 = 76_561_197_960_265_728;

static TEMP_FILE_SEQ: AtomicU64 = AtomicU64::new(1);

#[derive(Clone, Copy)]
struct BindingTarget {
    input: &'static str,
    vdf_input: &'static str,
    source: &'static str,
}

const BINDING_TARGETS: &[BindingTarget] = &[
    BindingTarget {
        input: "R1",
        vdf_input: "right_bumper",
        source: "switch",
    },
    BindingTarget {
        input: "L1",
        vdf_input: "left_bumper",
        source: "switch",
    },
    BindingTarget {
        input: "A",
        vdf_input: "button_a",
        source: "button_diamond",
    },
    BindingTarget {
        input: "B",
        vdf_input: "button_b",
        source: "button_diamond",
    },
    BindingTarget {
        input: "X",
        vdf_input: "button_x",
        source: "button_diamond",
    },
    BindingTarget {
        input: "Y",
        vdf_input: "button_y",
        source: "button_diamond",
    },
    BindingTarget {
        input: "DPadUp",
        vdf_input: "dpad_north",
        source: "dpad",
    },
    BindingTarget {
        input: "DPadDown",
        vdf_input: "dpad_south",
        source: "dpad",
    },
    BindingTarget {
        input: "DPadLeft",
        vdf_input: "dpad_west",
        source: "dpad",
    },
    BindingTarget {
        input: "DPadRight",
        vdf_input: "dpad_east",
        source: "dpad",
    },
];

struct ResolvedAction {
    canonical_action: String,
    binding_text: String,
}

struct SourceBindingEntry {
    group_id: String,
    source: String,
    is_active: bool,
}

struct TemplateBuild {
    root: VdfNode,
    vdf_text: String,
    resolved_actions: HashMap<String, ResolvedAction>,
    applied_bindings: Vec<AppliedBinding>,
    trackpad_modes: Vec<AppliedTrackpadMode>,
    warnings: Vec<String>,
    baseline_source: String,
    diff_summary: String,
}

/// 探测 Steam 根目录：检查默认安装路径（`ProgramFiles(x86)\Steam`、`ProgramFiles\Steam`）。
/// 如需结合注册表 `HKCU\Software\Valve\Steam`，请使用 [`detect_steam_install_dir_with`]。
pub fn detect_steam_install_dir() -> Option<PathBuf> {
    detect_steam_install_dir_with(SteamRegistryHint::default)
}

/// 探测 Steam 根目录：优先采用注入回调提供的注册表探测结果（`SteamPath` / `SteamExe`），
/// 再回退 `ProgramFiles(x86)\Steam` 与 `ProgramFiles\Steam`。均不存在时返回 `None`。
pub fn detect_steam_install_dir_with<F>(registry_probe: F) -> Option<PathBuf>
where
    F: FnOnce() -> SteamRegistryHint,
{
    let mut candidates: Vec<String> = Vec::new();
    let hint = registry_probe();

    if let Some(steam_path) = hint.steam_path {
        candidates.push(steam_path);
    }
    if let Some(steam_exe) = hint.steam_exe {
        #[cfg(windows)]
        let replaced = steam_exe.replace('/', "\\");
        #[cfg(not(windows))]
        let replaced = steam_exe;
        if let Some(parent) = Path::new(&replaced).parent() {
            candidates.push(parent.to_string_lossy().into_owned());
        }
    }

    if let Some(pf_x86) = env::var_os("ProgramFiles(x86)") {
        let mut p = PathBuf::from(pf_x86);
        p.push("Steam");
        candidates.push(p.to_string_lossy().into_owned());
    } else if cfg!(windows) {
        candidates.push(r"C:\Program Files (x86)\Steam".to_string());
    }

    if let Some(pf) = env::var_os("ProgramFiles") {
        let mut p = PathBuf::from(pf);
        p.push("Steam");
        candidates.push(p.to_string_lossy().into_owned());
    } else if cfg!(windows) {
        candidates.push(r"C:\Program Files\Steam".to_string());
    }

    #[cfg(target_os = "macos")]
    if let Some(home) = env::var_os("HOME") {
        let home_path = PathBuf::from(home);
        candidates.push(
            home_path
                .join("Library")
                .join("Application Support")
                .join("Steam")
                .to_string_lossy()
                .into_owned(),
        );
    }

    #[cfg(all(unix, not(target_os = "macos")))]
    if let Some(home) = env::var_os("HOME") {
        let home_path = PathBuf::from(home);
        candidates.push(
            home_path
                .join(".local")
                .join("share")
                .join("Steam")
                .to_string_lossy()
                .into_owned(),
        );
        candidates.push(
            home_path
                .join(".steam")
                .join("steam")
                .to_string_lossy()
                .into_owned(),
        );
    }

    for candidate in candidates {
        if let Some(normalized) = normalize_steam_path(&candidate) {
            if normalized.is_dir() {
                return Some(normalized);
            }
        }
    }

    None
}

/// 解析指定 Steam 根目录对应的 `controller_base` 目录：
/// - Windows / Linux：`<steam_root>/controller_base`；
/// - macOS 自更新包：优先检查 `<steam_root>/controller_base`，不存在时自动回落
///   `<steam_root>/Steam.AppBundle/Steam/Contents/MacOS/controller_base`。
pub fn resolve_controller_base_dir(steam_root: &Path) -> PathBuf {
    let direct = steam_root.join("controller_base");
    if direct.is_dir() {
        return direct;
    }
    let mac_bundle = steam_root
        .join("Steam.AppBundle")
        .join("Steam")
        .join("Contents")
        .join("MacOS")
        .join("controller_base");
    if mac_bundle.is_dir() {
        return mac_bundle;
    }
    direct
}

/// 克隆基线 VDF 并生成 `triton` 桌面模板文本（Mapped 模式）。
///
/// `baseline_vdf_path` 为 `None` 时自动读取 `<Steam>/controller_base/desktop_neptune.vdf`
/// （macOS 自动兼容 `Steam.AppBundle/Steam/Contents/MacOS/controller_base/desktop_neptune.vdf`）；
/// 该文件或显式传入路径不可用时回退内置最小合法基线。
pub fn generate_triton_template_vdf(
    profile: &SteamSyncProfile,
    baseline_vdf_path: Option<&Path>,
) -> Result<String, SteamSyncError> {
    let resolved_path: Option<PathBuf> = match baseline_vdf_path {
        Some(p) => Some(p.to_path_buf()),
        None => detect_steam_install_dir().and_then(|root| {
            let candidate = resolve_controller_base_dir(&root).join("desktop_neptune.vdf");
            candidate.is_file().then_some(candidate)
        }),
    };

    Ok(build_template(profile, resolved_path.as_deref())?.vdf_text)
}

/// 生成“全清零透传”模板（BlankPassthrough 模式）。
///
/// 必须克隆完整的真实 `desktop_neptune.vdf` 基线（缺失时报错，绝不用内置最小骨架），
/// 遍历全部 `group` 置 `mode = "disabled"` 并彻底删除 `inputs` / `settings` / `gameactions`，
/// 清空 `action_layers`，保留 `actions`、`preset` / `group_source_bindings` 骨架以及
/// `settings.left_trackpad_mode = "0"`、`right_trackpad_mode = "0"`。
pub fn generate_blank_template_vdf(
    baseline_vdf_path: Option<&Path>,
) -> Result<String, SteamSyncError> {
    Ok(build_blank_template(baseline_vdf_path)?.vdf_text)
}

/// 生成 Steam Deck（`controller_neptune`）专用桌面清零模板（仅保留 View 键 `button_menu` → `controller_action SHOW_KEYBOARD`，
/// 其余所有按键/触控板/扳机/摇杆全部 `disabled`）。
pub fn generate_neptune_blank_template_vdf(
    baseline_vdf_path: Option<&Path>,
) -> Result<String, SteamSyncError> {
    Ok(build_neptune_blank_template(baseline_vdf_path)?.vdf_text)
}

/// 将生成好的 `triton` 桌面模板同步到 Steam 全局模板目录。
///
/// - `dry_run = true`：纯只读，不创建目录、不写任何文件，仅在内存中校验并返回预览；
/// - `dry_run = false`：在 `controller_base\templates\` 内用同目录临时文件 + 覆盖重命名原子写入，
///   然后重新读取并执行 AST `deep_equals` 与语义校验。
pub fn sync_template_to_steam(
    profile: &SteamSyncProfile,
    dry_run: bool,
    steam_dir: Option<&Path>,
    output_file_name: Option<&str>,
    mode: SteamTemplateMode,
) -> Result<SteamSyncResult, SteamSyncError> {
    let detected;
    let requested_dir = match steam_dir {
        Some(dir) => dir,
        None => {
            detected = detect_steam_install_dir().ok_or_else(|| {
                SteamSyncError::SteamDirNotFound(
                    "未找到 Steam 安装目录：默认路径均不可用，请显式传入 steam_dir。".to_string(),
                )
            })?;
            detected.as_path()
        }
    };

    let root = resolve_existing_steam_dir(requested_dir)?;
    let file_name = normalize_output_file_name(output_file_name, mode)?;
    let controller_base_dir = resolve_controller_base_dir(&root);
    let template_dir = controller_base_dir.join("templates");
    let target_path = normalize_path_buf(&template_dir.join(&file_name));

    let baseline_candidate = controller_base_dir.join("desktop_neptune.vdf");
    let baseline_path = baseline_candidate
        .is_file()
        .then_some(baseline_candidate.as_path());

    let build = match mode {
        SteamTemplateMode::BlankPassthrough => {
            let Some(real_baseline) = baseline_path else {
                return Err(SteamSyncError::BaselineNotFound(
                    "Steam 目录缺少 controller_base\\desktop_neptune.vdf 真实基线，无法生成清零模板（不会使用内置最小骨架）。"
                        .to_string(),
                ));
            };
            build_blank_template(Some(real_baseline))?
        }
        SteamTemplateMode::BlankNeptuneViewKeyboard => {
            let Some(real_baseline) = baseline_path else {
                return Err(SteamSyncError::BaselineNotFound(
                    "Steam 目录缺少 controller_base/desktop_neptune.vdf 真实基线，无法生成 Steam Deck 清零模板。"
                        .to_string(),
                ));
            };
            build_neptune_blank_template(Some(real_baseline))?
        }
        SteamTemplateMode::Mapped => build_template(profile, baseline_path)?,
    };

    if !dry_run {
        fs::create_dir_all(&template_dir).map_err(|source| SteamSyncError::Io {
            path: template_dir.clone(),
            source,
        })?;
        atomic_write_all_text(&target_path, &build.vdf_text)?;

        let read_back = vdf::parse_file(&target_path).map_err(|err| {
            SteamSyncError::VerificationFailed(format!(
                "原子写入后的模板无法重新解析：{}：{err}",
                target_path.display()
            ))
        })?;

        if !read_back.deep_equals(&build.root) {
            return Err(SteamSyncError::VerificationFailed(
                "原子写入后的模板重新解析结果与生成 AST 不一致，已中止。".to_string(),
            ));
        }

        match mode {
            SteamTemplateMode::BlankPassthrough => verify_blank_template(&read_back)?,
            SteamTemplateMode::BlankNeptuneViewKeyboard => {
                verify_neptune_blank_template(&read_back)?
            }
            SteamTemplateMode::Mapped => {
                verify_template_against_profile(&read_back, profile, &build.resolved_actions)?
            }
        }
    }

    let target_str = target_path.to_string_lossy().into_owned();
    let next_step_guide = match mode {
        SteamTemplateMode::BlankPassthrough => build_blank_next_step_guide(&target_path),
        SteamTemplateMode::BlankNeptuneViewKeyboard => {
            build_neptune_blank_next_step_guide(&target_path)
        }
        SteamTemplateMode::Mapped => build_next_step_guide(&target_path, &profile.template_title),
    };

    Ok(SteamSyncResult {
        template_mode: mode,
        target_path: target_str,
        written: !dry_run,
        dry_run,
        verified: true,
        generated_vdf: build.vdf_text,
        diff_summary: build.diff_summary,
        baseline_source: build.baseline_source,
        applied_bindings: build.applied_bindings,
        applied_trackpad_modes: build.trackpad_modes,
        warnings: build.warnings,
        next_step_guide,
    })
}

/// 只读扫描当前账号的 `Steam Controller Configs` 配置并返回结构化诊断报告。
///
/// 不创建、不修改任何文件或目录；解析失败等信息进入 `warnings` / `error`，不会中止流程。
pub fn inspect_current_desktop_layouts(steam_dir: Option<&Path>) -> SteamDesktopLayoutReport {
    let mut warnings: Vec<String> = Vec::new();
    let mut account_ids: Vec<String> = Vec::new();
    let mut config_sets: Vec<SteamConfigSetScan> = Vec::new();
    let mut layouts: Vec<SteamDesktopLayoutScan> = Vec::new();

    let detected_dir;
    let requested = match steam_dir {
        Some(p) => Some(p),
        None => {
            detected_dir = detect_steam_install_dir();
            detected_dir.as_deref()
        }
    };

    let normalized_steam_dir = requested.and_then(|p| normalize_steam_path(&p.to_string_lossy()));
    let Some(steam_root) = normalized_steam_dir.filter(|p| p.is_dir()) else {
        let msg = match requested {
            None => "未找到 Steam 安装目录：注册表 SteamPath 与默认路径均不可用。".to_string(),
            Some(p) => format!("Steam 安装目录不存在：{}。", p.display()),
        };
        warnings.push(msg);
        return SteamDesktopLayoutReport {
            steam_directory: requested.and_then(|p| {
                normalize_steam_path(&p.to_string_lossy()).map(|n| n.to_string_lossy().into_owned())
            }),
            steam_directory_exists: false,
            warnings,
            ..Default::default()
        };
    };

    let configs_root = steam_root
        .join("steamapps")
        .join("common")
        .join("Steam Controller Configs");

    if configs_root.is_dir() {
        match fs::read_dir(&configs_root) {
            Ok(entries) => {
                for entry in entries.flatten() {
                    let path = entry.path();
                    if path.is_dir() {
                        if let Some(name) = path.file_name().and_then(|n| n.to_str()) {
                            if !name.is_empty() {
                                account_ids.push(name.to_string());
                            }
                        }
                    }
                }
                sort_case_insensitive(&mut account_ids);
            }
            Err(err) => {
                warnings.push(format!("无法枚举 Steam Controller Configs 账号目录：{err}"));
            }
        }
    } else {
        warnings.push(format!(
            "未找到 Steam Controller Configs 目录：{}。",
            configs_root.display()
        ));
    }

    let (mut current_account_id, current_account_name) = detect_current_account(&steam_root);
    if current_account_id.is_none() && account_ids.len() == 1 {
        current_account_id = Some(account_ids[0].clone());
        warnings.push("loginusers.vdf 无法确定当前账号，已按唯一账号目录推测。".to_string());
    }

    let mut account_dir: Option<PathBuf> = None;
    if let Some(acc_id) = &current_account_id {
        let candidate = configs_root.join(acc_id);
        if candidate.is_dir() {
            account_dir = Some(normalize_path_buf(&candidate));
        } else {
            warnings.push(format!(
                "当前账号 {acc_id} 没有对应的 Steam Controller Configs 目录。"
            ));
        }
    } else {
        warnings.push(
            "无法确定当前 Steam 账号（loginusers.vdf 缺失或无法解析，且账号目录不唯一）。"
                .to_string(),
        );
    }

    let mut config_dir: Option<PathBuf> = None;
    if let Some(acc_dir) = &account_dir {
        let candidate = acc_dir.join("config");
        if candidate.is_dir() {
            config_dir = Some(candidate);
        } else {
            warnings.push(format!("当前账号缺少 config 目录：{}。", candidate.display()));
        }
    }

    let mut triton_config_set_path: Option<String> = None;
    let mut triton_config_set_present = false;
    let mut triton_entry_count = 0usize;
    let mut triton_has_413080 = false;

    if let Some(cfg_dir) = &config_dir {
        let config_set_files = collect_sorted_matching_files(cfg_dir, |name| {
            let lower = name.to_ascii_lowercase();
            lower.starts_with("configset_") && lower.ends_with(".vdf")
        });

        match config_set_files {
            Ok(files) => {
                for file in files {
                    let scan = scan_config_set_file(&file);
                    if let Some(err) = &scan.error {
                        warnings.push(format!("configset 解析失败：{}：{err}", scan.file_name));
                    }
                    config_sets.push(scan);
                }
            }
            Err(err) => {
                warnings.push(format!("无法枚举 configset_*.vdf：{err}"));
            }
        }

        let triton_path = cfg_dir.join("configset_controller_triton.vdf");
        triton_config_set_present = triton_path.is_file();
        if let Some(triton_scan) = config_sets
            .iter()
            .find(|s| s.file_name.eq_ignore_ascii_case("configset_controller_triton.vdf"))
        {
            triton_config_set_path = Some(triton_scan.path.clone());
            triton_entry_count = triton_scan.entry_count;
            triton_has_413080 = triton_scan.has_413080_entry;
        } else if triton_config_set_present {
            triton_config_set_path = Some(normalize_path_buf(&triton_path).to_string_lossy().into_owned());
        }
    }

    let desktop_config_dir = config_dir.as_ref().map(|d| d.join(DESKTOP_APP_ID));
    if let Some(desk_dir) = &desktop_config_dir {
        if desk_dir.is_dir() {
            match collect_sorted_matching_files(desk_dir, |name| {
                name.to_ascii_lowercase().ends_with(".vdf")
            }) {
                Ok(layout_files) => {
                    for file in layout_files {
                        let scan = scan_desktop_layout_file(&file);
                        if let Some(err) = &scan.error {
                            warnings.push(format!("布局文件解析失败：{}：{err}", scan.file_name));
                        }
                        layouts.push(scan);
                    }
                    if layouts.is_empty() {
                        warnings.push("413080 目录中没有可解析的 *.vdf 布局文件。".to_string());
                    }
                }
                Err(err) => {
                    warnings.push(format!("无法枚举 413080 布局文件：{err}"));
                }
            }
        } else if config_dir.is_some() {
            warnings.push(format!("未找到 413080 桌面配置目录：{}。", desk_dir.display()));
        }
    }

    // 识别按序列号生效的 configset_<serial>.vdf（如 configset_TST0000000001.vdf）：
    // 若内含 413080 条目，Steam 会优先加载 413080\<serial>.vdf；缺失则回退到内置 steamdesktop.vdf。
    let mut serial_triton_indices: Vec<usize> = Vec::new();
    for scan in &config_sets {
        let Some(serial) = &scan.serial_number_hint else {
            continue;
        };
        if serial.trim().is_empty() || !scan.has_413080_entry {
            continue;
        }

        let expected_file_name = format!("{serial}.vdf");
        let matched_idx = layouts
            .iter()
            .position(|l| l.file_name.eq_ignore_ascii_case(&expected_file_name));

        let Some(idx) = matched_idx else {
            let summary = match &scan.entry_413080_summary {
                Some(s) if !s.trim().is_empty() => format!("（{s}）"),
                _ => String::new(),
            };
            warnings.push(format!(
                "序列号配置集 {} 含 413080 条目{summary}，但缺少对应桌面布局 {DESKTOP_APP_ID}\\{expected_file_name}：\
Steam 会回退到内置 steamdesktop.vdf（如 X→PageUp、左触控板反向滚轮），与 DeskMouse 产生冲突。",
                scan.file_name
            ));
            continue;
        };

        if layouts[idx]
            .controller_type
            .as_deref()
            .is_some_and(|ct| ct.eq_ignore_ascii_case(TRITON_CONTROLLER_TYPE))
        {
            serial_triton_indices.push(idx);
        }
    }

    if config_dir.is_some() && serial_triton_indices.is_empty() {
        if !triton_config_set_present {
            warnings.push(
                "未找到 configset_controller_triton.vdf：Steam 尚未为 2026 款控制器写入 configset。"
                    .to_string(),
            );
        } else if !triton_has_413080 {
            warnings.push(
                "configset_controller_triton.vdf 中没有 413080 条目：Steam 尚未为 controller_triton 保存桌面配置。"
                    .to_string(),
            );
        }
    }

    let effective_idx = serial_triton_indices
        .first()
        .copied()
        .or_else(|| {
            layouts.iter().position(|l| {
                l.file_name.eq_ignore_ascii_case("controller_triton.vdf")
                    && l.controller_type
                        .as_deref()
                        .is_some_and(|ct| ct.eq_ignore_ascii_case(TRITON_CONTROLLER_TYPE))
            })
        })
        .or_else(|| {
            layouts.iter().position(|l| {
                l.controller_type
                    .as_deref()
                    .is_some_and(|ct| ct.eq_ignore_ascii_case(TRITON_CONTROLLER_TYPE))
            })
        })
        .or_else(|| {
            layouts
                .iter()
                .position(|l| l.file_name.eq_ignore_ascii_case("controller_triton.vdf"))
        })
        .or_else(|| (!layouts.is_empty()).then_some(0));

    let effective = effective_idx.map(|i| &layouts[i]);
    let actual_controller_type = effective.and_then(|l| l.controller_type.clone());
    let effective_is_triton = actual_controller_type
        .as_deref()
        .is_some_and(|ct| ct.eq_ignore_ascii_case(TRITON_CONTROLLER_TYPE));

    let mut unsupported: Vec<String> = Vec::new();
    if let Some(eff) = effective {
        unsupported.extend(eff.unsupported_items.iter().cloned());
        if !effective_is_triton {
            unsupported.push(format!(
                "controller_type 不匹配：期望 controller_triton，文件内实际为 {}（{}）。",
                actual_controller_type.as_deref().unwrap_or("(缺失)"),
                eff.file_name
            ));
        }
    }

    let has_triton_layout = layouts.iter().any(|l| {
        l.controller_type
            .as_deref()
            .is_some_and(|ct| ct.eq_ignore_ascii_case(TRITON_CONTROLLER_TYPE))
    });
    if !has_triton_layout {
        unsupported.push(
            "未找到 controller_triton 的 413080 桌面布局文件（期望 413080\\controller_triton.vdf）。"
                .to_string(),
        );
        warnings.push(match effective {
            None => "413080 目录中没有 controller_triton 桌面布局。".to_string(),
            Some(eff) => format!(
                "413080 目录中没有 controller_triton 桌面布局；选中的 {} 实际 controller_type 为 {}。",
                eff.file_name,
                actual_controller_type.as_deref().unwrap_or("(缺失)")
            ),
        });
    }

    SteamDesktopLayoutReport {
        steam_directory: Some(steam_root.to_string_lossy().into_owned()),
        steam_directory_exists: true,
        account_ids,
        current_account_id,
        current_account_name,
        current_account_directory: account_dir.map(|p| p.to_string_lossy().into_owned()),
        config_directory: config_dir.map(|p| p.to_string_lossy().into_owned()),
        triton_config_set_path,
        triton_config_set_present,
        triton_config_set_entry_count: triton_entry_count,
        triton_config_set_has_413080_entry: triton_has_413080,
        desktop_config_directory: desktop_config_dir.map(|p| p.to_string_lossy().into_owned()),
        effective_layout_path: effective.map(|l| l.path.clone()),
        actual_controller_type,
        effective_layout_is_triton: effective_is_triton,
        effective_layout_is_blank: effective.is_some_and(|l| l.is_effectively_blank),
        key_summaries: effective.map(|l| l.key_summaries.clone()).unwrap_or_default(),
        unsupported_items: dedup_non_blank(unsupported),
        warnings: dedup_non_blank(warnings),
        config_sets,
        layouts,
    }
}

// -------------------------------------------------------------------------
// 生成与校验
// -------------------------------------------------------------------------

fn build_template(
    profile: &SteamSyncProfile,
    baseline_path: Option<&Path>,
) -> Result<TemplateBuild, SteamSyncError> {
    let resolved_actions = validate_and_resolve(profile)?;
    let mut warnings = Vec::new();

    let (mut root, baseline_source) = match baseline_path {
        Some(path) if path.is_file() => {
            let node = vdf::parse_file(path)?;
            (node, normalize_path_buf(path).to_string_lossy().into_owned())
        }
        _ => {
            warnings.push(
                "未找到可用的 controller_base\\desktop_neptune.vdf，已改用内置最小合法基线；无关输入口保留基线默认值。"
                    .to_string(),
            );
            (
                builtin_baseline::create(),
                builtin_baseline::SOURCE_LABEL.to_string(),
            )
        }
    };

    if root.key != "controller_mappings" {
        return Err(SteamSyncError::InvalidState(format!(
            "基线 VDF 的根节点必须是 controller_mappings，实际为 \"{}\"。",
            root.key
        )));
    }

    let old_title = root.get_scalar("title").map(str::to_string);
    let old_controller_type = root.get_scalar("controller_type").map(str::to_string);

    // 预检 Default 预设与目标槽位结构存在性。
    let mut applied = Vec::new();
    let mut trackpad_modes = Vec::new();
    let mut old_bindings: HashMap<String, Option<String>> = HashMap::new();
    let mut old_trackpad_modes: HashMap<String, Option<String>> = HashMap::new();

    root.set_scalar("controller_type", profile.controller_type.trim());
    root.set_scalar("title", &profile.template_title);

    for target in BINDING_TARGETS {
        let action = &resolved_actions[target.input];
        let matched_locations = find_target_input_locations(&root, *target)?;
        for (group_idx, group_id, input_idx) in matched_locations {
            let group = &mut root.children[group_idx];
            let inputs = group
                .find_block_mut("inputs")
                .expect("find_target_input_locations 已校验 inputs 块存在");
            let input_node = &mut inputs.children[input_idx];
            let prev = get_full_press_binding_text(input_node).map(str::to_string);
            old_bindings.insert(
                binding_history_key(target.input, &group_id, target.vdf_input),
                prev,
            );

            set_full_press_binding(input_node, &action.binding_text);
            applied.push(AppliedBinding::new(
                target.input,
                target.source,
                group_id,
                target.vdf_input,
                action.canonical_action.clone(),
                action.binding_text.clone(),
            ));
        }
    }

    apply_trackpad_source(
        &mut root,
        "left_trackpad",
        "LeftTrackpad",
        profile.left_trackpad_mode,
        &mut old_trackpad_modes,
        &mut trackpad_modes,
    )?;
    apply_trackpad_source(
        &mut root,
        "right_trackpad",
        "RightTrackpad",
        profile.right_trackpad_mode,
        &mut old_trackpad_modes,
        &mut trackpad_modes,
    )?;

    let vdf_text = vdf::serialize(&root);
    let reparsed = vdf::parse(&vdf_text).map_err(|err| {
        SteamSyncError::VerificationFailed(format!("生成后的 VDF 文本无法重新解析：{err}"))
    })?;

    if !reparsed.deep_equals(&root) {
        return Err(SteamSyncError::VerificationFailed(
            "生成后的 VDF 文本往返解析后与内存 AST 不一致。".to_string(),
        ));
    }

    verify_template_against_profile(&reparsed, profile, &resolved_actions)?;

    let mut diff_lines = vec![
        format!(
            "[字段] controller_type：{} → {}",
            old_controller_type.as_deref().unwrap_or("(缺失)"),
            profile.controller_type.trim()
        ),
        format!(
            "[字段] title：{} → {}",
            old_title.as_deref().unwrap_or("(缺失)"),
            profile.template_title
        ),
    ];

    let mut changed_bindings = 0usize;
    for binding in &applied {
        let key = binding_history_key(&binding.input, &binding.group_id, &binding.vdf_input);
        let old = old_bindings.get(&key).and_then(|v| v.as_deref());
        if old == Some(binding.binding_text.as_str()) {
            diff_lines.push(format!(
                "[绑定] {}（group {} / {}）：保持 {}（未变化）",
                binding.input, binding.group_id, binding.vdf_input, binding.binding_text
            ));
        } else {
            changed_bindings += 1;
            diff_lines.push(format!(
                "[绑定] {}（group {} / {}）：{} → {}",
                binding.input,
                binding.group_id,
                binding.vdf_input,
                old.unwrap_or("(缺失)"),
                binding.binding_text
            ));
        }
    }

    let mut changed_trackpads = 0usize;
    for trackpad in &trackpad_modes {
        let key = trackpad_history_key(&trackpad.trackpad, &trackpad.group_id);
        let old = old_trackpad_modes.get(&key).and_then(|v| v.as_deref());
        if old == Some(trackpad.vdf_mode.as_str()) {
            diff_lines.push(format!(
                "[触摸板] {}（group {}）：保持 {}（未变化）",
                trackpad.trackpad, trackpad.group_id, trackpad.vdf_mode
            ));
        } else {
            changed_trackpads += 1;
            diff_lines.push(format!(
                "[触摸板] {}（group {}）：{} → {}",
                trackpad.trackpad,
                trackpad.group_id,
                old.unwrap_or("(缺失)"),
                trackpad.vdf_mode
            ));
        }
    }

    diff_lines.push(format!(
        "合计：应用并校验 {} 个绑定（{changed_bindings} 个相对基线变化）、{} 个触摸板 mode（{changed_trackpads} 个变化）；\
Default 的其他输入、其他预设与 Gamepad 动作集均未改动。",
        applied.len(),
        trackpad_modes.len()
    ));

    let diff_summary = format!("基线：{baseline_source}\n{}", diff_lines.join("\n"));

    Ok(TemplateBuild {
        root,
        vdf_text,
        resolved_actions,
        applied_bindings: applied,
        trackpad_modes,
        warnings,
        baseline_source,
        diff_summary,
    })
}

fn build_blank_template(baseline_path: Option<&Path>) -> Result<TemplateBuild, SteamSyncError> {
    let resolved_baseline = resolve_required_real_baseline(baseline_path)?;
    let mut root = vdf::parse_file(&resolved_baseline)?;

    if root.key != "controller_mappings" {
        return Err(SteamSyncError::InvalidState(format!(
            "基线 VDF 的根节点必须是 controller_mappings，实际为 \"{}\"。",
            root.key
        )));
    }

    let old_title = root.get_scalar("title").map(str::to_string);
    let old_controller_type = root.get_scalar("controller_type").map(str::to_string);

    let group_count = root
        .children
        .iter()
        .filter(|n| n.key == "group" && n.is_block())
        .count();
    if group_count == 0 {
        return Err(SteamSyncError::InvalidState(
            "真实基线里没有任何 group，无法生成清零模板。".to_string(),
        ));
    }

    root.set_scalar("controller_type", TRITON_CONTROLLER_TYPE);
    root.set_scalar("title", BLANK_TEMPLATE_TITLE);

    for child in &mut root.children {
        if child.key == "action_layers" && child.is_block() {
            child.children.clear();
        }
    }

    let mut removed_blocks = 0usize;
    for child in &mut root.children {
        if child.key == "group" && child.is_block() {
            child.set_scalar("mode", "disabled");
            let before = child.children.len();
            child.children.retain(|c| {
                !(c.is_block()
                    && (c.key == "inputs" || c.key == "settings" || c.key == "gameactions"))
            });
            removed_blocks += before - child.children.len();
        }
    }

    {
        let settings = root.get_or_add_block("settings");
        settings.set_scalar("left_trackpad_mode", "0");
        settings.set_scalar("right_trackpad_mode", "0");
    }

    let vdf_text = vdf::serialize(&root);
    let reparsed = vdf::parse(&vdf_text).map_err(|err| {
        SteamSyncError::VerificationFailed(format!("生成后的清零 VDF 文本无法重新解析：{err}"))
    })?;

    if !reparsed.deep_equals(&root) {
        return Err(SteamSyncError::VerificationFailed(
            "生成后的清零 VDF 文本往返解析后与内存 AST 不一致。".to_string(),
        ));
    }

    verify_blank_template(&reparsed)?;

    let baseline_str = resolved_baseline.to_string_lossy().into_owned();
    let diff_lines = [
        format!(
            "[字段] controller_type：{} → {TRITON_CONTROLLER_TYPE}",
            old_controller_type.as_deref().unwrap_or("(缺失)")
        ),
        format!(
            "[字段] title：{} → {BLANK_TEMPLATE_TITLE}",
            old_title.as_deref().unwrap_or("(缺失)")
        ),
        format!(
            "[清零] 遍历全部 {group_count} 个 group：mode → disabled，删除 {removed_blocks} 个 inputs/settings/gameactions 块"
        ),
        "[清零] action_layers 已清空；settings.left_trackpad_mode=0、right_trackpad_mode=0"
            .to_string(),
        "[保留] actions、preset 与 group_source_bindings 骨架原样保留".to_string(),
        "[校验] 全树 0 个 binding 节点、0 个输出 token（key_press / mouse_button / mouse_wheel / xinput_button / controller_action）"
            .to_string(),
    ];

    Ok(TemplateBuild {
        root,
        vdf_text,
        resolved_actions: HashMap::new(),
        applied_bindings: Vec::new(),
        trackpad_modes: Vec::new(),
        warnings: Vec::new(),
        baseline_source: baseline_str.clone(),
        diff_summary: format!("基线：{baseline_str}\n{}", diff_lines.join("\n")),
    })
}

const NEPTUNE_VIEW_KEYBOARD_BINDING: &str = "controller_action SHOW_KEYBOARD";

fn find_default_active_switch_group_id(root: &VdfNode) -> Option<String> {
    let default_preset = root
        .find_all("preset")
        .filter(|n| n.is_block())
        .find(|p| p.get_scalar("name") == Some("Default"))?;
    let bindings = default_preset.find_block("group_source_bindings")?;
    for child in &bindings.children {
        if let Some(val) = &child.value {
            let parts: Vec<&str> = val.split_whitespace().collect();
            if parts.len() >= 2
                && parts[0].eq_ignore_ascii_case("switch")
                && parts[1].eq_ignore_ascii_case("active")
            {
                return Some(child.key.clone());
            }
        }
    }
    None
}

fn build_neptune_blank_template(
    baseline_path: Option<&Path>,
) -> Result<TemplateBuild, SteamSyncError> {
    let resolved_baseline = resolve_required_real_baseline(baseline_path)?;
    let mut root = vdf::parse_file(&resolved_baseline)?;

    if root.key != "controller_mappings" {
        return Err(SteamSyncError::InvalidState(format!(
            "基线 VDF 的根节点必须是 controller_mappings，实际为 \"{}\"。",
            root.key
        )));
    }

    let old_title = root.get_scalar("title").map(str::to_string);
    let old_controller_type = root.get_scalar("controller_type").map(str::to_string);
    let switch_group_id = find_default_active_switch_group_id(&root).ok_or_else(|| {
        SteamSyncError::InvalidState(
            "真实 desktop_neptune.vdf 基线的 Default 预设中缺少激活的 switch group，无法保留 View 软键盘键。"
                .to_string(),
        )
    })?;

    root.set_scalar("controller_type", NEPTUNE_CONTROLLER_TYPE);
    root.set_scalar("title", NEPTUNE_BLANK_TEMPLATE_TITLE);

    for child in &mut root.children {
        if child.key == "action_layers" && child.is_block() {
            child.children.clear();
        }
    }

    let mut disabled_groups = 0usize;
    let mut kept_switch_group = false;
    for child in &mut root.children {
        if child.key == "group" && child.is_block() {
            let is_target_switch = child.get_scalar("id") == Some(switch_group_id.as_str());
            if is_target_switch {
                kept_switch_group = true;
                child.set_scalar("mode", "switches");
                child.children.retain(|c| {
                    !(c.is_block()
                        && (c.key == "inputs" || c.key == "settings" || c.key == "gameactions"))
                });
                let mut inputs = VdfNode::block("inputs");
                inputs.children.push(create_activator_input(
                    "button_menu",
                    "Full_Press",
                    NEPTUNE_VIEW_KEYBOARD_BINDING,
                ));
                child.children.push(inputs);
            } else {
                disabled_groups += 1;
                child.set_scalar("mode", "disabled");
                child.children.retain(|c| {
                    !(c.is_block()
                        && (c.key == "inputs" || c.key == "settings" || c.key == "gameactions"))
                });
            }
        }
    }

    if !kept_switch_group {
        return Err(SteamSyncError::InvalidState(format!(
            "真实基线中未找到 Default 预设指向的 switch group {switch_group_id}。"
        )));
    }

    {
        let settings = root.get_or_add_block("settings");
        settings.set_scalar("left_trackpad_mode", "0");
        settings.set_scalar("right_trackpad_mode", "0");
    }

    let vdf_text = vdf::serialize(&root);
    let reparsed = vdf::parse(&vdf_text).map_err(|err| {
        SteamSyncError::VerificationFailed(format!(
            "生成后的 Steam Deck 清零 VDF 文本无法重新解析：{err}"
        ))
    })?;

    if !reparsed.deep_equals(&root) {
        return Err(SteamSyncError::VerificationFailed(
            "生成后的 Steam Deck 清零 VDF 文本往返解析后与内存 AST 不一致。".to_string(),
        ));
    }

    verify_neptune_blank_template(&reparsed)?;

    let baseline_str = resolved_baseline.to_string_lossy().into_owned();
    let applied_bindings = vec![AppliedBinding::new(
        "View",
        "switch",
        switch_group_id.clone(),
        "button_menu",
        "SystemAction:ToggleTouchKeyboard",
        NEPTUNE_VIEW_KEYBOARD_BINDING,
    )];
    let diff_lines = [
        format!(
            "[字段] controller_type：{} → {NEPTUNE_CONTROLLER_TYPE}",
            old_controller_type.as_deref().unwrap_or("(缺失)")
        ),
        format!(
            "[字段] title：{} → {NEPTUNE_BLANK_TEMPLATE_TITLE}",
            old_title.as_deref().unwrap_or("(缺失)")
        ),
        format!(
            "[清零] 其余 {disabled_groups} 个 group 全部 mode → disabled 且删除 inputs/settings/gameactions"
        ),
        format!(
            "[保留] group {switch_group_id}（switch）仅保留 View 键（button_menu）→ {NEPTUNE_VIEW_KEYBOARD_BINDING}（唤起 SteamOS 虚拟键盘）"
        ),
        "[清零] action_layers 已清空；settings.left_trackpad_mode=0、right_trackpad_mode=0"
            .to_string(),
        "[校验] 全树仅存在 1 个 binding（View 唤起软键盘），其余输入 0 输出".to_string(),
    ];

    Ok(TemplateBuild {
        root,
        vdf_text,
        resolved_actions: HashMap::new(),
        applied_bindings,
        trackpad_modes: Vec::new(),
        warnings: Vec::new(),
        baseline_source: baseline_str.clone(),
        diff_summary: format!("基线：{baseline_str}\n{}", diff_lines.join("\n")),
    })
}

fn verify_neptune_blank_template(root: &VdfNode) -> Result<(), SteamSyncError> {
    if root.key != "controller_mappings" {
        return Err(SteamSyncError::VerificationFailed(
            "Steam Deck 清零校验失败：根节点不是 controller_mappings。".to_string(),
        ));
    }
    if root.get_scalar("controller_type") != Some(NEPTUNE_CONTROLLER_TYPE) {
        return Err(SteamSyncError::VerificationFailed(
            "Steam Deck 清零校验失败：controller_type 不是 controller_neptune。".to_string(),
        ));
    }
    if root.get_scalar("title") != Some(NEPTUNE_BLANK_TEMPLATE_TITLE) {
        return Err(SteamSyncError::VerificationFailed(format!(
            "Steam Deck 清零校验失败：title 应为 \"{NEPTUNE_BLANK_TEMPLATE_TITLE}\"。"
        )));
    }
    let switch_group_id = find_default_active_switch_group_id(root).ok_or_else(|| {
        SteamSyncError::VerificationFailed(
            "Steam Deck 清零校验失败：Default 预设缺少 switch active group。".to_string(),
        )
    })?;

    let mut binding_values = Vec::new();
    for group in root.find_all("group").filter(|n| n.is_block()) {
        let gid = group.get_scalar("id").unwrap_or("(无 id)");
        if gid == switch_group_id {
            if !group
                .get_scalar("mode")
                .is_some_and(|m| m.eq_ignore_ascii_case("switches"))
            {
                return Err(SteamSyncError::VerificationFailed(format!(
                    "Steam Deck 清零校验失败：switch group {gid} 的 mode 应为 switches。"
                )));
            }
            let inputs = group.find_block("inputs").ok_or_else(|| {
                SteamSyncError::VerificationFailed(format!(
                    "Steam Deck 清零校验失败：switch group {gid} 缺少 inputs 块。"
                ))
            })?;
            if inputs.children.len() != 1 || inputs.children[0].key != "button_menu" {
                return Err(SteamSyncError::VerificationFailed(format!(
                    "Steam Deck 清零校验失败：switch group {gid} 只能保留 button_menu 一个输入。"
                )));
            }
            for node in group.descendants() {
                if node.key.eq_ignore_ascii_case("binding") {
                    if let Some(v) = &node.value {
                        binding_values.push(v.clone());
                    }
                }
            }
        } else {
            if !group
                .get_scalar("mode")
                .is_some_and(|m| m.eq_ignore_ascii_case("disabled"))
            {
                return Err(SteamSyncError::VerificationFailed(format!(
                    "Steam Deck 清零校验失败：group {gid} 的 mode 应为 disabled。"
                )));
            }
            if group.find_block("inputs").is_some()
                || group.find_block("settings").is_some()
                || group.find_block("gameactions").is_some()
            {
                return Err(SteamSyncError::VerificationFailed(format!(
                    "Steam Deck 清零校验失败：group {gid} 仍残留 inputs/settings/gameactions。"
                )));
            }
        }
    }

    if binding_values != [NEPTUNE_VIEW_KEYBOARD_BINDING] {
        return Err(SteamSyncError::VerificationFailed(format!(
            "Steam Deck 清零校验失败：期望全树仅有唯一绑定 {NEPTUNE_VIEW_KEYBOARD_BINDING}，实际为 {binding_values:?}。"
        )));
    }

    Ok(())
}

fn resolve_required_real_baseline(baseline_vdf_path: Option<&Path>) -> Result<PathBuf, SteamSyncError> {
    if let Some(path) = baseline_vdf_path {
        if !path.is_file() {
            return Err(SteamSyncError::BaselineNotFound(format!(
                "找不到真实的 desktop_neptune.vdf 基线：{}。清零模板不会使用内置最小骨架，已中止。",
                path.display()
            )));
        }
        return Ok(normalize_path_buf(path));
    }

    if let Some(steam_root) = detect_steam_install_dir() {
        let candidate = resolve_controller_base_dir(&steam_root).join("desktop_neptune.vdf");
        if candidate.is_file() {
            return Ok(normalize_path_buf(&candidate));
        }
    }

    Err(SteamSyncError::BaselineNotFound(
        "找不到真实的 controller_base\\desktop_neptune.vdf 基线文件，无法生成清零模板（不会用残缺的内置骨架）。\
请确认 Steam 已安装，或用 baseline_vdf_path 显式指定基线。"
            .to_string(),
    ))
}

fn verify_blank_template(root: &VdfNode) -> Result<(), SteamSyncError> {
    if root.key != "controller_mappings" {
        return Err(SteamSyncError::VerificationFailed(
            "清零校验失败：根节点不是 controller_mappings。".to_string(),
        ));
    }

    if root.get_scalar("controller_type") != Some(TRITON_CONTROLLER_TYPE) {
        return Err(SteamSyncError::VerificationFailed(
            "清零校验失败：controller_type 不是 controller_triton。".to_string(),
        ));
    }

    if root.get_scalar("title") != Some(BLANK_TEMPLATE_TITLE) {
        return Err(SteamSyncError::VerificationFailed(format!(
            "清零校验失败：title 应为 \"{BLANK_TEMPLATE_TITLE}\"，实际为 \"{}\"。",
            root.get_scalar("title").unwrap_or("(缺失)")
        )));
    }

    let groups: Vec<&VdfNode> = root.find_all("group").filter(|n| n.is_block()).collect();
    if groups.is_empty() {
        return Err(SteamSyncError::VerificationFailed(
            "清零校验失败：一个 group 都没有。".to_string(),
        ));
    }

    for group in groups {
        let group_id = group.get_scalar("id").unwrap_or("(无 id)");
        let mode = group.get_scalar("mode");
        if !mode.is_some_and(|m| m.eq_ignore_ascii_case("disabled")) {
            return Err(SteamSyncError::VerificationFailed(format!(
                "清零校验失败：group {group_id} 的 mode 应为 disabled，实际为 \"{}\"。",
                mode.unwrap_or("(缺失)")
            )));
        }
        if group.find_block("inputs").is_some()
            || group.find_block("settings").is_some()
            || group.find_block("gameactions").is_some()
        {
            return Err(SteamSyncError::VerificationFailed(format!(
                "清零校验失败：group {group_id} 仍残留 inputs / settings / gameactions 块。"
            )));
        }
    }

    if contains_any_output_token(root) {
        return Err(SteamSyncError::VerificationFailed(
            "清零校验失败：全树仍存在 binding 节点或输出 token。".to_string(),
        ));
    }

    for action_layer in root.find_all("action_layers").filter(|n| n.is_block()) {
        if !action_layer.children.is_empty() {
            return Err(SteamSyncError::VerificationFailed(
                "清零校验失败：action_layers 没有清空。".to_string(),
            ));
        }
    }

    let settings = root.find_block("settings").ok_or_else(|| {
        SteamSyncError::VerificationFailed("清零校验失败：根 settings 块缺失。".to_string())
    })?;
    if settings.get_scalar("left_trackpad_mode") != Some("0")
        || settings.get_scalar("right_trackpad_mode") != Some("0")
    {
        return Err(SteamSyncError::VerificationFailed(
            "清零校验失败：settings.left_trackpad_mode / right_trackpad_mode 应为 0。".to_string(),
        ));
    }

    if root.find_block("actions").is_none() {
        return Err(SteamSyncError::VerificationFailed(
            "清零校验失败：actions 块缺失。".to_string(),
        ));
    }

    let presets: Vec<&VdfNode> = root.find_all("preset").filter(|n| n.is_block()).collect();
    if presets.is_empty() {
        return Err(SteamSyncError::VerificationFailed(
            "清零校验失败：preset 骨架缺失。".to_string(),
        ));
    }
    for preset in presets {
        if preset.find_block("group_source_bindings").is_none() {
            return Err(SteamSyncError::VerificationFailed(
                "清零校验失败：preset 的 group_source_bindings 骨架缺失。".to_string(),
            ));
        }
    }

    Ok(())
}

/// 全树是否还存在任何产出节点（`binding`）或输出 token。
pub(crate) fn contains_any_output_token(root: &VdfNode) -> bool {
    for node in root.descendants() {
        if node.key.eq_ignore_ascii_case("binding") {
            return true;
        }
        let Some(value) = &node.value else {
            continue;
        };
        if value.is_empty() {
            continue;
        }
        let lower = value.to_ascii_lowercase();
        if lower.contains("key_press")
            || lower.contains("mouse_button")
            || lower.contains("mouse_wheel")
            || lower.contains("xinput_button")
            || lower.contains("controller_action")
        {
            return true;
        }
    }
    false
}

fn validate_and_resolve(
    profile: &SteamSyncProfile,
) -> Result<HashMap<String, ResolvedAction>, SteamSyncError> {
    if profile.template_title.trim().is_empty() {
        return Err(SteamSyncError::InvalidArgument(
            "SteamSyncProfile.templateTitle 不能为空。".to_string(),
        ));
    }

    let controller_type = profile.controller_type.trim();
    if !controller_type.eq_ignore_ascii_case(TRITON_CONTROLLER_TYPE) {
        return Err(SteamSyncError::InvalidArgument(format!(
            "generate_triton_template_vdf 仅支持 controller_type={TRITON_CONTROLLER_TYPE}，实际为 \"{controller_type}\"。"
        )));
    }

    let mut provided: BTreeMap<String, String> = BTreeMap::new();
    for (raw_key, raw_val) in &profile.bindings {
        let trimmed_key = raw_key.trim();
        let Some(&canonical_input) = BINDING_INPUT_NAMES
            .iter()
            .find(|&&name| name.eq_ignore_ascii_case(trimmed_key))
        else {
            return Err(SteamSyncError::InvalidArgument(format!(
                "profile.bindings 包含未知输入槽位 \"{raw_key}\"；允许的槽位是：{}。",
                BINDING_INPUT_NAMES.join("、")
            )));
        };

        if provided.contains_key(canonical_input) {
            return Err(SteamSyncError::InvalidArgument(format!(
                "profile.bindings 重复提供输入槽位 \"{canonical_input}\"。"
            )));
        }

        let trimmed_val = raw_val.trim();
        if trimmed_val.is_empty() {
            return Err(SteamSyncError::InvalidArgument(format!(
                "profile.bindings[\"{canonical_input}\"] 的规范动作为空。"
            )));
        }

        provided.insert(canonical_input.to_string(), trimmed_val.to_string());
    }

    let missing: Vec<&str> = BINDING_INPUT_NAMES
        .iter()
        .copied()
        .filter(|&name| !provided.contains_key(name))
        .collect();
    if !missing.is_empty() {
        return Err(SteamSyncError::InvalidArgument(format!(
            "profile.bindings 缺少输入槽位：{}。",
            missing.join("、")
        )));
    }

    let mut resolved = HashMap::with_capacity(BINDING_TARGETS.len());
    for target in BINDING_TARGETS {
        let canonical_action = provided
            .get(target.input)
            .expect("已校验全部 10 个槽位存在")
            .clone();
        let binding_text = key_token_map::map_action(&canonical_action)?.to_string();
        resolved.insert(
            target.input.to_string(),
            ResolvedAction {
                canonical_action,
                binding_text,
            },
        );
    }

    Ok(resolved)
}

fn verify_template_against_profile(
    root: &VdfNode,
    profile: &SteamSyncProfile,
    resolved_actions: &HashMap<String, ResolvedAction>,
) -> Result<(), SteamSyncError> {
    if root.key != "controller_mappings" {
        return Err(SteamSyncError::VerificationFailed(
            "校验失败：根节点不是 controller_mappings。".to_string(),
        ));
    }

    let expected_ct = profile.controller_type.trim();
    if root.get_scalar("controller_type") != Some(expected_ct) {
        return Err(SteamSyncError::VerificationFailed(format!(
            "校验失败：controller_type 应为 \"{expected_ct}\"，实际为 \"{}\"。",
            root.get_scalar("controller_type").unwrap_or("(缺失)")
        )));
    }

    if root.get_scalar("title") != Some(profile.template_title.as_str()) {
        return Err(SteamSyncError::VerificationFailed(format!(
            "校验失败：title 应为 \"{}\"，实际为 \"{}\"。",
            profile.template_title,
            root.get_scalar("title").unwrap_or("(缺失)")
        )));
    }

    let layout_indices = extract_default_layout_indices(root)?;
    let source_bindings = layout_indices.source_bindings;
    let group_indices = layout_indices.group_indices;

    let mut verified_bindings = 0usize;
    for target in BINDING_TARGETS {
        let expected = &resolved_actions[target.input].binding_text;
        let groups = resolve_active_group_indices(&source_bindings, &group_indices, target.source);
        if groups.is_empty() {
            return Err(SteamSyncError::VerificationFailed(format!(
                "基线 Default 预设没有激活的 \"{}\" group，无法校验 {}。",
                target.source, target.input
            )));
        }

        let mut found_for_target = 0usize;
        for (group_id, group_idx) in groups {
            let group = &root.children[group_idx];
            let Some(inputs) = group.find_block("inputs") else {
                continue;
            };
            let Some(input_node) = inputs
                .children
                .iter()
                .find(|n| n.is_block() && n.key == target.vdf_input)
            else {
                continue;
            };

            let bindings: Vec<&str> = get_full_press_bindings_block(input_node)
                .map(|b| {
                    b.find_all("binding")
                        .filter(|n| n.is_scalar())
                        .filter_map(|n| n.value.as_deref())
                        .collect()
                })
                .unwrap_or_default();

            if bindings.len() != 1 || bindings[0] != expected {
                return Err(SteamSyncError::VerificationFailed(format!(
                    "校验失败：{}（{}，group {group_id}）的 Full_Press binding 应为 \"{expected}\"，实际为 \"{}\"（binding 数 {}）。",
                    target.input,
                    target.vdf_input,
                    bindings.first().copied().unwrap_or("(缺失)"),
                    bindings.len()
                )));
            }

            found_for_target += 1;
            verified_bindings += 1;
        }

        if found_for_target == 0 {
            return Err(SteamSyncError::VerificationFailed(format!(
                "校验失败：Default 预设的激活 {} group 中缺少 {} 输入口。",
                target.source, target.vdf_input
            )));
        }
    }

    if verified_bindings < BINDING_TARGETS.len() {
        return Err(SteamSyncError::VerificationFailed(format!(
            "校验失败：只找到并验证了 {verified_bindings} 个绑定，期望至少 {} 个。",
            BINDING_TARGETS.len()
        )));
    }

    verify_trackpad_mode(
        root,
        &source_bindings,
        &group_indices,
        "left_trackpad",
        profile.left_trackpad_mode,
    )?;
    verify_trackpad_mode(
        root,
        &source_bindings,
        &group_indices,
        "right_trackpad",
        profile.right_trackpad_mode,
    )?;

    Ok(())
}

fn verify_trackpad_mode(
    root: &VdfNode,
    source_bindings: &[SourceBindingEntry],
    group_indices: &HashMap<String, usize>,
    source: &str,
    mode: SteamTrackpadMode,
) -> Result<(), SteamSyncError> {
    let expected = map_trackpad_mode(mode);
    let groups = resolve_active_group_indices(source_bindings, group_indices, source);
    if groups.is_empty() {
        return Err(SteamSyncError::VerificationFailed(format!(
            "校验失败：Default 预设没有激活的 {source} group。"
        )));
    }

    for (group_id, group_idx) in groups {
        let actual = root.children[group_idx].get_scalar("mode");
        if actual != Some(expected) {
            return Err(SteamSyncError::VerificationFailed(format!(
                "校验失败：{source}（group {group_id}）的 mode 应为 \"{expected}\"，实际为 \"{}\"。",
                actual.unwrap_or("(缺失)")
            )));
        }
    }
    Ok(())
}

struct DefaultLayoutIndices {
    preset_name: String,
    source_bindings: Vec<SourceBindingEntry>,
    group_indices: HashMap<String, usize>,
}

fn extract_default_layout_indices(root: &VdfNode) -> Result<DefaultLayoutIndices, SteamSyncError> {
    let presets: Vec<&VdfNode> = root.find_all("preset").filter(|n| n.is_block()).collect();
    let preset = presets
        .iter()
        .copied()
        .find(|n| n.get_scalar("name") == Some("Default"))
        .or_else(|| {
            presets
                .iter()
                .copied()
                .find(|n| n.get_scalar("id") == Some("0"))
        })
        .ok_or_else(|| {
            SteamSyncError::InvalidState(
                "基线缺少名为 Default 的 preset，无法定位 Desktop 动作集。".to_string(),
            )
        })?;

    let default_name = preset.get_scalar("name").unwrap_or("Default").to_string();
    let source_block = preset.find_block("group_source_bindings").ok_or_else(|| {
        SteamSyncError::InvalidState("Default 预设缺少 group_source_bindings 块。".to_string())
    })?;

    let mut source_bindings = Vec::new();
    for child in &source_block.children {
        let Some(val) = child.value.as_deref() else {
            continue;
        };
        let tokens: Vec<&str> = val.split_whitespace().collect();
        if tokens.is_empty() {
            continue;
        }
        // "dpad active modeshift" 是按住组合键时才生效的附加层，不是 Default 的常规激活映射；
        // 只把纯 active 项当作目标，避免误改 modeshift 层里的 group。
        let tail = &tokens[1..];
        let is_active = tail.iter().any(|t| t.eq_ignore_ascii_case("active"))
            && !tail.iter().any(|t| t.eq_ignore_ascii_case("modeshift"));
        source_bindings.push(SourceBindingEntry {
            group_id: child.key.clone(),
            source: tokens[0].to_string(),
            is_active,
        });
    }

    let mut group_indices = HashMap::new();
    for (idx, child) in root.children.iter().enumerate() {
        if child.key == "group" && child.is_block() {
            if let Some(id) = child.get_scalar("id") {
                group_indices.entry(id.to_string()).or_insert(idx);
            }
        }
    }

    Ok(DefaultLayoutIndices {
        preset_name: default_name,
        source_bindings,
        group_indices,
    })
}

fn resolve_active_group_indices(
    source_bindings: &[SourceBindingEntry],
    group_indices: &HashMap<String, usize>,
    source: &str,
) -> Vec<(String, usize)> {
    let mut result = Vec::new();
    let mut seen = HashSet::new();

    for entry in source_bindings {
        if !entry.is_active
            || !entry.source.eq_ignore_ascii_case(source)
            || !seen.insert(entry.group_id.clone())
        {
            continue;
        }
        if let Some(&idx) = group_indices.get(&entry.group_id) {
            result.push((entry.group_id.clone(), idx));
        }
    }

    result
}

/// 返回 `(group_idx_in_root, group_id, input_idx_in_group_inputs)` 列表。
fn find_target_input_locations(
    root: &VdfNode,
    target: BindingTarget,
) -> Result<Vec<(usize, String, usize)>, SteamSyncError> {
    let layout_indices = extract_default_layout_indices(root)?;
    let groups = resolve_active_group_indices(
        &layout_indices.source_bindings,
        &layout_indices.group_indices,
        target.source,
    );
    if groups.is_empty() {
        return Err(SteamSyncError::InvalidState(format!(
            "基线 Default 预设没有激活的 \"{}\" group，无法写入 {}。",
            target.source, target.input
        )));
    }

    let mut result = Vec::new();
    for (group_id, group_idx) in groups {
        let group = &root.children[group_idx];
        let Some(inputs) = group.find_block("inputs") else {
            continue;
        };
        if let Some(input_idx) = inputs
            .children
            .iter()
            .position(|n| n.is_block() && n.key == target.vdf_input)
        {
            result.push((group_idx, group_id, input_idx));
        }
    }

    if result.is_empty() {
        return Err(SteamSyncError::InvalidState(format!(
            "基线 Default 预设的激活 {} group 中没有 {} 输入口，无法写入 {}。",
            target.source, target.vdf_input, target.input
        )));
    }

    Ok(result)
}

fn get_full_press_block(input_node: &VdfNode) -> Option<&VdfNode> {
    let activators = input_node.find_block("activators")?;
    activators
        .children
        .iter()
        .find(|n| n.is_block() && n.key.eq_ignore_ascii_case("Full_Press"))
}

fn get_full_press_bindings_block(input_node: &VdfNode) -> Option<&VdfNode> {
    get_full_press_block(input_node)?.find_block("bindings")
}

fn get_full_press_binding_text(input_node: &VdfNode) -> Option<&str> {
    get_full_press_bindings_block(input_node)?
        .find_all("binding")
        .find(|n| n.is_scalar())
        .and_then(|n| n.value.as_deref())
}

fn set_full_press_binding(input_node: &mut VdfNode, binding_text: &str) {
    let activators = input_node.get_or_add_block("activators");
    let full_press_idx = activators
        .children
        .iter()
        .position(|n| n.is_block() && n.key.eq_ignore_ascii_case("Full_Press"));

    let full_press = match full_press_idx {
        Some(idx) => &mut activators.children[idx],
        None => activators.add_block("Full_Press"),
    };

    let bindings = full_press.get_or_add_block("bindings");
    bindings.children.clear();
    bindings.add_scalar("binding", binding_text);
}

fn apply_trackpad_source(
    root: &mut VdfNode,
    source: &str,
    trackpad_name: &str,
    mode: SteamTrackpadMode,
    old_trackpad_modes: &mut HashMap<String, Option<String>>,
    applied_trackpad_modes: &mut Vec<AppliedTrackpadMode>,
) -> Result<(), SteamSyncError> {
    let layout_indices = extract_default_layout_indices(root)?;
    let groups = resolve_active_group_indices(
        &layout_indices.source_bindings,
        &layout_indices.group_indices,
        source,
    );
    if groups.is_empty() {
        return Err(SteamSyncError::InvalidState(format!(
            "基线 Default 预设没有激活的 {source} group，无法设置 {trackpad_name} 模式。"
        )));
    }

    let vdf_mode = map_trackpad_mode(mode);

    for (group_id, group_idx) in groups {
        let group = &mut root.children[group_idx];
        let current_mode = group.get_scalar("mode").map(str::to_string);
        old_trackpad_modes.insert(
            trackpad_history_key(trackpad_name, &group_id),
            current_mode.clone(),
        );

        if current_mode.as_deref() != Some(vdf_mode) {
            group.set_scalar("mode", vdf_mode);
            match mode {
                SteamTrackpadMode::ScrollWheel2D => rebuild_scroll_wheel_inputs(group),
                SteamTrackpadMode::Mouse => rebuild_mouse_inputs(group),
                SteamTrackpadMode::Disabled => {
                    // disabled 模式本身不依赖 inputs；保留原来的 inputs 块避免丢信息。
                }
            }
        }

        applied_trackpad_modes.push(AppliedTrackpadMode {
            trackpad: trackpad_name.to_string(),
            source: source.to_string(),
            group_id,
            vdf_mode: vdf_mode.to_string(),
        });
    }

    Ok(())
}

fn map_trackpad_mode(mode: SteamTrackpadMode) -> &'static str {
    match mode {
        SteamTrackpadMode::ScrollWheel2D => "scrollwheel",
        SteamTrackpadMode::Mouse => "absolute_mouse",
        SteamTrackpadMode::Disabled => "disabled",
    }
}

fn rebuild_scroll_wheel_inputs(group: &mut VdfNode) {
    let mut inputs = VdfNode::block("inputs");
    inputs.add(create_activator_input(
        "scroll_clockwise",
        "Full_Press",
        "mouse_wheel SCROLL_DOWN",
    ));
    inputs.add(create_activator_input(
        "scroll_counterclockwise",
        "Full_Press",
        "mouse_wheel SCROLL_UP",
    ));
    inputs.add(create_activator_input(
        "click",
        "Soft_Press",
        "mouse_button MIDDLE",
    ));
    replace_inputs_block(group, inputs);

    let settings = group.get_or_add_block("settings");
    if settings.get_scalar("scroll_angle").is_none() {
        settings.add_scalar("scroll_angle", "160");
    }
}

fn rebuild_mouse_inputs(group: &mut VdfNode) {
    let mut inputs = VdfNode::block("inputs");
    inputs.add(create_activator_input(
        "click",
        "Soft_Press",
        "mouse_button LEFT",
    ));
    replace_inputs_block(group, inputs);
}

fn replace_inputs_block(group: &mut VdfNode, new_inputs: VdfNode) {
    let mut first_index = None;
    for i in (0..group.children.len()).rev() {
        if group.children[i].is_block() && group.children[i].key == "inputs" {
            first_index = Some(i);
            group.children.remove(i);
        }
    }

    match first_index {
        Some(idx) if idx <= group.children.len() => group.children.insert(idx, new_inputs),
        _ => group.children.push(new_inputs),
    }
}

fn binding_history_key(input: &str, group_id: &str, vdf_input: &str) -> String {
    format!("{input}|{group_id}|{vdf_input}")
}

fn trackpad_history_key(trackpad: &str, group_id: &str) -> String {
    format!("{trackpad}|{group_id}")
}

// -------------------------------------------------------------------------
// 写入与路径校验
// -------------------------------------------------------------------------

fn resolve_existing_steam_dir(steam_dir: &Path) -> Result<PathBuf, SteamSyncError> {
    let raw = steam_dir.to_string_lossy();
    if raw.trim().is_empty() {
        return Err(SteamSyncError::SteamDirNotFound(
            "未找到 Steam 安装目录，请显式传入 steam_dir。".to_string(),
        ));
    }

    let normalized = normalize_steam_path(&raw).ok_or_else(|| {
        SteamSyncError::SteamDirNotFound(format!("Steam 安装目录路径非法：{}", steam_dir.display()))
    })?;
    if !normalized.is_dir() {
        return Err(SteamSyncError::SteamDirNotFound(normalized.to_string_lossy().into_owned()));
    }
    Ok(normalized)
}

fn normalize_output_file_name(
    output_file_name: Option<&str>,
    mode: SteamTemplateMode,
) -> Result<String, SteamSyncError> {
    let Some(raw) = output_file_name.map(str::trim).filter(|s| !s.is_empty()) else {
        return Ok(match mode {
            SteamTemplateMode::BlankPassthrough => BLANK_TEMPLATE_FILE_NAME.to_string(),
            SteamTemplateMode::BlankNeptuneViewKeyboard => {
                NEPTUNE_BLANK_TEMPLATE_FILE_NAME.to_string()
            }
            SteamTemplateMode::Mapped => DEFAULT_TEMPLATE_FILE_NAME.to_string(),
        });
    };

    let invalid_chars = ['\\', '/', ':', '*', '?', '"', '<', '>', '|'];
    if raw == "."
        || raw == ".."
        || raw.chars().any(|c| c.is_control() || invalid_chars.contains(&c))
        || Path::new(raw).file_name().and_then(|s| s.to_str()) != Some(raw)
    {
        return Err(SteamSyncError::InvalidArgument(
            "output_file_name 只能是 templates 目录下的单个文件名，不能包含路径分隔符或非法字符。"
                .to_string(),
        ));
    }

    let mut name = raw.to_string();
    if !name.to_ascii_lowercase().ends_with(".vdf") {
        name.push_str(".vdf");
    }
    Ok(name)
}

fn atomic_write_all_text(target_path: &Path, content: &str) -> Result<(), SteamSyncError> {
    let directory = target_path.parent().ok_or_else(|| {
        SteamSyncError::InvalidState(format!("目标路径没有父目录：{}", target_path.display()))
    })?;
    let file_name = target_path
        .file_name()
        .and_then(|n| n.to_str())
        .unwrap_or("template.vdf");
    let seq = TEMP_FILE_SEQ.fetch_add(1, Ordering::Relaxed);
    let temp_path = directory.join(format!(".{file_name}.{}-{seq}.tmp", std::process::id()));

    let write_res: Result<(), std::io::Error> = (|| {
        let mut file = OpenOptions::new()
            .write(true)
            .create_new(true)
            .open(&temp_path)?;
        file.write_all(content.as_bytes())?;
        file.sync_all()?;
        Ok(())
    })();

    if let Err(source) = write_res {
        let _ = fs::remove_file(&temp_path);
        return Err(SteamSyncError::Io {
            path: temp_path,
            source,
        });
    }

    if let Err(source) = fs::rename(&temp_path, target_path) {
        let _ = fs::remove_file(&temp_path);
        return Err(SteamSyncError::Io {
            path: target_path.to_path_buf(),
            source,
        });
    }

    Ok(())
}

fn build_next_step_guide(target_path: &Path, template_title: &str) -> Vec<String> {
    let file_name = target_path
        .file_name()
        .and_then(|n| n.to_str())
        .unwrap_or(DEFAULT_TEMPLATE_FILE_NAME);
    vec![
        "1. 打开 Steam → 设置 → 控制器 → Steam Controller 桌面布局（2026 款 Steam Controller 的 controller_type 为 controller_triton）。"
            .to_string(),
        format!(
            "2. 在模板下拉框中选择 “{template_title}”（文件 {file_name}），应用并确认保存为当前桌面配置。"
        ),
        "3. 回到桌面验证：右触摸板移动指针；R1 左键、L1 右键、X 右 Ctrl、A 回车、B Esc、Y 中键，D-Pad 为方向键。"
            .to_string(),
        "4. 若模板列表里暂时看不到新模板：完全退出并重启 Steam 后再查看；本工具只写 controller_base\\templates\\，不会改 413080 的云同步 autosave。"
            .to_string(),
    ]
}

fn build_blank_next_step_guide(target_path: &Path) -> Vec<String> {
    let file_name = target_path
        .file_name()
        .and_then(|n| n.to_str())
        .unwrap_or(BLANK_TEMPLATE_FILE_NAME);
    vec![
        "1. 打开 Steam → 设置 → 控制器 → Steam Controller 桌面布局（2026 款 Steam Controller 的 controller_type 为 controller_triton）。"
            .to_string(),
        format!(
            "2. 在模板下拉框中选择 “{BLANK_TEMPLATE_TITLE}”（文件 {file_name}），应用并保存为当前桌面配置。"
        ),
        "3. 把 DeskMouse 的 Steam 共存策略设为「仅游戏时礼让（OffOnlyInGame）」：Steam 桌面空闲时由 DeskMouse 接管，进入游戏后立刻礼让、退出游戏 400ms 后收回。"
            .to_string(),
        "4. 清零布局禁用全部 group 的输入输出、只保留骨架；本工具只写 controller_base\\templates\\，不会改 413080 的云同步 autosave。"
            .to_string(),
    ]
}

fn build_neptune_blank_next_step_guide(target_path: &Path) -> Vec<String> {
    let file_name = target_path
        .file_name()
        .and_then(|n| n.to_str())
        .unwrap_or(NEPTUNE_BLANK_TEMPLATE_FILE_NAME);
    vec![
        "1. 在 Steam Deck 桌面模式打开 Steam → 设置 → 控制器 → 桌面布局（Desktop Layout）→ 编辑。".to_string(),
        format!(
            "2. 点击当前布局名称 → 模板（Templates）→ 选择 “{NEPTUNE_BLANK_TEMPLATE_TITLE}”（文件 {file_name}）并应用。"
        ),
        "3. 该模板禁用其余所有手柄输入交给 desk-daemon 接管，仅保留 View（双框键）唤起 SteamOS 虚拟键盘；软键盘弹出或进入大屏幕/游戏时 desk-daemon 自动礼让。".to_string(),
        "4. 本工具只写入 controller_base/templates/，不会直接修改 413080 云同步 autosave。".to_string(),
    ]
}

// -------------------------------------------------------------------------
// 只读巡检辅助
// -------------------------------------------------------------------------

fn scan_config_set_file(file_path: &Path) -> SteamConfigSetScan {
    let file_name = file_path
        .file_name()
        .and_then(|n| n.to_str())
        .unwrap_or_default()
        .to_string();
    let full_path = normalize_path_buf(file_path).to_string_lossy().into_owned();
    let (controller_type_hint, serial_number_hint) = infer_config_set_target(&file_name);

    match vdf::parse_file(file_path) {
        Ok(root) => {
            let container = if root.key == "controller_config" {
                &root
            } else {
                root.find_block("controller_config").unwrap_or(&root)
            };

            let entry_blocks: Vec<&VdfNode> =
                container.children.iter().filter(|c| c.is_block()).collect();
            let app_ids: Vec<String> = entry_blocks.iter().map(|c| c.key.clone()).collect();
            let desktop_entry = entry_blocks
                .iter()
                .copied()
                .find(|c| c.key == DESKTOP_APP_ID);

            SteamConfigSetScan {
                path: full_path,
                file_name,
                controller_type_hint,
                serial_number_hint,
                entry_count: entry_blocks.len(),
                app_ids,
                has_413080_entry: desktop_entry.is_some(),
                entry_413080_summary: desktop_entry.map(summarize_scalar_block),
                error: None,
            }
        }
        Err(err) => SteamConfigSetScan {
            path: full_path,
            file_name,
            controller_type_hint,
            serial_number_hint,
            entry_count: 0,
            app_ids: Vec::new(),
            has_413080_entry: false,
            entry_413080_summary: None,
            error: Some(err.to_string()),
        },
    }
}

fn infer_config_set_target(file_name: &str) -> (Option<String>, Option<String>) {
    let lower = file_name.to_ascii_lowercase();
    if !lower.starts_with("configset_") || !lower.ends_with(".vdf") || file_name.len() < 14 {
        return (None, None);
    }

    let inner = &file_name["configset_".len()..file_name.len() - 4];
    if inner.trim().is_empty() {
        return (None, None);
    }

    if inner
        .get(.."controller_".len())
        .is_some_and(|p| p.eq_ignore_ascii_case("controller_"))
    {
        (Some(inner.to_string()), None)
    } else {
        (None, Some(inner.to_string()))
    }
}

fn summarize_scalar_block(block: &VdfNode) -> String {
    let pairs: Vec<String> = block
        .children
        .iter()
        .filter(|c| c.is_scalar())
        .map(|c| format!("{}={}", c.key, c.value.as_deref().unwrap_or("")))
        .collect();
    if pairs.is_empty() {
        "(空块)".to_string()
    } else {
        pairs.join(", ")
    }
}

fn scan_desktop_layout_file(file_path: &Path) -> SteamDesktopLayoutScan {
    let file_name = file_path
        .file_name()
        .and_then(|n| n.to_str())
        .unwrap_or_default()
        .to_string();
    let full_path = normalize_path_buf(file_path).to_string_lossy().into_owned();

    let root = match vdf::parse_file(file_path) {
        Ok(r) => r,
        Err(err) => {
            return SteamDesktopLayoutScan {
                path: full_path,
                file_name,
                title: None,
                controller_type: None,
                description: None,
                group_count: 0,
                enabled_group_count: 0,
                non_disabled_groups: Vec::new(),
                is_effectively_blank: false,
                preset_count: 0,
                preset_names: Vec::new(),
                default_preset_name: None,
                left_trackpad_mode: None,
                right_trackpad_mode: None,
                key_summaries: Vec::new(),
                unsupported_items: Vec::new(),
                error: Some(err.to_string()),
            };
        }
    };

    let presets: Vec<&VdfNode> = root.find_all("preset").filter(|n| n.is_block()).collect();
    let preset_names: Vec<String> = presets
        .iter()
        .map(|p| {
            p.get_scalar("name")
                .or_else(|| p.get_scalar("id"))
                .unwrap_or("(未命名)")
                .to_string()
        })
        .collect();

    let group_blocks: Vec<&VdfNode> = root.find_all("group").filter(|n| n.is_block()).collect();
    let non_disabled_groups: Vec<String> = group_blocks
        .iter()
        .filter(|g| {
            !g.get_scalar("mode")
                .is_some_and(|m| m.eq_ignore_ascii_case("disabled"))
        })
        .map(|g| g.get_scalar("id").unwrap_or("(无 id)").to_string())
        .collect();

    let is_effectively_blank = !group_blocks.is_empty()
        && non_disabled_groups.is_empty()
        && !contains_any_output_token(&root);

    let mut summaries = Vec::new();
    let mut unsupported = Vec::new();
    let mut default_preset_name = None;
    let mut left_trackpad_mode = None;
    let mut right_trackpad_mode = None;

    match extract_default_layout_indices(&root) {
        Ok(layout_indices) => {
            default_preset_name = Some(layout_indices.preset_name);
            let source_bindings = layout_indices.source_bindings;
            let group_indices = layout_indices.group_indices;

            for target in BINDING_TARGETS {
                let groups =
                    resolve_active_group_indices(&source_bindings, &group_indices, target.source);
                if groups.is_empty() {
                    unsupported.push(format!(
                        "Default 预设缺少激活的 {} 来源（{}）。",
                        target.source, target.input
                    ));
                    continue;
                }

                let mut found_input = false;
                for (group_id, group_idx) in groups {
                    let group = &root.children[group_idx];
                    let Some(input_node) = group.find_block("inputs").and_then(|inputs| {
                        inputs
                            .children
                            .iter()
                            .find(|n| n.is_block() && n.key == target.vdf_input)
                    }) else {
                        continue;
                    };

                    found_input = true;
                    let binding_text = get_full_press_binding_text(input_node).unwrap_or("");
                    let canonical = if !binding_text.is_empty() {
                        key_token_map::try_map_binding(binding_text).map(str::to_string)
                    } else {
                        None
                    };

                    if canonical.is_none() {
                        let display = if binding_text.is_empty() {
                            "(空)"
                        } else {
                            binding_text
                        };
                        unsupported.push(format!(
                            "{}（{}）：\"{display}\" 无法 1:1 映射为桌面鼠标规范动作。",
                            target.input, target.vdf_input
                        ));
                    }

                    summaries.push(SteamKeyBindingSummary {
                        input: target.input.to_string(),
                        group_id,
                        source: target.source.to_string(),
                        vdf_input: target.vdf_input.to_string(),
                        binding_text: binding_text.to_string(),
                        is_mapped: canonical.is_some(),
                        canonical_action: canonical,
                    });
                }

                if !found_input {
                    unsupported.push(format!(
                        "Default 预设的 {} group 中缺少 {} 输入口（{}）。",
                        target.source, target.vdf_input, target.input
                    ));
                }
            }

            left_trackpad_mode =
                read_trackpad_mode(&root, &source_bindings, &group_indices, "left_trackpad", &mut unsupported);
            right_trackpad_mode =
                read_trackpad_mode(&root, &source_bindings, &group_indices, "right_trackpad", &mut unsupported);
        }
        Err(err) => {
            unsupported.push(format!("Default 预设结构无法完整解析：{err}"));
        }
    }

    SteamDesktopLayoutScan {
        path: full_path,
        file_name,
        title: root.get_scalar("title").map(str::to_string),
        controller_type: root.get_scalar("controller_type").map(str::to_string),
        description: root.get_scalar("description").map(str::to_string),
        group_count: group_blocks.len(),
        enabled_group_count: non_disabled_groups.len(),
        non_disabled_groups,
        is_effectively_blank,
        preset_count: presets.len(),
        preset_names,
        default_preset_name,
        left_trackpad_mode,
        right_trackpad_mode,
        key_summaries: summaries,
        unsupported_items: dedup_non_blank(unsupported),
        error: None,
    }
}

fn read_trackpad_mode(
    root: &VdfNode,
    source_bindings: &[SourceBindingEntry],
    group_indices: &HashMap<String, usize>,
    source: &str,
    unsupported: &mut Vec<String>,
) -> Option<String> {
    let groups = resolve_active_group_indices(source_bindings, group_indices, source);
    if groups.is_empty() {
        unsupported.push(format!("Default 预设缺少激活的 {source} group。"));
        return None;
    }

    let (group_id, group_idx) = &groups[0];
    let mode = root.children[*group_idx].get_scalar("mode");
    match mode {
        Some(m) if !m.trim().is_empty() => Some(m.to_string()),
        _ => {
            unsupported.push(format!("{source}（group {group_id}）缺少 mode 字段。"));
            None
        }
    }
}

fn detect_current_account(steam_root: &Path) -> (Option<String>, Option<String>) {
    let login_users_path = steam_root.join("config").join("loginusers.vdf");
    if !login_users_path.is_file() {
        return (None, None);
    }

    let Ok(root) = vdf::parse_file(&login_users_path) else {
        return (None, None);
    };

    let users_block = if root.key == "users" {
        Some(&root)
    } else {
        root.find_block("users")
    };

    let Some(users) = users_block else {
        return (None, None);
    };

    let user_nodes: Vec<&VdfNode> = users.children.iter().filter(|c| c.is_block()).collect();
    if user_nodes.is_empty() {
        return (None, None);
    }

    let chosen = user_nodes
        .iter()
        .copied()
        .find(|n| n.get_scalar("MostRecent") == Some("1"))
        .or_else(|| {
            user_nodes
                .iter()
                .copied()
                .find(|n| n.get_scalar("AutoLogin") == Some("1"))
        })
        .or_else(|| {
            user_nodes
                .iter()
                .copied()
                .max_by_key(|n| {
                    n.get_scalar("Timestamp")
                        .and_then(|t| t.parse::<i64>().ok())
                        .unwrap_or(0)
                })
        })
        .expect("user_nodes 非空");

    let account_id = chosen
        .key
        .parse::<i64>()
        .ok()
        .filter(|&id64| id64 > STEAM_ID64_BASE)
        .map(|id64| (id64 - STEAM_ID64_BASE).to_string());

    let account_name = chosen
        .get_scalar("AccountName")
        .or_else(|| chosen.get_scalar("PersonaName"))
        .map(str::to_string);

    (account_id, account_name)
}

// -------------------------------------------------------------------------
// 路径与集合工具
// -------------------------------------------------------------------------

fn normalize_steam_path(raw: &str) -> Option<PathBuf> {
    let trimmed = raw.trim().trim_matches('"');
    if trimmed.is_empty() {
        return None;
    }

    #[cfg(windows)]
    let cleaned = trimmed.replace('/', "\\");
    #[cfg(not(windows))]
    let cleaned = trimmed.to_string();

    let abs = std::path::absolute(Path::new(&cleaned)).ok()?;
    Some(trim_trailing_separator(abs))
}

fn normalize_path_buf(path: &Path) -> PathBuf {
    match std::path::absolute(path) {
        Ok(abs) => trim_trailing_separator(abs),
        Err(_) => path.to_path_buf(),
    }
}

fn trim_trailing_separator(path: PathBuf) -> PathBuf {
    let s = path.to_string_lossy();
    // 保留盘符根目录如 "C:\" 或 "/"
    if s.len() <= 3 && (s.ends_with(":\\") || s == "/") {
        return path;
    }
    let trimmed = s.trim_end_matches(['\\', '/']);
    if trimmed.len() == 2 && trimmed.ends_with(':') {
        PathBuf::from(format!("{trimmed}\\"))
    } else if trimmed.is_empty() && s.starts_with('/') {
        PathBuf::from("/")
    } else {
        PathBuf::from(trimmed)
    }
}

fn collect_sorted_matching_files<F>(dir: &Path, predicate: F) -> Result<Vec<PathBuf>, std::io::Error>
where
    F: Fn(&str) -> bool,
{
    let mut files = Vec::new();
    for entry in fs::read_dir(dir)? {
        let entry = entry?;
        let path = entry.path();
        if path.is_file() {
            if let Some(name) = path.file_name().and_then(|n| n.to_str()) {
                if predicate(name) {
                    files.push(path);
                }
            }
        }
    }
    files.sort_by(|a, b| {
        let na = a.file_name().and_then(|s| s.to_str()).unwrap_or("");
        let nb = b.file_name().and_then(|s| s.to_str()).unwrap_or("");
        na.to_ascii_lowercase()
            .cmp(&nb.to_ascii_lowercase())
            .then_with(|| na.cmp(nb))
    });
    Ok(files)
}

fn sort_case_insensitive(items: &mut [String]) {
    items.sort_by(|a, b| {
        a.to_ascii_lowercase()
            .cmp(&b.to_ascii_lowercase())
            .then_with(|| a.cmp(b))
    });
}

fn dedup_non_blank(items: Vec<String>) -> Vec<String> {
    let mut seen = HashSet::new();
    let mut out = Vec::new();
    for item in items {
        if item.trim().is_empty() {
            continue;
        }
        if seen.insert(item.clone()) {
            out.push(item);
        }
    }
    out
}
