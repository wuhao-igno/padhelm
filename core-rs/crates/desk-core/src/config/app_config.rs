//! 强类型应用配置模型（schemaVersion = 3），与现有 `config.json` 字段逐字兼容。

use std::collections::BTreeMap;

use serde::{Deserialize, Deserializer, Serialize};

use crate::config::ActionBinding;

/// Steam 共存策略。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize, Default)]
pub enum SteamCoexistenceMode {
    /// 默认：检测到 Steam 运行即礼让，Steam 退出 6 秒后恢复接管。
    #[default]
    OffWhileSteam = 0,
    /// 手动：不因 Steam 自动礼让，由用户（UI/CLI）显式切换。
    Manual = 1,
    /// 仅游戏时礼让：Steam 客户端空闲时仍由 DeskMouse 接管，进入游戏后立刻礼让，
    /// 退出游戏回到桌面 400ms 后收回控制权。
    OffOnlyInGame = 2,
}

/// 触控板 LRA 触觉反馈强度。
/// 映射到 Triton 0x82 触觉命令报告的 `gain_db` 为：Low = -6 dB、Medium = -3 dB、High = 0 dB。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize, Default)]
pub enum TrackpadHapticStrength {
    /// 轻柔（-6 dB）。
    Low = 0,
    /// 适中（-3 dB，默认）。
    #[default]
    Medium = 1,
    /// 明显（0 dB）。
    High = 2,
}

/// 左扳机按住时的修饰层配置。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TriggerHoldLayerConfig {
    /// 是否启用左扳机修饰层。
    #[serde(default)]
    pub enabled: bool,
    /// 进入修饰层的高阈值（0..1），默认 `0.65`。
    #[serde(default = "default_enter_threshold")]
    pub enter_threshold: f64,
    /// 退出修饰层的低阈值（0..1），默认 `0.45`；必须小于进入阈值。
    #[serde(default = "default_exit_threshold")]
    pub exit_threshold: f64,
    /// 修饰层没有为某个按键配置绑定时，是否回退到基础绑定；默认 `true`。
    #[serde(default = "default_true")]
    pub fallthrough_to_base: bool,
    /// 修饰层生效期间的按键绑定。
    #[serde(default)]
    pub bindings: BTreeMap<String, ActionBinding>,
}

impl Default for TriggerHoldLayerConfig {
    fn default() -> Self {
        Self {
            enabled: false,
            enter_threshold: default_enter_threshold(),
            exit_threshold: default_exit_threshold(),
            fallthrough_to_base: true,
            bindings: BTreeMap::new(),
        }
    }
}

/// 轮盘条目（预留给轮盘 UI / 动作绑定）。
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize, Default)]
#[serde(rename_all = "camelCase")]
pub struct RadialMenuItem {
    /// 稳定的条目 id。
    #[serde(default)]
    pub id: String,
    /// 展示给用户的标签。
    #[serde(default)]
    pub label: String,
    /// 选中时希望触发的动作。
    #[serde(default)]
    pub action: ActionBinding,
}

/// 8 扇区轮盘的几何参数与预留条目列表（扇区 0 = 正上，顺时针编号）。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RadialMenuOptions {
    /// 中心死区半径（进入选择所需的最小摇杆矢量长度），默认 `0.35`。
    #[serde(default = "default_inner_deadzone")]
    pub inner_deadzone: f64,
    /// 中心死区的迟滞：已选中后掉到 `inner_deadzone - deadzone_hysteresis` 以下才取消选择，默认 `0.05`。
    #[serde(default = "default_deadzone_hysteresis")]
    pub deadzone_hysteresis: f64,
    /// 扇区边界的角度迟滞（度），默认 `6.0`。
    #[serde(default = "default_angular_hysteresis")]
    pub angular_hysteresis_degrees: f64,
    /// 扇区编号的顺时针旋转偏移（度），默认 `0.0`。
    #[serde(default)]
    pub rotation_offset_degrees: f64,
    /// 预留的轮盘条目列表。
    #[serde(default)]
    pub items: Vec<RadialMenuItem>,
}

impl Default for RadialMenuOptions {
    fn default() -> Self {
        Self {
            inner_deadzone: default_inner_deadzone(),
            deadzone_hysteresis: default_deadzone_hysteresis(),
            angular_hysteresis_degrees: default_angular_hysteresis(),
            rotation_offset_degrees: 0.0,
            items: Vec::new(),
        }
    }
}

