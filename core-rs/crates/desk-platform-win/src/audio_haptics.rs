//! 音频转震动驱动（`音频转震动.exe`）伴随进程管理器：
//! 状态检查、同目录 `USBPcapSetup-*.exe` 只读提醒、按规范化完整路径识别实例、
//! 防双开启动（注入 `SC_LIZARD_RESCUE=0`）与优雅关闭（`WM_CLOSE` 等 1500ms + 进程树兜底）。

use std::fs;
use std::path::{Path, PathBuf};
use std::process::Command;

use serde::{Deserialize, Serialize};

use desk_core::config::AudioHapticsConfig;

use crate::paths::normalize_absolute_path;
use crate::process::{
    enumerate_processes, is_pid_alive, kill_process_tree, try_close_main_window,
    wait_for_process_exit,
};

/// 探测到的运行中关联进程信息。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct AudioHapticsProcessInfo {
    /// 进程 PID。
    pub pid: u32,
    /// 进程名（不含或含 `.exe` 均可，匹配时忽略 `.exe` 后缀与大小写）。
    pub process_name: String,
    /// 规范化后的可执行文件完整路径（无法查询时为 `None`）。
    pub executable_path: Option<PathBuf>,
}

/// 音频转震动驱动（`音频转震动.exe`）状态快照（字段 camelCase 对齐 C# CLI）。
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AudioHapticsStatus {
    /// 目标进程当前是否正在运行。
    pub is_running: bool,
    /// 运行中的主进程 PID；未运行时为 `None`。
    pub pid: Option<u32>,
    /// 规范化后的配置可执行文件路径（未配置时为空字符串）。
    pub executable_path: String,
    /// 配置的可执行文件在磁盘上是否存在。
    pub file_exists: bool,
    /// 可执行文件同目录是否存在 `USBPcapSetup-*.exe` 安装包（仅作温和提示，绝不改动用户文件）。
    pub has_auto_install_usbpcap_warning: bool,
    /// 面向用户/日志的中文状态或操作结果说明。
    pub message: String,
}

/// 音频转震动进程与文件探针抽象，便于离线单元测试注入 Mock。
pub trait AudioHapticsProcessOps {
    /// 检查文件是否存在。
    fn file_exists(&self, path: &Path) -> bool;

    /// 检查目录顶层是否存在 `USBPcapSetup-*.exe` 安装包（纯只读）。
    fn has_usbpcap_setup_in_dir(&self, directory: &Path) -> bool;

    /// 查找正在运行的匹配进程（按规范化完整路径或默认进程名匹配）。
    fn find_matching_processes(
        &self,
        normalized_executable_path: Option<&Path>,
        default_process_name: &str,
    ) -> Vec<AudioHapticsProcessInfo>;

    /// 启动进程并返回新进程 PID。
    fn start_process(
        &self,
        executable_path: &Path,
        working_directory: &Path,
        disable_lizard_rescue: bool,
    ) -> Result<u32, String>;

    /// 判断指定 PID 的进程是否仍在运行。
    fn is_process_alive(&self, pid: u32) -> bool;

    /// 向进程主窗口发送关闭请求（`WM_CLOSE`），返回是否成功投递。
    fn try_close_main_window(&self, pid: u32) -> bool;

    /// 等待进程在指定毫秒数内退出；已退出返回 `true`，超时仍存活返回 `false`。
    fn wait_for_exit(&self, pid: u32, timeout_ms: u32) -> bool;

    /// 强制终止整个进程树（优雅关闭超时后的兜底）。
    fn kill_process_tree(&self, pid: u32);
}

/// 默认的 Windows 进程与文件系统探针实现。
#[derive(Debug, Default, Clone, Copy)]
pub struct DefaultAudioHapticsProcessOps;

impl AudioHapticsProcessOps for DefaultAudioHapticsProcessOps {
    fn file_exists(&self, path: &Path) -> bool {
        !path.as_os_str().is_empty() && path.is_file()
    }

    fn has_usbpcap_setup_in_dir(&self, directory: &Path) -> bool {
        if directory.as_os_str().is_empty() || !directory.is_dir() {
            return false;
        }
        let Ok(entries) = fs::read_dir(directory) else {
            return false;
        };
        for entry in entries.flatten() {
            let path = entry.path();
            if !path.is_file() {
                continue;
            }
            if let Some(file_name) = path.file_name().and_then(|n| n.to_str()) {
                if is_usbpcap_setup_filename(file_name) {
                    return true;
                }
            }
        }
        false
    }

