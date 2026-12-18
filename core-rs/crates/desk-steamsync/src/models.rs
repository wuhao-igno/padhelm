//! Steam 桌面布局同步与巡检的数据传输对象（DTO，JSON camelCase 对齐 C# 黄金参考）。

use std::collections::BTreeMap;

use serde::{Deserialize, Serialize};

/// 2026 款 Steam Controller 的 VDF `controller_type`。
pub const TRITON_CONTROLLER_TYPE: &str = "controller_triton";

/// Steam Deck 内置控制器的 VDF `controller_type`。
pub const NEPTUNE_CONTROLLER_TYPE: &str = "controller_neptune";

/// 默认映射模板标题（写入 VDF 根节点的 `title`）。
pub const DEFAULT_TEMPLATE_TITLE: &str = "Steam Controller 桌面鼠标";

/// 清零模板标题（`Steam Controller 桌面清零 (DeskMouse 接管)`）。
pub const BLANK_TEMPLATE_TITLE: &str = "Steam Controller 桌面清零 (DeskMouse 接管)";

/// Steam Deck 专用清零模板标题（保留 View 键唤起 SteamOS 虚拟键盘，其余全部禁用）。
pub const NEPTUNE_BLANK_TEMPLATE_TITLE: &str = "Steam Deck 桌面清零 (DeskMouse 接管)";

/// `bindings` 字典要求的 10 个槽位，顺序固定用于错误提示与结果输出。
pub const BINDING_INPUT_NAMES: [&str; 10] = [
    "R1",
    "L1",
    "A",
    "B",
    "X",
    "Y",
    "DPadUp",
    "DPadDown",
    "DPadLeft",
    "DPadRight",
];

/// Steam 桌面模板的生成模式。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default, Serialize, Deserialize)]
pub enum SteamTemplateMode {
    /// 默认：映射当前配置的 10 个槽位与两只触摸板（配合 `OffWhileSteam` 使用）。
    #[default]
    Mapped = 0,
    /// 全清零透传（Triton）：克隆真实基线、禁用全部 `group` 并删除其 `inputs`/`settings`/`gameactions`（配合 `OffOnlyInGame` 使用）。
    BlankPassthrough = 1,
    /// Steam Deck 桌面清零（Neptune）：禁用其余全部 `group`，仅保留 View 键（`button_menu`）唤起 SteamOS 虚拟键盘（`controller_action SHOW_KEYBOARD`）。
    BlankNeptuneViewKeyboard = 2,
}

/// 触控板在桌面布局中的用途；映射到 Steam VDF 的 `group.mode`。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum SteamTrackpadMode {
    /// 2D 滚轮：映射为 Steam 原生 `scrollwheel` 模式（默认用于左触摸板）。
    ScrollWheel2D,
    /// 桌面鼠标：映射为 `absolute_mouse` 模式（默认用于右触摸板）。
    Mouse,
    /// 禁用触摸板：映射为 `disabled` 模式。
    Disabled,
}

/// Steam Desktop Layout 同步用的中立配置 DTO。
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SteamSyncProfile {
    /// 在 Steam 模板列表中显示的标题。
    pub template_title: String,
    /// VDF 根字段 `controller_type`，默认 `controller_triton`。
    pub controller_type: String,
    /// 逻辑输入名（R1/L1/A/B/X/Y/DPadUp/DPadDown/DPadLeft/DPadRight）到规范动作的映射。
    pub bindings: BTreeMap<String, String>,
    /// 左触摸板用途，默认 2D 滚轮。
    pub left_trackpad_mode: SteamTrackpadMode,
    /// 右触摸板用途，默认鼠标。
    pub right_trackpad_mode: SteamTrackpadMode,
}

impl Default for SteamSyncProfile {
    fn default() -> Self {
        Self::create_default()
    }
}

impl SteamSyncProfile {
    /// 创建一期默认配置：R1=左键、L1=右键、A=Enter、B=Esc、X=右 Ctrl、Y=中键、D-Pad=方向键。
    pub fn create_default() -> Self {
        Self {
            template_title: DEFAULT_TEMPLATE_TITLE.to_string(),
            controller_type: TRITON_CONTROLLER_TYPE.to_string(),
            bindings: Self::create_default_bindings(),
            left_trackpad_mode: SteamTrackpadMode::ScrollWheel2D,
            right_trackpad_mode: SteamTrackpadMode::Mouse,
        }
    }

    /// 创建一期默认的 10 个绑定。
    pub fn create_default_bindings() -> BTreeMap<String, String> {
        let mut map = BTreeMap::new();
        map.insert("R1".to_string(), "MouseButton:Left".to_string());
        map.insert("L1".to_string(), "MouseButton:Right".to_string());
        map.insert("A".to_string(), "Key:Return".to_string());
        map.insert("B".to_string(), "Key:Escape".to_string());
        map.insert("X".to_string(), "Key:RightControl".to_string());
        map.insert("Y".to_string(), "MouseButton:Middle".to_string());
        map.insert("DPadUp".to_string(), "Key:Up".to_string());
        map.insert("DPadDown".to_string(), "Key:Down".to_string());
        map.insert("DPadLeft".to_string(), "Key:Left".to_string());
        map.insert("DPadRight".to_string(), "Key:Right".to_string());
        map
    }
}