/// 右扳机按住时打开的 8 扇区轮盘配置；默认关闭。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RightTriggerHoldConfig {
    /// 是否启用右扳机轮盘，默认关闭。
    #[serde(default)]
    pub enabled: bool,
    /// 打开轮盘的扳机高阈值（0..1），默认 `0.65`。
    #[serde(default = "default_enter_threshold")]
    pub enter_threshold: f64,
    /// 关闭轮盘的扳机低阈值（0..1），默认 `0.45`。
    #[serde(default = "default_exit_threshold")]
    pub exit_threshold: f64,
    /// 轮盘扇区的几何参数与预留条目列表。
    #[serde(default)]
    pub radial_menu: RadialMenuOptions,
}

impl Default for RightTriggerHoldConfig {
    fn default() -> Self {
        Self {
            enabled: false,
            enter_threshold: default_enter_threshold(),
            exit_threshold: default_exit_threshold(),
            radial_menu: RadialMenuOptions::default(),
        }
    }
}

/// 音频转震动驱动（伴随程序 `音频转震动.exe`）联动配置。
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AudioHapticsConfig {
    /// 音频转震动可执行文件绝对路径（允许为空字符串表示未配置）。
    #[serde(default = "default_audio_haptics_path")]
    pub executable_path: String,
    /// 是否在启动子进程时注入 `SC_LIZARD_RESCUE=0`，默认 `true`。
    #[serde(default = "default_true")]
    pub disable_lizard_rescue: bool,
}

impl AudioHapticsConfig {
    /// 默认的音频转震动驱动可执行文件路径。
    pub const DEFAULT_EXECUTABLE_PATH: &'static str =
        r"C:\User Apps\Apps\steam controller 音频控制驱动\音频转震动.exe";
}

impl Default for AudioHapticsConfig {
    fn default() -> Self {
        Self {
            executable_path: default_audio_haptics_path(),
            disable_lizard_rescue: true,
        }
    }
}

/// 强类型 JSON 配置（`schemaVersion = 3`）。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AppConfig {
    /// 配置结构版本号，目前为 `3`（v1/v2 旧配置会在读取时无损迁移）。
    #[serde(default = "default_schema_version")]
    pub schema_version: i32,
    /// 是否随 Windows 登录自动启动。
    #[serde(default)]
    pub auto_start: bool,
    /// Steam 共存模式，默认 `OffWhileSteam`。
    #[serde(default)]
    pub steam_coexistence_mode: SteamCoexistenceMode,
    /// 右触控板相对鼠标灵敏度（像素/整块触控板归一化位移），默认 `1200.0`。
    #[serde(default = "default_mouse_sensitivity")]
    pub mouse_sensitivity: f64,
    /// 右触控板逐次采样的最小位移阈值（归一化坐标），默认 `0.0005`。
    #[serde(default = "default_mouse_deadzone")]
    pub mouse_deadzone: f64,
    /// 左触控板 2D 滚轮灵敏度（滚轮格数/整块触控板归一化位移），默认 `32.0`。
    #[serde(default = "default_scroll_sensitivity")]
    pub scroll_sensitivity: f64,
    /// 是否反转左触控板的垂直滚动方向。
    #[serde(default)]
    pub invert_vertical_scroll: bool,
    /// 是否反转左触控板的水平滚动方向。
    #[serde(default)]
    pub invert_horizontal_scroll: bool,
    /// 是否启用左右触控板下 LRA 的触觉反馈（默认开启；缺字段时也取 `true`）。
    #[serde(default = "default_true")]
    pub trackpad_haptics_enabled: bool,
    /// 触控板触觉反馈强度，默认 `Medium`。
    #[serde(default)]
    pub trackpad_haptics_strength: TrackpadHapticStrength,
    /// 手柄按键 → 动作绑定。
    #[serde(default)]
    pub bindings: BTreeMap<String, ActionBinding>,
    /// 左扳机按住时生效的修饰层。
    #[serde(default)]
    pub left_trigger_hold: TriggerHoldLayerConfig,
    /// 右扳机按住时打开的 8 扇区轮盘。
    #[serde(default)]
    pub right_trigger_hold: RightTriggerHoldConfig,
    /// 音频转震动驱动联动配置。
    #[serde(default)]
    pub audio_haptics: AudioHapticsConfig,
}

impl AppConfig {
    /// 当前配置结构版本。
    pub const CURRENT_SCHEMA_VERSION: i32 = 3;