    fn find_matching_processes(
        &self,
        normalized_executable_path: Option<&Path>,
        default_process_name: &str,
    ) -> Vec<AudioHapticsProcessInfo> {
        let normalized_target = normalized_executable_path
            .map(normalize_absolute_path)
            .map(|p| p.to_string_lossy().into_owned());

        let mut matched = Vec::new();
        for proc_info in enumerate_processes(true) {
            let path_matched = match (&normalized_target, &proc_info.full_path) {
                (Some(target), Some(actual)) if !target.is_empty() => {
                    let actual_norm = normalize_absolute_path(actual);
                    paths_equal_ignore_ascii_case(target, &actual_norm.to_string_lossy())
                }
                _ => false,
            };

            let name_matched = !default_process_name.is_empty()
                && process_name_matches(&proc_info.exe_name, default_process_name);

            if path_matched || name_matched {
                let stem = strip_exe_suffix(&proc_info.exe_name).to_string();
                matched.push(AudioHapticsProcessInfo {
                    pid: proc_info.pid,
                    process_name: stem,
                    executable_path: proc_info.full_path,
                });
            }
        }

        matched.sort_by_key(|p| p.pid);
        matched
    }

    fn start_process(
        &self,
        executable_path: &Path,
        working_directory: &Path,
        disable_lizard_rescue: bool,
    ) -> Result<u32, String> {
        let mut cmd = Command::new(executable_path);
        if !working_directory.as_os_str().is_empty() {
            cmd.current_dir(working_directory);
        }
        if disable_lizard_rescue {
            cmd.env(AudioHapticsManager::<Self>::LIZARD_RESCUE_ENV_VAR, "0");
        }

        let child = cmd
            .spawn()
            .map_err(|e| format!("无法拉起子进程（{}）：{e}", executable_path.display()))?;
        Ok(child.id())
    }

    fn is_process_alive(&self, pid: u32) -> bool {
        is_pid_alive(pid)
    }

    fn try_close_main_window(&self, pid: u32) -> bool {
        try_close_main_window(pid)
    }

    fn wait_for_exit(&self, pid: u32, timeout_ms: u32) -> bool {
        wait_for_process_exit(pid, timeout_ms)
    }

    fn kill_process_tree(&self, pid: u32) {
        kill_process_tree(pid);
    }
}

/// 音频转震动驱动（`音频转震动.exe`）联动管理器。
pub struct AudioHapticsManager<O: AudioHapticsProcessOps = DefaultAudioHapticsProcessOps> {
    process_ops: O,
}

impl Default for AudioHapticsManager<DefaultAudioHapticsProcessOps> {
    fn default() -> Self {
        Self::new()
    }
}

impl AudioHapticsManager<DefaultAudioHapticsProcessOps> {
    /// 使用默认 Windows 进程与文件系统实现创建管理器。
    pub fn new() -> Self {
        Self {
            process_ops: DefaultAudioHapticsProcessOps,
        }
    }
}

impl<O: AudioHapticsProcessOps> AudioHapticsManager<O> {
    /// 默认的音频转震动进程名（不含 `.exe`）。
    pub const DEFAULT_PROCESS_NAME: &'static str = "音频转震动";

    /// 同目录 USBPcap 安装包匹配模式说明（仅作只读提示，绝不修改用户文件）。
    pub const USBPCAP_SETUP_PATTERN: &'static str = "USBPcapSetup-*.exe";

    /// 抑制 8 秒 Lizard 兜底恢复的环境变量名。
    pub const LIZARD_RESCUE_ENV_VAR: &'static str = "SC_LIZARD_RESCUE";

    /// 优雅关闭等待超时（毫秒）。
    pub const GRACEFUL_STOP_TIMEOUT_MS: u32 = 1500;

    /// 启动后确认进程存活的等待时间（毫秒）。
    pub const STARTUP_CONFIRM_TIMEOUT_MS: u32 = 250;

    /// 使用指定的进程操作抽象创建管理器（用于离线单元测试）。
    pub fn with_ops(process_ops: O) -> Self {
        Self { process_ops }
    }

    /// 只读访问底层进程操作实现（测试用）。
    pub fn process_ops(&self) -> &O {
        &self.process_ops
    }

