//! 运行时状态模型与原子状态文件读写（兼容 `%LOCALAPPDATA%\SteamControllerDesk\runtime-status.json`）。

use std::fs;
use std::path::{Path, PathBuf};

use serde::{Deserialize, Serialize};

use crate::coexistence::SteamState;
use crate::config::write_text_atomic;
use crate::input::InputBackendKind;

/// 引擎对外报告的运行状态。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize, Default)]
pub enum RuntimeState {
    /// 已接管手柄并正在注入。
    Active = 0,
    /// 检测到 Steam 运行，已释放手柄礼让。
    YieldedToSteam = 1,
    /// 用户暂停或系统休眠挂起。
    Paused = 2,
    /// 没有检测到已连接的 Steam Controller。
    #[default]
    NoController = 3,
    /// 初始化/注入/配置等出现错误，详细原因见 `last_message`。
    Error = 4,
}

/// 可序列化的运行时状态模型，写入 `runtime-status.json` 供 CLI / Agent / WinUI 3 读取。
/// JSON 字段为 camelCase，枚举写为字符串。
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RuntimeStatus {
    /// 引擎进程 PID。
    pub pid: u32,
    /// 本次状态生成时间（UTC，ISO 8601）。
    pub updated_at_utc: String,
    /// 引擎运行态。
    pub state: RuntimeState,
    /// 最近一次探测到的 Steam 状态。
    pub steam_state: SteamState,
    /// 当前/最近打开的手柄名称；未连接时为空字符串。
    #[serde(default)]
    pub controller_name: String,
    /// 前台窗口进程完整性级别是否高于当前进程（UIPI 可能拦截注入）。
    #[serde(default)]
    pub foreground_elevated: bool,
    /// 当前配置文件绝对路径。
    #[serde(default)]
    pub config_path: String,
    /// 当前生效的非 `None` 绑定数量。
    #[serde(default)]
    pub bindings_count: usize,
    /// 当前输入注入后端种类。
    #[serde(default)]
    pub input_backend: InputBackendKind,
    /// 输入后端的中文名称（诊断用）。
    #[serde(default = "default_backend_name")]
    pub input_backend_name: String,
    /// VHF 虚拟 HID 驱动是否就绪。
    #[serde(default)]
    pub virtual_hid_ready: bool,
    /// VHF 虚拟 HID 驱动版本（未就绪时为 `null`）。
    #[serde(default)]
    pub virtual_hid_version: Option<String>,
    /// 处于 Win32 降级模式时的中文原因；VHF 就绪时为 `null`。
    #[serde(default)]
    pub fallback_reason: Option<String>,
    /// 面向人的中文提示（暂停、礼让、错误原因等）；正常 `Active` 时可为 `null`。
    #[serde(default)]
    pub last_message: Option<String>,
}

fn default_backend_name() -> String {
    "Win32 SendInput".to_string()
}

impl Default for RuntimeStatus {
    fn default() -> Self {
        Self {
            pid: 0,
            updated_at_utc: String::new(),
            state: RuntimeState::NoController,
            steam_state: SteamState::NoSteam,
            controller_name: String::new(),
            foreground_elevated: false,
            config_path: String::new(),
            bindings_count: 0,
            input_backend: InputBackendKind::Win32SendInput,
            input_backend_name: default_backend_name(),
            virtual_hid_ready: false,
            virtual_hid_version: None,
            fallback_reason: None,
            last_message: None,
        }
    }
}

/// 运行时状态文件的读写封装（原子 `.tmp` 刷盘替换）。
pub struct RuntimeStatusStore {
    status_path: PathBuf,
}

impl RuntimeStatusStore {
    /// 默认状态文件名。
    pub const DEFAULT_FILE_NAME: &'static str = "runtime-status.json";

    /// 创建状态存储。
    pub fn new(status_path: impl Into<PathBuf>) -> Self {
        Self {
            status_path: status_path.into(),
        }
    }

    /// 状态文件路径。
    pub fn status_path(&self) -> &Path {
        &self.status_path
    }

    /// 原子写入状态文件。
    pub fn write(&self, status: &RuntimeStatus) -> Result<(), String> {
        let json = serde_json::to_string_pretty(status)
            .map_err(|e| format!("序列化运行时状态失败：{e}"))?;
        write_text_atomic(&self.status_path, &(json + "\n"))
            .map_err(|e| format!("写入运行时状态文件失败：{e}"))
    }

    /// 读取状态；文件不存在、为空或被截断/损坏时返回 `None`。
    pub fn read(&self) -> Option<RuntimeStatus> {
        self.try_read().ok()
    }

    /// 尝试读取状态；失败时返回中文错误描述。
    pub fn try_read(&self) -> Result<RuntimeStatus, String> {
        if !self.status_path.exists() {
            return Err(format!(
                "运行时状态文件不存在：{}",
                self.status_path.display()
            ));
        }

        let text = fs::read_to_string(&self.status_path)
            .map_err(|e| format!("读取运行时状态失败：{e}"))?;
        if text.trim().is_empty() {
            return Err("运行时状态文件内容为空。".to_string());
        }

        serde_json::from_str::<RuntimeStatus>(&text)
            .map_err(|e| format!("读取运行时状态失败：{e}"))
    }

    /// 删除状态文件（引擎优雅退出时调用）；不存在时静默成功。
    pub fn delete(&self) -> std::io::Result<()> {
        if self.status_path.exists() {
            fs::remove_file(&self.status_path)?;
        }
        Ok(())
    }
}