    /// 统计有效（非 `None`）的基础绑定数量。
    pub fn count_effective_bindings(&self) -> usize {
        self.bindings.values().filter(|b| !b.is_none()).count()
    }

    /// 统计左扳机修饰层有效（非 `None`）的绑定数量。
    pub fn count_effective_left_trigger_bindings(&self) -> usize {
        self.left_trigger_hold
            .bindings
            .values()
            .filter(|b| !b.is_none())
            .count()
    }

    /// 序列化为带缩进的规范 camelCase JSON 文本。
    pub fn to_json_pretty(&self) -> Result<String, serde_json::Error> {
        serde_json::to_string_pretty(self)
    }

    /// 反序列化 JSON 文本为 [`AppConfig`]（支持注释、尾逗号与旧版 `null` 扩展段迁移）。
    pub fn from_json_str(json: &str) -> Result<Self, String> {
        let cleaned = strip_json_comments_and_trailing_commas(json);
        let raw: RawAppConfig =
            serde_json::from_str(&cleaned).map_err(|e| format!("JSON 解析失败：{e}"))?;
        raw.into_app_config()
    }
}

impl Default for AppConfig {
    fn default() -> Self {
        Self {
            schema_version: Self::CURRENT_SCHEMA_VERSION,
            auto_start: false,
            steam_coexistence_mode: SteamCoexistenceMode::OffWhileSteam,
            mouse_sensitivity: default_mouse_sensitivity(),
            mouse_deadzone: default_mouse_deadzone(),
            scroll_sensitivity: default_scroll_sensitivity(),
            invert_vertical_scroll: false,
            invert_horizontal_scroll: false,
            trackpad_haptics_enabled: true,
            trackpad_haptics_strength: TrackpadHapticStrength::Medium,
            bindings: BTreeMap::new(),
            left_trigger_hold: TriggerHoldLayerConfig::default(),
            right_trigger_hold: RightTriggerHoldConfig::default(),
            audio_haptics: AudioHapticsConfig::default(),
        }
    }
}