    /// 查询当前运行状态、文件存在性与同目录 `USBPcapSetup-*.exe` 安装包提示。
    pub fn get_status(&self, config: &AudioHapticsConfig) -> AudioHapticsStatus {
        let (normalized_text, normalized_path, file_exists, has_usbpcap_warning) =
            self.inspect_path(&config.executable_path);
        let running = self.process_ops.find_matching_processes(
            normalized_path.as_deref(),
            Self::DEFAULT_PROCESS_NAME,
        );

        if let Some(first) = running.first() {
            return AudioHapticsStatus {
                is_running: true,
                pid: Some(first.pid),
                executable_path: normalized_text,
                file_exists,
                has_auto_install_usbpcap_warning: has_usbpcap_warning,
                message: format!("音频转震动运行中（PID {}）。", first.pid),
            };
        }

        if normalized_text.is_empty() {
            return AudioHapticsStatus {
                is_running: false,
                pid: None,
                executable_path: String::new(),
                file_exists: false,
                has_auto_install_usbpcap_warning: false,
                message: "未配置音频转震动程序路径。".to_string(),
            };
        }

        if !file_exists {
            return AudioHapticsStatus {
                is_running: false,
                pid: None,
                executable_path: normalized_text.clone(),
                file_exists: false,
                has_auto_install_usbpcap_warning: has_usbpcap_warning,
                message: format!("未找到音频转震动程序：{normalized_text}"),
            };
        }

        AudioHapticsStatus {
            is_running: false,
            pid: None,
            executable_path: normalized_text,
            file_exists: true,
            has_auto_install_usbpcap_warning: has_usbpcap_warning,
            message: "音频转震动已停止。".to_string(),
        }
    }

    /// 启动音频转震动驱动：若已运行则幂等返回（防双开）；
    /// 否则校验文件存在、设置工作目录并按配置注入 `SC_LIZARD_RESCUE=0`，拉起后短等待确认进程存活。
    pub fn start(&self, config: &AudioHapticsConfig) -> AudioHapticsStatus {
        let (normalized_text, normalized_path, file_exists, has_usbpcap_warning) =
            self.inspect_path(&config.executable_path);
        let existing = self.process_ops.find_matching_processes(
            normalized_path.as_deref(),
            Self::DEFAULT_PROCESS_NAME,
        );

        if let Some(first) = existing.first() {
            return AudioHapticsStatus {
                is_running: true,
                pid: Some(first.pid),
                executable_path: normalized_text,
                file_exists,
                has_auto_install_usbpcap_warning: has_usbpcap_warning,
                message: format!(
                    "音频转震动已在运行中（PID {}），已幂等跳过重复启动。",
                    first.pid
                ),
            };
        }

        let Some(ref exe_path) = normalized_path else {
            return AudioHapticsStatus {
                is_running: false,
                pid: None,
                executable_path: String::new(),
                file_exists: false,
                has_auto_install_usbpcap_warning: false,
                message: "无法启动：未配置音频转震动程序路径。".to_string(),
            };
        };

        if !file_exists {
            return AudioHapticsStatus {
                is_running: false,
                pid: None,
                executable_path: normalized_text.clone(),
                file_exists: false,
                has_auto_install_usbpcap_warning: has_usbpcap_warning,
                message: format!("无法启动：未找到音频转震动程序 {normalized_text}。"),
            };
        }

        let working_directory = exe_path
            .parent()
            .filter(|p| !p.as_os_str().is_empty())
            .unwrap_or_else(|| Path::new("."));

        let launched_pid = match self.process_ops.start_process(
            exe_path,
            working_directory,
            config.disable_lizard_rescue,
        ) {
            Ok(pid) => pid,
            Err(err) => {
                return AudioHapticsStatus {
                    is_running: false,
                    pid: None,
                    executable_path: normalized_text,
                    file_exists: true,
                    has_auto_install_usbpcap_warning: has_usbpcap_warning,
                    message: format!("启动音频转震动失败：{err}"),
                };
            }
        };

        // WaitForExit 在确认窗内提前退出时返回 true；若超时仍运行则返回 false。
        let exited_early = self
            .process_ops
            .wait_for_exit(launched_pid, Self::STARTUP_CONFIRM_TIMEOUT_MS);
        let alive = !exited_early && self.process_ops.is_process_alive(launched_pid);
        if !alive {
            return AudioHapticsStatus {
                is_running: false,
                pid: None,
                executable_path: normalized_text,
                file_exists: true,
                has_auto_install_usbpcap_warning: has_usbpcap_warning,
                message: "音频转震动启动后已退出，请检查驱动状态或设备连接。".to_string(),
            };
        }

        AudioHapticsStatus {
            is_running: true,
            pid: Some(launched_pid),
            executable_path: normalized_text,
            file_exists: true,
            has_auto_install_usbpcap_warning: has_usbpcap_warning,
            message: format!("音频转震动已启动（PID {launched_pid}）。"),
        }
    }