/// 已写入（或在预览中计划写入）`Default` 预设的一个输入绑定。
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AppliedBinding {
    pub input: String,
    pub source: String,
    pub group_id: String,
    pub vdf_input: String,
    pub canonical_action: String,
    pub binding_text: String,
    /// 便于日志展示的位置描述（`Default/group[{groupId}]/{vdfInput}`）。
    pub location: String,
}

impl AppliedBinding {
    pub fn new(
        input: impl Into<String>,
        source: impl Into<String>,
        group_id: impl Into<String>,
        vdf_input: impl Into<String>,
        canonical_action: impl Into<String>,
        binding_text: impl Into<String>,
    ) -> Self {
        let group_id = group_id.into();
        let vdf_input = vdf_input.into();
        let location = format!("Default/group[{group_id}]/{vdf_input}");
        Self {
            input: input.into(),
            source: source.into(),
            group_id,
            vdf_input,
            canonical_action: canonical_action.into(),
            binding_text: binding_text.into(),
            location,
        }
    }
}

/// 已写入的触摸板 mode 信息。
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AppliedTrackpadMode {
    pub trackpad: String,
    pub source: String,
    pub group_id: String,
    pub vdf_mode: String,
}

/// `sync_template_to_steam` 返回的结构化结果。
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SteamSyncResult {
    /// 本次生成的模板模式：默认映射布局，或配合 `OffOnlyInGame` 的全清零布局。
    pub template_mode: SteamTemplateMode,
    /// 最终目标路径：`<Steam>\controller_base\templates\<outputFileName>`。
    pub target_path: String,
    /// 是否真的写盘；`dry_run=true` 时始终为 `false`。
    pub written: bool,
    pub dry_run: bool,
    /// 输出文本（重新解析后的字段）是否通过完整校验；`dry_run` 时也在内存里校验。
    pub verified: bool,
    /// 生成出来的完整 VDF 文本，可作 dry-run 预览。
    pub generated_vdf: String,
    /// 相对基线（`controller_type`、`title`、10 个绑定、触摸板 mode 等）的中文差异摘要。
    pub diff_summary: String,
    /// 基线来源：实际 `desktop_neptune.vdf` 的路径，或“内置最小合法基线”。
    pub baseline_source: String,
    /// 本次应用到 `Default` 预设的 10 个绑定。
    pub applied_bindings: Vec<AppliedBinding>,
    /// 左右触摸板最终采用的 VDF mode。
    pub applied_trackpad_modes: Vec<AppliedTrackpadMode>,
    /// 中文告警；例如回退内置基线。
    pub warnings: Vec<String>,
    /// 给用户 / Agent 在 Steam UI 里选择模板的简明步骤。
    pub next_step_guide: Vec<String>,
}

/// 对一个 `configset_*.vdf` 的只读扫描结果。
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SteamConfigSetScan {
    /// 文件绝对路径。
    pub path: String,
    /// 文件名，例如 `configset_controller_triton.vdf`。
    pub file_name: String,
    /// 从文件名推断的控制器类型；`configset_controller_triton.vdf` 对应 `controller_triton`。
    pub controller_type_hint: Option<String>,
    /// 从文件名推断的控制器序列号（例如 `configset_TST0000000001.vdf` 对应 `TST0000000001`）；通用类型 configset 为 `None`。
    pub serial_number_hint: Option<String>,
    /// `controller_config` 下的条目数（每个 appid 一条）。
    pub entry_count: usize,
    /// `controller_config` 下出现的 appid，按文件顺序。
    pub app_ids: Vec<String>,
    /// 是否包含 `413080` 条目（Steam Controller 桌面配置使用的 appid）。
    #[serde(rename = "has413080Entry")]
    pub has_413080_entry: bool,
    /// `413080` 条目的概要，例如 `autosave=1`。
    #[serde(rename = "entry413080Summary")]
    pub entry_413080_summary: Option<String>,
    /// 解析失败时的中文错误；正常为 `None`。
    pub error: Option<String>,
}

/// `Desktop` 预设中一个输入口的绑定摘要。
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SteamKeyBindingSummary {
    /// 面向使用者的逻辑输入名，例如 `R1`、`A`、`DPadUp`。
    pub input: String,
    /// 所属 `group` 的 id。
    pub group_id: String,
    /// `group_source_bindings` 中的来源名，例如 `switch`、`button_diamond`、`dpad`。
    pub source: String,
    /// VDF `inputs` 里的输入名，例如 `right_bumper`、`button_a`、`dpad_north`。
    pub vdf_input: String,
    /// VDF 里的原始绑定字符串，例如 `key_press RETURN`。
    pub binding_text: String,
    /// 可 1:1 映射时的规范动作；无法映射时为 `None`。
    pub canonical_action: Option<String>,
    /// 是否成功映射到 `key_token_map` 的 Exact 表。
    pub is_mapped: bool,
}