/// 区分“JSON 缺省”与“显式写入 null”的中间结构，确保 v1/v2 `null` 兼容与 v3 `null` 拒绝语义与 C# 完全一致。
#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct RawAppConfig {
    #[serde(default = "default_schema_version")]
    schema_version: i32,
    #[serde(default)]
    auto_start: bool,
    #[serde(default)]
    steam_coexistence_mode: SteamCoexistenceMode,
    #[serde(default = "default_mouse_sensitivity")]
    mouse_sensitivity: f64,
    #[serde(default = "default_mouse_deadzone")]
    mouse_deadzone: f64,
    #[serde(default = "default_scroll_sensitivity")]
    scroll_sensitivity: f64,
    #[serde(default)]
    invert_vertical_scroll: bool,
    #[serde(default)]
    invert_horizontal_scroll: bool,
    #[serde(default = "default_true")]
    trackpad_haptics_enabled: bool,
    #[serde(default)]
    trackpad_haptics_strength: TrackpadHapticStrength,
    #[serde(default, deserialize_with = "deserialize_double_option")]
    bindings: Option<Option<BTreeMap<String, ActionBinding>>>,
    #[serde(default, deserialize_with = "deserialize_double_option")]
    left_trigger_hold: Option<Option<RawTriggerHoldLayerConfig>>,
    #[serde(default, deserialize_with = "deserialize_double_option")]
    right_trigger_hold: Option<Option<RawRightTriggerHoldConfig>>,
    #[serde(default, deserialize_with = "deserialize_double_option")]
    audio_haptics: Option<Option<RawAudioHapticsConfig>>,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct RawTriggerHoldLayerConfig {
    #[serde(default)]
    enabled: bool,
    #[serde(default = "default_enter_threshold")]
    enter_threshold: f64,
    #[serde(default = "default_exit_threshold")]
    exit_threshold: f64,
    #[serde(default = "default_true")]
    fallthrough_to_base: bool,
    #[serde(default, deserialize_with = "deserialize_double_option")]
    bindings: Option<Option<BTreeMap<String, ActionBinding>>>,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct RawRightTriggerHoldConfig {
    #[serde(default)]
    enabled: bool,
    #[serde(default = "default_enter_threshold")]
    enter_threshold: f64,
    #[serde(default = "default_exit_threshold")]
    exit_threshold: f64,
    #[serde(default, deserialize_with = "deserialize_double_option")]
    radial_menu: Option<Option<RawRadialMenuOptions>>,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct RawRadialMenuOptions {
    #[serde(default = "default_inner_deadzone")]
    inner_deadzone: f64,
    #[serde(default = "default_deadzone_hysteresis")]
    deadzone_hysteresis: f64,
    #[serde(default = "default_angular_hysteresis")]
    angular_hysteresis_degrees: f64,
    #[serde(default)]
    rotation_offset_degrees: f64,
    #[serde(default, deserialize_with = "deserialize_double_option")]
    items: Option<Option<Vec<RadialMenuItem>>>,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct RawAudioHapticsConfig {
    #[serde(
        default = "default_opt_audio_path",
        deserialize_with = "deserialize_double_option"
    )]
    executable_path: Option<Option<String>>,
    #[serde(default = "default_true")]
    disable_lizard_rescue: bool,
}

fn default_opt_audio_path() -> Option<Option<String>> {
    Some(Some(default_audio_haptics_path()))
}

impl RawAppConfig {
    fn into_app_config(self) -> Result<AppConfig, String> {
        let is_legacy = self.schema_version == 1 || self.schema_version == 2;

        let bindings = match self.bindings {
            None => BTreeMap::new(),
            Some(Some(b)) => b,
            Some(None) => return Err("bindings 不能为 null。".to_string()),
        };

        let left_trigger_hold = match self.left_trigger_hold {
            None => TriggerHoldLayerConfig::default(),
            Some(None) if is_legacy => TriggerHoldLayerConfig::default(),
            Some(None) => return Err("leftTriggerHold 不能为 null。".to_string()),
            Some(Some(lt)) => {
                let lt_bindings = match lt.bindings {
                    None => BTreeMap::new(),
                    Some(None) if is_legacy => BTreeMap::new(),
                    Some(None) => return Err("leftTriggerHold.bindings 不能为 null。".to_string()),
                    Some(Some(b)) => b,
                };
                TriggerHoldLayerConfig {
                    enabled: lt.enabled,
                    enter_threshold: lt.enter_threshold,
                    exit_threshold: lt.exit_threshold,
                    fallthrough_to_base: lt.fallthrough_to_base,
                    bindings: lt_bindings,
                }
            }
        };

        let right_trigger_hold = match self.right_trigger_hold {
            None => RightTriggerHoldConfig::default(),
            Some(None) if is_legacy => RightTriggerHoldConfig::default(),
            Some(None) => return Err("rightTriggerHold 不能为 null。".to_string()),
            Some(Some(rt)) => {
                let radial_menu = match rt.radial_menu {
                    None => RadialMenuOptions::default(),
                    Some(None) if is_legacy => RadialMenuOptions::default(),
                    Some(None) => {
                        return Err("rightTriggerHold.radialMenu 不能为 null。".to_string())
                    }
                    Some(Some(rm)) => {
                        let items = match rm.items {
                            None => Vec::new(),
                            Some(None) if is_legacy => Vec::new(),
                            Some(None) => {
                                return Err("rightTriggerHold.radialMenu.items 不能为 null。".to_string())
                            }
                            Some(Some(items)) => items,
                        };
                        RadialMenuOptions {
                            inner_deadzone: rm.inner_deadzone,
                            deadzone_hysteresis: rm.deadzone_hysteresis,
                            angular_hysteresis_degrees: rm.angular_hysteresis_degrees,
                            rotation_offset_degrees: rm.rotation_offset_degrees,
                            items,
                        }
                    }
                };
                RightTriggerHoldConfig {
                    enabled: rt.enabled,
                    enter_threshold: rt.enter_threshold,
                    exit_threshold: rt.exit_threshold,
                    radial_menu,
                }
            }
        };

        let audio_haptics = match self.audio_haptics {
            None => AudioHapticsConfig::default(),
            Some(None) if is_legacy => AudioHapticsConfig::default(),
            Some(None) => return Err("audioHaptics 不能为 null。".to_string()),
            Some(Some(ah)) => {
                let executable_path = match ah.executable_path {
                    None => default_audio_haptics_path(),
                    Some(Some(p)) => p,
                    Some(None) => {
                        return Err(
                            "audioHaptics.executablePath 不能为 null（未配置请使用空字符串）。"
                                .to_string(),
                        )
                    }
                };
                AudioHapticsConfig {
                    executable_path,
                    disable_lizard_rescue: ah.disable_lizard_rescue,
                }
            }
        };

        Ok(AppConfig {
            schema_version: self.schema_version,
            auto_start: self.auto_start,
            steam_coexistence_mode: self.steam_coexistence_mode,
            mouse_sensitivity: self.mouse_sensitivity,
            mouse_deadzone: self.mouse_deadzone,
            scroll_sensitivity: self.scroll_sensitivity,
            invert_vertical_scroll: self.invert_vertical_scroll,
            invert_horizontal_scroll: self.invert_horizontal_scroll,
            trackpad_haptics_enabled: self.trackpad_haptics_enabled,
            trackpad_haptics_strength: self.trackpad_haptics_strength,
            bindings,
            left_trigger_hold,
            right_trigger_hold,
            audio_haptics,
        })
    }
}

fn deserialize_double_option<'de, T, D>(deserializer: D) -> Result<Option<Option<T>>, D::Error>
where
    T: Deserialize<'de>,
    D: Deserializer<'de>,
{
    Option::<T>::deserialize(deserializer).map(Some)
}

const fn default_schema_version() -> i32 {
    AppConfig::CURRENT_SCHEMA_VERSION
}
const fn default_mouse_sensitivity() -> f64 {
    1200.0
}
const fn default_mouse_deadzone() -> f64 {
    0.0005
}
const fn default_scroll_sensitivity() -> f64 {
    32.0
}
const fn default_true() -> bool {
    true
}
const fn default_enter_threshold() -> f64 {
    0.65
}
const fn default_exit_threshold() -> f64 {
    0.45
}
const fn default_inner_deadzone() -> f64 {
    0.35
}
const fn default_deadzone_hysteresis() -> f64 {
    0.05
}
const fn default_angular_hysteresis() -> f64 {
    6.0
}
fn default_audio_haptics_path() -> String {
    AudioHapticsConfig::DEFAULT_EXECUTABLE_PATH.to_string()
}

/// 剥离 JSON 中的 `//` / `/* */` 注释以及对象/数组尾随逗号（对齐 C# `ConfigJson` 宽容读取行为）。
pub(crate) fn strip_json_comments_and_trailing_commas(input: &str) -> String {
    let bytes = input.as_bytes();
    let mut out = String::with_capacity(input.len());
    let mut i = 0;
    let mut in_string = false;
    let mut escape = false;

    while i < bytes.len() {
        let ch = bytes[i];
        if in_string {
            let s = &input[i..];
            let c = s.chars().next().unwrap();
            out.push(c);
            i += c.len_utf8();
            if escape {
                escape = false;
            } else if c == '\\' {
                escape = true;
            } else if c == '"' {
                in_string = false;
            }
            continue;
        }

        if ch == b'"' {
            in_string = true;
            out.push('"');
            i += 1;
            continue;
        }

        if ch == b'/' && i + 1 < bytes.len() {
            if bytes[i + 1] == b'/' {
                i += 2;
                while i < bytes.len() && bytes[i] != b'\n' {
                    i += 1;
                }
                continue;
            }
            if bytes[i + 1] == b'*' {
                i += 2;
                while i + 1 < bytes.len() && !(bytes[i] == b'*' && bytes[i + 1] == b'/') {
                    i += 1;
                }
                i = (i + 2).min(bytes.len());
                continue;
            }
        }

        if ch == b',' {
            // 向后跳过空白与注释，若紧接着是 `}` 或 `]` 则忽略该尾逗号。
            let mut j = i + 1;
            let mut is_trailing = false;
            while j < bytes.len() {
                let next = bytes[j];
                if next.is_ascii_whitespace() {
                    j += 1;
                } else if next == b'/' && j + 1 < bytes.len() && bytes[j + 1] == b'/' {
                    j += 2;
                    while j < bytes.len() && bytes[j] != b'\n' {
                        j += 1;
                    }
                } else if next == b'/' && j + 1 < bytes.len() && bytes[j + 1] == b'*' {
                    j += 2;
                    while j + 1 < bytes.len() && !(bytes[j] == b'*' && bytes[j + 1] == b'/') {
                        j += 1;
                    }
                    j = (j + 2).min(bytes.len());
                } else {
                    is_trailing = next == b'}' || next == b']';
                    break;
                }
            }
            if is_trailing {
                i += 1;
                continue;
            }
        }

        let s = &input[i..];
        let c = s.chars().next().unwrap();
        out.push(c);
        i += c.len_utf8();
    }

    out
}