    /// 优雅关闭音频转震动驱动：优先向顶层窗口发送 `WM_CLOSE` 并等待最多 1500ms，
    /// 超时再强杀进程树；未运行时幂等返回。
    pub fn stop(&self, config: &AudioHapticsConfig) -> AudioHapticsStatus {
        let (normalized_text, normalized_path, file_exists, has_usbpcap_warning) =
            self.inspect_path(&config.executable_path);
        let running = self.process_ops.find_matching_processes(
            normalized_path.as_deref(),
            Self::DEFAULT_PROCESS_NAME,
        );

        if running.is_empty() {
            return AudioHapticsStatus {
                is_running: false,
                pid: None,
                executable_path: normalized_text,
                file_exists,
                has_auto_install_usbpcap_warning: has_usbpcap_warning,
                message: "音频转震动未在运行。".to_string(),
            };
        }

        let mut forced_kill = false;
        for proc_info in &running {
            let closed_gracefully = self.process_ops.try_close_main_window(proc_info.pid)
                && self
                    .process_ops
                    .wait_for_exit(proc_info.pid, Self::GRACEFUL_STOP_TIMEOUT_MS);

            if !closed_gracefully && self.process_ops.is_process_alive(proc_info.pid) {
                self.process_ops.kill_process_tree(proc_info.pid);
                let _ = self.process_ops.wait_for_exit(proc_info.pid, 500);
                forced_kill = true;
            }
        }

        let remaining = self.process_ops.find_matching_processes(
            normalized_path.as_deref(),
            Self::DEFAULT_PROCESS_NAME,
        );
        if let Some(first) = remaining.first() {
            return AudioHapticsStatus {
                is_running: true,
                pid: Some(first.pid),
                executable_path: normalized_text,
                file_exists,
                has_auto_install_usbpcap_warning: has_usbpcap_warning,
                message: format!(
                    "音频转震动关闭未完全退出（仍有进程 PID {} 存活）。",
                    first.pid
                ),
            };
        }

        AudioHapticsStatus {
            is_running: false,
            pid: None,
            executable_path: normalized_text,
            file_exists,
            has_auto_install_usbpcap_warning: has_usbpcap_warning,
            message: if forced_kill {
                "音频转震动未在 1500ms 内响应优雅关闭，已强制终止进程树。".to_string()
            } else {
                "已优雅关闭音频转震动。".to_string()
            },
        }
    }

    fn inspect_path(&self, raw_path: &str) -> (String, Option<PathBuf>, bool, bool) {
        let trimmed = raw_path.trim();
        if trimmed.is_empty() {
            return (String::new(), None, false, false);
        }

        let normalized_path = normalize_absolute_path(Path::new(trimmed));
        let normalized_text = normalized_path.to_string_lossy().into_owned();
        let file_exists = self.process_ops.file_exists(&normalized_path);
        let has_usbpcap_warning = normalized_path
            .parent()
            .filter(|dir| !dir.as_os_str().is_empty())
            .is_some_and(|dir| self.process_ops.has_usbpcap_setup_in_dir(dir));

        (
            normalized_text,
            Some(normalized_path),
            file_exists,
            has_usbpcap_warning,
        )
    }
}

/// 判断文件名是否匹配 `USBPcapSetup-*.exe`（忽略 ASCII 大小写）。
pub fn is_usbpcap_setup_filename(file_name: &str) -> bool {
    let lower = file_name.trim().to_ascii_lowercase();
    lower.starts_with("usbpcapsetup-")
        && lower.ends_with(".exe")
        && lower.len() >= "usbpcapsetup-.exe".len()
}

pub fn strip_exe_suffix(name: &str) -> &str {
    let bytes = name.as_bytes();
    if bytes.len() >= 4 && bytes[bytes.len() - 4..].eq_ignore_ascii_case(b".exe") {
        &name[..name.len() - 4]
    } else {
        name
    }
}

pub fn process_name_matches(exe_name: &str, expected_stem: &str) -> bool {
    let actual_stem = strip_exe_suffix(exe_name.trim());
    let expected = strip_exe_suffix(expected_stem.trim());
    actual_stem.eq_ignore_ascii_case(expected)
}

fn paths_equal_ignore_ascii_case(a: &str, b: &str) -> bool {
    a.eq_ignore_ascii_case(b)
}