/// 对一个 `controller_mappings` VDF 文件的只读解析摘要。
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SteamDesktopLayoutScan {
    /// 文件绝对路径。
    pub path: String,
    /// 文件名。
    pub file_name: String,
    /// 根节点 `controller_mappings` 的 `title`。
    pub title: Option<String>,
    /// 文件内实际解析到的 `controller_type`（不是按文件名猜的）。
    pub controller_type: Option<String>,
    /// 根节点的 `description`。
    pub description: Option<String>,
    pub group_count: usize,
    /// `mode` 不是 `disabled` 的 group 数量（清零布局必须为 0）。
    pub enabled_group_count: usize,
    /// `mode` 不是 `disabled` 的 group id 列表（清零布局必须为空）。
    pub non_disabled_groups: Vec<String>,
    /// 是否“事实上全清零”：全部 group 都是 `disabled`，且全树找不到任何 `binding` 产出节点或输出 token。
    pub is_effectively_blank: bool,
    pub preset_count: usize,
    pub preset_names: Vec<String>,
    pub default_preset_name: Option<String>,
    /// `Default` 预设中左触摸板激活 group 的 VDF mode；未找到时为 `None`。
    pub left_trackpad_mode: Option<String>,
    /// `Default` 预设中右触摸板激活 group 的 VDF mode；未找到时为 `None`。
    pub right_trackpad_mode: Option<String>,
    /// `Default` 预设的键位摘要。
    pub key_summaries: Vec<SteamKeyBindingSummary>,
    /// 本文件 `Default` 预设里无法 1:1 映射的绑定或结构项。
    pub unsupported_items: Vec<String>,
    /// 解析失败时的中文错误；正常为 `None`。
    pub error: Option<String>,
}

/// `inspect_current_desktop_layouts` 返回的结构化只读诊断报告。
#[derive(Debug, Clone, PartialEq, Eq, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SteamDesktopLayoutReport {
    pub steam_directory: Option<String>,
    pub steam_directory_exists: bool,
    /// `Steam Controller Configs` 下的全部账号目录 id。
    pub account_ids: Vec<String>,
    /// 当前账号 id（由 `loginusers.vdf` 的 SteamID64 减去基址换算），无法确定时为 `None`。
    pub current_account_id: Option<String>,
    pub current_account_name: Option<String>,
    pub current_account_directory: Option<String>,
    /// 当前账号的 `config` 目录。
    pub config_directory: Option<String>,
    /// `configset_controller_triton.vdf` 路径。
    pub triton_config_set_path: Option<String>,
    pub triton_config_set_present: bool,
    pub triton_config_set_entry_count: usize,
    #[serde(rename = "tritonConfigSetHas413080Entry")]
    pub triton_config_set_has_413080_entry: bool,
    /// 当前账号 `config` 下的 `413080` 目录（桌面配置）。
    pub desktop_config_directory: Option<String>,
    /// 当前 `413080` 目录里最相关的布局路径（序列号 triton 布局 → `controller_triton.vdf` → 其他 triton → 首个）。
    pub effective_layout_path: Option<String>,
    /// `effective_layout_path` 文件内实际解析到的 `controller_type`。
    pub actual_controller_type: Option<String>,
    /// 选中的布局是否是 `controller_triton`。
    pub effective_layout_is_triton: bool,
    /// 当前生效的桌面布局是否已经在事实上全清零（全部 group disabled 且零输出）。
    pub effective_layout_is_blank: bool,
    /// 选中布局的键位摘要，便于直接展示。
    pub key_summaries: Vec<SteamKeyBindingSummary>,
    /// 选中布局的不支持项，以及 `controller_type` 不匹配等顶层诊断。
    pub unsupported_items: Vec<String>,
    pub warnings: Vec<String>,
    /// 所有扫描过的 `configset_*.vdf` 摘要。
    pub config_sets: Vec<SteamConfigSetScan>,
    /// `413080` 目录里所有扫描过的 `*.vdf` 布局摘要。
    pub layouts: Vec<SteamDesktopLayoutScan>,
}

/// 可由调用方注入的 Steam 注册表探测结果（避免 `desk-steamsync` 强依赖 Win32 crate）。
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct SteamRegistryHint {
    /// `HKCU\Software\Valve\Steam\SteamPath` 的值（Steam 可能写正斜杠）。
    pub steam_path: Option<String>,
    /// `HKCU\Software\Valve\Steam\SteamExe` 的值（取其父目录）。
    pub steam_exe: Option<String>,
}
